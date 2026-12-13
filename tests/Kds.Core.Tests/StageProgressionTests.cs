using Kds.Core;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="StageProgression"/> 的验收用例：PRD D13「一行 RemainingQty=0 才推进阶段」
/// + 设计 §2.5 阶段推进六条。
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

    [Fact]
    public void CanAdvanceStage_DecimalOverload_UsesQtyMathTolerance()
    {
        // 设计 §2.5：decimal 重载走 QtyMath.IsZero（容差 1e-6），不是 == 比较
        Assert.True(StageProgression.CanAdvanceStage(0.0000005m));
        Assert.False(StageProgression.CanAdvanceStage(0.001m));
    }

    [Theory]
    [InlineData(3, 0, 2, false)]
    [InlineData(3, 1, 2, true)]
    [InlineData(3, 3, 0, true)]
    [InlineData(2.5, 0, 2.5, true)]
    public void IsStageComplete_GuardsOnRemainingNotCompleted(
        double qty,
        double cancelledQty,
        double completedQty,
        bool expected)
    {
        // 设计 §2.5 / S5：守卫是 RemainingQty == 0，**不是** CompletedQty == Qty
        var complete = StageProgression.IsStageComplete((decimal)qty, (decimal)cancelledQty, (decimal)completedQty);

        Assert.Equal(expected, complete);
    }

    // ── 设计 §2.5 阶段推进六条 ─────────────────────────────────────────────

    [Fact]
    public void Advance_FullPath_ReturnsNextStageWithoutSkipped()
    {
        // 全流程：Path=[Prep,Cook,Expo]，cur=Prep，三阶段都有屏 → (Cook, [])
        var path = StagePathParser.Normalize("Prep,Cook,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Prep, Stage.Cook, Stage.Expo);

        var target = StageProgression.Advance(Stage.Prep, path, probe, TestData.MatchedStations);

        Assert.Equal(Stage.Cook, target.Stage);
        Assert.Empty(target.Skipped);
    }

    [Fact]
    public void Advance_PathSkipsStage_ReportsSkippedStage()
    {
        // 跳过工序：Path=[Prep,Expo]，cur=Prep → (Expo, [Cook])
        var path = StagePathParser.Normalize("Prep,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Prep, Stage.Cook, Stage.Expo);

        var target = StageProgression.Advance(Stage.Prep, path, probe, TestData.MatchedStations);

        Assert.Equal(Stage.Expo, target.Stage);
        Assert.Equal(new[] { Stage.Cook }, target.Skipped);
    }

    [Fact]
    public void Advance_NoScreenForNextStage_JumpsToFollowingServedStage()
    {
        // 无屏承接：Path=[Prep,Cook,Expo]，cur=Prep，Cook 无屏、Expo 有屏 → (Expo, [Cook])
        var path = StagePathParser.Normalize("Prep,Cook,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Prep, Stage.Expo);

        var target = StageProgression.Advance(Stage.Prep, path, probe, TestData.MatchedStations);

        Assert.Equal(Stage.Expo, target.Stage);
        Assert.Equal(new[] { Stage.Cook }, target.Skipped);
    }

    [Fact]
    public void Advance_NoStageServed_ReturnsNoTargetAndReportsAllSkipped()
    {
        // 全无屏：三阶段都没屏 → 无下一站（该行进 Done，调用方记 ROLE_NO_SCREEN）
        var path = StagePathParser.Normalize("Prep,Cook,Expo");
        var probe = new TestData.StageProbe();

        var target = StageProgression.Advance(Stage.Prep, path, probe, TestData.MatchedStations);

        Assert.Null(target.Stage);
        Assert.Equal(new[] { Stage.Cook, Stage.Expo }, target.Skipped);
        Assert.Equal(WorkflowStage.Done, StageProgression.ResolveStageAfterBump(target));
    }

    [Fact]
    public void Advance_LastStation_ReturnsNoTarget()
    {
        // 最后一站：Path=[Cook,Expo]，cur=Expo → 无下一站（进 Done）
        var path = StagePathParser.Normalize("Cook,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Cook, Stage.Expo);

        var target = StageProgression.Advance(Stage.Expo, path, probe, TestData.MatchedStations);

        Assert.Null(target.Stage);
        Assert.Empty(target.Skipped);
        Assert.Equal(WorkflowStage.Done, StageProgression.ResolveStageAfterBump(target));
    }

    [Fact]
    public void ResolveEntryStage_SingleStagePath_EntersThatStageDirectly()
    {
        // 单阶段：Path=[Expo]，订单创建 → 首阶段 Expo（Pending → Expo）
        var path = StagePathParser.Normalize("Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Expo);

        var target = StageProgression.ResolveEntryStage(path, probe, TestData.MatchedStations);

        Assert.Equal(Stage.Expo, target.Stage);
        Assert.Empty(target.Skipped);
        Assert.Equal(WorkflowStage.Expo, StageProgression.ResolveStageAfterBump(target));
    }

    [Fact]
    public void ResolveEntryStage_FirstStageHasNoScreen_ContinuesToNextServedStage()
    {
        // 脚注 ①：首阶段无屏承接时继续跳到下一个有屏承接的阶段
        var path = StagePathParser.Normalize("Prep,Cook,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Cook);

        var target = StageProgression.ResolveEntryStage(path, probe, TestData.MatchedStations);

        Assert.Equal(Stage.Cook, target.Stage);
        Assert.Equal(new[] { Stage.Prep }, target.Skipped);
    }

    [Fact]
    public void ResolveEntryStage_NoScreenAnywhere_EntersDone()
    {
        // 脚注 ①：全部无屏承接 → 直接 Done 并记 ROLE_NO_SCREEN
        var path = StagePathParser.Normalize("Prep,Cook,Expo");
        var probe = new TestData.StageProbe();

        var target = StageProgression.ResolveEntryStage(path, probe, TestData.MatchedStations);

        Assert.Null(target.Stage);
        Assert.Equal(WorkflowStage.Done, StageProgression.ResolveStageAfterBump(target));
    }

    [Fact]
    public void Advance_CurrentStageNotInPath_ReturnsNoTarget()
    {
        // 配置漂移兜底：当前阶段不在快照 Path 内（历史数据）→ 视作已到末尾，不抛异常（铁律 E3）
        var path = StagePathParser.Normalize("Cook,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Prep, Stage.Cook, Stage.Expo);

        var target = StageProgression.Advance(Stage.Prep, path, probe, TestData.MatchedStations);

        Assert.Null(target.Stage);
        Assert.Empty(target.Skipped);
    }

    [Fact]
    public void Advance_NoMatchedStation_NeverReachesAnyScreen()
    {
        // 档口反选无命中 → 任何阶段都不承接
        var path = StagePathParser.Normalize("Prep,Cook,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Cook);

        var target = StageProgression.Advance(Stage.Prep, path, probe, new HashSet<Guid>());

        Assert.Null(target.Stage);
        Assert.Equal(new[] { Stage.Cook, Stage.Expo }, target.Skipped);
    }

    [Fact]
    public void ResolveStageAfterBump_UsesFallbackDoneForNoTarget()
    {
        var noTarget = default(Kds.Core.Domain.StageAdvanceTarget);

        Assert.Equal(WorkflowStage.Done, StageProgression.ResolveStageAfterBump(noTarget));
        Assert.Equal(
            WorkflowStage.Done,
            StageProgression.ResolveStageAfterBump(noTarget, fallbackDone: WorkflowStage.Done));
    }

    [Theory]
    [InlineData(StageStatus.Waiting, 1, StageStatus.Doing)]
    [InlineData(StageStatus.Doing, 0.5, StageStatus.Doing)]
    [InlineData(StageStatus.Waiting, 0, StageStatus.Completed)]
    [InlineData(StageStatus.Doing, 0, StageStatus.Completed)]
    public void ResolveStatusAfterBump_PartialKeepsDoingFullCompletes(
        StageStatus current,
        double remainingQty,
        StageStatus expected)
    {
        // 设计 §2.3：部分划单不改 StageStatus（0 < CompletedQty 且 RemainingQty > 0 仍是 Doing）
        var status = StageProgression.ResolveStatusAfterBump(current, (decimal)remainingQty);

        Assert.Equal(expected, status);
    }
}
