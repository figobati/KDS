using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 设计 §2.1 不变量 A1–A5：终态集合唯一真源、工序映射、二态降级值域。
/// </summary>
public sealed class WorkflowStageRulesTests
{
    [Fact]
    public void TerminalStages_IsExactlyDoneCancelledVoidClosed()
    {
        // A1：终态集中定义，禁止散写（PRD 03 §2.15.1「终态共 4 个」）
        Assert.Equal(4, WorkflowStageRules.TerminalStages.Count);
        Assert.Contains(WorkflowStage.Done, WorkflowStageRules.TerminalStages);
        Assert.Contains(WorkflowStage.Cancelled, WorkflowStageRules.TerminalStages);
        Assert.Contains(WorkflowStage.Void, WorkflowStageRules.TerminalStages);
        Assert.Contains(WorkflowStage.Closed, WorkflowStageRules.TerminalStages);
        Assert.DoesNotContain(WorkflowStage.Pending, WorkflowStageRules.TerminalStages);
    }

    [Theory]
    [InlineData(WorkflowStage.Pending, false)]
    [InlineData(WorkflowStage.Prep, false)]
    [InlineData(WorkflowStage.Cook, false)]
    [InlineData(WorkflowStage.Expo, false)]
    [InlineData(WorkflowStage.Done, true)]
    [InlineData(WorkflowStage.Cancelled, true)]
    [InlineData(WorkflowStage.Void, true)]
    [InlineData(WorkflowStage.Closed, true)]
    public void IsTerminal_MatchesTerminalSet(WorkflowStage stage, bool expected)
    {
        Assert.Equal(expected, WorkflowStageRules.IsTerminal(stage));
    }

    [Theory]
    [InlineData(WorkflowStage.Prep, true)]
    [InlineData(WorkflowStage.Cook, true)]
    [InlineData(WorkflowStage.Expo, true)]
    [InlineData(WorkflowStage.Pending, false)]
    [InlineData(WorkflowStage.Done, false)]
    [InlineData(WorkflowStage.Cancelled, false)]
    [InlineData(WorkflowStage.Void, false)]
    [InlineData(WorkflowStage.Closed, false)]
    public void IsActive_OnlyPrepCookExpo(WorkflowStage stage, bool expected)
    {
        // A5：二态模式不得出现 Prep/Cook/Expo 之外的用法；这里先锁「活跃工序 = 三态」
        Assert.Equal(expected, WorkflowStageRules.IsActive(stage));
    }

    [Theory]
    [InlineData(WorkflowStage.Prep, Stage.Prep)]
    [InlineData(WorkflowStage.Cook, Stage.Cook)]
    [InlineData(WorkflowStage.Expo, Stage.Expo)]
    public void TryGetStage_ActiveStagesMapOneToOne(WorkflowStage stage, Stage expected)
    {
        Assert.True(WorkflowStageRules.TryGetStage(stage, out var workStage));
        Assert.Equal(expected, workStage);
    }

    [Theory]
    [InlineData(WorkflowStage.Pending)]
    [InlineData(WorkflowStage.Done)]
    [InlineData(WorkflowStage.Cancelled)]
    [InlineData(WorkflowStage.Void)]
    [InlineData(WorkflowStage.Closed)]
    public void TryGetStage_NonActiveStages_ReturnsFalse(WorkflowStage stage)
    {
        Assert.False(WorkflowStageRules.TryGetStage(stage, out _), "设计 §2.1：Pending/Done/终态 → false");
    }

    [Fact]
    public void FromStage_MapsBackToWorkflowStage()
    {
        Assert.Equal(WorkflowStage.Prep, WorkflowStageRules.FromStage(Stage.Prep));
        Assert.Equal(WorkflowStage.Cook, WorkflowStageRules.FromStage(Stage.Cook));
        Assert.Equal(WorkflowStage.Expo, WorkflowStageRules.FromStage(Stage.Expo));
    }

    [Fact]
    public void ToUndoReceiptStage_DoneIsNotAStage_LastBusinessStageIsExpo()
    {
        // 契约 common.schema.json#/$defs/Stage 只有 Prep|Cook|Expo（无 Done）：
        // 撤销回执 UndoStage 对 Done 行发最后业务阶段 Expo
        Assert.Equal(Stage.Prep, WorkflowStageRules.ToUndoReceiptStage(WorkflowStage.Prep));
        Assert.Equal(Stage.Cook, WorkflowStageRules.ToUndoReceiptStage(WorkflowStage.Cook));
        Assert.Equal(Stage.Expo, WorkflowStageRules.ToUndoReceiptStage(WorkflowStage.Expo));
        Assert.Equal(Stage.Expo, WorkflowStageRules.ToUndoReceiptStage(WorkflowStage.Done));
    }

