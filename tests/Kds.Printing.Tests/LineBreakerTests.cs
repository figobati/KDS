namespace Kds.Printing.Tests;

using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Templates;
using Xunit;

/// <summary>
/// 折行算法（设计 §3.6）：EscPos 度量确定性（ASCII 12 dots / CJK 24 dots @ size 0），
/// 覆盖 英文词不拆 / 避头尾 / 超长词硬拆不截断 / 续行缩进 / 居中逐行居中 / 单行快路径。
/// </summary>
public sealed class LineBreakerTests
{
    private static readonly LineBreaker Breaker = LayoutTestFixtures.Breaker;
    private static readonly TextWidthMeasurer Measurer = LayoutTestFixtures.Measurer;

    private static TextRunStyle Style(int size = 0) => LayoutTestFixtures.EscPosStyle(size);

    private static IReadOnlyList<string> LinesOf(string text, decimal budget, int indentCols = 0, TemplateAlign align = TemplateAlign.Left)
        => Breaker.Break(text, Style(), budget, indentCols, align).Select(l => l.Text).ToList();

    // ── Tokenize ──────────────────────────────────────────────────────────

    [Fact]
    public void Tokenize_AsciiWordRun_IsSingleToken_AndOthersPerCodePoint()
    {
        Assert.Equal(
            new[] { "Hi", ",", " ", "你", "好", "!", " " },
            LineBreaker.Tokenize("Hi, 你好! "));

        Assert.Equal(new[] { "a-b%c+d.e_f", " ", "x2.5" }, LineBreaker.Tokenize("a-b%c+d.e_f x2.5"));
        Assert.Equal(new[] { "a/b:c@d&e'f" }, LineBreaker.Tokenize("a/b:c@d&e'f"));
        // 反：非词字符逐码位（全角括号/中文不并词）
        Assert.Equal(new[] { "（", "微", "辣", "）" }, LineBreaker.Tokenize("（微辣）"));
        Assert.Empty(LineBreaker.Tokenize(null));
        Assert.Empty(LineBreaker.Tokenize(string.Empty));
    }

    [Fact]
    public void Tokenize_ConcatEqualsOriginal()
    {
        const string text = "Black Pepper 牛肉粒（微辣） 份 1/2 50% +A&B'C";
        Assert.Equal(text, string.Concat(LineBreaker.Tokenize(text)));
    }

    [Fact]
    public void IsForbiddenLineStart_MatchesDesignSet()
    {
        foreach (var c in "，。、；：？！）》」』】）…%.,;:?!)]}")
            Assert.True(LineBreaker.IsForbiddenLineStart(c.ToString()), c.ToString());

        Assert.False(LineBreaker.IsForbiddenLineStart("好"));
        Assert.False(LineBreaker.IsForbiddenLineStart("("));
        Assert.False(LineBreaker.IsForbiddenLineStart("（"));
        Assert.False(LineBreaker.IsForbiddenLineStart("abc"));
        Assert.False(LineBreaker.IsForbiddenLineStart(string.Empty));
    }

    // ── 单行快路径 / 基本预算判定 ─────────────────────────────────────────

    [Fact]
    public void TextFitsBudget_Exactly_FastPathSingleLine()
    {
        var lines = Breaker.Break("hello wo", Style(), budgetDots: 96m, indentCols: 0);

        var line = Assert.Single(lines);
        Assert.Equal("hello wo", line.Text);
        Assert.Equal(96m, line.Width);
        Assert.Equal(0m, line.X);
        Assert.True(line.IsFirstLine);
    }

    [Fact]
    public void TextOverBudget_ByOneChar_Wraps()
    {
        // "hello wor" = 9 × 12 = 108 > 96 → 折行
        var lines = Breaker.Break("hello wor", Style(), budgetDots: 96m, indentCols: 0);

        Assert.Equal(["hello", "wor"], lines.Select(l => l.Text));
        Assert.DoesNotContain("…", string.Concat(lines.Select(l => l.Text)));
    }

    [Fact]
    public void EmptyOrNullText_ReturnsNoLines()
    {
        Assert.Empty(Breaker.Break(null, Style(), 96m));
        Assert.Empty(Breaker.Break(string.Empty, Style(), 96m));
    }

