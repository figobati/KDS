namespace Kds.Printing.Tests;

using Kds.Printing.Layout;
using Kds.Printing.Rules;
using Kds.Printing.Templates;
using Xunit;

/// <summary>
/// 纸张列宽基线（设计 §3.5）：Mm58/76/80 = 32/40/48 列 = 384/480/576 dots，ColDot = 12；
/// 固定列宽表、列间隔分配公式（余数全加最后一个间隔）、列盒渲染宽 / 内容盒 / 对齐。
/// </summary>
public sealed class PaperLayoutTests
{
    public static TheoryData<string, int, int> PaperCases => new()
    {
        { "Mm58", 32, 384 },
        { "Mm76", 40, 480 },
        { "Mm80", 48, 576 },
    };

    [Theory]
    [MemberData(nameof(PaperCases))]
    public void For_PaperWidth_MatchesDesignTable_AndColDotIs12(string paper, int columns, int widthDots)
    {
        var layout = PaperLayout.For(paper);

        Assert.Equal(paper, layout.PaperWidth);
        Assert.Equal(columns, layout.Columns);
        Assert.Equal(widthDots, layout.WidthDots);
        Assert.Equal(12, layout.ColDot);
        Assert.Equal(PrintPaperWidth.ColDot, layout.ColDot);
        Assert.Equal(layout.Columns * layout.ColDot, layout.WidthDots);
    }

