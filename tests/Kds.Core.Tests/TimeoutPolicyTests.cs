using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="TimeoutPolicy"/> 验收：设计文档 §3.6 + 05 §4.4.1/§4.4.2（§6.5 要求覆盖起菜/等叫/定格/严格大于/预警）。
/// 口径：起点 = LastFireAt；Held → 已用 0；ProducedAt 非空 → 定格；超时 ⟺ 已用 &gt; 阈值；预警 ⟺ 已用 ≥ 阈值×WarnRatio。
/// </summary>
public sealed class TimeoutPolicyTests
{
    private const int Threshold = 1200;          // 20 分钟
    private const decimal WarnRatio = 0.8m;
    private const int WarnSeconds = 960;         // 1200 × 0.8

    private static readonly DateTimeOffset Now = LineFactory.Now;

    // ---- 起菜计时起点 ----

    [Fact]
    public void Evaluate_TimedFromLastFireAt_NotFromOrderCreateTime()
    {
        // 下单 1h 前，起菜 10 分钟前 → 已用 600s（不是 4200s）
        var line = LineFactory.Timeout(lastFireAt: Now.AddMinutes(-10), orderCreateTime: Now.AddHours(-1));

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.Equal(TimeSpan.FromSeconds(600), state.Elapsed);
        Assert.False(state.IsTimeout);
        Assert.False(state.IsWarn);
    }

    [Fact]
    public void Evaluate_NoFireYetAndPlacedNotTreatedAsFired_HasNoElapsedTime()
    {
        var line = LineFactory.Timeout(
            lastFireAt: null,
            stage: WorkflowStage.Pending,
            notifyState: NotifyState.Placed,
            treatPlacedAsFired: false);

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.Equal(TimeSpan.Zero, state.Elapsed);
        Assert.False(state.IsTimeout);
        Assert.Null(state.TimeoutAt);
        Assert.Null(state.WarnAt);
    }

    [Fact]
    public void Evaluate_PlacedTreatedAsFired_CountsFromOrderCreateTime()
    {
        var line = LineFactory.Timeout(
            lastFireAt: null,
            stage: WorkflowStage.Pending,
            notifyState: NotifyState.Placed,
            treatPlacedAsFired: true,
            orderCreateTime: Now.AddMinutes(-5));

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.Equal(TimeSpan.FromSeconds(300), state.Elapsed);
        Assert.Equal(Now.AddMinutes(-5).AddSeconds(WarnSeconds), state.WarnAt);
    }

    [Fact]
    public void Evaluate_PlacedTreatedAsFired_ButAlreadyFired_UsesLastFireAt()
    {
        var line = LineFactory.Timeout(
            lastFireAt: Now.AddMinutes(-1),
            stage: WorkflowStage.Prep,
            notifyState: NotifyState.Fired,
            treatPlacedAsFired: true,
            orderCreateTime: Now.AddHours(-2));

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.Equal(TimeSpan.FromSeconds(60), state.Elapsed);
    }

    // ---- 等叫清零重算 ----

    [Fact]
    public void Evaluate_Held_ElapsedIsZeroEvenAfterHours()
    {
        var line = LineFactory.Timeout(lastFireAt: Now.AddHours(-2), isHold: true);

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.Equal(TimeSpan.Zero, state.Elapsed);
        Assert.False(state.IsTimeout);
        Assert.False(state.IsWarn);
    }

    [Fact]
    public void Evaluate_NotHeld_SameLineTimesOut()
    {
        // 反例：同一行去掉等叫即按起菜计时 → 超时
        var line = LineFactory.Timeout(lastFireAt: Now.AddHours(-2), isHold: false);

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.True(state.IsTimeout);
    }

    // ---- 制作完成定格 ----

    [Fact]
    public void Evaluate_Produced_FreezesElapsedAtProducedSeconds()
    {
        var producedAt = Now.AddMinutes(-15);
        var line = LineFactory.Timeout(lastFireAt: Now.AddHours(-1), producedAt: producedAt, producedSeconds: 900);

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.Equal(TimeSpan.FromSeconds(900), state.Elapsed);
        Assert.False(state.IsTimeout);
    }

