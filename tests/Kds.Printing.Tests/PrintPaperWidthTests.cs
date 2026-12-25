namespace Kds.Printing.Tests;

using Kds.Printing.Rules;
using Xunit;

/// <summary>
/// <c>PrinterConfig.PaperWidth</c> 值域扩 <c>Mm76</c>（只改校验/文档，不改列定义）+ 纸张列宽基线（设计 §3.5）。
/// </summary>
public sealed class PrintPaperWidthTests
{
    [Theory]
    [InlineData("Mm58", 32, 384)]
    [InlineData("Mm76", 40, 480)]
    [InlineData("Mm80", 48, 576)]
    public void AllowedPaperWidths_MapToColumnsAndWidthDots(string paperWidth, int columns, int widthDots)
    {
        Assert.True(PrintPaperWidth.IsAllowed(paperWidth));
        Assert.Equal(columns, PrintPaperWidth.ColumnsOf(paperWidth));
        Assert.Equal(widthDots, PrintPaperWidth.WidthDotsOf(paperWidth));
        Assert.Equal(12, PrintPaperWidth.ColDot);

        // 逻辑宽均为 8 的倍数 → 1bpp 行字节无需补位（设计 §3.2）
        Assert.Equal(0, widthDots % 8);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("mm58")]
    [InlineData("Mm57")]
    [InlineData("Mm70")]
    [InlineData("Mm80 ")]
    public void IsAllowed_RejectsAnythingElse(string? paperWidth)
    {
        Assert.False(PrintPaperWidth.IsAllowed(paperWidth));
    }

    [Fact]
    public void ColumnsOf_UnknownPaperWidth_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => PrintPaperWidth.ColumnsOf("Mm57"));
    }

    [Fact]
    public void Allowed_ListsThreePaperWidths()
    {
        Assert.Equal(["Mm58", "Mm76", "Mm80"], PrintPaperWidth.Allowed);
    }
}