    [Fact]
    public void ToUndoReceiptStage_NeverLeavesContractStageEnum()
    {
        // 穷举全部主状态：返回值必须是 schema Stage 枚举内定义的三值之一（编译期类型已是 Stage，仍逐一锁死）
        foreach (var stage in Enum.GetValues<WorkflowStage>())
        {
            var receiptStage = WorkflowStageRules.ToUndoReceiptStage(stage);
            Assert.True(Enum.IsDefined(receiptStage), $"{stage} → {receiptStage} 不在 Stage 枚举内");
            Assert.Contains(receiptStage, Enum.GetValues<Stage>());
        }
    }

    [Fact]
    public void EnumNumericValues_AreFixedByContract()
    {
        // 设计 §2.1 号段写死（枚举存 TEXT，但号段本身仍不允许改）
        Assert.Equal(0, (int)WorkflowStage.Pending);
        Assert.Equal(1, (int)WorkflowStage.Prep);
        Assert.Equal(2, (int)WorkflowStage.Cook);
        Assert.Equal(3, (int)WorkflowStage.Expo);
        Assert.Equal(4, (int)WorkflowStage.Done);
        Assert.Equal(5, (int)WorkflowStage.Cancelled);
        Assert.Equal(6, (int)WorkflowStage.Void);
        Assert.Equal(7, (int)WorkflowStage.Closed);
        Assert.Equal(0, (int)StageStatus.Waiting);
        Assert.Equal(1, (int)StageStatus.Doing);
        Assert.Equal(2, (int)StageStatus.Completed);
        Assert.Equal(3, (int)StageStatus.Skipped);
        Assert.Equal(1, (int)Stage.Prep);
        Assert.Equal(2, (int)Stage.Cook);
        Assert.Equal(3, (int)Stage.Expo);
    }

    [Fact]
    public void NotifyState_SegmentsAreTenApartAndAppendOnly()
    {
        // 设计 §2.1.6：10 间隔、只增不改
        Assert.Equal(10, (int)NotifyState.Placed);
        Assert.Equal(20, (int)NotifyState.Fired);
        Assert.Equal(30, (int)NotifyState.Held);
        Assert.Equal(40, (int)NotifyState.Produced);
        Assert.Equal(50, (int)NotifyState.Cancelled);
        Assert.Equal(60, (int)NotifyState.Voided);
        Assert.Equal(70, (int)NotifyState.Closed);
        Assert.Equal(10, (int)VoidReasonCode.WrongDish);
        Assert.Equal(99, (int)VoidReasonCode.Other);
    }

    [Fact]
    public void OrderType_MatchesSchemaTruth()
    {
        // 设计 §7 待裁决 1：以 schema/common.schema.json 为准 DineIn/Takeaway/Pickup
        Assert.Equal(0, (int)OrderType.DineIn);
        Assert.Equal(1, (int)OrderType.Takeaway);
        Assert.Equal(2, (int)OrderType.Pickup);
    }

    [Theory]
    [InlineData(ErrorCode.Ok, "OK")]
    [InlineData(ErrorCode.DetailAlreadyCompleted, "DETAIL_ALREADY_COMPLETED")]
    [InlineData(ErrorCode.DetailCancelled, "DETAIL_CANCELLED")]
    [InlineData(ErrorCode.DetailClosed, "DETAIL_CLOSED")]
    [InlineData(ErrorCode.StageMismatch, "STAGE_MISMATCH")]
    [InlineData(ErrorCode.WorkflowDisabled, "WORKFLOW_DISABLED")]
    [InlineData(ErrorCode.UndoStateAdvanced, "UNDO_STATE_ADVANCED")]
    [InlineData(ErrorCode.UndoWindowExpired, "UNDO_WINDOW_EXPIRED")]
    [InlineData(ErrorCode.UndoAlreadyReverted, "UNDO_ALREADY_REVERTED")]
    [InlineData(ErrorCode.UndoConflict, "UNDO_CONFLICT")]
    [InlineData(ErrorCode.UndoDisabled, "UNDO_DISABLED")]
    [InlineData(ErrorCode.UndoNotOwnAction, "UNDO_NOT_OWN_ACTION")]
    public void ErrorCode_ToWireName_MatchesPrd08Table(ErrorCode code, string expected)
    {
        // 设计附录 A / PRD 08 §10.6：线上错误码是 UPPER_SNAKE，枚举名只是 C# 载体
        Assert.Equal(expected, code.ToWireName());
    }
}
