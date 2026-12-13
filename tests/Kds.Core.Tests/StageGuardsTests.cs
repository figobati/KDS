using Kds.Core;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// <see cref="StageGuards"/>：状态机层守卫（对应设计 §5.2 第 2/4/5 步与 §5.5 第 5 步的状态部分）。
/// 铁律 E3：一律返回错误码，不抛异常。
/// </summary>
public sealed class StageGuardsTests
{
    [Fact]
    public void CheckStageComplete_MatchingStage_Allows()
    {
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Cook, Stage.Cook, enableWorkflowState: true);

        Assert.True(decision.IsAllowed);
        Assert.Equal(ErrorCode.Ok, decision.ErrorCode);
    }

    [Fact]
    public void CheckStageComplete_StageMismatch_Rejects()
    {
        // S10：Prep 状态下发 Stage=Cook 的划单 → STAGE_MISMATCH
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Prep, Stage.Cook, enableWorkflowState: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.StageMismatch, decision.ErrorCode);
    }

    [Fact]
    public void CheckStageComplete_PendingLine_RejectsWithStageMismatch()
    {
        // Pending 是毫秒级瞬时态，屏上不应停留；真的收到划单说明状态已漂移
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Pending, Stage.Prep, enableWorkflowState: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.StageMismatch, decision.ErrorCode);
    }

    [Fact]
    public void CheckStageComplete_ThreeStateWithoutStage_RejectsValidationFailed()
    {
        // 设计 §5.2 第 2 步：三态下 Stage == null → VALIDATION_FAILED
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Prep, null, enableWorkflowState: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.ValidationFailed, decision.ErrorCode);
    }

    [Fact]
    public void CheckStageComplete_TwoStateWithStage_RejectsWorkflowDisabled()
    {
        // S12：二态模式 + 带 Stage 的划单 → WORKFLOW_DISABLED
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Pending, Stage.Prep, enableWorkflowState: false);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.WorkflowDisabled, decision.ErrorCode);
    }

    [Fact]
    public void CheckStageComplete_TwoStateWithoutStage_Allows()
    {
        // S13：二态模式 + Stage=null → 合法（行直接 Done，见 ResolveStageAfterBump 默认值）
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Pending, null, enableWorkflowState: false);

        Assert.True(decision.IsAllowed);
        Assert.Equal(ErrorCode.Ok, decision.ErrorCode);
    }

    [Theory]
    [InlineData(WorkflowStage.Done, ErrorCode.DetailAlreadyCompleted)]
    [InlineData(WorkflowStage.Cancelled, ErrorCode.DetailCancelled)]
    [InlineData(WorkflowStage.Closed, ErrorCode.DetailClosed)]
    [InlineData(WorkflowStage.Void, ErrorCode.DetailAlreadyCompleted)]
    public void CheckStageComplete_TerminalLine_RejectsWithDistinctCodes(
        WorkflowStage stage,
        ErrorCode expected)
    {
        // S7/S8/S9：三个终态必须给出可区分的错误码（Closed ≠ Cancelled）
        var decision = StageGuards.CheckStageComplete(stage, Stage.Prep, enableWorkflowState: true);

        Assert.False(decision.IsAllowed);
        Assert.Equal(expected, decision.ErrorCode);
    }

    [Fact]
    public void CheckStageComplete_TerminalLine_TwoStateAlsoRejects()
    {
        // 二态屏同样不得对终态行再划单
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Cancelled, null, enableWorkflowState: false);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.DetailCancelled, decision.ErrorCode);
    }

    [Fact]
    public void CheckStageComplete_ConfigErrorWinsOverTerminalCheck()
    {
        // 判定顺序固定：先判「该不该做」（配置），再判状态（§5.2 第 2 步在第 4 步之前）
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Done, Stage.Expo, enableWorkflowState: false);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.WorkflowDisabled, decision.ErrorCode);
    }

    [Fact]
    public void CheckUndoStage_NotAdvanced_Allows()
    {
        var decision = StageGuards.CheckUndoStage(WorkflowStage.Cook, WorkflowStage.Cook);

        Assert.True(decision.IsAllowed);
        Assert.Equal(ErrorCode.Ok, decision.ErrorCode);
    }

    [Fact]
    public void CheckUndoStage_StateAdvanced_Rejects()
    {
        // S11：Prep→Cook 又被推进到 Expo，再撤销切配那次 → UNDO_STATE_ADVANCED
        var decision = StageGuards.CheckUndoStage(WorkflowStage.Expo, WorkflowStage.Cook);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
    }

    [Theory]
    [InlineData(WorkflowStage.Cancelled)]
    [InlineData(WorkflowStage.Void)]
    [InlineData(WorkflowStage.Closed)]
    public void CheckUndoStage_Terminal_RejectsWithTerminalReason(WorkflowStage stage)
    {
        // S14 / D14：Cancelled 连撤销都不允许；Reason 用 Terminal 与「被推进」区分
        var decision = StageGuards.CheckUndoStage(stage, stage);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
        Assert.Equal("Terminal", decision.Reason);
    }

    [Fact]
    public void CheckUndoStage_DoneLine_IsNotTerminalForUndo()
    {
        // 设计 §5.5 第 5 步：Done 允许撤销（撤销「交付」= 回退到 Expo）
        var decision = StageGuards.CheckUndoStage(WorkflowStage.Done, WorkflowStage.Done);

        Assert.True(decision.IsAllowed);
    }

    [Fact]
    public void CheckUndoStage_OperationWithoutToStage_Rejects()
    {
        // 操作记录缺 ToStage（历史脏数据）→ 不能判断「是否被越过」，按拒绝处理
        var decision = StageGuards.CheckUndoStage(WorkflowStage.Cook, operationToStage: null);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
    }
}
