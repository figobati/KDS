using Kds.Core;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="StageProgression"/> 的验收用例：PRD D13「一行 RemainingQty=0 才推进阶段」。
/// </summary>
public sealed class StageProgressionTests
{
    [Fact]
    public void CanAdvanceStage_RemainingQtyIsZero_ReturnsTrue()
    {
        // 正例：该行剩余数量已归零 → 允许推进阶段
        var canAdvance = StageProgression.CanAdvanceStage(remainingQty: 0);

        Assert.True(canAdvance, "RemainingQty=0 是 PRD D13 规定的推进条件");
    }

    [Fact]
    public void CanAdvanceStage_RemainingQtyIsPositive_ReturnsFalse()
    {
        // 反例：该行还有未划数量 → 不允许推进阶段
        var canAdvance = StageProgression.CanAdvanceStage(remainingQty: 1);

        Assert.False(canAdvance, "RemainingQty>0 时必须留在当前阶段");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(99)]
    public void CanAdvanceStage_RemainingQtyGreaterThanOne_ReturnsFalse(int remainingQty)
    {
        // 反例补充：多份未划完同样不能推进
        var canAdvance = StageProgression.CanAdvanceStage(remainingQty);

        Assert.False(canAdvance, $"RemainingQty={remainingQty} 时不得推进阶段");
    }
}