    [Fact]
    public void For_InvalidPaper_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PaperLayout.For("Mm100"));
        Assert.Throws<ArgumentOutOfRangeException>(() => PaperLayout.For("mm58"));
    }

    [Fact]
    public void AllocateGaps_DesignExamples_RemainderAllToLastGap()
    {
        // OrderSummary 58mm [1,1]；80mm [3,3]；ItemSummary(Column) 58mm [1,1,2]
        Assert.Equal([1, 1], PaperLayout.AllocateGaps(2, 2));
        Assert.Equal([3, 3], PaperLayout.AllocateGaps(6, 2));
        Assert.Equal([1, 1, 2], PaperLayout.AllocateGaps(4, 3));
    }

    [Fact]
    public void AllocateGaps_RemainderAlwaysLandsOnLastGapOnly()
    {
        // 5 / 3 = 1 余 2 → [1,1,3]（不是 [2,2,1]）
        Assert.Equal([1, 1, 3], PaperLayout.AllocateGaps(5, 3));
        // 2 / 3 = 0 余 2 → [0,0,2]
        Assert.Equal([0, 0, 2], PaperLayout.AllocateGaps(2, 3));
        Assert.Equal(5, PaperLayout.AllocateGaps(5, 3).Sum());
    }

    [Fact]
    public void AllocateGaps_ZeroGaps_EmptyForSingleColumn_OrThrowsWithNonZeroTotal()
    {
        Assert.Empty(PaperLayout.AllocateGaps(0, 0));
        Assert.Throws<ArgumentException>(() => PaperLayout.AllocateGaps(2, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => PaperLayout.AllocateGaps(2, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => PaperLayout.AllocateGaps(-1, 2));
    }

    public static TheoryData<string, int[], int> OrderSummaryCases => new()
    {
        { "Mm58", [20, 4, 6], 2 },
        { "Mm76", [28, 4, 6], 2 },
        { "Mm80", [32, 4, 6], 6 },
    };

    [Theory]
    [MemberData(nameof(OrderSummaryCases))]
    public void BuildColumns_OrderSummary_MatchesFixedWidthTable_AndFillsWidthDots(string paper, int[] widths, int gapTotal)
    {
        var paperLayout = PaperLayout.For(paper);
        var cols = PaperLayout.BuildColumns(
            TemplateKind.OrderSummary,
            TemplateTasteLayout.OwnLine,
            paper,
            [TemplateColumn.Dish, TemplateColumn.Unit, TemplateColumn.Qty]);

        Assert.Equal(3, cols.Slots.Count);
        Assert.Equal(gapTotal, cols.GapTotalCols);
        Assert.Equal(widths, cols.Slots.Select(s => s.WidthCols).ToArray());
        Assert.Equal([TemplateColumn.Dish, TemplateColumn.Unit, TemplateColumn.Qty], cols.Slots.Select(s => s.Column));
        Assert.Equal([TemplateAlign.Left, TemplateAlign.Center, TemplateAlign.Right], cols.Slots.Select(s => s.Align));

        // 列宽 + 列间隔合计 = 纸张列数
        Assert.Equal(paperLayout.Columns, widths.Sum() + gapTotal);

        // 每列渲染宽 = (列宽 + 前间隔) × 12；首列无前间隔；总和 = WidthDots
        Assert.Equal(0, cols.Slots[0].GapBeforeCols);
        Assert.Equal(widths[0] * 12, cols.Slots[0].RenderWidthDots);
        for (var i = 1; i < cols.Slots.Count; i++)
        {
            var slot = cols.Slots[i];
            Assert.Equal((slot.WidthCols + slot.GapBeforeCols) * 12, slot.RenderWidthDots);
            Assert.Equal(cols.Slots[i - 1].X + cols.Slots[i - 1].RenderWidthDots, slot.X);
            Assert.Equal(slot.X + slot.GapBeforeCols * 12, slot.ContentX);
            Assert.Equal(slot.WidthCols * 12, slot.ContentWidthDots);
        }

        Assert.Equal(paperLayout.WidthDots, cols.Slots.Sum(s => s.RenderWidthDots));
    }

    [Fact]
    public void BuildColumns_OrderSummary58_GapsAreOneOne()
    {
        var cols = PaperLayout.BuildColumns(
            TemplateKind.OrderSummary, TemplateTasteLayout.OwnLine, "Mm58",
            [TemplateColumn.Dish, TemplateColumn.Unit, TemplateColumn.Qty]);

        Assert.Equal([0, 1, 1], cols.Slots.Select(s => s.GapBeforeCols));
        // Dish: 0..240 | Unit: 240..300 (内容 252..300) | Qty: 300..384 (内容 312..384)
        Assert.Equal((0, 240), (cols.Slots[0].X, cols.Slots[0].RenderWidthDots));
        Assert.Equal((240, 60, 252, 48), (cols.Slots[1].X, cols.Slots[1].RenderWidthDots, cols.Slots[1].ContentX, cols.Slots[1].ContentWidthDots));
        Assert.Equal((300, 84, 312, 72), (cols.Slots[2].X, cols.Slots[2].RenderWidthDots, cols.Slots[2].ContentX, cols.Slots[2].ContentWidthDots));
    }

    [Fact]
    public void BuildColumns_OrderSummary80_GapsAreThreeThree()
    {
        var cols = PaperLayout.BuildColumns(
            TemplateKind.OrderSummary, TemplateTasteLayout.OwnLine, "Mm80",
            [TemplateColumn.Dish, TemplateColumn.Unit, TemplateColumn.Qty]);

        Assert.Equal([0, 3, 3], cols.Slots.Select(s => s.GapBeforeCols));
        Assert.Equal(576, cols.Slots.Sum(s => s.RenderWidthDots));
    }

    public static TheoryData<string, int[], int, int[]> ItemSummaryColumnCases => new()
    {
        { "Mm58", [8, 10, 4, 6], 4, [1, 1, 2] },
        { "Mm76", [12, 14, 4, 6], 4, [1, 1, 2] },
        { "Mm80", [12, 16, 4, 6], 10, [3, 3, 4] },
    };

    [Theory]
    [MemberData(nameof(ItemSummaryColumnCases))]
    public void BuildColumns_ItemSummaryColumn_MatchesFixedWidthTable(string paper, int[] widths, int gapTotal, int[] expectedGaps)
    {
        var cols = PaperLayout.BuildColumns(
            TemplateKind.ItemSummary,
            TemplateTasteLayout.Column,
            paper,
            [TemplateColumn.Table, TemplateColumn.Taste, TemplateColumn.Unit, TemplateColumn.Qty]);

        Assert.Equal(4, cols.Slots.Count);
        Assert.Equal(widths, cols.Slots.Select(s => s.WidthCols).ToArray());
        Assert.Equal(gapTotal, cols.GapTotalCols);
        Assert.Equal(expectedGaps, cols.Slots.Skip(1).Select(s => s.GapBeforeCols).ToArray());
        Assert.Equal(PaperLayout.For(paper).WidthDots, cols.Slots.Sum(s => s.RenderWidthDots));
        Assert.Equal([TemplateAlign.Left, TemplateAlign.Left, TemplateAlign.Center, TemplateAlign.Right], cols.Slots.Select(s => s.Align));
    }

    public static TheoryData<string, int> ItemSummaryMergedTableWidths => new()
    {
        { "Mm58", 18 },
        { "Mm76", 26 },
        { "Mm80", 28 },
    };

    [Theory]
    [MemberData(nameof(ItemSummaryMergedTableWidths))]
    public void BuildColumns_ItemSummaryOwnLineAndInline_MergesTasteColumnIntoTable(string paper, int tableWidth)
    {
        foreach (var layout in new[] { TemplateTasteLayout.OwnLine, TemplateTasteLayout.Inline })
        {
            var cols = PaperLayout.BuildColumns(
                TemplateKind.ItemSummary,
                layout,
                paper,
                [TemplateColumn.Table, TemplateColumn.Taste, TemplateColumn.Unit, TemplateColumn.Qty]);

            Assert.Equal(3, cols.Slots.Count);
            Assert.DoesNotContain(cols.Slots, s => s.Column == TemplateColumn.Taste);
            Assert.Equal(tableWidth, cols.Slots[0].WidthCols);
            Assert.Equal([TemplateColumn.Table, TemplateColumn.Unit, TemplateColumn.Qty], cols.Slots.Select(s => s.Column));
            Assert.Equal(PaperLayout.For(paper).WidthDots, cols.Slots.Sum(s => s.RenderWidthDots));
        }
    }

    [Fact]
    public void BuildColumns_EmptyColumns_FallsBackToCanonicalColumns()
    {
        var cols = PaperLayout.BuildColumns(TemplateKind.OrderSummary, TemplateTasteLayout.OwnLine, "Mm58", []);
        Assert.Equal([TemplateColumn.Dish, TemplateColumn.Unit, TemplateColumn.Qty], cols.Slots.Select(s => s.Column));

        var itemCols = PaperLayout.BuildColumns(TemplateKind.ItemSummary, TemplateTasteLayout.Column, "Mm58", []);
        Assert.Equal([TemplateColumn.Table, TemplateColumn.Taste, TemplateColumn.Unit, TemplateColumn.Qty], itemCols.Slots.Select(s => s.Column));
    }

    [Fact]
    public void BuildColumns_ColumnOrderFromNodeIsPreserved()
    {
        var cols = PaperLayout.BuildColumns(
            TemplateKind.OrderSummary,
            TemplateTasteLayout.OwnLine,
            "Mm58",
            [TemplateColumn.Qty, TemplateColumn.Dish, TemplateColumn.Unit]);

        Assert.Equal([TemplateColumn.Qty, TemplateColumn.Dish, TemplateColumn.Unit], cols.Slots.Select(s => s.Column));
        Assert.Equal([6, 20, 4], cols.Slots.Select(s => s.WidthCols));
        // 间隔分配仍按位置：G=2, gaps=2 → [1,1]
        Assert.Equal([0, 1, 1], cols.Slots.Select(s => s.GapBeforeCols));
    }

    [Fact]
    public void BuildColumns_SubsetColumns_LeftoverWidthGoesToLastContentBox_TotalStillWidthDots()
    {
        var cols = PaperLayout.BuildColumns(
            TemplateKind.OrderSummary,
            TemplateTasteLayout.OwnLine,
            "Mm58",
            [TemplateColumn.Dish, TemplateColumn.Qty]);

        Assert.Equal(2, cols.Slots.Count);
        Assert.Equal(384, cols.Slots.Sum(s => s.RenderWidthDots));
        Assert.Equal(384, cols.Slots[^1].X + cols.Slots[^1].RenderWidthDots);
        // 基线分配：Dish 240 + Qty(6+2)*12=96 = 336，剩 48 补到最后列内容区
        Assert.Equal(72 + 48, cols.Slots[^1].ContentWidthDots);
    }

    [Fact]
    public void BuildColumns_UnsupportedKindOrColumn_Throws()
    {
        Assert.Throws<ArgumentException>(() => PaperLayout.BuildColumns(
            TemplateKind.ItemSlip, TemplateTasteLayout.OwnLine, "Mm58", [TemplateColumn.Dish]));
        Assert.Throws<ArgumentException>(() => PaperLayout.BuildColumns(
            TemplateKind.OrderSummary, TemplateTasteLayout.OwnLine, "Mm58", [TemplateColumn.Table]));
        Assert.Throws<ArgumentOutOfRangeException>(() => PaperLayout.BuildColumns(
            TemplateKind.OrderSummary, TemplateTasteLayout.OwnLine, "Mm96", [TemplateColumn.Dish]));
    }
}
