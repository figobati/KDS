using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Workflow.Display;
using Xunit;

namespace Kds.Workflow.Tests;

/// <summary>
/// 桌台模式组装顺序（设计 §6.2 DisplayProjection / §6.5）：过滤 → 分组 → MergeKey。
/// 分组键 = 业务键 <c>(OrderId, TableId)</c>（D10：一条 <c>OrderTableRel</c> = 一卡，**禁字符串分组**）。
/// </summary>
public sealed class DisplayAssemblerTableModeTests
{
    private static readonly Guid TableA = DisplayFixture.TableA;
    private static readonly Guid TableB = DisplayFixture.TableB;
    private static readonly Guid OrderA = DisplayFixture.OrderA;
    private static readonly Guid OrderB = DisplayFixture.OrderB;

    private static Guid Detail(int n) => DisplayFixture.Id(801 + n);

    [Fact]
    public void T1_OneOrderTableRel_OneCard()
    {
        // 一条 (OrderId, TableId) 关联 = 一卡；OrderA/TableA 两行、OrderB/TableA 一行 → 两卡
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "雪碧"),
            DisplayFixture.Row(Detail(3), OrderB, TableA, name: "可乐"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.TableMode, rows));

        Assert.Equal(2, result.Cards.Count);
        Assert.Equal(3, result.Rows.Count);
        Assert.Equal(0, result.FilteredOutCount);

        var first = result.Cards[0];
        Assert.Equal(DisplayCardKind.Table, first.Kind);
        Assert.True(
            first.TableKey is { } key && key == new TableCardKey(OrderA, TableA),
            "第一张卡必须是 (OrderA, TableA)");
        Assert.Equal(new[] { Detail(1), Detail(2) }, first.Rows.Select(static r => r.DetailId));
        Assert.Equal(2m, first.TotalQty);
        Assert.Null(first.Key);

        var second = result.Cards[1];
        Assert.True(second.TableKey is { } other && other == new TableCardKey(OrderB, TableA));
        Assert.Equal(1m, second.TotalQty);
    }

    [Fact]
    public void T2_LinkedTable_SplitsIntoOneCardPerTable()
    {
        // 联台：同一 OrderId 挂两张桌 → 天然两卡（每桌一卡）
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableB, name: "雪碧"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.TableMode, rows));

        Assert.Equal(2, result.Cards.Count);
        Assert.All(result.Cards, static card => Assert.Equal(1, card.RowCount));
        Assert.Contains(result.Cards, static c => c.TableKey == new TableCardKey(OrderA, TableA));
        Assert.Contains(result.Cards, static c => c.TableKey == new TableCardKey(OrderA, TableB));
    }

    [Fact]
    public void T3_SharedTable_SplitsIntoOneCardPerOrder()
    {
        // 拼桌：同一 TableId 挂两张单 → 两卡（不同订单退菜/结账各自独立）
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderB, TableA, name: "可乐"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.TableMode, rows));

        Assert.Equal(2, result.Cards.Count);
        Assert.Contains(result.Cards, static c => c.TableKey == new TableCardKey(OrderA, TableA));
        Assert.Contains(result.Cards, static c => c.TableKey == new TableCardKey(OrderB, TableA));
    }

    [Fact]
    public void T4_TableMode_DoesNotMerge_ButStillPrecomputesMergeKey()
    {
        // 桌台模式卡内逐条展示、不做合并（§3.0.4）；
        // 但每行的 MergeKey 仍按可见工序预计算（§3.0.3 一套数据两种分组：切菜品模式零请求）
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.TableMode, rows));

        var card = Assert.Single(result.Cards);
        Assert.Equal(2, card.RowCount);
        Assert.Equal(new[] { Detail(1), Detail(2) }, card.Rows.Select(static r => r.DetailId));

        var expected = MergeKeyBuilder.Build(rows[0].Merge, MergeRule.AllOn);
        foreach (var row in card.Rows)
        {
            Assert.True(row.TryGetCurrentKey(out var key), "每行必须有当前工序的归集键");
            Assert.Equal(expected, key);
            Assert.Equal(1, row.MergeKeys.Count);
        }
    }

    [Fact]
    public void T5_FilterBeforeGroup_NoEmptyCardForFullyFilteredRel()
    {
        // 过滤先于分组：整卡的行都被过滤 → 该卡不存在（不是"空卡"）
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderB, TableB, name: "雪碧", matchedStations: [DisplayFixture.StationB]),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.TableMode, rows));

        var card = Assert.Single(result.Cards);
        Assert.True(card.TableKey is { } key && key == new TableCardKey(OrderA, TableA));
        Assert.Equal(1, result.FilteredOutCount);
        Assert.Single(result.Rows);
    }

    [Fact]
    public void T6_TableScopeFilteredBeforeGrouping_CardHoldsOnlyVisibleRows()
    {
        // 桌台范围（v7.9）在行级过滤、分组之前 → 卡内只剩范围内行，计数为本屏口径
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableB, name: "雪碧"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(tableIds: [TableA]),
                DisplayViewMode.TableMode,
                rows));

        var card = Assert.Single(result.Cards);
        Assert.Equal(1, card.RowCount);
        Assert.Equal(1m, card.TotalQty);
        Assert.Equal(1, result.FilteredOutCount);
    }

    [Fact]
    public void T7_CardTotals_ExcludeCancelledQty_AndUseScreenScope()
    {
        // 卡上计数用屏口径（可见行）：退菜份数不计入待出
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, qty: 3m, cancelledQty: 1m),
            DisplayFixture.Row(Detail(2), OrderA, TableA, qty: 2m, completedQty: 1m),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.TableMode, rows));

        var card = Assert.Single(result.Cards);
        Assert.Equal(5m, card.TotalQty);
        Assert.Equal(3m, card.TotalRemainingQty);
    }
}
