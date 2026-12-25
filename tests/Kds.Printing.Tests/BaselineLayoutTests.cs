namespace Kds.Printing.Tests;

using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Xunit;

/// <summary>
/// H1 · 多字号混排底边（baseline）对齐（设计 §3.3，写死进单测）：
/// 同行所有 run 共用 <c>baselineY = Row.Top + Row.Ascent</c>；
/// <c>Row.Ascent = max(run.Ascent)</c>、<c>Row.Descent = max(run.Descent)</c>、
/// <c>Row.Height = Ascent + Descent + LineGapDots(默认 2)</c>；<b>禁止顶/底对齐</b>。
/// </summary>
public sealed class BaselineLayoutTests : IDisposable
{
    private readonly string _tmpRoot;
    private readonly TextWidthMeasurer _measurer;

    public BaselineLayoutTests()
    {
        _tmpRoot = Path.Combine(AppContext.BaseDirectory, "tmp-h1", Guid.NewGuid().ToString("N"));
        var resolver = new FontResolver(
            Path.Combine(_tmpRoot, "p"),
            Path.Combine(_tmpRoot, "w"),
            TestFonts.BundledDir);
        _measurer = new TextWidthMeasurer(resolver);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tmpRoot))
                Directory.Delete(_tmpRoot, recursive: true);
        }
        catch (IOException)
        {
            // ignore cleanup failures
        }
    }

    [Fact]
    public void H1_SameRow_MixedSizes_ShareBaseline_AndRowHeightIsMaxAscentPlusMaxDescentPlus2()
    {
        // 验收：同一行 {size 6 "黑胡椒牛肉粒", size 0 " 份"}
        var big = _measurer.DescribeRuns("黑胡椒牛肉粒", new TextRunStyle { Size = 6, FontBinding = ZhCnNotoSc });
        var small = _measurer.DescribeRuns(" 份", new TextRunStyle { Size = 0, FontBinding = ZhCnNotoSc });
        var runs = big.Concat(small).ToList();

        Assert.Equal(2, runs.Count);

        var row = BaselineLayout.LayoutRow(runs, rowTop: 40);

        // 1) 两 run BaselineY 相等（底边对齐）
        Assert.Equal(2, row.Runs.Count);
        Assert.All(row.Runs, placement => Assert.Equal(row.BaselineY, placement.BaselineY));

        // 2) 行升/降部取最大值；行高 = maxAscent + maxDescent + 2
        Assert.Equal(runs.Max(r => r.Ascent), row.Ascent);
        Assert.Equal(runs.Max(r => r.Descent), row.Descent);
        Assert.Equal(BaselineLayout.DefaultLineGapDots, row.LineGapDots);
        Assert.Equal(2, row.LineGapDots);
        Assert.Equal(row.Ascent + row.Descent + 2, row.Height);

        // 3) 全行唯一基线 = Row.Top + Row.Ascent
        Assert.Equal(40, row.Top);
        Assert.Equal(row.Top + row.Ascent, row.BaselineY);
        Assert.Equal(big[0].Ascent, row.Ascent); // 大字号撑开行升部
        Assert.Equal(big[0].Descent, row.Descent);
        Assert.Equal(72, big[0].FontPx);
        Assert.Equal(24, small[0].FontPx);
    }

    [Fact]
    public void H1_Negative_IsNotTopAligned_NorBottomAligned()
    {
        var big = _measurer.DescribeRuns("黑胡椒牛肉粒", new TextRunStyle { Size = 6, FontBinding = ZhCnNotoSc });
        var small = _measurer.DescribeRuns(" 份", new TextRunStyle { Size = 0, FontBinding = ZhCnNotoSc });
        var row = BaselineLayout.LayoutRow([.. big, .. small], rowTop: 100);

        var bigRun = row.Runs[0];
        var smallRun = row.Runs[1];

        // 大字号升/降部更大
        Assert.True(bigRun.Ascent > smallRun.Ascent);
        Assert.True(bigRun.Descent > 0);
        Assert.True(smallRun.Descent > 0);

        // 反：若按「顶对齐」，小字号 run 的基线会落在 Top + 自己的 Ascent —— 被禁止
        Assert.NotEqual(row.Top + smallRun.Ascent, smallRun.BaselineY);
        Assert.Equal(row.Top + row.Ascent, smallRun.BaselineY);

        // 反：若按「底对齐」，小字号 run 的基线会等于行底 - 自己的 Descent - LineGap —— 被禁止
        var rowBottom = row.Top + row.Height - row.LineGapDots;
        Assert.NotEqual(rowBottom - smallRun.Descent, smallRun.BaselineY);

        // 正：两 run 基线相同（底边对齐）
        Assert.Equal(bigRun.BaselineY, smallRun.BaselineY);
    }

    [Fact]
    public void LayoutRow_LineGapDots_AffectsOnlyHeight_NotBaseline()
    {
        var runs = _measurer.DescribeRuns("黑", new TextRunStyle { Size = 6, FontBinding = ZhCnNotoSc });

        var defaultGap = BaselineLayout.LayoutRow(runs, rowTop: 10);
        var noGap = BaselineLayout.LayoutRow(runs, rowTop: 10, lineGapDots: 0);
        var largeGap = BaselineLayout.LayoutRow(runs, rowTop: 10, lineGapDots: 5);

        Assert.Equal(2, defaultGap.LineGapDots);
        Assert.Equal(defaultGap.Ascent + defaultGap.Descent, noGap.Height);
        Assert.Equal(defaultGap.Ascent + defaultGap.Descent + 5, largeGap.Height);
        Assert.Equal(defaultGap.BaselineY, noGap.BaselineY);
        Assert.Equal(defaultGap.BaselineY, largeGap.BaselineY);
    }

    [Fact]
    public void LayoutRow_EmptyRuns_Throws()
    {
        Assert.Throws<ArgumentException>(() => BaselineLayout.LayoutRow([], rowTop: 0));
        Assert.Throws<ArgumentNullException>(() => BaselineLayout.LayoutRow(null!, rowTop: 0));
    }

    [Fact]
    public void LayoutRow_NegativeLineGap_Throws()
    {
        var runs = _measurer.DescribeRuns("黑", new TextRunStyle { FontBinding = ZhCnNotoSc });

        Assert.Throws<ArgumentOutOfRangeException>(() => BaselineLayout.LayoutRow(runs, rowTop: 0, lineGapDots: -1));
    }

    [Fact]
    public void LayoutRow_SingleRun_RowHeightIsOwnAscentPlusDescentPlusGap()
    {
        var run = _measurer.DescribeRuns("黑", new TextRunStyle { Size = 0, FontBinding = ZhCnNotoSc });
        var single = Assert.Single(run);

        var row = BaselineLayout.LayoutRow(run, rowTop: 0);

        Assert.Equal(single.Ascent, row.Ascent);
        Assert.Equal(single.Descent, row.Descent);
        Assert.Equal(single.Ascent + single.Descent + 2, row.Height);
        Assert.Equal(single.Ascent, row.BaselineY);
        Assert.Equal(row.BaselineY, Assert.Single(row.Runs).BaselineY);
    }

    [Fact]
    public void DescribeRuns_SplitsMixedScript_IntoPerFontVerticalMetrics()
    {
        // en-US 绑定 NotoSansLatin：A 走 Latin、中 回退 NotoSansSC —— 两段各自度量、同一行仍共享基线
        var style = new TextRunStyle
        {
            Size = 0,
            Lang = "en-US",
            FontBinding = new Dictionary<string, string> { ["en-US"] = "NotoSansLatin" },
        };

        var runs = _measurer.DescribeRuns("A中", style);
        Assert.Equal(2, runs.Count);
        Assert.Equal("NotoSansLatin", runs[0].FontId);
        Assert.Equal("NotoSansSC", runs[1].FontId);

        var row = BaselineLayout.LayoutRow(runs, rowTop: 6);
        Assert.Equal(row.Top + row.Ascent, row.BaselineY);
        Assert.All(row.Runs, r => Assert.Equal(row.BaselineY, r.BaselineY));
        Assert.Equal(runs.Max(r => r.Ascent), row.Ascent);
        Assert.Equal(runs.Max(r => r.Descent), row.Descent);
        Assert.Equal(row.Ascent + row.Descent + 2, row.Height);
    }

    private static readonly Dictionary<string, string> ZhCnNotoSc = new() { ["zh-CN"] = "NotoSansSC" };
}
