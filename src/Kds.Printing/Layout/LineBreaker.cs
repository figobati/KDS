namespace Kds.Printing.Layout;

using System.Text;
using Kds.Printing.Rules;
using Kds.Printing.Templates;

/// <summary>一段同一样式的内联文本（<see cref="LineBreaker"/> 的多样式输入单元）。</summary>
/// <param name="Text">文本。</param>
/// <param name="Style">度量/字体样式。</param>
/// <param name="IsSecondary">是否副语言段（双语 Parenthesis 括号内 / SecondLine 副行）。</param>
public sealed record InlineSpan(string Text, TextRunStyle Style, bool IsSecondary = false);

/// <summary>折行后一行内的一段同一样式文本。</summary>
/// <param name="Text">文本。</param>
/// <param name="Style">样式。</param>
/// <param name="IsSecondary">是否副语言段。</param>
public sealed record BrokenSpan(string Text, TextRunStyle Style, bool IsSecondary);

/// <summary>
/// 折行结果的一行（设计 §3.6）：<see cref="X"/> 是相对块左边界（预算区起点）的偏移。
/// </summary>
/// <param name="Spans">行内各样式段（保序）。</param>
/// <param name="Width">行宽（dots，已 Round3；不含续行缩进）。</param>
/// <param name="X">行起点 X（dots）：左对齐首行 0 / 续行 <c>IndentCols × 12</c>；居中逐行居中；右对齐逐行右对齐。</param>
/// <param name="IsFirstLine">是否块的首行。</param>
public sealed record BrokenLine(IReadOnlyList<BrokenSpan> Spans, decimal Width, decimal X, bool IsFirstLine)
{
    /// <summary>整行文本（各段拼接）。</summary>
    public string Text => string.Concat(Spans.Select(s => s.Text));
}

/// <summary>
/// 折行算法（设计 §3.6，照抄 + <see cref="Break(string?, TextRunStyle, decimal, int, TemplateAlign, ICollection{string}?)"/> 多样式扩展）：
/// <list type="number">
/// <item>先按回退链切 FontRun（度量内部 <see cref="TextWidthMeasurer"/> 完成）；Measure 用 Round3；</item>
/// <item><c>Round3(Measure(text)) &lt;= budgetDots</c> → 单行返回（不折）；</item>
/// <item>Tokenize：连续 <c>[A-Za-z0-9._%+\-/#:@&amp;']</c> 为一个词 token；其余每 Unicode 码位一个 token；</item>
/// <item>贪心装行：fits → cur += u；不 fits → 避头标点移上一行末 token 到下行；cur 空（单 token 超预算）→
/// 词按码位硬拆、单码位独占一行不缩放不截断；否则 flush；</item>
/// <item>续行缩进：除首行外 <c>IndentCols × 12</c> dots（默认 2 → 24）；<c>Align=Center</c> 块续行不缩进、逐行居中；</item>
/// <item>任何分支不截断。</item>
/// </list>
/// </summary>
public sealed class LineBreaker
{
    /// <summary>续行缩进缺省列数（设计 §3.6：默认 2 → 24 dots）。</summary>
    public const int DefaultIndentCols = 2;

    /// <summary>词 token 的 ASCII 字符集（设计 §3.6 第 3 步原文）。</summary>
    public const string WordChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._%+-/#:@&'";

    /// <summary>
    /// 避头标点（设计 §3.6 第 4 步原文，去重）：
    /// <c>，。、；：？！）》」』】）…%.,;:?!)]}</c>。
    /// </summary>
    public const string ForbiddenLineStartChars = "，。、；：？！）》」』】）…%.,;:?!)]}";

    private readonly TextWidthMeasurer _measurer;

    /// <summary>构造折行器。</summary>
    /// <param name="measurer">文本度量器（字体回退链 + Round3）。</param>
    public LineBreaker(TextWidthMeasurer measurer)
    {
        _measurer = measurer ?? throw new ArgumentNullException(nameof(measurer));
    }

