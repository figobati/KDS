using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 撤销判定的回滚清单（设计 §5.5 / 03 §2.19.3）：判定通过后必须把「要回滚什么」一次说清。
/// </summary>
/// <remarks>
/// 六步判定本身由 <c>UndoPolicy</c> 承担（既有用例 <c>UndoPolicyTests</c> 已锁）；
/// 本类只验证 <see cref="UndoPlanPolicy"/> 在判定之上补的：时间窗右端点、回滚清单、
/// 份数回滚口径、整批原子性。
/// </remarks>
public sealed class UndoPlanPolicyTests
{
    [Fact]
    public void Decide_AllowsAtExactWindowBoundary()
    {
        // 窗口含右端点：正好 120s 仍可撤
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(occurredAt: TestData.Now.AddSeconds(-120)),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(undoWindowSeconds: 120),
            TestData.Now);

        Assert.True(decision.IsAllowed);
    }

    [Fact]
    public void Decide_ExpiresOneSecondOverWindow()
    {
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(occurredAt: TestData.Now.AddSeconds(-121)),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(undoWindowSeconds: 120),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoWindowExpired, decision.ErrorCode);
    }

    [Fact]
    public void Decide_PlanCarriesFullRollbackChecklist()
    {
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook),
            TestData.Line(WorkflowStage.Cook, StageStatus.Completed, completedQty: 3m),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        var plan = decision.Plan!;
        Assert.Equal(WorkflowStage.Cook, plan.FromStage);
        Assert.Equal(WorkflowStage.Prep, plan.ToStage);
        Assert.Equal(StageStatus.Waiting, plan.ToStatus);
        Assert.True(plan.ClearsStageCompleteTime);
        Assert.True(plan.ClearsStageElapsed);
        Assert.True(plan.CancelsPrintJobs);
        Assert.True(plan.SendsItemUndo);
        Assert.True(plan.PushesLineReverted);
        Assert.Equal(TestData.Detail1, plan.DetailId);
    }

    [Fact]
    public void Decide_RevertedQtyIsCappedByCompletedQty()
    {
        // CompletedQty 只记了 2 份（部分划单），本次操作记 3 份 → 只回滚 2
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook),
            TestData.Line(WorkflowStage.Cook, StageStatus.Doing, completedQty: 2m),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        Assert.Equal(2m, decision.Plan!.RevertedQty);
    }

    [Fact]
    public void Decide_ProducedAtEqualToOperationTime_IsCleared()
    {
        var occurredAt = TestData.Now.AddSeconds(-40);

        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Cook, WorkflowStage.Expo, occurredAt: occurredAt),
            TestData.Line(WorkflowStage.Expo, producedAt: occurredAt),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        Assert.True(decision.Plan!.ClearProducedSnapshot);
    }

    [Fact]
    public void Decide_ProducedAtOlderThanOperation_IsKept()
    {
        // 上一次就写过的 ProducedAt（早于本操作）不属于本次回滚范围
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Cook, WorkflowStage.Expo, occurredAt: TestData.Now.AddSeconds(-40)),
            TestData.Line(WorkflowStage.Expo, producedAt: TestData.Now.AddMinutes(-5)),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        Assert.False(decision.Plan!.ClearProducedSnapshot);
    }

    [Fact]
    public void Decide_AdjacentStages_DoNotClearSkippedStages()
    {
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Cook, WorkflowStage.Expo),
            TestData.Line(WorkflowStage.Expo),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        Assert.False(decision.Plan!.ClearsSkippedStages);
    }

    [Fact]
    public void Decide_OperationWithoutFromStage_ValidationFailed()
    {
        // 接入类操作没有 FromStage，撤销回不到任何地方 → 返回错误码而不是抛异常（铁律 E3）
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(fromStage: null, toStage: WorkflowStage.Prep),
            TestData.Line(WorkflowStage.Prep),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.ValidationFailed, decision.ErrorCode);
        Assert.Null(decision.Plan);
    }

    [Fact]
    public void Decide_BeforeNotifyStatePassedThrough()
    {
        // 回滚清单要能带回 NotifyState（如 40→20）；快照里没有该列，由编排层从 OperationLog 补齐传入
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Cook, WorkflowStage.Expo),
            TestData.Line(WorkflowStage.Expo),
            TestData.Options(),
            TestData.Now,
            beforeNotifyState: NotifyState.Fired);

        Assert.True(decision.IsAllowed);
        Assert.Equal(NotifyState.Fired, decision.Plan!.RestoredNotifyState);
    }

    [Fact]
    public void Decide_WithoutBeforeNotifyState_LeavesItNull()
    {
        var decision = UndoPlanPolicy.Decide(
            TestData.Command(),
            TestData.Operation(),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        Assert.Null(decision.Plan!.RestoredNotifyState);
    }

    [Fact]
    public void DecideBatch_AllAllowed_ReturnsOnePlanPerItem()
    {
        var first = new UndoBatchItem(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook),
            TestData.Line(WorkflowStage.Cook));

        var second = new UndoBatchItem(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Cook, WorkflowStage.Expo),
            TestData.Line(WorkflowStage.Expo));

        var decision = UndoBatchPolicy.Decide([first, second], TestData.Options(), TestData.Now);

        Assert.True(decision.IsAllowed);
        Assert.Equal(ErrorCode.Ok, decision.ErrorCode);
        Assert.Equal(2, decision.Plans.Count);
        Assert.All(decision.Results, item => Assert.True(item.Success));
    }

    [Fact]
    public void DecideBatch_EmptyBatch_ValidationFailed()
    {
        var decision = UndoBatchPolicy.Decide([], TestData.Options(), TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.ValidationFailed, decision.ErrorCode);
    }

    [Fact]
    public void DecideBatch_OneItemWindowExpired_WholeBatchRejected()
    {
        var okItem = new UndoBatchItem(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook),
            TestData.Line(WorkflowStage.Cook));

        var expired = new UndoBatchItem(
            TestData.Command(),
            TestData.Operation(WorkflowStage.Prep, WorkflowStage.Cook, occurredAt: TestData.Now.AddSeconds(-500)),
            TestData.Line(WorkflowStage.Cook));

        var decision = UndoBatchPolicy.Decide([okItem, expired], TestData.Options(), TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.BatchUndoPartialBlocked, decision.ErrorCode);
        Assert.Empty(decision.Plans);
        Assert.Equal(ErrorCode.UndoWindowExpired, decision.Results[1].ErrorCode);
    }
}
