namespace Kds.Printing.Tests;

using Kds.Printing.Layout;
using Xunit;

/// <summary>
/// H2 · 浮点宽度 Round3 收敛（设计 §3.3，写死进单测）：
/// <c>Round3(double) = Math.Round((decimal)d, 3, AwayFromZero)</c>；fits 用收敛值精确比较。
/// </summary>
public sealed class DotMathTests
{
    [Fact]
    public void Round3_UsesAwayFromZero_AtThirdDecimal()
    {
        Assert.Equal(240.000m, DotMath.Round3(240.0004));
        Assert.Equal(240.001m, DotMath.Round3(240.001));
        Assert.Equal(240.001m, DotMath.Round3(240.0005));   // 半位远离零
        Assert.Equal(1.235m, DotMath.Round3(1.2345));
        Assert.Equal(-0.001m, DotMath.Round3(-0.0005));
        Assert.Equal(240.000m, DotMath.Round3(240.0004m));
        Assert.Equal(240.001m, DotMath.Round3(240.001m));
    }

    [Fact]
    public void Fits_AcceptanceBoundary_2400004_Fits_240001_DoesNot()
    {
        // 验收：Measure=240.0004 → Round3=240.000 <= 240 不折；240.001 → 折行
        Assert.True(DotMath.Fits(240.0004m, 240m));
        Assert.False(DotMath.Fits(240.001m, 240m));

        // 边界按 <= 判定：刚好满宽算放得下
        Assert.True(DotMath.Fits(240m, 240m));
        Assert.False(DotMath.Fits(240.0005m, 240m));
        Assert.False(DotMath.Fits(240.0004m, 239.999m));
    }

    [Fact]
    public void SumRound3_RoundsEachPartFirst_ThenSums_ThenRoundsAgain()
    {
        // 各自 0.0004 都收敛成 0.000；若先加再收敛会得 0.001（H2 第 2 条禁止）
        Assert.Equal(0.000m, DotMath.SumRound3([0.0004m, 0.0004m]));
        Assert.Equal(0.001m, DotMath.Round3(0.0004m + 0.0004m));

        Assert.Equal(240.000m, DotMath.SumRound3([240.0004m, 0.0004m]));
        Assert.Equal(39.336m, DotMath.SumRound3([15.336m, 24m]));
    }

    [Fact]
    public void CenterX_And_RightX_RoundTo3Decimals()
    {
        Assert.Equal(72.000m, DotMath.CenterX(384m, 240m));
        Assert.Equal(71.500m, DotMath.CenterX(384m, 241m));
        Assert.Equal(144.000m, DotMath.RightX(384m, 240m));
        Assert.Equal(0.000m, DotMath.RightX(240m, 240m));
        Assert.Equal(71.999m, DotMath.CenterX(384m, 240.002m)); // (143.998)/2 = 71.999
    }

    [Fact]
    public void ToPixel_UsesFloorOfRound3PlusHalf()
    {
        // 统一规则：(int)Math.Floor(Round3(x) + 0.5m)
        Assert.Equal(72, DotMath.ToPixel(72m));
        Assert.Equal(72, DotMath.ToPixel(71.5m));
        Assert.Equal(71, DotMath.ToPixel(71.499m));
        Assert.Equal(72, DotMath.ToPixel(71.4995m)); // Round3(71.4995)=71.500 → 72
        Assert.Equal(0, DotMath.ToPixel(0m));
        Assert.Equal(1, DotMath.ToPixel(0.5m));
        Assert.Equal(-1, DotMath.ToPixel(-1.5m));   // Floor(-1.0) = -1（按公式字面）
    }
}
