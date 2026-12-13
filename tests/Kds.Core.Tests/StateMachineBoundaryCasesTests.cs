using Kds.Core;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 设计 §2.8 状态机边界用例表 S1–S15 逐条落地。
/// </summary>
/// <remarks>
/// <para>
/// 设计 §2.6 的 <c>LineTransitionPlan</c>（<c>StageBeginTime=now</c> / <c>CurrentStationId</c> 重算 /
/// <c>Order.Done</c> 回执）属划单写路径（§5.2 表 + §5.6 七步）的产出，本卡是纯状态机，
/// 只断言其**状态前置条件与判定结果**；计划对象的字段由划单卡在其上组装，不在此重复发明。
/// </para>
/// </remarks>
public sealed class StateMachineBoundaryCasesTests
{
    [Fact]
    public void S1_Pending_EntersFirstStageThatHasScreen()
    {
        // Pending + Path=[Cook,Expo]，首站 Cook 有屏 → Pending→Cook，StageStatus=Waiting
        var path = StagePathParser.Normalize("Cook,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Cook, Stage.Expo);

        var entry = StageProgression.ResolveEntryStage(path, probe, TestData.MatchedStations);
        var toStage = StageProgression.ResolveStageAfterBump(entry);

        Assert.Equal(Stage.Cook, entry.Stage);
        Assert.Equal(WorkflowStage.Cook, toStage);
        Assert.True(
            WorkflowStageTransitions.IsAllowed(WorkflowStage.Pending, toStage, TransitionCause.EngineEnterFirstStage),
            "①：Pending → 第一个有效阶段（可为 Cook，不是恒为 Prep）");

        // 进入阶段时为 Waiting（PRD 03 §2.15.2：StageBeginTime 空、计时未开始），首次操作才转 Doing
        Assert.True(StageStatusTransitions.IsAllowed(StageStatus.Waiting, StageStatus.Doing, TransitionCause.Bump));
    }

    [Fact]
    public void S2_BumpPrep_SkipsCookAndRecordsSkipped()
    {
        // Prep 划完，Path=[Prep,Expo] → Prep→Expo，SkippedStages=[Cook]
        var path = StagePathParser.Normalize("Prep,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Prep, Stage.Expo);

        var target = StageProgression.Advance(Stage.Prep, path, probe, TestData.MatchedStations);

        Assert.Equal(Stage.Expo, target.Stage);
        Assert.Equal(new[] { Stage.Cook }, target.Skipped);
        Assert.True(WorkflowStageTransitions.IsAllowed(WorkflowStage.Prep, WorkflowStage.Expo, TransitionCause.Bump));
        Assert.Equal(WorkflowStage.Expo, StageProgression.ResolveStageAfterBump(target));
    }

    [Fact]
    public void S3_BumpCook_ExpoHasNoScreen_GoesStraightToDone()
    {
        // Cook 划完，Path=[Prep,Cook,Expo]，Expo 无屏承接 → Cook→Done（**不是**停在 Expo）
        var path = StagePathParser.Normalize("Prep,Cook,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Prep, Stage.Cook);

        var target = StageProgression.Advance(Stage.Cook, path, probe, TestData.MatchedStations);
        var toStage = StageProgression.ResolveStageAfterBump(target);

        Assert.Null(target.Stage);
        Assert.Equal(new[] { Stage.Expo }, target.Skipped);
        Assert.Equal(WorkflowStage.Done, toStage);
        Assert.True(WorkflowStageTransitions.IsAllowed(WorkflowStage.Cook, toStage, TransitionCause.Bump));

        // ToStage = Done 是下游发 Order.Done 回执的触发条件（§5.2 表）；回执本卡不组装
    }

    [Fact]
    public void S4_PartialBump_DoesNotAdvanceAndStaysDoing()
    {
        // 部分划：Qty=3，Remaining=2，本次划 2 → CompletedQty=2，StageStatus=Doing，不推进
        const decimal qty = 3m;
        const decimal cancelledQty = 0m;
        const decimal bumpQty = 2m;

        var completedAfter = cancelledQty + bumpQty;
        var remainingAfter = QtyMath.Remaining(qty, cancelledQty, completedAfter);

        Assert.False(StageProgression.IsStageComplete(qty, cancelledQty, completedAfter));
        Assert.False(StageProgression.CanAdvanceStage(remainingAfter));
        Assert.Equal(StageStatus.Doing, StageProgression.ResolveStatusAfterBump(StageStatus.Waiting, remainingAfter));
        Assert.True(StageStatusTransitions.IsAllowed(StageStatus.Waiting, StageStatus.Doing, TransitionCause.Bump));
    }

    [Fact]
    public void S5_PartialBumpWithCancelledQty_RemainingZeroAdvances()
    {
        // 部分划 + 退份：Qty=3，CancelledQty=1，本次划 2 → Remaining=0 → Completed 并推进
        const decimal qty = 3m;
        const decimal cancelledQty = 1m;
        const decimal bumpQty = 2m;

        var completedAfter = bumpQty;
        var remainingAfter = QtyMath.Remaining(qty, cancelledQty, completedAfter);

        Assert.Equal(0m, remainingAfter);
        Assert.NotEqual(qty, completedAfter); // 守卫不是 CompletedQty == Qty
        Assert.True(StageProgression.IsStageComplete(qty, cancelledQty, completedAfter));
        Assert.Equal(StageStatus.Completed, StageProgression.ResolveStatusAfterBump(StageStatus.Doing, remainingAfter));
        Assert.True(StageStatusTransitions.IsAllowed(StageStatus.Doing, StageStatus.Completed, TransitionCause.Bump));
    }

    [Fact]
    public void S6_BumpLastStation_CompletesLine()
    {
        // Expo 划完（最后一站）→ WorkflowStage=Done，StageStatus=Completed
        var path = StagePathParser.Normalize("Prep,Cook,Expo");
        var probe = new TestData.StageProbe().Serve(Stage.Prep, Stage.Cook, Stage.Expo);

        var target = StageProgression.Advance(Stage.Expo, path, probe, TestData.MatchedStations);

        Assert.Null(target.Stage);
        Assert.Equal(WorkflowStage.Done, StageProgression.ResolveStageAfterBump(target));
        Assert.Equal(StageStatus.Completed, StageProgression.ResolveStatusAfterBump(StageStatus.Waiting, remainingQtyAfterBump: 0m));
    }

    [Fact]
    public void S7_DoneLine_StageCompleteRejected()
    {
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Done, Stage.Expo, enableWorkflowState: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.DetailAlreadyCompleted, decision.ErrorCode);
    }

    [Fact]
    public void S8_CancelledLine_StageCompleteRejected()
    {
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Cancelled, Stage.Prep, enableWorkflowState: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.DetailCancelled, decision.ErrorCode);
    }

    [Fact]
    public void S9_ClosedLine_StageCompleteRejectedWithDistinctCode()
    {
        // 与 DETAIL_CANCELLED 必须区分（PRD 03 §2.14.3：需先在管理端【恢复】）
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Closed, Stage.Prep, enableWorkflowState: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.DetailClosed, decision.ErrorCode);
        Assert.NotEqual(ErrorCode.DetailCancelled, decision.ErrorCode);
    }

