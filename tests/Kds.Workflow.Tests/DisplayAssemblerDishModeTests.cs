using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Workflow.Display;
using Xunit;

namespace Kds.Workflow.Tests;

/// <summary>
/// 菜品模式组装顺序（设计 §6.2 / §6.5）：过滤 → 按品项名分组（D9/D13）→ 每工序 MergeKey。
/// 卡片键 = <see cref="MergeKey"/>；「拆成单份」形态下退化为 <c>DETAIL:{DetailId}</c>。
/// </summary>
public sealed class DisplayAssemblerDishModeTests
{
    private static readonly Guid TableA = DisplayFixture.TableA;
    private static readonly Guid TableB = DisplayFixture.TableB;
    private static readonly Guid OrderA = DisplayFixture.OrderA;
    private static readonly Guid OrderB = DisplayFixture.OrderB;

    private static Guid Detail(int n) => DisplayFixture.Id(801 + n);

    [Fact]
    public void D1_SameNameAndSpec_MergedIntoOneCard_WithCoreMergeKey()
    {
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, rows));

        var card = Assert.Single(result.Cards);
        Assert.Equal(DisplayCardKind.Dish, card.Kind);
        Assert.Equal(Stage.Cook, card.Stage);
        Assert.Equal("可乐", card.DishName);
        Assert.Equal(2, card.RowCount);
        Assert.Equal(2m, card.TotalQty);

        // 键必须是 Core 的 MergeKeyBuilder 结果（不另立算法）；同卡的键恒等
        var expected = MergeKeyBuilder.Build(rows[0].Merge, MergeRule.AllOn);
        Assert.Equal(expected, card.Key!.Value);
        Assert.All(card.Rows, r => Assert.Equal(expected, r.CurrentKey));
    }

    [Fact]
    public void D2_DifferentFlavor_OneCard_WhenDiffFlavorOn()
    {
        // Merge_DiffFlavor = 1（默认全开）= 口味不同也合并 → 同键同卡
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐", taste: "少辣"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐", taste: "正常"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, rows));

        var card = Assert.Single(result.Cards);
        Assert.Equal(2, card.RowCount);
        Assert.Equal("可乐", card.DishName);
    }

    [Fact]
    public void D3_DifferentFlavor_TwoCards_WhenDiffFlavorOff()
    {
        // Merge_DiffFlavor = 0 = 口味参与归集 → 一个口味一张卡
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐", taste: "少辣"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐", taste: "正常"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(),
                DisplayViewMode.DishMode,
                rows,
                baseRule: DisplayFixture.Rule(diffFlavor: false)));

        Assert.Equal(2, result.Cards.Count);
        Assert.All(result.Cards, static c => Assert.Equal("可乐", c.DishName));
        Assert.NotEqual(result.Cards[0].Key, result.Cards[1].Key);
    }

    [Fact]
    public void D4_StageOverride_AppliesToItsStageOnly()
    {
        // MergeRuleByStageJson：Cook 打开超时参与归集 → 超时行与非超时行分开；
        // 未覆盖（屏级忽略超时）时合并成一张卡
        var overrides = MergeRuleByStage.Parse("{ \"Cook\": { \"Merge_Timeout\": false } }");
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐", isTimeoutNow: true),
        };

        var split = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(),
                DisplayViewMode.DishMode,
                rows,
                stageOverrides: overrides));

        Assert.Equal(2, split.Cards.Count);

        var merged = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, rows));

        Assert.Single(merged.Cards);
    }

    [Fact]
    public void D5_SinglePortion_OneDetailPerCard_ButKeepsDishName()
    {
        // 请求级「拆成单份」（屏端开关）权威：每行一卡，键 = DETAIL:{DetailId}，卡上仍带品项名
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(),
                DisplayViewMode.DishMode,
                rows,
                singlePortion: true));

        Assert.Equal(2, result.Cards.Count);
        Assert.Equal(MergeKey.DetailUnique(Detail(1)), result.Cards[0].Key!.Value);
        Assert.Equal(MergeKey.DetailUnique(Detail(2)), result.Cards[1].Key!.Value);
        Assert.All(result.Cards, static c => Assert.Equal("可乐", c.DishName));
        Assert.All(result.Cards, static c => Assert.True(c.Key is { IsDetailUnique: true }));
    }

    [Fact]
    public void D6_ByWeight_AlwaysDetailUnique()
    {
        // 称重菜恒不合并（D3 硬前置），即使没开「拆成单份」
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "土豆", saleMode: SaleMode.ByWeight),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "土豆", saleMode: SaleMode.ByWeight),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, rows));

        Assert.Equal(2, result.Cards.Count);
        Assert.All(result.Cards, static c => Assert.True(c.Key is { IsDetailUnique: true }));
    }

    [Fact]
    public void D7_CrossOrder_Merged_WhenDiffOrderOn()
    {
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderB, TableB, name: "可乐"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, rows));

        var card = Assert.Single(result.Cards);
        Assert.Equal(2, card.RowCount);

        var split = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(),
                DisplayViewMode.DishMode,
                rows,
                baseRule: DisplayFixture.Rule(diffOrder: false)));

        Assert.Equal(2, split.Cards.Count);
    }

    [Fact]
    public void D8_DifferentNames_TwoCards()
    {
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "雪碧"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, rows));

        Assert.Equal(2, result.Cards.Count);
        Assert.Equal(new[] { "可乐", "雪碧" }, result.Cards.Select(static c => c.DishName));
    }

    [Fact]
    public void D9_SameNameDifferentSpec_TwoCards()
    {
        // 规格恒参与归集（D3 硬边界），不靠 7 项开关
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐", spec: "大杯"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: "可乐", spec: "小杯"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, rows));

        Assert.Equal(2, result.Cards.Count);
    }

    [Fact]
    public void D10_CompositeScreen_CardsOnlyOnRowCurrentStage_ButKeysPerVisibleStage()
    {
        // 多工序综合屏：卡片只落在行的**当前**工序（不能把 Cook 行塞进 Prep 卡）；
        // 但每行的归集键按全部可见工序预计算（§3.3 每工序一份键）
        var screen = DisplayFixture.Screen(
            TerminalType.Composite,
            DisplayFixture.Stages(Stage.Prep, Stage.Cook, Stage.Expo),
            stationIds: [DisplayFixture.StationA]);

        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, stage: Stage.Cook, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableA, stage: Stage.Expo, name: "可乐"),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(screen, DisplayViewMode.DishMode, rows));

        Assert.Equal(2, result.Cards.Count);
        Assert.Equal(new[] { Stage.Cook, Stage.Expo }, result.Cards.Select(static c => c.Stage!.Value));
        Assert.All(result.Rows, static r => Assert.Equal(3, r.MergeKeys.Count));
        Assert.All(result.Cards, static c => Assert.Equal(1, c.RowCount));
    }

    [Fact]
    public void D11_FilterBeforeGrouping_CardCountIsScreenScope()
    {
        // 过滤先于分组：不可见行不参与成卡，也不参与计数
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: "可乐"),
            DisplayFixture.Row(Detail(2), OrderA, TableB, name: "可乐"),
            DisplayFixture.Row(Detail(3), OrderB, TableA, name: "可乐", matchedStations: [DisplayFixture.StationB]),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(tableIds: [TableA]),
                DisplayViewMode.DishMode,
                rows));

        var card = Assert.Single(result.Cards);
        Assert.Equal(1, card.RowCount);
        Assert.Equal(1m, card.TotalQty);
        Assert.Equal(2, result.FilteredOutCount);
    }
}
