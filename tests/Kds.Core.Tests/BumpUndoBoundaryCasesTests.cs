using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 设计 §5.7 边界用例表 B1–B28 逐条落地（划单 / 部分划单 / 撤销）。
/// </summary>
/// <remarks>
/// 每条用例只断言「判定结果 + 计划里本用例要证明的那几个字段」，不做整体快照比较，
/// 这样后续给 <c>LineTransitionPlan</c> 加字段不会打破既有用例。
/// </remarks>
public sealed class BumpUndoBoundaryCasesTests
{
    // ---------------- B1–B12：划单 / 部分划单 ----------------

    [Fact]
    public void B1_FullBump_CompletesAndAdvances()
    {
        // Qty=3, Remaining=3，划 3 份，Version 对 → Completed，推进到下一站 Cook
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 3m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m),
            BumpFixture.Context());

        Assert.True(decision.IsAllowed);
        Assert.Equal(ErrorCode.Ok, decision.ErrorCode);

        var plan = Assert.IsType<LineTransitionPlan>(decision.Plan);
        Assert.Equal(3m, plan.CompletedQtyDelta);
        Assert.Equal(0m, plan.RemainingQtyAfter);
        Assert.True(plan.IsFullComplete);
        Assert.Equal(WorkflowStage.Cook, plan.ToStage);
        Assert.Equal(StageStatus.Waiting, plan.ToStatus);
        Assert.Equal(Stage.Cook, plan.NextStage);
        Assert.True(plan.Advances);
        Assert.True(plan.PushesLineCompleted);
        Assert.True(plan.PushesStageAdvanced);
        Assert.True(plan.SendsItemComplete);
        // 进入的是 Cook（不是 Expo）→ 不写 ProducedAt
        Assert.Null(plan.ProducedAt);
    }

    [Fact]
    public void B2_PartialBump_StaysInStageAsDoing()
    {
        // 同上，划 2 份 → CompletedQty=2，Doing，不推进，IsFullComplete=false，打印 2 份
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 2m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m),
            BumpFixture.Context());

        Assert.True(decision.IsAllowed);

        var plan = Assert.IsType<LineTransitionPlan>(decision.Plan);
        Assert.Equal(2m, plan.CompletedQtyDelta);
        Assert.Equal(1m, plan.RemainingQtyAfter);
        Assert.False(plan.IsFullComplete);
        Assert.Equal(WorkflowStage.Prep, plan.ToStage);
        Assert.Equal(StageStatus.Doing, plan.ToStatus);
        Assert.False(plan.Advances);
        Assert.False(plan.PushesLineCompleted);
        Assert.False(plan.PushesStageAdvanced);
        Assert.Equal(2m, plan.PrintQty);
        Assert.Null(plan.ProducedAt);
    }

    [Fact]
    public void B3_QtyExceedsRemaining_RejectedWithoutPlan()
    {
        // Remaining=1，划 2 份 → QTY_EXCEEDS_REMAINING，不写入任何行
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 2m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 1m),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.QtyExceedsRemaining, decision.ErrorCode);
        Assert.Null(decision.Plan);
    }

    [Fact]
    public void B4_ZeroQty_ValidationFailed()
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 0m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.ValidationFailed, decision.ErrorCode);
        Assert.Null(decision.Plan);
    }

    [Fact]
    public void B5_QtyNotMultipleOfStep_QtyStepMismatch()
    {
        // QtyStep=0.5，划 0.3
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 0.3m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m, qtyStep: 0.5m),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.QtyStepMismatch, decision.ErrorCode);
    }

    [Fact]
    public void B6_QtyIsExactMultipleOfStep_AllowedAndRemainingIsNormalized()
    {
        // QtyStep=0.5，划 0.5 → 合法；Remaining 减 0.5，无浮点误差
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 0.5m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 1m, qtyStep: 0.5m),
            BumpFixture.Context());

        Assert.True(decision.IsAllowed);
        Assert.Equal(0.5m, decision.Plan!.RemainingQtyAfter);
        Assert.False(decision.Plan.IsFullComplete);
        Assert.Equal(StageStatus.Doing, decision.Plan.ToStatus);
    }

    [Fact]
    public void B7_WeighedItemPartialSplit_Rejected()
    {
        // 称重菜 Qty=1.2，划 0.6 → WEIGHED_ITEM_NOT_SPLITTABLE
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 0.6m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 1.2m, qtyStep: 0.1m),
            BumpFixture.Context(saleMode: SaleMode.ByWeight));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.WeighedItemNotSplittable, decision.ErrorCode);
    }

    [Fact]
    public void B8_WeighedItemWholeQty_Allowed()
    {
        // 称重菜 Qty=1.2，划 1.2 → 合法
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 1.2m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 1.2m, qtyStep: 0.1m),
            BumpFixture.Context(saleMode: SaleMode.ByWeight));

        Assert.True(decision.IsAllowed);
        Assert.Equal(0m, decision.Plan!.RemainingQtyAfter);
    }

    [Fact]
    public void B9_VersionConflict_Rejected()
    {
        // Version=3 提交，库里已 4
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(expectedVersion: 3),
            BumpFixture.Line(WorkflowStage.Prep, version: 4),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.VersionConflict, decision.ErrorCode);
    }

    [Fact]
    public void B10_DuplicateClientEventId_IsIdempotentAndWritesNothing()
    {
        // 同 ClientEventId 重投 → DUPLICATE_EVENT（HTTP 200，视为成功），不生成写计划
        var processed = new HashSet<Guid> { BumpFixture.ClientEvent };

        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(),
            BumpFixture.Line(WorkflowStage.Prep),
            BumpFixture.Context(processedClientEventIds: processed));

        Assert.False(decision.IsAllowed);          // 不能再写一行
        Assert.True(decision.IsDuplicate);         // 但不是失败
        Assert.True(decision.IsSuccess);
        Assert.Equal(ErrorCode.DuplicateEvent, decision.ErrorCode);
        Assert.Null(decision.Plan);
    }

    [Fact]
    public void B11_FullyCancelledLine_DetailCancelled()
    {
        // CancelledQty=3=Qty 后划单
        var line = BumpFixture.Line(WorkflowStage.Cancelled, qty: 3m, cancelledQty: 3m);

        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(),
            line,
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.DetailCancelled, decision.ErrorCode);
    }

    [Fact]
    public void B12_RemainingZeroButStageNotAdvanced_DetailAlreadyCompleted()
    {
        // 已划完（Remaining=0）但阶段未推进（异常态）再划
        var line = BumpFixture.Line(WorkflowStage.Cook, qty: 3m, completedQty: 3m);

        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(stage: Stage.Cook, qty: 1m),
            line,
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.DetailAlreadyCompleted, decision.ErrorCode);
    }

    // ---------------- B13–B21：撤销 ----------------

    [Fact]
    public void B13_UndoWithinWindowAndStageUnchanged_Allowed()
    {
        // 100s 前 Prep→Cook，现仍 Cook，Version 未变 → 成功，回 Prep、Waiting
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(expectedVersion: 1),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook, occurredAt: TestData.Now.AddSeconds(-100)),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        var plan = Assert.IsType<UndoPlan>(decision.Plan);
        Assert.Equal(WorkflowStage.Prep, plan.ToStage);
        Assert.Equal(StageStatus.Waiting, plan.ToStatus);
        Assert.Equal(WorkflowStage.Cook, plan.FromStage);
        // 合法阶段上的撤销不受 Done→Expo 映射影响：Prep→Cook 撤销仍发 Cook
        Assert.Equal(Stage.Cook, plan.UndoStage);
    }

    [Fact]
    public void B14_UndoBeyondWindow_Rejected()
    {
        // 121s 前 → UNDO_WINDOW_EXPIRED
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(occurredAt: TestData.Now.AddSeconds(-121)),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoWindowExpired, decision.ErrorCode);
        Assert.Null(decision.Plan);
    }

    [Fact]
    public void B15_StageAlreadyAdvanced_Rejected()
    {
        // 现为 Expo（已被制作屏推进）→ UNDO_STATE_ADVANCED
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook),
            TestData.Line(WorkflowStage.Expo),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
    }

    [Fact]
    public void B16_AlreadyReverted_Rejected()
    {
        // op.RevertedAt 非空 → UNDO_ALREADY_REVERTED
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(revertedAt: TestData.Now.AddSeconds(-5)),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoAlreadyReverted, decision.ErrorCode);
    }

    [Fact]
    public void B17_VersionChanged_UndoConflict()
    {
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(expectedVersion: 1),
            TestData.Operation(),
            TestData.Line(WorkflowStage.Cook, version: 2),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoConflict, decision.ErrorCode);
    }

    [Fact]
    public void B18_OtherTerminalAction_NotOwnAction()
    {
        // RequireSameOperator=1 且是别的屏的操作 → UNDO_NOT_OWN_ACTION
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(terminalId: Guid.NewGuid()),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(requireSameOperator: true),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoNotOwnAction, decision.ErrorCode);
    }

    [Fact]
    public void B19_UndoProducedBump_ClearsProducedSnapshot()
    {
        // 撤销制作完成（写过 ProducedAt）→ ProducedAt/ProducedSeconds/IsTimeout/TimeoutSeconds 全清空
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Cook, WorkflowStage.Expo, occurredAt: TestData.Now.AddSeconds(-60)),
            TestData.Line(WorkflowStage.Expo, StageStatus.Completed, producedAt: TestData.Now.AddSeconds(-30)),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        Assert.True(decision.Plan!.ClearProducedSnapshot, "漏清 = 幽灵超时");
    }

    [Fact]
    public void B20_UndoOfSkippingBump_ReturnsToFromStageAndClearsSkipped()
    {
        // 撤销 A→C 越级（SkippedStages=[B]）→ 回 A，SkippedStages 清空（不是回 B）
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Expo, occurredAt: TestData.Now.AddSeconds(-30)),
            TestData.Line(WorkflowStage.Expo),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Prep, plan.ToStage);
        Assert.True(plan.ClearsSkippedStages);
    }

    [Fact]
    public void B21_BatchUndoWithOneAdvancedLine_BlockedAtomically()
    {
        // 整批撤销中 1 行已被推进 → BATCH_UNDO_PARTIAL_BLOCKED，整批不撤
        var ok = new UndoBatchItem(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook),
            TestData.Line(WorkflowStage.Cook));

        var advanced = new UndoBatchItem(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook),
            TestData.Line(WorkflowStage.Expo));

        var decision = UndoBatchPolicy.Decide([ok, advanced], TestData.Options(), TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.BatchUndoPartialBlocked, decision.ErrorCode);
        Assert.Empty(decision.Plans);
        Assert.True(decision.Results[0].Success);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.Results[1].ErrorCode);
    }

    // ---------------- B22–B28：二态 / 权限 / 综合屏 / 重划 ----------------

    [Fact]
    public void B22_TwoStateBump_GoesStraightToDone()
    {
        // 二态模式划单（Stage=null）→ 行 Done，Remaining=0，IsFullComplete=true
        var decision = BumpPolicy.DecideTwoState(
            BumpFixture.Command(stage: null, qty: 3m),
            BumpFixture.Line(WorkflowStage.Prep, qty: 3m),
            BumpFixture.Context(enableWorkflowState: false));

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Done, plan.ToStage);
        Assert.Equal(StageStatus.Completed, plan.ToStatus);
        Assert.Equal(0m, plan.RemainingQtyAfter);
        Assert.True(plan.IsFullComplete);
        Assert.True(plan.PushesLineCompleted);
    }

    [Fact]
    public void B23_TwoStateWithStage_WorkflowDisabled()
    {
        var decision = BumpPolicy.DecideTwoState(
            BumpFixture.Command(stage: Stage.Prep),
            BumpFixture.Line(WorkflowStage.Prep),
            BumpFixture.Context(enableWorkflowState: false));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.WorkflowDisabled, decision.ErrorCode);
    }

    [Fact]
    public void B24_TerminalCannotOperate_TerminalNotAllowed()
    {
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(),
            BumpFixture.Line(WorkflowStage.Prep),
            BumpFixture.Context(enableOperate: false));

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.TerminalNotAllowed, decision.ErrorCode);
    }

    [Fact]
    public void B25_CompositeScreenUndo_SameFourConditions()
    {
        // 综合屏撤销自己划的单：与其他屏同一套条件，无特殊化（03 §2.19.11）
        var own = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(),
            TestData.Now);

        Assert.True(own.IsAllowed);

        // 同一操作、换一块屏来撤 → 归属条件照样拦下（综合屏没有豁免）
        var otherScreen = UndoPlanPolicy.Decide(
            TestData.Command(terminalId: Guid.NewGuid()),
            TestData.Operation(),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(),
            TestData.Now);

        Assert.False(otherScreen.IsAllowed);
        Assert.Equal(ErrorCode.UndoNotOwnAction, otherScreen.ErrorCode);
    }

    [Fact]
    public void B26_UndoExpoToDone_BackToExpoWaiting()
    {
        // 撤销传菜屏 Expo→Done（现 Done，op.ToStage=Done）→ 回 Expo + Waiting
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Expo, WorkflowStage.Done),
            TestData.Line(WorkflowStage.Done, StageStatus.Completed, completedQty: 3m),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Expo, plan.ToStage);
        Assert.Equal(StageStatus.Waiting, plan.ToStatus);

        // Item.Undo 的 UndoStage 按 common.schema.json#/$defs/Stage 只能发 Prep|Cook|Expo——
        // Done 不是可发阶段（越界值），撤销 Done 行发最后业务阶段 Expo。
        Assert.Equal(Stage.Expo, plan.UndoStage);
        Assert.Equal(WorkflowStage.Expo, plan.RestoredStage);  // RestoredStage=Expo
    }

    [Fact]
    public void B26b_UndoOfDoneLine_UndoStageStaysInsideContractStageEnum()
    {
        // 撤销 Done 行 → UndoStage ∈ {Prep,Cook,Expo}（绝不发 Done / Pending）
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Expo, WorkflowStage.Done),
            TestData.Line(WorkflowStage.Done, StageStatus.Completed, completedQty: 3m),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Contains(plan.UndoStage, Enum.GetValues<Stage>());
        Assert.NotEqual(nameof(WorkflowStage.Done), plan.UndoStage.ToString());
        Assert.Equal(Stage.Expo, plan.UndoStage);
    }

    [Fact]
    public void B26c_UndoOfSkipBumpToDone_ReceiptsExpoAndRestoresFromStage()
    {
        // 越级撤销：Prep→Done 一手（跳了 Cook/Expo）→ UndoStage 仍发最后业务阶段 Expo，
        // RestoredStage 回本手 FromStage=Prep（不是「上一格」），SkippedStages 一并清空
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Done),
            TestData.Line(WorkflowStage.Done, StageStatus.Completed, completedQty: 3m),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(Stage.Expo, plan.UndoStage);
        Assert.Equal(WorkflowStage.Prep, plan.RestoredStage);
        Assert.Equal(WorkflowStage.Prep, plan.ToStage);
        Assert.True(plan.ClearsSkippedStages);
    }

    [Fact]
    public void B26d_UndoOfTwoStateBumpToDone_ReceiptsExpoAndRestoredPendingIsLegal()
    {
        // 二态模式：Pending→Done 一步到位（无工序）→ UndoStage 仍发 Expo（schema 无 Pending 可发），
        // RestoredStage=Pending 属 schema 允许的「Stage 或 Pending」
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Pending, WorkflowStage.Done),
            TestData.Line(WorkflowStage.Done, StageStatus.Completed, completedQty: 3m),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(Stage.Expo, plan.UndoStage);
        Assert.Equal(WorkflowStage.Pending, plan.RestoredStage);
        Assert.Contains(plan.UndoStage, Enum.GetValues<Stage>());
    }

    [Fact]
    public void B27_UndoWhenCurrentStageIsCancelled_TerminalReason()
    {
        // 撤销一条 op.ToStage=Cook，而现态是 Cancelled → UNDO_STATE_ADVANCED（Reason=Terminal）
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook),
            TestData.Line(WorkflowStage.Cancelled, cancelledQty: 3m),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
        Assert.Equal("Terminal", decision.Reason);
    }

    [Fact]
    public void B28_RedoAfterUndo_NoExemptionFromVersionGuard()
    {
        // 撤销后 5 秒内点【重划】，但该行已被别人推进（Version 变）→ VERSION_CONFLICT
        var decision = BumpPolicy.DecideStageComplete(
            BumpFixture.Command(qty: 3m, expectedVersion: 1),
            BumpFixture.Line(WorkflowStage.Prep, version: 2),
            BumpFixture.Context());

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.VersionConflict, decision.ErrorCode);
    }
}
