using Kds.Infrastructure.Seed;
using Kds.Printing.Templates;
using Xunit;

namespace Kds.Printing.Tests;

/// <summary>
/// 三类默认种子树（设计 §4.2，数据层卡已种）：Parser 必须能解析它们，且静态扫描出的变量清单
/// 与种子落库的 <c>Variables</c> 逐字节一致（扫描顺序 = 树深度优先顺序）。
/// </summary>
public sealed class TemplateSeedTreeTests
{
    public static TheoryData<string> SeedKinds => new(PrintTemplateSeeds.All.Select(s => s.TemplateKind));

    [Theory]
    [MemberData(nameof(SeedKinds))]
    public void SeedTree_ParsesAndScansSameVariablesJson(string templateKind)
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == templateKind);

        var result = TemplateParser.Parse(seed.BodyJson, seed.TemplateKind, TemplateTestData.ZhCnKeys);

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => e.Reason)));
        Assert.NotNull(result.Tree);
        Assert.Equal(1, result.Tree!.SchemaVersion);
        Assert.Equal(TemplateNodeType.Column, result.Tree.Root.Type);
        Assert.Equal(seed.Variables, result.VariablesJson);
    }

    [Theory]
    [MemberData(nameof(SeedKinds))]
    public void SeedTree_PassesFullSaveValidation(string templateKind)
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == templateKind);
        var context = new TemplateSaveContext
        {
            ZhCnLanguageKeys = TemplateTestData.ZhCnKeys,
            FontCatalog = new FakeFontCatalog(),
        };
        var request = new TemplateSaveRequest
        {
            TemplateKind = seed.TemplateKind,
            TasteLayout = PrintTemplateSeeds.TasteLayout,
            LangMode = PrintTemplateSeeds.LangModeDefault,
            PrimaryLang = null,
            SecondaryLang = null,
            DualLayout = PrintTemplateSeeds.DualLayoutDefault,
            FontBindingsJson = PrintTemplateSeeds.FontBindingsJsonDefault,
            BodyJson = seed.BodyJson,
            IsDefault = true,
        };

        var result = TemplateSaveValidator.Validate(request, context);

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => e.Reason)));
        Assert.NotNull(result.Tree);
        Assert.Equal(seed.Variables, result.VariablesJson);
    }

    [Fact]
    public void Seeds_AreExactlyThreeKinds()
    {
        Assert.Equal(
            ["OrderSummary", "ItemSummary", "ItemSlip"],
            PrintTemplateSeeds.All.Select(s => s.TemplateKind));
    }

    [Fact]
    public void SeedOrderSummary_TreeShape_MatchesDesignTicket1()
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == "OrderSummary");
        var tree = TemplateParser.Parse(seed.BodyJson, seed.TemplateKind, TemplateTestData.ZhCnKeys).Tree!;

        var children = tree.Root.Children;
        Assert.Equal(9, children.Count);
        Assert.Equal(TemplateNodeType.Text, children[0].Type);
        Assert.Equal("print.title.orderSummary", children[0].Key);
        Assert.Equal(1, children[0].Size);
        Assert.Equal(TemplateAlign.Center, children[0].Align);
        Assert.Equal(TemplateNodeType.TableHeader, children[4].Type);
        Assert.Equal([TemplateColumn.Dish, TemplateColumn.Unit, TemplateColumn.Qty], children[4].Columns);

        var repeat = children[5];
        Assert.Equal(TemplateNodeType.Repeat, repeat.Type);
        Assert.Equal(TemplateRepeatCollection.Items, repeat.Collection);
        Assert.Equal(2, repeat.Child!.Children.Count);
        Assert.Equal(TemplateNodeType.TableRow, repeat.Child.Children[0].Type);
        Assert.Equal(TemplateNodeType.TasteLine, repeat.Child.Children[1].Type);
        Assert.Equal(2, repeat.Child.Children[1].IndentCols);
        Assert.Equal("-", repeat.Child.Children[1].Prefix);
    }

    [Fact]
    public void SeedItemSummary_TreeShape_MatchesDesignTicket2()
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == "ItemSummary");
        var tree = TemplateParser.Parse(seed.BodyJson, seed.TemplateKind, TemplateTestData.ZhCnKeys).Tree!;

        var repeat = tree.Root.Children[4];
        Assert.Equal(TemplateNodeType.Repeat, repeat.Type);
        Assert.Equal(TemplateRepeatCollection.TableRows, repeat.Collection);
        var tableRow = repeat.Child!.Children[0];
        Assert.Equal(
            [TemplateColumn.Table, TemplateColumn.Taste, TemplateColumn.Unit, TemplateColumn.Qty],
            tableRow.Columns);
    }

    [Fact]
    public void SeedItemSlip_TreeShape_MatchesDesignTicket3()
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == "ItemSlip");
        var tree = TemplateParser.Parse(seed.BodyJson, seed.TemplateKind, TemplateTestData.ZhCnKeys).Tree!;

        var children = tree.Root.Children;
        Assert.Equal(10, children.Count);
        var tableBlock = children[5];
        Assert.Equal(TemplateNodeType.ItemNameBlock, tableBlock.Type);
        Assert.Equal(TemplateItemNameVariant.Table, tableBlock.Variant);
        Assert.Equal(3, tableBlock.Size);
        var dishBlock = children[6];
        Assert.Equal(TemplateItemNameVariant.DishWithTaste, dishBlock.Variant);
        Assert.Equal(6, dishBlock.Size);
        Assert.True(dishBlock.TasteInline);
        var combo = children[9];
        Assert.Equal(TemplateNodeType.Var, combo.Type);
        Assert.Equal("ComboLabel", combo.Name);
        Assert.Equal(TemplateAlign.Center, combo.Align);
    }
}
