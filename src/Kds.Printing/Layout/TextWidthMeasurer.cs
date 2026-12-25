namespace Kds.Printing.Layout;

using Kds.Printing.Fonts;
using Kds.Printing.Rules;
using SkiaSharp;

/// <summary>单个字体 run 的度量结果（宽度已 Round3 + 垂直度量）。</summary>
/// <param name="FontId">FontId。</param>
/// <param name="Text">run 文本。</param>
/// <param name="FontPx">位图字号（<c>24 × hy × FontScale</c>）。</param>
/// <param name="Width">宽度（dots，已 Round3）。</param>
/// <param name="Ascent">字身升部 <c>ceil(-Metrics.Ascent)</c>（正数）。</param>
/// <param name="Descent">字身降部 <c>ceil(Metrics.Descent)</c>（正数）。</param>
public sealed record FontRunMetrics(
    string FontId,
    string Text,
    int FontPx,
    decimal Width,
    int Ascent,
    int Descent);

/// <summary>
/// 文本宽度/垂直度量（设计 §3.2 / §3.3 / §5.3）：
/// <list type="bullet">
/// <item>Image：先按回退链 <see cref="FontResolver.SplitRuns"/> 逐字切分，每段用 Skia 前进宽度测量，再各自 Round3 求和；</item>
/// <item>EscPos：GBK 列宽 × 12 dots（ASCII 1 列，其余含 CJK/全角 2 列）；</item>
/// <item>水平缩放：位图 <c>Width = advance(FontPx) × wx / hy</c>（等价于「24px 基准宽度 × wx」，即两倍高只加高不增宽、
/// 两倍大宽×2；与 EscPos <c>GS ! n</c> 两模式同档同宽，详见 <see cref="FontSizeEntry.HorizontalScale"/> 说明）。</item>
/// </list>
/// </summary>
public sealed class TextWidthMeasurer
{
    private readonly FontResolver _resolver;

    /// <summary>构造度量器。</summary>
    /// <param name="resolver">字体解析器（决定逐字回退链与本机字体可用性）。</param>
    public TextWidthMeasurer(FontResolver resolver)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <summary>
    /// 测量文本宽度（dots，<b>已 Round3</b>）。
    /// <para>
    /// Image：<paramref name="text"/> 先按 <see cref="FontResolver.SplitRuns"/> 切段，每段各自 Round3 后求和再 Round3；
    /// EscPos：GBK 列宽 × 12 × wx × FontScale。
    /// </para>
    /// </summary>
    /// <param name="text">文本（空/null 返回 0）。</param>
    /// <param name="style">run 样式。</param>
    /// <param name="warnings">可选：逐字回退/字体缺失 Warnings 收集器。</param>
    /// <returns>收敛后的宽度 decimal。</returns>
    public decimal Measure(string? text, TextRunStyle style, ICollection<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(style);

        if (string.IsNullOrEmpty(text))
            return 0m;

        if (style.RenderMode == PrintRenderMode.EscPos)
        {
            var entry = style.SizeEntry;
            return DotMath.Round3(CountColumns(text) * (decimal)PrintPaperWidth.ColDot * entry.WidthFactor * style.FontScale);
        }

        var runs = _resolver.SplitRuns(text, style.Lang, style.FontBinding, warnings);
        return MeasureRuns(runs, style);
    }

    /// <summary>
    /// 测量多个已切分 run 的总宽（各段先 Round3，求和后再 Round3）。
    /// </summary>
    /// <param name="runs">字体 run 列表。</param>
    /// <param name="style">run 样式。</param>
    /// <returns>收敛后的总宽。</returns>
    public decimal MeasureRuns(IReadOnlyList<FontRun> runs, TextRunStyle style)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(style);

        if (runs.Count == 0)
            return 0m;

        decimal sum = 0m;
        foreach (var run in runs)
            sum += MeasureRun(run, style);