    /// <summary>单样式折行（设计 §3.6 主入口）。</summary>
    /// <param name="text">待折行文本（空/null 返回空列表）。</param>
    /// <param name="style">文本样式（字体/字号/语言/模式）。</param>
    /// <param name="budgetDots">行预算（dots，整数；主文本列宽 × 12 或整行宽）。</param>
    /// <param name="indentCols">续行缩进列数（默认 2 → 24 dots；Center 块忽略）。</param>
    /// <param name="align">对齐（Left/Center/Right）。</param>
    /// <param name="warnings">可选：度量告警收集器（FontUnavailable/GlyphMissing）。</param>
    public IReadOnlyList<BrokenLine> Break(
        string? text,
        TextRunStyle style,
        decimal budgetDots,
        int indentCols = DefaultIndentCols,
        TemplateAlign align = TemplateAlign.Left,
        ICollection<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(style);
        if (string.IsNullOrEmpty(text))
            return [];
        return Break([new InlineSpan(text, style)], budgetDots, indentCols, align, warnings);
    }

    /// <summary>
    /// 多样式折行（同一段流内混排不同字体/字号，如 Row 内联 / Parenthesis 括号内副语言 0.75×）：算法同 §3.6，
    /// 候选宽度按「相邻同样式段各自 Round3 求和后再 Round3」计算（H2）。
    /// </summary>
    /// <param name="spans">内联文本段（空段忽略）。</param>
    /// <param name="budgetDots">行预算（dots，必须 &gt; 0）。</param>
    /// <param name="indentCols">续行缩进列数（默认 2）。</param>
    /// <param name="align">对齐。</param>
    /// <param name="warnings">可选：度量告警收集器。</param>
    public IReadOnlyList<BrokenLine> Break(
        IReadOnlyList<InlineSpan> spans,
        decimal budgetDots,
        int indentCols = DefaultIndentCols,
        TemplateAlign align = TemplateAlign.Left,
        ICollection<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(spans);
        if (budgetDots <= 0)
            throw new ArgumentOutOfRangeException(nameof(budgetDots), budgetDots, "折行预算必须为正数。");
        if (indentCols < 0)
            throw new ArgumentOutOfRangeException(nameof(indentCols), indentCols, "续行缩进列数不能为负。");

        var nonEmpty = new List<InlineSpan>(spans.Count);
        foreach (var span in spans)
        {
            ArgumentNullException.ThrowIfNull(span);
            ArgumentNullException.ThrowIfNull(span.Style);
            if (!string.IsNullOrEmpty(span.Text))
                nonEmpty.Add(span);
        }

        if (nonEmpty.Count == 0)
            return [];

        // 第 2 步：整段测量 <= 预算 → 单行返回（不折）。相邻同样式段先合并再各自 Round3 求和（H2）。
        var singleSpans = new List<BrokenSpan>();
        foreach (var span in nonEmpty)
        {
            if (singleSpans.Count > 0
                && ReferenceEquals(singleSpans[^1].Style, span.Style)
                && singleSpans[^1].IsSecondary == span.IsSecondary)
            {
                singleSpans[^1] = singleSpans[^1] with { Text = singleSpans[^1].Text + span.Text };
            }
            else
            {
                singleSpans.Add(new BrokenSpan(span.Text, span.Style, span.IsSecondary));
            }
        }

        var totalWidth = 0m;
        foreach (var span in singleSpans)
            totalWidth += _measurer.Measure(span.Text, span.Style, warnings);
        totalWidth = DotMath.Round3(totalWidth);
        if (totalWidth <= budgetDots)
            return [new BrokenLine(singleSpans, totalWidth, AlignX(align, budgetDots, totalWidth, isFirstLine: true, indentCols), IsFirstLine: true)];

        // 第 3 步：Tokenize（跨 span 不合并词）。
        var tokens = new List<StyledToken>();
        foreach (var span in nonEmpty)
        {
            foreach (var token in Tokenize(span.Text))
                tokens.Add(new StyledToken(token, span.Style, span.IsSecondary, IsWordToken(token)));
        }

        var lines = new List<List<StyledToken>>();
        var cur = new List<StyledToken>();

        void FlushCurrent(List<StyledToken> line)
        {
            var end = line.Count;
            while (end > 0 && IsWhitespaceToken(line[end - 1]))
                end--;
            if (end == 0)
                return;
            lines.Add(end == line.Count ? line : line.GetRange(0, end));
        }

        void FlushCur()
        {
            FlushCurrent(cur);
            cur = [];
        }

        bool FitsWith(StyledToken token)
        {
            var probe = new List<StyledToken>(cur.Count + 1);
            probe.AddRange(cur);
            probe.Add(token);
            return DotMath.Fits(MeasureTokens(probe, warnings), budgetDots);
        }

        bool FitsAlone(StyledToken token) => DotMath.Fits(MeasureTokens([token], warnings), budgetDots);

        bool FitsPiece(List<StyledToken> piece, StyledToken token)
        {
            var probe = new List<StyledToken>(piece.Count + 1);
            probe.AddRange(piece);
            probe.Add(token);
            return DotMath.Fits(MeasureTokens(probe, warnings), budgetDots);
        }

        // 第 4 步 c：单个 token 宽于预算 → 词按码位硬拆 / 单码位独占一行（不缩放不截断）。
        void OverflowToken(StyledToken token)
        {
            if (token.IsWord)
            {
                var piece = new List<StyledToken>();
                foreach (var rune in token.Text.EnumerateRunes())
                {
                    var cp = new StyledToken(rune.ToString(), token.Style, token.IsSecondary, IsWord: false);
                    if (FitsPiece(piece, cp))
                    {
                        piece.Add(cp);
                        continue;
                    }

                    if (piece.Count > 0)
                    {
                        lines.Add(piece);
                        piece = [];
                    }

                    if (FitsPiece(piece, cp))
                        piece.Add(cp);
                    else
                        lines.Add([cp]); // 单码位仍超预算：独占一行原样输出
                }

                cur = piece;
                return;
            }

            lines.Add([token]); // 非词 token（超宽单字/超宽全角标点）：独占一行，不缩放不截断
            cur = [];
        }

        foreach (var u in tokens)
        {
            if (cur.Count == 0)
            {
                // 续行行首：前导空格丢弃（首行保留原文空格）。
                if (lines.Count > 0 && IsWhitespaceToken(u))
                    continue;

                if (FitsAlone(u))
                {
                    cur.Add(u);
                }
                else
                {
                    OverflowToken(u);
                }

                continue;
            }

            // 第 4 步 a：fits → cur += u。
            if (FitsWith(u))
            {
                cur.Add(u);
                continue;
            }

            // 第 4 步 b：避头标点。
            if (IsForbiddenLineStart(u.Text))
            {
                if (cur.Count >= 2)
                {
                    var moved = cur[^1];
                    cur.RemoveAt(cur.Count - 1);
                    FlushCur();
                    cur.Add(moved);
                    cur.Add(u);
                }
                else
                {
                    // cur 仅 1 token：忽略「移上一行末 token」，u 另起一行。
                    FlushCur();
                    if (IsWhitespaceToken(u))
                        continue;
                    if (FitsAlone(u))
                        cur.Add(u);
                    else
                        OverflowToken(u);
                }

                continue;
            }

            // 第 4 步 c：否则 flush(cur)（行尾空格丢弃）；u 另起一行（前导空格丢弃）。
            FlushCur();
            if (IsWhitespaceToken(u))
                continue;
            if (FitsAlone(u))
                cur.Add(u);
            else
                OverflowToken(u);
        }

        if (cur.Count > 0)
            FlushCurrent(cur);

        // 第 5/6 步：汇总每行宽度 + 续行缩进 / 对齐。
        var result = new List<BrokenLine>(lines.Count);
        var indentDots = (decimal)indentCols * PrintPaperWidth.ColDot;
        for (var k = 0; k < lines.Count; k++)
        {
            var lineTokens = lines[k];
            var brokenSpans = new List<BrokenSpan>();
            var width = 0m;
            var i = 0;
            while (i < lineTokens.Count)
            {
                var style = lineTokens[i].Style;
                var isSecondary = lineTokens[i].IsSecondary;
                var builder = new StringBuilder();
                while (i < lineTokens.Count
                       && ReferenceEquals(lineTokens[i].Style, style)
                       && lineTokens[i].IsSecondary == isSecondary)
                {
                    builder.Append(lineTokens[i].Text);
                    i++;
                }

                var text = builder.ToString();
                width += _measurer.Measure(text, style, warnings);
                brokenSpans.Add(new BrokenSpan(text, style, isSecondary));
            }

            width = DotMath.Round3(width);
            var isFirst = k == 0;
            decimal x = align switch
            {
                TemplateAlign.Center => DotMath.CenterX(budgetDots, width),
                TemplateAlign.Right => DotMath.RightX(budgetDots, width),
                _ => isFirst ? 0m : indentDots,
            };

            result.Add(new BrokenLine(brokenSpans, width, DotMath.Round3(x), isFirst));
        }

        return result;
    }