    [Fact]
    public void Evaluate_Produced_DoesNotKeepGrowingAsNowAdvances()
    {
        var producedAt = Now.AddMinutes(-15);
        var line = LineFactory.Timeout(lastFireAt: Now.AddHours(-1), producedAt: producedAt, producedSeconds: 900);

        var early = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);
        var late = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now.AddHours(3));

        Assert.Equal(early.Elapsed, late.Elapsed);
        Assert.Equal(early.IsTimeout, late.IsTimeout);
    }

    [Fact]
    public void Evaluate_ProducedOverThreshold_IsTimeout()
    {
        var line = LineFactory.Timeout(
            lastFireAt: Now.AddHours(-1),
            producedAt: Now.AddMinutes(-1),
            producedSeconds: 1500);

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.True(state.IsTimeout);
        Assert.Equal(TimeSpan.FromSeconds(1500), state.Elapsed);
    }

    [Fact]
    public void Evaluate_ProducedWithoutProducedSeconds_FallsBackToProducedAtMinusFire()
    {
        var line = LineFactory.Timeout(
            lastFireAt: Now.AddMinutes(-30),
            producedAt: Now.AddMinutes(-10),
            producedSeconds: null);

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.Equal(TimeSpan.FromSeconds(1200), state.Elapsed);
        Assert.False(state.IsTimeout);  // 严格大于：等于阈值不算超时
    }

    // ---- 严格大于 ----

    [Fact]
    public void Evaluate_ElapsedEqualsThreshold_IsNotTimeout()
    {
        var line = LineFactory.Timeout(lastFireAt: Now.AddSeconds(-Threshold));

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.Equal(TimeSpan.FromSeconds(Threshold), state.Elapsed);
        Assert.False(state.IsTimeout);
        Assert.True(state.IsWarn);
    }

    [Fact]
    public void Evaluate_ElapsedJustOverThreshold_IsTimeout()
    {
        var line = LineFactory.Timeout(lastFireAt: Now.AddSeconds(-(Threshold + 1)));

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.True(state.IsTimeout);
    }

    [Fact]
    public void Evaluate_ElapsedJustUnderThreshold_IsNotTimeout()
    {
        var line = LineFactory.Timeout(lastFireAt: Now.AddSeconds(-(Threshold - 1)));

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.False(state.IsTimeout);
        Assert.True(state.IsWarn);
    }

    // ---- 预警 ----

    [Fact]
    public void Evaluate_ElapsedJustBelowWarnRatio_IsNotWarn()
    {
        var line = LineFactory.Timeout(lastFireAt: Now.AddSeconds(-(WarnSeconds - 1)));

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.False(state.IsWarn);
        Assert.False(state.IsTimeout);
    }

    [Fact]
    public void Evaluate_ElapsedEqualsWarnRatio_IsWarn()
    {
        var line = LineFactory.Timeout(lastFireAt: Now.AddSeconds(-WarnSeconds));

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.True(state.IsWarn);
        Assert.False(state.IsTimeout);
    }

    [Fact]
    public void Evaluate_WarnAndTimeoutBoundaries_AreReported()
    {
        var fireAt = Now.AddSeconds(-WarnSeconds);
        var line = LineFactory.Timeout(lastFireAt: fireAt);

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.Equal(fireAt.AddSeconds(WarnSeconds), state.WarnAt);
        Assert.Equal(fireAt.AddSeconds(Threshold), state.TimeoutAt);
    }

    [Fact]
    public void Evaluate_FlagsAreIndependent_TimeoutLineAlsoReportsWarn()
    {
        // §3.6 两条公式各自独立（预警 ⟺ 已用 ≥ 阈值×ratio；超时 ⟺ 已用 > 阈值），
        // 同时命中时两个标记都为 true；界面按 §4.4.3 取优先级（超时红 > 预警橙黄）。
        var line = LineFactory.Timeout(lastFireAt: Now.AddHours(-2));

        var state = TimeoutPolicy.Evaluate(line, Threshold, WarnRatio, Now);

        Assert.True(state.IsTimeout);
        Assert.True(state.IsWarn);
    }

    [Fact]
    public void Evaluate_ThresholdNotConfigured_NeverWarnsOrTimesOut()
    {
        // 阈值 0 = 未配置（不是「立刻超时」）
        var line = LineFactory.Timeout(lastFireAt: Now.AddHours(-5));

        var state = TimeoutPolicy.Evaluate(line, totalTimeoutSeconds: 0, warnRatio: WarnRatio, now: Now);

        Assert.False(state.IsTimeout);
        Assert.False(state.IsWarn);
        Assert.Equal(TimeSpan.FromHours(5), state.Elapsed);
        Assert.Null(state.TimeoutAt);
        Assert.Null(state.WarnAt);
    }

    [Fact]
    public void Evaluate_DefaultInput_DoesNotThrow()
    {
        var state = TimeoutPolicy.Evaluate(default, Threshold, WarnRatio, Now);

        Assert.Equal(TimeSpan.Zero, state.Elapsed);
        Assert.False(state.IsTimeout);
    }

    // ---- 三级追溯 Resolve ----

    [Fact]
    public void Resolve_ItemConfigured_WinsOverTypeAndStore()
    {
        var threshold = TimeoutPolicy.Resolve(itemSeconds: 2700, typeSeconds: 1800, storeSeconds: 1200);

        Assert.Equal(2700, threshold.TotalTimeoutSeconds);
        Assert.Equal(TimeoutSource.Item, threshold.Source);
    }

    [Fact]
    public void Resolve_ItemMissing_FallsBackToType()
    {
        var threshold = TimeoutPolicy.Resolve(itemSeconds: null, typeSeconds: 1800, storeSeconds: 1200);

        Assert.Equal(1800, threshold.TotalTimeoutSeconds);
        Assert.Equal(TimeoutSource.Type, threshold.Source);
    }

    [Fact]
    public void Resolve_ItemZero_TreatedAsUnconfigured_FallsBackToType()
    {
        // 05 §4.4.2：空值与 0 都视为「未配置」，0 不是「立刻超时」
        var threshold = TimeoutPolicy.Resolve(itemSeconds: 0, typeSeconds: 1800, storeSeconds: 1200);

        Assert.Equal(1800, threshold.TotalTimeoutSeconds);
        Assert.Equal(TimeoutSource.Type, threshold.Source);
    }

    [Fact]
    public void Resolve_ItemAndTypeMissing_FallsBackToStore()
    {
        var threshold = TimeoutPolicy.Resolve(itemSeconds: null, typeSeconds: null, storeSeconds: 1200);

        Assert.Equal(1200, threshold.TotalTimeoutSeconds);
        Assert.Equal(TimeoutSource.Store, threshold.Source);
    }

    [Fact]
    public void Resolve_ItemAndTypeZero_FallsBackToStore()
    {
        var threshold = TimeoutPolicy.Resolve(itemSeconds: 0, typeSeconds: 0, storeSeconds: 1200);

        Assert.Equal(1200, threshold.TotalTimeoutSeconds);
        Assert.Equal(TimeoutSource.Store, threshold.Source);
    }

    [Fact]
    public void Resolve_NegativeValues_TreatedAsUnconfigured()
    {
        var threshold = TimeoutPolicy.Resolve(itemSeconds: -5, typeSeconds: -1, storeSeconds: 900);

        Assert.Equal(900, threshold.TotalTimeoutSeconds);
        Assert.Equal(TimeoutSource.Store, threshold.Source);
    }

    [Fact]
    public void Resolve_StoreNotConfigured_YieldsZeroThreshold()
    {
        var threshold = TimeoutPolicy.Resolve(itemSeconds: null, typeSeconds: null, storeSeconds: 0);

        Assert.Equal(0, threshold.TotalTimeoutSeconds);
        Assert.Equal(TimeoutSource.Store, threshold.Source);
    }

    [Fact]
    public void Resolve_DefaultsWarnRatioToPointEight()
    {
        var threshold = TimeoutPolicy.Resolve(itemSeconds: null, typeSeconds: null, storeSeconds: 1200);

        Assert.Equal(0.8m, threshold.WarnRatio);
    }

    [Fact]
    public void Resolve_ExplicitWarnRatio_IsKept()
    {
        var threshold = TimeoutPolicy.Resolve(itemSeconds: null, typeSeconds: null, storeSeconds: 1200, warnRatio: 0.5m);

        Assert.Equal(0.5m, threshold.WarnRatio);
    }

    [Fact]
    public void Resolve_ThenEvaluate_UsesResolvedThreshold()
    {
        var threshold = TimeoutPolicy.Resolve(itemSeconds: null, typeSeconds: 600, storeSeconds: 1200);
        var line = LineFactory.Timeout(lastFireAt: Now.AddSeconds(-601));

        var state = TimeoutPolicy.Evaluate(line, threshold.TotalTimeoutSeconds, threshold.WarnRatio, Now);

        Assert.True(state.IsTimeout);
    }
}