    [Fact]
    public void S10_StageMismatch_Rejected()
    {
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Prep, Stage.Cook, enableWorkflowState: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.StageMismatch, decision.ErrorCode);
    }

    [Fact]
    public void S11_UndoAfterStateAdvanced_Rejected()
    {
        // Prep→Cook 后又被推进到 Expo，再撤销切配那次 → UNDO_STATE_ADVANCED
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(fromStage: WorkflowStage.Prep, toStage: WorkflowStage.Cook, occurredAt: TestData.Now.AddSeconds(-15)),
            TestData.Line(WorkflowStage.Expo),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
    }

    [Fact]
    public void S12_TwoStateModeWithStage_Rejected()
    {
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Pending, Stage.Prep, enableWorkflowState: false);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.WorkflowDisabled, decision.ErrorCode);
    }

    [Fact]
    public void S13_TwoStateModeWithoutStage_CompletesLineDirectly()
    {
        // 二态模式 + Stage=null → 行直接 Done，StageStatus=Completed
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Pending, requestedStage: null, enableWorkflowState: false);

        Assert.True(decision.IsAllowed);
        Assert.Equal(ErrorCode.Ok, decision.ErrorCode);

        // 二态没有中间阶段：无 target → 直接 Done；剩余归零 → Completed
        var target = default(Kds.Core.Domain.StageAdvanceTarget);
        Assert.Equal(WorkflowStage.Done, StageProgression.ResolveStageAfterBump(target));
        Assert.Equal(StageStatus.Completed, StageProgression.ResolveStatusAfterBump(StageStatus.Waiting, remainingQtyAfterBump: 0m));
    }

    [Fact]
    public void S14_UndoOnCancelledLine_RejectedAsTerminal()
    {
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(fromStage: WorkflowStage.Cook, toStage: WorkflowStage.Cancelled),
            TestData.Line(WorkflowStage.Cancelled),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
        Assert.Equal("Terminal", decision.Reason);
    }

    [Fact]
    public void S15_ManualFlowMode_FallsBackToAutoWithWarning()
    {
        // 配置异常：V1 只实现 Auto；读到 Manual 时按 Auto 跑并告警，不中断出餐
        var resolution = FlowModeRules.Resolve(FlowMode.Manual);

        Assert.Equal(FlowMode.Auto, resolution.Effective);
        Assert.True(resolution.FallbackApplied);
        Assert.Equal("FLOW_MODE_FALLBACK", resolution.WarningCode);
    }
}
