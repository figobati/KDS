using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Workflow.Display;
using Xunit;

namespace Kds.Workflow.Tests;

/// <summary>
/// 组装顺序不可交换（设计 §6.5：过滤 → 分组 → MergeKey）。三条锁死点：
/// <list type="number">
/// <item>过滤先于分组：整卡/整桶被过滤 → 不产生空卡；卡内行数 = 该组可见行数；</item>
/// <item>过滤先于 MergeKey：不可见行不参与归集键，也不出现在任何卡里；</item>
/// <item>分组先于 MergeKey：键只对分组后的存活行计算，同卡键恒等、不同卡键不同。</item>
/// </list>
/// </summary>
public sealed class DisplayAssemblerOrderingTests
{
    private static readonly Guid TableA = DisplayFixture.TableA;
    private static readonly Guid TableB = DisplayFixture.TableB;
    private static readonly Guid OrderA = DisplayFixture.OrderA;
    private static readonly Guid OrderB = DisplayFixture.OrderB;

    private static Guid Detail(int n) => DisplayFixture.Id(801 + n);

    private static DisplayRow[] MixedRows() =>
    [
        // OrderA/TableA：可见 2 行（Cook + 命中 StationA）
        DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
        DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐"),
        // OrderA/TableB：全不可见（桌台不在本屏范围）
        DisplayFixture.Row(Detail(3), OrderA, TableB, name: "可乐"),
        // OrderB/TableA：全不可见（工序不同）
        DisplayFixture.Row(Detail(4), OrderB, TableA, stage: Stage.Expo, name: "雪碧"),
        // OrderB/TableB：全不可见（档口未命中）
        DisplayFixture.Row(Detail(5), OrderB, TableB, name: "雪碧", matchedStations: [DisplayFixture.StationB]),
    ];

    [Fact]
    public void O1_FilterDecisionsComeFromCoreRowVisibility()
    {
        var screen = DisplayFixture.CookScreen(tableIds: [TableA]);
        var rows = MixedRows();

        var result = DisplayAssembler.Assemble(DisplayFixture.Request(screen, DisplayViewMode.TableMode, rows));

        var visibleFromCore = rows
            .Where(r => RowVisibility.IsVisible(screen, r.VisibilityInput))
            .Select(static r => r.DetailId)
            .ToArray();

        Assert.Equal(visibleFromCore, result.Rows.Select(static r => r.DetailId));
        Assert.Equal(rows.Length - visibleFromCore.Length, result.FilteredOutCount);
    }

    [Fact]
    public void O2_FilterBeforeGroup_NoEmptyCards_AndCountsAreVisibleOnly()
    {
        var screen = DisplayFixture.CookScreen(tableIds: [TableA]);
        var rows = MixedRows();

        var result = DisplayAssembler.Assemble(DisplayFixture.Request(screen, DisplayViewMode.TableMode, rows));

        // 只应剩 OrderA/TableA 一张卡（其余组合被整组过滤掉 → 不产生空卡）
        var card = Assert.Single(result.Cards);
        Assert.True(card.TableKey is { } key && key == new TableCardKey(OrderA, TableA));
        Assert.Equal(2, card.RowCount);
        Assert.Equal(2m, card.TotalQty);
        Assert.DoesNotContain(result.Cards, static c => c.RowCount == 0);
    }

    [Fact]
    public void O3_FilterBeforeMergeKey_NoKeyOfFilteredRowAppears()
    {
        // 同名三行，只有两行可见（第三行桌台超范围）：键必须只来自存活行
        var screen = DisplayFixture.CookScreen(tableIds: [TableA]);
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(3), OrderA, TableB, name: "可乐"),
        };

        var result = DisplayAssembler.Assemble(DisplayFixture.Request(screen, DisplayViewMode.DishMode, rows));

        var card = Assert.Single(result.Cards);
        Assert.Equal(2, card.RowCount);
        Assert.DoesNotContain(card.Rows, static r => r.DetailId == Detail(3));
        Assert.All(
            result.Rows,
            r => Assert.NotEqual(MergeKey.DetailUnique(Detail(3)), r.CurrentKey));
    }

    [Fact]
    public void O4_GroupBeforeMergeKey_SameCardSameKey_DifferentCardDifferentKey()
    {
        // 口味参与归集（Merge_DiffFlavor=0）→ 少辣 2 行一卡、正常 1 行一卡
        var screen = DisplayFixture.CookScreen();
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐", taste: "少辣"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐", taste: "少辣"),
            DisplayFixture.Row(Detail(3), OrderA, TableA, name: "可乐", taste: "正常"),
        };
        var rule = DisplayFixture.Rule(diffFlavor: false);

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(screen, DisplayViewMode.DishMode, rows, baseRule: rule));

        Assert.Equal(2, result.Cards.Count);
        foreach (var card in result.Cards)
        {
            var first = card.Rows[0].CurrentKey;
            Assert.Equal(first, card.Key!.Value);
            Assert.All(card.Rows, r => Assert.Equal(first, r.CurrentKey));
        }

        Assert.NotEqual(result.Cards[0].Key, result.Cards[1].Key);
        // 键就是 Core 的打键结果（逐行算、按卡分组）
        Assert.Equal(
            MergeKeyBuilder.Build(rows[0].Merge, rule),
            result.Cards[0].Key!.Value);
    }

    [Fact]
    public void O5_CardsPartitionRows_NoDuplicationNoLoss()
    {
        var screen = DisplayFixture.CookScreen();
        var rows = MixedRows();

        foreach (var view in new[] { DisplayViewMode.TableMode, DisplayViewMode.DishMode })
        {
            var result = DisplayAssembler.Assemble(DisplayFixture.Request(screen, view, rows));

            Assert.Equal(result.Rows.Count, result.Cards.Sum(static c => c.RowCount));
            Assert.Equal(
                result.Rows.Select(static r => r.DetailId).OrderBy(static id => id),
                result.Cards.SelectMany(static c => c.Rows).Select(static r => r.DetailId).OrderBy(static id => id));
        }
    }

    [Fact]
    public void O6_AssemblyIsPure_SameInputSameOutput()
    {
        var screen = DisplayFixture.CookScreen();
        var rows = MixedRows();
        var request = DisplayFixture.Request(screen, DisplayViewMode.DishMode, rows);

        var first = DisplayAssembler.Assemble(request);
        var second = DisplayAssembler.Assemble(request);

        Assert.Equal(first.Cards.Count, second.Cards.Count);
        Assert.Equal(
            first.Cards.Select(static c => c.Key),
            second.Cards.Select(static c => c.Key));
        Assert.Equal(
            first.Cards.Select(static c => c.RowCount),
            second.Cards.Select(static c => c.RowCount));
    }

    [Fact]
    public void O7_VisibilityUsesStageNotWorkflowStage()
    {
        // 工序维度只看 Stage（Done/Cancelled 不是工序）；这一条是已完成视图口径的基础
        var screen = DisplayFixture.CookScreen();
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, stage: Stage.Cook, workflowStage: WorkflowStage.Done),
            DisplayFixture.Row(Detail(2), OrderA, TableA, stage: Stage.Cook, workflowStage: WorkflowStage.Void),
        };

        var result = DisplayAssembler.Assemble(DisplayFixture.Request(screen, DisplayViewMode.TableMode, rows));

        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(0, result.FilteredOutCount);
    }
}
