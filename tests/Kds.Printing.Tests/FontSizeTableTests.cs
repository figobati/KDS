namespace Kds.Printing.Tests;

using Kds.Printing;
using Xunit;

/// <summary>
/// 13 档字号表（设计 §3.4）逐行核对：枚举值 0–12 ↔ WidthFactor/HeightFactor ↔ 位图字高 24×hy ↔ EscPos <c>GS ! n</c>。
/// </summary>
public sealed class FontSizeTableTests
{
    // 设计 §3.4 表：Size, Meaning, wx, hy
    public static TheoryData<int, string, int, int> DesignRows => new()
    {
        { 0, "正常", 1, 1 },
        { 1, "两倍高", 1, 2 },
        { 2, "两倍宽", 2, 1 },
        { 3, "两倍大", 2, 2 },
        { 4, "三倍高", 1, 3 },
        { 5, "三倍宽", 3, 1 },
        { 6, "三倍大", 3, 3 },
        { 7, "四倍高", 1, 4 },
        { 8, "四倍宽", 4, 1 },
        { 9, "四倍大", 4, 4 },
        { 10, "五倍高", 1, 5 },
        { 11, "五倍宽", 5, 1 },
        { 12, "五倍大", 5, 5 },
    };

    [Fact]
    public void All_HasThirteenEntries_InOrder_0_To_12()
    {
        Assert.Equal(FontSizeTable.Count, FontSizeTable.All.Count);
        Assert.Equal(13, FontSizeTable.All.Count);
        for (var i = 0; i < FontSizeTable.All.Count; i++)
            Assert.Equal(i, FontSizeTable.All[i].Size);
    }

    [Theory]
    [MemberData(nameof(DesignRows))]
    public void Entry_MatchesDesignTable(int size, string meaning, int widthFactor, int heightFactor)
    {
        var entry = FontSizeTable.Get(size);

        Assert.Equal(size, entry.Size);
        Assert.Equal(meaning, entry.Meaning);
        Assert.Equal(widthFactor, entry.WidthFactor);
        Assert.Equal(heightFactor, entry.HeightFactor);

        // 位图字高 = 24 × hy；主字号 FontPx = 24 × hy
        Assert.Equal(24 * heightFactor, entry.BitmapHeightDots);
        Assert.Equal(24 * heightFactor, entry.FontPx);

        // EscPos GS ! n = ((wx - 1) << 4) | (hy - 1)
        Assert.Equal((byte)(((widthFactor - 1) << 4) | (heightFactor - 1)), entry.EscPosGsBangN);
        Assert.Equal(entry.EscPosGsBangN, FontSizeTable.EscPosGsBangNFor(size));

        // 水平缩放 = wx / hy（两倍大=1、两倍高=0.5、两倍宽=2）
        Assert.Equal((decimal)widthFactor / heightFactor, entry.HorizontalScale);
    }

    [Fact]
    public void Get_OutOfRangeSize_Throws_AndTryGetReturnsFalse()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FontSizeTable.Get(-1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FontSizeTable.Get(13));

        Assert.False(FontSizeTable.TryGet(-1, out _));
        Assert.False(FontSizeTable.TryGet(13, out _));
        Assert.True(FontSizeTable.TryGet(0, out var first));
        Assert.Equal("正常", first.Meaning);
        Assert.True(FontSizeTable.TryGet(12, out var last));
        Assert.Equal("五倍大", last.Meaning);
    }

    [Fact]
    public void SecondaryFontPx_MatchesDesignD6()
    {
        // 设计 D6 / §3.4：size 0→18、3→36、6→54；其余按 Round(24 × hy × 0.75)
        Assert.Equal(18, FontSizeTable.SecondaryFontPx(0));
        Assert.Equal(36, FontSizeTable.SecondaryFontPx(1));
        Assert.Equal(18, FontSizeTable.SecondaryFontPx(2));
        Assert.Equal(36, FontSizeTable.SecondaryFontPx(3));
        Assert.Equal(54, FontSizeTable.SecondaryFontPx(6));
        Assert.Equal(90, FontSizeTable.SecondaryFontPx(12));
        Assert.Equal(54, FontSizeTable.FontPxFor(6, 0.75m));
    }

    [Fact]
    public void FontPxFor_NonPositiveScale_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => FontSizeTable.FontPxFor(0, 0m));
        Assert.Throws<ArgumentOutOfRangeException>(() => FontSizeTable.FontPxFor(0, -0.5m));
    }
}