        return DotMath.Round3(sum);
    }

    /// <summary>
    /// 测量单个 run 宽度（dots，已 Round3）。
    /// </summary>
    /// <param name="run">字体 run。</param>
    /// <param name="style">run 样式。</param>
    /// <returns>收敛后的宽度。</returns>
    public decimal MeasureRun(FontRun run, TextRunStyle style)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(style);

        var entry = style.SizeEntry;
        if (style.RenderMode == PrintRenderMode.EscPos)
        {
            return DotMath.Round3(CountColumns(run.Text) * (decimal)PrintPaperWidth.ColDot * entry.WidthFactor * style.FontScale);
        }

        using var font = CreateFont(run.Typeface, style.FontPx);
        var advance = font.MeasureText(run.Text, null);
        return DotMath.Round3((decimal)advance * entry.WidthFactor / entry.HeightFactor);
    }

    /// <summary>
    /// 测量单个 run：宽度（已 Round3）+ 垂直度量（<c>Ascent = ceil(-Metrics.Ascent)</c>、<c>Descent = ceil(Metrics.Descent)</c>，均正数）。
    /// EscPos 模式无软字体基线概念：<c>Ascent = FontPx</c>、<c>Descent = 0</c>（仅作统一接口占位）。
    /// </summary>
    /// <param name="run">字体 run。</param>
    /// <param name="style">run 样式。</param>
    /// <returns>度量结果。</returns>
    public FontRunMetrics MeasureMetrics(FontRun run, TextRunStyle style)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(style);

        var width = MeasureRun(run, style);
        if (style.RenderMode == PrintRenderMode.EscPos)
            return new FontRunMetrics(run.FontId, run.Text, style.FontPx, width, style.FontPx, 0);

        using var font = CreateFont(run.Typeface, style.FontPx);
        var metrics = font.Metrics;
        var ascent = (int)Math.Ceiling(-(double)metrics.Ascent);
        var descent = (int)Math.Ceiling((double)metrics.Descent);
        return new FontRunMetrics(run.FontId, run.Text, style.FontPx, width, ascent, descent);
    }

    /// <summary>
    /// 把一段文本按回退链切成物理 run 并算好垂直度量（供 H1 行基线对齐使用）。
    /// </summary>
    /// <param name="text">文本。</param>
    /// <param name="style">run 样式。</param>
    /// <param name="warnings">可选：Warnings 收集器。</param>
    /// <returns>每段同字体 run 的 <see cref="RowRunInput"/>。</returns>
    public IReadOnlyList<RowRunInput> DescribeRuns(string? text, TextRunStyle style, ICollection<string>? warnings = null)
    {
        ArgumentNullException.ThrowIfNull(style);

        if (string.IsNullOrEmpty(text))
            return [];

        if (style.RenderMode == PrintRenderMode.EscPos)
            return [new RowRunInput(text, FontCatalog.Builtin, style.FontPx, style.FontPx, 0)];

        var runs = _resolver.SplitRuns(text, style.Lang, style.FontBinding, warnings);
        var result = new List<RowRunInput>(runs.Count);
        foreach (var run in runs)
        {
            var m = MeasureMetrics(run, style);
            result.Add(new RowRunInput(m.Text, m.FontId, m.FontPx, m.Ascent, m.Descent));
        }

        return result;
    }

    /// <summary>
    /// GBK 列宽：ASCII（&lt; 0x80）1 列，其余（CJK / 全角标点 / 非 ASCII 码位）2 列。
    /// </summary>
    /// <param name="text">文本。</param>
    /// <returns>列数。</returns>
    public static int CountColumns(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var columns = 0;
        foreach (var rune in text.EnumerateRunes())
            columns += rune.Value < 0x80 ? 1 : 2;
        return columns;
    }

    /// <summary>
    /// 创建按 §3.2 锁死参数的 <see cref="SKFont"/>：
    /// <c>Hinting = Normal</c>、<c>Subpixel = false</c>、<c>Edging = Antialias</c>、<c>EmbeddedBitmaps = false</c>。
    /// 调用方负责 Dispose（渲染过程无静态可变状态）。
    /// </summary>
    /// <param name="typeface">字体对象。</param>
    /// <param name="fontPx">字号（dots，正整数）。</param>
    /// <returns>新 <see cref="SKFont"/>。</returns>
    public static SKFont CreateFont(SKTypeface typeface, int fontPx)
    {
        ArgumentNullException.ThrowIfNull(typeface);
        if (fontPx <= 0)
            throw new ArgumentOutOfRangeException(nameof(fontPx), fontPx, "FontPx 必须为正整数。");

        return new SKFont(typeface, fontPx)
        {
            Hinting = SKFontHinting.Normal,
            Subpixel = false,
            Edging = SKFontEdging.Antialias,
            EmbeddedBitmaps = false,
        };
    }
}
