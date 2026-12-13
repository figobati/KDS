using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Core.Reference;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 划单判定（设计 §5.2）：九步固定校验顺序、终态原因码、可见性，以及
/// <c>ProducedAt</c> 写入时点（§5.2 脚注：最易错）。
/// </summary>
/// <remarks>
/// 顺序即契约：同一行同时命中多条时返回靠前那条的错误码，以下用「双错」用例锁死顺序。
/// </remarks>
public sealed class BumpPolicyTests
{
    [Fact]
    public void DecideStageComplete_TerminalNotAllowed_WinsOverStageConfig()
    {
        // 顺序 1 → 2：终端没权限时，即便工序配置也错，返回 TERMINAL_NOT_ALLOWED
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep),
            BumpFixture.Line(WorkflowStage.Prep),
            BumpFixture.Context(enableOperate: false, enableWorkflowState: false));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.TerminalNotAllowed, decision.ErrorCode);
    }

    [Fact]
    public void DecideStageComplete_MissingStageInThreeState_ValidationFailed()
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: null),
            BumpFixture.Line(WorkflowStage.Prep),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.ValidationFailed, decision.ErrorCode);
        Assert.Equal("MissingStage", decision.Reason);
    }

    [Fact]
    public void DecideStageComplete_StageNotVisible_RejectedBeforeTerminalCheck()
    {
        // 顺序 3 → 4：不可见优先于行终态
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep),
            BumpFixture.Line(WorkflowStage.Cancelled),
            BumpFixture.Context(visibleStages: EffectiveStageSet.Of(Stage.Cook, Stage.Expo)));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.StageNotVisible, decision.ErrorCode);
    }

    [Theory]
    [InlineData(WorkflowStage.Done, StageStatus.Completed, ErrorCode.DetailAlreadyCompleted, "Done")]
    [InlineData(WorkflowStage.Cancelled, StageStatus.Waiting, ErrorCode.DetailCancelled, "Cancelled")]
    [InlineData(WorkflowStage.Void, StageStatus.Waiting, ErrorCode.DetailAlreadyCompleted, "Void")]
    [InlineData(WorkflowStage.Closed, StageStatus.Waiting, ErrorCode.DetailClosed, "Closed")]
    public void DecideStageComplete_TerminalLine_ReturnsReasonSpecificCode(
        WorkflowStage stage,
        StageStatus status,
        ErrorCode expected,
        string expectedReason)
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep),
            BumpFixture.Line(stage, status),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(expected, decision.ErrorCode);
        Assert.Equal(expectedReason, decision.Reason);
    }

    [Fact]
    public void DecideStageComplete_StageMismatch_RejectedBeforeVersionCheck()
    {
        // 顺序 5 → 6：阶段不匹配优先于乐观锁
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Cook, expectedVersion: 99),
            BumpFixture.Line(WorkflowStage.Prep, version: 1),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.StageMismatch, decision.ErrorCode);
    }

    [Fact]
    public void DecideStageComplete_PendingLine_StageMismatchWithPendingReason()
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Prep),
            BumpFixture.Line(WorkflowStage.Pending),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.StageMismatch, decision.ErrorCode);
        Assert.Equal("Pending", decision.Reason);
    }

    [Fact]
    public void DecideStageComplete_VersionConflictBeforeQtyChecks()
    {
        // 顺序 6 → 8：快照过期时数量结论无意义，先报版本冲突
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 99m, expectedVersion: 1),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m, version: 2),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.VersionConflict, decision.ErrorCode);
    }

    [Fact]
    public void DecideStageComplete_NegativeQty_ValidationFailed()
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: -1m),
            BumpFixture.Line(WorkflowStage.Prep),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.ValidationFailed, decision.ErrorCode);
        Assert.Equal("QtyNotPositive", decision.Reason);
    }

    [Fact]
    public void DecideStageComplete_ZeroQtyStep_SkipsStepCheck()
    {
        // 未配置步长（<=0）视为「不校验步长」，不把 2.5 份判成 QTY_STEP_MISMATCH
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 2.5m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m, qtyStep: 0m),
            BumpFixture.Context());

        Assert.True(decision.IsAllowed);
        Assert.Equal(0.5m, decision.Plan!.RemainingQtyAfter);
    }

    [Fact]
    public void DecideStageComplete_QtyExceedsBeforeWeighedCheck()
    {
        // 顺序 8 → 9：先报超剩余，再判称重不可分
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 2m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 1.2m, qtyStep: 0.1m),
            BumpFixture.Context(saleMode: SaleMode.ByWeight));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.QtyExceedsRemaining, decision.ErrorCode);
    }

    [Fact]
    public void DecideStageComplete_FullyCancelledButStageNotTerminal_DetailCancelled()
    {
        // CancelledQty 已吃满整行、主状态却没翻到 Cancelled（配置/事件竞态）→ 仍按已退菜拒绝
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(),
            BumpFixture.Line(WorkflowStage.Cook, qty: 3m, cancelledQty: 3m),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.DetailCancelled, decision.ErrorCode);
    }

    [Fact]
    public void DecideStageComplete_PartialBumpAtExpo_DoesNotWriteProducedAt()
    {
        // 「不得在每次部分划单时写 ProducedAt」
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Expo, qty: 1m),
            BumpFixture.Line(WorkflowStage.Expo, StageStatus.Doing, qty: 3m),
            BumpFixture.Context());

        Assert.True(decision.IsAllowed);
        Assert.Null(decision.Plan!.ProducedAt);
        Assert.Null(decision.Plan.ProducedSeconds);
    }

    [Fact]
    public void DecideStageComplete_FullBumpIntoExpo_WritesProducedSnapshot()
    {
        // Cook 划完 → Expo：ProducedAt=now，ProducedSeconds 从 LastFireAt 起算，未超时不记 TimeoutSeconds
        var lastFire = BumpFixture.Now.AddMinutes(-5);

        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Cook, qty: 3m),
            BumpFixture.Line(WorkflowStage.Cook, qty: 3m, lastFireAt: lastFire),
            BumpFixture.Context());

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Expo, plan.ToStage);
        Assert.Equal(BumpFixture.Now, plan.ProducedAt);
        Assert.Equal(300, plan.ProducedSeconds);
        Assert.False(plan.IsTimeout);
        Assert.Null(plan.TimeoutSeconds);
    }

    [Fact]
    public void DecideStageComplete_FullBumpIntoExpoWhenTimeout_RecordsOverrun()
    {
        var lastFire = BumpFixture.Now.AddMinutes(-20);

        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Cook, qty: 3m),
            BumpFixture.Line(WorkflowStage.Cook, qty: 3m, lastFireAt: lastFire, totalTimeoutSeconds: 900),
            BumpFixture.Context());

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(1200, plan.ProducedSeconds);
        Assert.True(plan.IsTimeout);
        Assert.Equal(300, plan.TimeoutSeconds);   // 1200 - 900
    }

    [Fact]
    public void DecideStageComplete_ProducedAtAlreadySet_NotOverwritten()
    {
        var existing = BumpFixture.Now.AddMinutes(-2);

        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Cook, qty: 3m),
            BumpFixture.Line(WorkflowStage.Cook, qty: 3m, producedAt: existing),
            BumpFixture.Context());

        Assert.True(decision.IsAllowed);
        Assert.Null(decision.Plan!.ProducedAt);
    }

    [Fact]
    public void DecideStageComplete_NoScreenForNextStage_GoesStraightToDone()
    {
        // Path=[Prep,Cook,Expo]，Expo 无屏承接 → Cook 划完直接 Done，Expo 记入 SkippedStages
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Cook, qty: 3m),
            BumpFixture.Line(WorkflowStage.Cook, qty: 3m),
            BumpFixture.Context(served: BumpFixture.Serving(Stage.Prep, Stage.Cook)));

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Done, plan.ToStage);
        Assert.Equal(StageStatus.Completed, plan.ToStatus);
        Assert.Null(plan.NextStage);
        Assert.Equal(new[] { Stage.Expo }, plan.SkippedStages);
        Assert.True(plan.SendsOrderDone);
    }

    [Fact]
    public void DecideStageComplete_LastStageDone_SendsOrderDoneReceipt()
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Expo, qty: 3m),
            BumpFixture.Line(WorkflowStage.Expo, qty: 3m),
            BumpFixture.Context());

        Assert.True(decision.IsAllowed);
        Assert.True(decision.Plan!.SendsOrderDone);
        Assert.False(decision.Plan.PushesStageAdvanced);
    }

    [Fact]
    public void DecideTwoState_PartialBump_KeepsStageAndDoesNotComplete()
    {
        // 二态下部分划单：不置 Done（待出份数还在），走 Doing + 无推送
        var decision = BumpPolicy.DecideTwoState(
            BumpFixture.Command(stage: null, qty: 1m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m),
            BumpFixture.Context(enableWorkflowState: false));

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Prep, plan.ToStage);
        Assert.Equal(StageStatus.Doing, plan.ToStatus);
        Assert.False(plan.IsFullComplete);
        Assert.False(plan.PushesLineCompleted);
        Assert.False(plan.SendsOrderDone);
    }

    [Fact]
    public void DecideStageComplete_TwoStateContext_UsesTwoStateSemantics()
    {
        // 上下文声明二态时，DecideStageComplete 自动走二态分支（调用方只需给一个入口）
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: null, qty: 3m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m),
            BumpFixture.Context(enableWorkflowState: false));

        Assert.True(decision.IsAllowed);
        Assert.Equal(WorkflowStage.Done, decision.Plan!.ToStage);
        Assert.False(decision.Plan.SendsOrderDone);   // 二态不发明单完成回执
    }

    [Fact]
    public void DecideStageComplete_ProcessedSetWithoutThisEvent_NotDuplicate()
    {
        var processed = new HashSet<Guid> { Guid.NewGuid() };

        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(),
            BumpFixture.Line(WorkflowStage.Prep),
            BumpFixture.Context(processedClientEventIds: processed));

        Assert.True(decision.IsAllowed);
        Assert.False(decision.IsDuplicate);
        Assert.True(decision.IsSuccess);
    }
}
