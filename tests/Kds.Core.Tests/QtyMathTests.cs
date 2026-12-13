using Kds.Core;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="QtyMath"/> 验收用例：设计 §0.4「数量比较唯一入口」。
/// </summary>
public sealed class QtyMathTests
{
    [Fact]
    public void Normalize_RoundsToThreeDecimalsAwayFromZero()
    {
        Assert.Equal(1.235m, QtyMath.Normalize(1.2345m));
        Assert.Equal(-1.235m, QtyMath.Normalize(-1.2345m));
        Assert.Equal(2.000m, QtyMath.Normalize(2m));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(0.0000009)]
    [InlineData(-0.0000009)]
    public void IsZero_WithinTolerance_ReturnsTrue(double value)
    {
        Assert.True(QtyMath.IsZero((decimal)value), $"{value} 在容差 {QtyMath.Tolerance} 内应视为 0");
    }

    [Theory]
    [InlineData(0.001)]
    [InlineData(-0.001)]
    [InlineData(1)]
    public void IsZero_OutsideTolerance_ReturnsFalse(double value)
    {
        Assert.False(QtyMath.IsZero((decimal)value));
    }

    [Theory]
    [InlineData(2.5, 0.5, true)]
    [InlineData(0.3, 0.5, false)]
    [InlineData(1, 0.5, true)]
    public void IsMultipleOf_ChecksStep(double value, double step, bool expected)
    {
        Assert.Equal(expected, QtyMath.IsMultipleOf((decimal)value, (decimal)step));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-1, 1)]
    public void IsMultipleOf_NonPositiveValueOrStep_ReturnsFalse(double value, double step)
    {
        Assert.False(QtyMath.IsMultipleOf((decimal)value, (decimal)step), "value>0 且 step>0 才成立");
    }

    [Fact]
    public void Remaining_SubtractsCancelledAndCompleted()
    {
        // 设计 §0.4：Remaining = Normalize(qty - cancelled - completed)
        Assert.Equal(0m, QtyMath.Remaining(qty: 3m, cancelledQty: 1m, completedQty: 2m));
        Assert.Equal(2m, QtyMath.Remaining(qty: 3m, cancelledQty: 0m, completedQty: 1m));
    }
}
