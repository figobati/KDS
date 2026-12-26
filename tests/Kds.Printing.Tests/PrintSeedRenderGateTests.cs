namespace Kds.Printing.Tests;

using Kds.Infrastructure.Seed;
using Kds.Printing;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Templates;
using Xunit;

/// <summary>
/// G1 构建门禁「打印模板渲染自检」（设计 <c>docs/Design/print-subsystem.md</c> §12 / PRD 09 §11.7.6 / PRD 13 §15）：
/// 3 种子模板 × 58/76/80mm × 单/双语（<c>SecondLine</c> / <c>Parenthesis</c>）× 随包默认字体（Noto SC/TC/Latin，
/// 不依赖本机 Windows 字体 → 跨机器确定性），实跑 <see cref="LayoutEngine"/> + <see cref="BitmapRenderer"/>：
/// **0 异常、0 告警、非空白页、页宽 = 384/480/576 dots**。任何一项失败即阻断构建。
/// </summary>
public sealed class PrintSeedRenderGateTests
{
    private static readonly BitmapRenderer Renderer = new(LayoutTestFixtures.Resolver);

    public static TheoryData<string, string, string> GateCases { get; } = BuildCases();

    private static TheoryData<string, string, string> BuildCases()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var seed in PrintTemplateSeeds.All)
        {
            foreach (var paper in new[] { "Mm58", "Mm76", "Mm80" })
            {
                foreach (var langCase in new[] { "Single", "DualSecondLine", "DualParenthesis" })
                    data.Add(seed.TemplateKind, paper, langCase);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(GateCases))]
    public void SeedTemplate_RendersWithoutErrorOrWarning(string templateKind, string paperWidth, string langCase)
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == templateKind);
        var parsed = TemplateParser.Parse(seed.BodyJson, seed.TemplateKind, TemplateTestData.ZhCnKeys);
        Assert.True(parsed.IsValid, string.Join("; ", parsed.Errors.Select(e => e.Reason)));

        var kind = Enum.Parse<TemplateKind>(templateKind);
        var dual = !string.Equals(langCase, "Single", StringComparison.Ordinal);
        var items = SampleItems(kind);
        var totals = kind == TemplateKind.ItemSummary
            ? new LayoutTotals(ItemCount: 1, TotalQty: items.Sum(i => i.Qty))
            : new LayoutTotals(ItemCount: items.Count, TotalQty: items.Sum(i => i.Qty));

        var document = new LayoutDocument
        {
            Template = parsed.Tree!,
            TemplateKind = kind,
            TasteLayout = Enum.Parse<TemplateTasteLayout>(PrintTemplateSeeds.TasteLayout),
            LangMode = dual ? TemplateLangMode.Dual : TemplateLangMode.Single,
            EffectivePrimaryLang = "zh-CN",
            SecondaryLang = dual ? "en-US" : null,
            DualLayout = string.Equals(langCase, "DualParenthesis", StringComparison.Ordinal)
                ? TemplateDualLayout.Parenthesis
                : TemplateDualLayout.SecondLine,
            FontBindings = LayoutTestFixtures.BundledBindings,
            PaperWidth = paperWidth,
            RenderMode = PrintRenderMode.Image,
            StoreMainLang = "zh-CN",
            StoreDefaultLang = "zh-CN",
            LanguagePacks = LayoutTestFixtures.Packs,
            Meta = LayoutTestFixtures.Meta(withEnglish: dual),
            Items = items,
            Totals = totals,
        };

        var page = LayoutTestFixtures.Engine.Layout(document);

        Assert.Empty(page.Warnings);
        Assert.NotEmpty(page.Rows);
        var expectedWidth = paperWidth switch
        {
            "Mm58" => 384,
            "Mm76" => 480,
            _ => 576,
        };
        Assert.Equal(expectedWidth, page.WidthDots);
        Assert.True(page.HeightDots > 0, "页高必须 > 0（空页不通过门禁）。");

        var bitmap = Renderer.Render(page);

        Assert.Equal(page.WidthDots, bitmap.Width);
        Assert.Equal(page.HeightDots, bitmap.Height);
        Assert.Equal(expectedWidth / 8, bitmap.RowBytes);
        Assert.Equal(bitmap.RowBytes * bitmap.Height, bitmap.Data.Length);
        Assert.Contains(bitmap.Data, b => b != 0); // 非空白页：至少有一个黑点
    }

    /// <summary>门禁用固定样例（与 Golden 同形）：长菜名触发 A 规则折行 + 做法 + 双语值齐全（不触发 SecondaryMissing）。</summary>
    private static IReadOnlyList<LayoutItem> SampleItems(TemplateKind kind)
    {
        var dish1 = LayoutTestFixtures.Localized(
            ("zh-CN", "黑胡椒牛肉粒"),
            ("en-US", "Black Pepper Beef"));
        var dish2 = LayoutTestFixtures.Localized(
            ("zh-CN", "宫保鸡丁"),
            ("en-US", "Kung Pao Chicken"));
        var dish3 = LayoutTestFixtures.Localized(
            ("zh-CN", "鲜麻青椒牛油锅底附毛肚鸭肠黄喉"),
            ("en-US", "Spicy Green Pepper Beef Tallow Hot Pot with Tripe"));
        var taste1 = LayoutTestFixtures.Localized(
            ("zh-CN", "加一点辣椒炒"),
            ("en-US", "A bit chili"));
        var table = LayoutTestFixtures.Localized(
            ("zh-CN", "思乐vip19"),
            ("en-US", "SiLe VIP19"));

        var items = new[]
        {
            new LayoutItem
            {
                DetailId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
                LineNo = 1,
                DishName = dish1,
                Taste = taste1,
                Qty = 1m,
                Unit = "份",
                TableNo = table,
            },
            new LayoutItem
            {
                DetailId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
                LineNo = 2,
                DishName = dish2,
                Taste = LayoutTestFixtures.Localized(("zh-CN", "少辣"), ("en-US", "Less spicy")),
                Qty = 2m,
                Unit = "份",
                TableNo = table,
            },
            new LayoutItem
            {
                DetailId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
                LineNo = 3,
                DishName = dish3,
                Qty = 1m,
                Unit = "份",
                TableNo = table,
            },
        };

        return kind == TemplateKind.ItemSlip ? [items[0]] : items;
    }
}
