using Kds.Core.Domain.Enums;
using Kds.Workflow.Display;
using Xunit;

namespace Kds.Workflow.Tests;

/// <summary>
/// 已完成视图与作业视图**同口径**（设计 §6.5：桌台/菜品两模式 + 已完成视图同口径）。
/// 要点：过滤认「行当前/完成时所在工序」(Stage)，不认主状态 —— <c>WorkflowStage.Done</c> 不是工序，
/// 拿它当 <c>Stage</c> 会把已完成行整片静默丢掉；分组与归集也不因数据来源不同而分叉。
/// </summary>
public sealed class DisplayAssemblerCompletedViewTests
{
    private static readonly Guid TableA = DisplayFixture.TableA;
    private static readonly Guid OrderA = DisplayFixture.OrderA;

    private static Guid Detail(int n) => DisplayFixture.Id(801 + n);

    private static DisplayRow[] CompletedRows() =>
    [
        DisplayFixture.Row(
            Detail(1), OrderA, TableA,
            stage: Stage.Cook,
            workflowStage: WorkflowStage.Done,
            name: "可乐",
            completedQty: 1m),
        DisplayFixture.Row(
            Detail(2), OrderA, TableA,
            stage: Stage.Cook,
            workflowStage: WorkflowStage.Done,
            name: "可乐",
            completedQty: 1m),
        // 半退行：退 1 份 + 完成 1 份，仍是一条明细（不得拆行/合并）
        DisplayFixture.Row(
            Detail(3), OrderA, TableA,
            stage: Stage.Cook,
            workflowStage: WorkflowStage.Cancelled,
            name: "雪碧",
            qty: 2m,
            cancelledQty: 1m,
            completedQty: 1m),
    ];

    [Fact]
    public void C1_CompletedRows_NotDropped_WhenStageVisible()
    {
        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(),
                DisplayViewMode.TableMode,
                CompletedRows(),
                kind: DisplayRowsetKind.Completed));

        Assert.Equal(3, result.Rows.Count);
        Assert.Equal(0, result.FilteredOutCount);
        Assert.Equal(DisplayRowsetKind.Completed, result.Kind);
    }

    [Fact]
    public void C2_CompletedView_SameCards_AsPendingView()
    {
        // 同一批行：仅主状态不同（Cook→Done），组装结果必须逐卡一致
        var pending = CompletedRows()
            .Select(static r => r with { Line = r.Line with { WorkflowStage = WorkflowStage.Cook } })
            .ToArray();

        var pendingResult = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, pending));
        var completedResult = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(),
                DisplayViewMode.DishMode,
                CompletedRows(),
                kind: DisplayRowsetKind.Completed));

        Assert.Equal(pendingResult.Cards.Count, completedResult.Cards.Count);
        Assert.Equal(
            pendingResult.Cards.Select(static c => c.Key),
            completedResult.Cards.Select(static c => c.Key));
        Assert.Equal(
            pendingResult.Cards.Select(static c => c.RowCount),
            completedResult.Cards.Select(static c => c.RowCount));
        Assert.Equal(DisplayRowsetKind.Pending, pendingResult.Kind);
    }

    [Fact]
    public void C3_CompletedRow_StageNotVisible_StillFiltered()
    {
        // 已完成行不豁免工序过滤：Expo 完成的菜不出现在 Cook 屏的已完成视图
        var rows = new[]
        {
            DisplayFixture.Row(
                Detail(1), OrderA, TableA,
                stage: Stage.Expo,
                workflowStage: WorkflowStage.Done,
                name: "可乐"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(),
                DisplayViewMode.TableMode,
                rows,
                kind: DisplayRowsetKind.Completed));

        Assert.Empty(result.Cards);
        Assert.Empty(result.Rows);
        Assert.Equal(1, result.FilteredOutCount);
    }

    [Fact]
    public void C4_CompletedView_TableGroupingUnchanged_ForSameOrderTableRel()
    {
        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(),
                DisplayViewMode.TableMode,
                CompletedRows(),
                kind: DisplayRowsetKind.Completed));

        // 一条 OrderTableRel = 一卡；半退行不拆行（D14）
        var card = Assert.Single(result.Cards);
        Assert.True(card.TableKey is { } key && key == new TableCardKey(OrderA, TableA));
        Assert.Equal(3, card.RowCount);
    }
}
