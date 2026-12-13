using Kds.Core;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 设计 §2.7 / PRD 03 §2.19.1 撤销四条件（本文档展开为六个判定步）：
/// 开关 → 归属 → 已撤销 → 时间窗 → 状态未被越过 → Version。每步一正一反。
/// </summary>
public sealed class UndoPolicyTests
{
    [Fact]
    public void Decide_AllConditionsMet_Allows()
    {
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(),
            TestData.Line(WorkflowStage.Cook, StageStatus.Completed),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
        Assert.Equal(ErrorCode.Ok, decision.ErrorCode);
        Assert.Null(decision.Reason);
    }

    [Fact]
    public void Decide_UndoDisabled_Rejects()
    {
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(enableUndo: false),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoDisabled, decision.ErrorCode);
    }

    [Fact]
    public void Decide_OwnershipDisabled_WinsOverOtherChecks()
    {
        // 判定顺序固定：开关在第 1 位，先于归属/时间窗
        var decision = UndoPolicy.Decide(
            TestData.Command(expectedVersion: 99),
            TestData.Operation(terminalId: Guid.NewGuid()),
            TestData.Line(WorkflowStage.Expo),
            TestData.Options(enableUndo: false),
            TestData.Now);

        Assert.Equal(ErrorCode.UndoDisabled, decision.ErrorCode);
    }

    [Fact]
    public void Decide_OtherTerminal_Rejects()
    {
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(terminalId: Guid.NewGuid()),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoNotOwnAction, decision.ErrorCode);
    }

    [Fact]
    public void Decide_OtherOperator_WhenSameOperatorRequired_Rejects()
    {
        var decision = UndoPolicy.Decide(
            TestData.Command(operatorName: "李师傅"),
            TestData.Operation(),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(requireSameOperator: true),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoNotOwnAction, decision.ErrorCode);
    }

    [Fact]
    public void Decide_OtherOperator_WhenSameOperatorNotRequired_Allows()
    {
        // 门店可关掉「只能撤自己的操作」（店长代撤）
        var decision = UndoPolicy.Decide(
            TestData.Command(operatorName: "李师傅"),
            TestData.Operation(),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(requireSameOperator: false),
            TestData.Now);

        Assert.True(decision.IsAllowed);
    }

    [Fact]
    public void Decide_AlreadyReverted_Rejects()
    {
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(revertedAt: TestData.Now.AddSeconds(-10)),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoAlreadyReverted, decision.ErrorCode);
    }

    [Fact]
    public void Decide_ExactlyAtWindowBoundary_Allows()
    {
        // 时间窗用「≤」：now - OccurredAt == UndoWindowSeconds 仍然可撤
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(occurredAt: TestData.Now.AddSeconds(-120)),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(undoWindowSeconds: 120),
            TestData.Now);

        Assert.True(decision.IsAllowed);
    }

    [Fact]
    public void Decide_WindowExpired_Rejects()
    {
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(occurredAt: TestData.Now.AddSeconds(-121)),
            TestData.Line(WorkflowStage.Cook),
            TestData.Options(undoWindowSeconds: 120),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoWindowExpired, decision.ErrorCode);
    }

    [Fact]
    public void Decide_WindowExpired_CheckedBeforeStageAdvanced()
    {
        // 判定顺序：时间窗（第 4 步）先于「状态未被越过」（第 5 步）
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(occurredAt: TestData.Now.AddSeconds(-600)),
            TestData.Line(WorkflowStage.Expo),
            TestData.Options(undoWindowSeconds: 120),
            TestData.Now);

        Assert.Equal(ErrorCode.UndoWindowExpired, decision.ErrorCode);
    }

    [Fact]
    public void Decide_StateAdvanced_Rejects()
    {
        // S11：切配那次操作已被 Cook→Expo 越过 → 不可跳状态撤销
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(fromStage: WorkflowStage.Prep, toStage: WorkflowStage.Cook, occurredAt: TestData.Now.AddSeconds(-20)),
            TestData.Line(WorkflowStage.Expo),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
    }

    [Fact]
    public void Decide_CancelledLine_RejectsWithTerminalReason()
    {
        // S14 / D14：已退菜行永不可撤销
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(fromStage: WorkflowStage.Prep, toStage: WorkflowStage.Cancelled),
            TestData.Line(WorkflowStage.Cancelled),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
        Assert.Equal("Terminal", decision.Reason);
    }

    [Fact]
    public void Decide_DoneLine_CanUndoBackToExpo()
    {
        // ⑧：Done 行允许撤销（回退到 Expo）
        var decision = UndoPolicy.Decide(
            TestData.Command(),
            TestData.Operation(fromStage: WorkflowStage.Expo, toStage: WorkflowStage.Done),
            TestData.Line(WorkflowStage.Done, StageStatus.Completed),
            TestData.Options(),
            TestData.Now);

        Assert.True(decision.IsAllowed);
    }

    [Fact]
    public void Decide_VersionConflict_Rejects()
    {
        var decision = UndoPolicy.Decide(
            TestData.Command(expectedVersion: 2),
            TestData.Operation(),
            TestData.Line(WorkflowStage.Cook, version: 3),
            TestData.Options(),
            TestData.Now);

        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.UndoConflict, decision.ErrorCode);
    }

    [Fact]
    public void Decide_StageAdvanced_CheckedBeforeVersion()
    {
        // 第 5 步先于第 6 步：状态已被越过时，即使版本也不对，先报 UNDO_STATE_ADVANCED
        var decision = UndoPolicy.Decide(
            TestData.Command(expectedVersion: 2),
            TestData.Operation(fromStage: WorkflowStage.Prep, toStage: WorkflowStage.Cook),
            TestData.Line(WorkflowStage.Expo, version: 3),
            TestData.Options(),
            TestData.Now);

        Assert.Equal(ErrorCode.UndoStateAdvanced, decision.ErrorCode);
    }

    [Fact]
    public void Decide_DoesNotThrowOnAnyRejectionPath()
    {
        // 铁律 E3：业务失败是正常返回，不是异常
        var decisions = new[]
        {
            UndoPolicy.Decide(TestData.Command(), TestData.Operation(), TestData.Line(WorkflowStage.Cook), TestData.Options(enableUndo: false), TestData.Now),
            UndoPolicy.Decide(TestData.Command(), TestData.Operation(revertedAt: TestData.Now), TestData.Line(WorkflowStage.Cook), TestData.Options(), TestData.Now),
            UndoPolicy.Decide(TestData.Command(), TestData.Operation(occurredAt: TestData.Now.AddHours(-1)), TestData.Line(WorkflowStage.Cook), TestData.Options(), TestData.Now),
            UndoPolicy.Decide(TestData.Command(expectedVersion: 5), TestData.Operation(), TestData.Line(WorkflowStage.Cook), TestData.Options(), TestData.Now),
        };

        Assert.All(decisions, d => Assert.False(d.IsAllowed));
    }
}