    /// <summary>
    /// Tokenize（设计 §3.6 第 3 步）：连续 <c>[A-Za-z0-9._%+\-/#:@&amp;']</c> 为一个词 token；
    /// 其余每个 Unicode 码位一个 token（CJK 字、全角标点、空格各 1 token）。
    /// </summary>
    /// <param name="text">文本。</param>
    /// <returns>token 序列（拼接 = 原文本）。</returns>
    public static IReadOnlyList<string> Tokenize(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var tokens = new List<string>();
        var word = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            if (IsWordRune(rune))
            {
                word.Append(rune.ToString());
                continue;
            }

            if (word.Length > 0)
            {
                tokens.Add(word.ToString());
                word.Clear();
            }

            tokens.Add(rune.ToString());
        }

        if (word.Length > 0)
            tokens.Add(word.ToString());

        return tokens;
    }

    /// <summary>该 token 是否为避头标点（设计 §3.6 第 4 步 b 集合）。</summary>
    /// <param name="token">token（通常为单码位）。</param>
    public static bool IsForbiddenLineStart(string token) =>
        !string.IsNullOrEmpty(token) && token.Length == 1 && ForbiddenLineStartChars.IndexOf(token[0]) >= 0;

    /// <summary>该 token 是否为「词」token（全由 <see cref="WordChars"/> 组成）。</summary>
    /// <param name="token">token。</param>
    public static bool IsWordToken(string token)
    {
        if (string.IsNullOrEmpty(token))
            return false;
        foreach (var c in token)
        {
            if (c >= 0x80 || WordChars.IndexOf(c) < 0)
                return false;
        }

        return true;
    }

    private static bool IsWordRune(Rune rune) =>
        rune.Value < 0x80 && WordChars.IndexOf((char)rune.Value) >= 0;

    private static bool IsWhitespaceToken(StyledToken token)
    {
        foreach (var c in token.Text)
        {
            if (!char.IsWhiteSpace(c))
                return false;
        }

        return token.Text.Length > 0;
    }

    private static decimal AlignX(TemplateAlign align, decimal budgetDots, decimal width, bool isFirstLine, int indentCols) => align switch
    {
        TemplateAlign.Center => DotMath.CenterX(budgetDots, width),
        TemplateAlign.Right => DotMath.RightX(budgetDots, width),
        _ => isFirstLine ? 0m : (decimal)indentCols * PrintPaperWidth.ColDot,
    };

    private decimal MeasureTokens(IReadOnlyList<StyledToken> tokens, ICollection<string>? warnings)
    {
        if (tokens.Count == 0)
            return 0m;

        var sum = 0m;
        var i = 0;
        while (i < tokens.Count)
        {
            var style = tokens[i].Style;
            var isSecondary = tokens[i].IsSecondary;
            var builder = new StringBuilder();
            while (i < tokens.Count
                   && ReferenceEquals(tokens[i].Style, style)
                   && tokens[i].IsSecondary == isSecondary)
            {
                builder.Append(tokens[i].Text);
                i++;
            }

            sum += _measurer.Measure(builder.ToString(), style, warnings);
        }

        return DotMath.Round3(sum);
    }

    private sealed record StyledToken(string Text, TextRunStyle Style, bool IsSecondary, bool IsWord);
}