    [Fact]
    public void InvalidBudgetOrIndent_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Breaker.Break("abc", Style(), 0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => Breaker.Break("abc", Style(), -12m));
        Assert.Throws<ArgumentOutOfRangeException>(() => Breaker.Break("abc", Style(), 96m, indentCols: -1));
    }

    // ── 英文词不拆 ────────────────────────────────────────────────────────

    [Fact]
    public void EnglishWords_AreNeverSplitBetweenLines()
    {
        var lines = LinesOf("hello world", budget: 96m);

        Assert.Equal(["hello", "world"], lines);
        // 反：不是按字符填满 8 字符（若拆词会是 "hello wo" / "rld"）
        Assert.DoesNotContain(lines, l => l.Contains("hello w", StringComparison.Ordinal));
    }

    [Fact]
    public void EnglishWord_OverflowToNextLine_TrailingSpaceDropped()
    {
        // "one two three"：one(36)+space(12)+two(36)=84 <= 84；+space+three > 84
        var lines = Breaker.Break("one two three", Style(), budgetDots: 84m, indentCols: 0);

        Assert.Equal(["one two", "three"], lines.Select(l => l.Text));
        Assert.DoesNotContain(lines, l => l.Text.EndsWith(' '));
    }

    [Fact]
    public void EnglishWord_LongerThanBudget_HardSplitByCodePoint()
    {
        // "abcdefghij" = 120 dots，预算 48 → 每行 4 字符（48 dots）
        var lines = LinesOf("abcdefghij", budget: 48m);

        Assert.Equal(["abcd", "efgh", "ij"], lines);
        Assert.Equal("abcdefghij", string.Concat(lines));
    }

    [Fact]
    public void EnglishWord_HardSplit_LastPieceCanCombineWithFollowingTokens()
    {
        // "abcdefghij 好" 预算 96：前 8 字符满行，剩 "ij"(24) + " "(12) + "好"(24) = 60 ≤ 96
        var lines = LinesOf("abcdefghij 好", budget: 96m);

        Assert.Equal(["abcdefgh", "ij 好"], lines);
    }

    // ── 避头尾 ────────────────────────────────────────────────────────────

    [Fact]
    public void ForbiddenLineStart_MovesPreviousTokenDown_SoPunctuationNeverStartsLine()
    {
        // "你好。" 预算 48：你好(48) 放得下；"。" 放不下且是避头标点 → 移 "好" 到下行
        var lines = LinesOf("你好。", budget: 48m);

        Assert.Equal(["你", "好。"], lines);
        Assert.DoesNotContain(lines, l => l.StartsWith('。'));
    }

    [Fact]
    public void ForbiddenLineStart_Negative_WhenWholeTextFits_SingleLineUnchanged()
    {
        var line = Assert.Single(Breaker.Break("你好。", Style(), budgetDots: 72m, indentCols: 0));

        Assert.Equal("你好。", line.Text);
        Assert.Equal(72m, line.Width);
    }

    [Fact]
    public void ForbiddenLineStart_CurHasSingleToken_IgnoresMove_PunctuationStartsNextLine()
    {
        // 预算 24：cur="好" 仅 1 token → 忽略「移上一行末 token」；"。" 独占下一行
        var lines = LinesOf("好。", budget: 24m);

        Assert.Equal(["好", "。"], lines);
    }

    [Theory]
    [InlineData("，")]
    [InlineData("。")]
    [InlineData("）")]
    [InlineData("…")]
    [InlineData(".")]
    [InlineData("!")]
    [InlineData("]")]
    public void ForbiddenLineStart_AllDesignPunctuation_MovesPreviousToken(string punct)
    {
        // "你好"=48 预算 48 满；标点放不下 → 移 "好" 与标点同行（"好"+标点 ≤ 48）
        var text = "你好" + punct;
        var lines = LinesOf(text, budget: 48m);

        Assert.Equal(["你", "好" + punct], lines);
        Assert.Equal(text, string.Concat(lines));
    }

    [Fact]
    public void ForbiddenLineStart_MovedPairOverBudget_KeepsPairTogether_NoTruncation()
    {
        // 预算 36："a"(12)+"中"(24)=36 满；"。"(24) 放不下 → 移 "中" 与 "。" 同行（48 > 36，不截断也不把 "。" 丢到行首）
        var lines = LinesOf("a中。", budget: 36m);

        Assert.Equal(["a", "中。"], lines);
        Assert.Equal("a中。", string.Concat(lines));
    }

    // ── 超长单字 / 不缩放不截断 ──────────────────────────────────────────

    [Fact]
    public void SingleCodePointWiderThanBudget_OwnLine_NoScalingNoTruncation()
    {
        // 预算 12 < CJK 24：每个码位独占一行
        var lines = Breaker.Break("你好", Style(), budgetDots: 12m, indentCols: 0);

        Assert.Equal(["你", "好"], lines.Select(l => l.Text));
        Assert.All(lines, l => Assert.Equal(24m, l.Width)); // 宽度原样 24，不缩放到 12
    }

    [Fact]
    public void MixedOverflow_WordHardSplitThenSingleCjk_AllTextPreserved()
    {
        // 预算 24："abcd"(48) 超预算 → 硬拆 "ab" / "cd"（各 24）；"你"、"好"（各 24）独占连续行
        var lines = LinesOf("abcd你好", budget: 24m);

        Assert.Equal(["ab", "cd", "你", "好"], lines);
        Assert.Equal("abcd你好", string.Concat(lines));
    }

    // ── 续行缩进 ──────────────────────────────────────────────────────────

    [Fact]
    public void LeftAlign_ContinuationLinesIndentedByIndentColsDots_Default2Cols()
    {
        var lines = Breaker.Break("你好你", Style(), budgetDots: 48m);

        Assert.Equal(2, lines.Count);
        Assert.Equal(0m, lines[0].X);
        Assert.Equal(24m, lines[1].X); // IndentCols=2 → 24 dots
        Assert.True(lines[0].IsFirstLine);
        Assert.False(lines[1].IsFirstLine);
    }

    [Fact]
    public void LeftAlign_IndentColsZero_ContinuationXIsZero()
    {
        var lines = Breaker.Break("你好你", Style(), budgetDots: 48m, indentCols: 0);
        Assert.Equal([0m, 0m], lines.Select(l => l.X));
    }

    [Fact]
    public void CenterAlign_ContinuationNotIndented_EachLineCentered()
    {
        // 预算 48："你好"(48) 居中 X=0；"你"(24) 居中 X=12（不是缩进 24）
        var lines = Breaker.Break("你好你", Style(), budgetDots: 48m, indentCols: 2, align: TemplateAlign.Center);

        Assert.Equal(["你好", "你"], lines.Select(l => l.Text));
        Assert.Equal(0m, lines[0].X);
        Assert.Equal(12m, lines[1].X);
        Assert.NotEqual(24m, lines[1].X);
    }

    [Fact]
    public void CenterAlign_HardSplitWord_EachLineCentered()
    {
        // "abcdef" 72 > 48 → "abcd"(48) X=0、"ef"(24) X=(48-24)/2=12
        var lines = Breaker.Break("abcdef", Style(), budgetDots: 48m, align: TemplateAlign.Center);

        Assert.Equal(["abcd", "ef"], lines.Select(l => l.Text));
        Assert.Equal(0m, lines[0].X);
        Assert.Equal(12m, lines[1].X);
    }

    [Fact]
    public void RightAlign_EachLineRightAligned()
    {
        var lines = Breaker.Break("你好你", Style(), budgetDots: 48m, align: TemplateAlign.Right);

        Assert.Equal(0m, lines[0].X);  // 48 - 48
        Assert.Equal(24m, lines[1].X); // 48 - 24
    }

    [Fact]
    public void SingleLine_CenterAndRight_AlignedWithinBudget()
    {
        var center = Breaker.Break("好", Style(), budgetDots: 48m, align: TemplateAlign.Center);
        Assert.Equal(12m, Assert.Single(center).X);

        var right = Breaker.Break("好", Style(), budgetDots: 60m, align: TemplateAlign.Right);
        Assert.Equal(36m, Assert.Single(right).X);
    }

    [Fact]
    public void LeadingSpacesOnContinuationLines_AreDropped()
    {
        // "a  b"：a(12)+空格(12) 满 24；第二个空格放不下 → flush "a "（行尾空格丢弃）→ 续行前导空格丢弃 → "b"
        var lines = LinesOf("a  b", budget: 24m);

        Assert.Equal(["a", "b"], lines);
    }

    // ── 多种样式 / Image 模式 ─────────────────────────────────────────────

    [Fact]
    public void MultiSpan_KeepsStylePerSpan_AndWrapsByCombinedWidth()
    {
        var big = Style(size: 2); // wx=2 → CJK 48 dots
        var small = Style(size: 0); // CJK 24 dots
        var spans = new List<InlineSpan>
        {
            new("黑", big),
            new("ab", small),
        };

        var lines = Breaker.Break(spans, budgetDots: 60m, indentCols: 0);

        Assert.Equal(2, lines.Count);
        Assert.Equal("黑", lines[0].Text);
        Assert.Equal(48m, lines[0].Width);
        Assert.Equal("ab", lines[1].Text);
        Assert.Equal(24m, lines[1].Width);
    }

    [Fact]
    public void MultiSpan_SameStyleAdjacent_MergedIntoOneBrokenSpan()
    {
        var style = Style();
        var spans = new List<InlineSpan>
        {
            new("你好", style),
            new("世界", style),
        };

        var line = Assert.Single(Breaker.Break(spans, budgetDots: 96m, indentCols: 0));
        Assert.Equal("你好世界", line.Text);
        Assert.Single(line.Spans);
        Assert.Equal(96m, line.Width);
    }

    [Fact]
    public void ImageMode_EnglishWordNotBroken_AndBudgetBoundaryUsesRound3()
    {
        var style = LayoutTestFixtures.ImageStyle(0, FontCatalog.LangEnUs, 1m);
        var whole = Measurer.Measure("hello world", style);

        var single = Breaker.Break("hello world", style, whole, indentCols: 0);
        Assert.Single(single);
        Assert.Equal("hello world", single[0].Text);

        var wrapped = Breaker.Break("hello world", style, whole - 0.001m, indentCols: 0);
        Assert.Equal(["hello", "world"], wrapped.Select(l => l.Text));
    }

    [Fact]
    public void ImageMode_CjkBoundary_ExactlyBudgetDoesNotWrap()
    {
        var style = LayoutTestFixtures.ImageStyle(0, FontCatalog.LangZhCn, 1m);
        var ten = Measurer.Measure("黑胡椒牛肉粒一二三四", style); // 10 CJK × 24 = 240

        Assert.Equal(240m, ten);
        Assert.Single(Breaker.Break("黑胡椒牛肉粒一二三四", style, ten, indentCols: 0));
        Assert.Equal(2, Breaker.Break("黑胡椒牛肉粒一二三四五", style, ten, indentCols: 0).Count);
    }
}
