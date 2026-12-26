using System.Security.Cryptography;
using Kds.Infrastructure.Seed;
using Kds.Printing;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Templates;
using Xunit;

namespace Kds.Printing.Tests;

/// <summary>
/// Golden 图测试（设计 §3.7）：固定快照 + 锁定 SkiaSharp 版本（3.119.1）+ 仅随包 Noto 字体（跨机器确定性）
/// → 断言 1bpp 字节的 SHA-256（不比较「看起来一样」）。
/// <para>
/// 升级 SkiaSharp 版本（或改渲染算法/固定快照）时：设环境变量 <c>KDS_UPDATE_GOLDEN=1</c> 跑一次本类
/// 重新生成 <c>tests/Kds.Printing.Tests/Golden/*.1bpp</c> + <c>*.sha256</c>，并在 PR 说明差异。
/// </para>
/// </summary>
public sealed class GoldenTests
{
    private const string UpdateEnvVar = "KDS_UPDATE_GOLDEN";

    private static readonly BitmapRenderer Renderer = new(LayoutTestFixtures.Resolver);

    public static TheoryData<string> CaseNames
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var goldenCase in GoldenCases)
                data.Add(goldenCase.Name);
            return data;
        }
    }

    private static IReadOnlyList<GoldenCase> GoldenCases { get; } = BuildCases();

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Golden_1bppBytes_MatchRecordedByteFileAndSha256(string name)
    {
        var goldenCase = GoldenCases.Single(c => c.Name == name);
        var rendered = Render(goldenCase);

        var bytes = rendered.Bytes;
        var expectedHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

        var binPath = GoldenPath(name + ".1bpp");
        var shaPath = GoldenPath(name + ".sha256");

        if (string.Equals(Environment.GetEnvironmentVariable(UpdateEnvVar), "1", StringComparison.Ordinal))
        {
            File.WriteAllBytes(binPath, bytes);
            File.WriteAllText(shaPath, expectedHash + "\n");
        }

        Assert.True(File.Exists(binPath), $"缺少 Golden 文件 {binPath}（设 {UpdateEnvVar}=1 生成）。");
        Assert.True(File.Exists(shaPath), $"缺少 Golden 摘要 {shaPath}（设 {UpdateEnvVar}=1 生成）。");

        var recordedHash = File.ReadAllText(shaPath).Trim();
        Assert.Equal(expectedHash, recordedHash);

        var recordedBytes = File.ReadAllBytes(binPath);
        Assert.Equal(bytes, recordedBytes);
        Assert.Contains(bytes, b => b != 0); // 非空白页（至少有一个黑点）

        // 尺寸与页布局一致（rowBytes = WidthDots / 8，均 8 的倍数无需补位）
        Assert.Equal(rendered.Page.WidthDots, rendered.Bitmap.Width);
        Assert.Equal(rendered.Page.HeightDots, rendered.Bitmap.Height);
        Assert.Equal(rendered.Page.WidthDots / 8, rendered.Bitmap.RowBytes);
        Assert.Equal(rendered.Bitmap.RowBytes * rendered.Bitmap.Height, bytes.Length);
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Golden_RenderTwice_ByteIdentical(string name)
    {
        var goldenCase = GoldenCases.Single(c => c.Name == name);

        var first = Render(goldenCase).Bytes;
        var second = Render(goldenCase).Bytes;

        Assert.Equal(first, second);
    }

    [Fact]
    public void Golden_OrderSummary_CoversMultiBandGsv0()
    {
        var goldenCase = GoldenCases.Single(c => c.Name == "OrderSummary-Mm58");
        var rendered = Render(goldenCase);

        var stream = GsV0Encoder.Encode(rendered.Bitmap);

        // 固定快照（3 条明细含超长菜名 + 做法行）高度 > 256 行 → 至少两个 GS v 0 分带。
        Assert.True(rendered.Page.HeightDots > GsV0Encoder.MaxRowsPerBand, $"高度 {rendered.Page.HeightDots} 应 > 256。");
        var bandCount = (rendered.Page.HeightDots + GsV0Encoder.MaxRowsPerBand - 1) / GsV0Encoder.MaxRowsPerBand;
        Assert.True(bandCount >= 2);
        Assert.Equal(new byte[] { 0x1B, 0x64, 0x04 }, stream[^3..]);
        Assert.Equal(rendered.Bitmap.Data.Length + (bandCount * 8) + 3, stream.Length);
    }

    [Theory]
    [InlineData(58, 384)]
    [InlineData(76, 480)]
    [InlineData(80, 576)]
    public void Golden_PaperWidths_ProduceRowBytesWithoutPadding(int mm, int widthDots)
    {
        var paperWidth = "Mm" + mm;
        var goldenCase = GoldenCases.Single(c => c.Name == "ItemSlip-Mm58");
        var doc = BuildDocument(goldenCase, paperWidth);

        var page = LayoutTestFixtures.Engine.Layout(doc);
        var bitmap = Renderer.Render(page);

        Assert.Equal(widthDots, page.WidthDots);
        Assert.Equal(widthDots / 8, bitmap.RowBytes);
        Assert.Equal(bitmap.RowBytes * bitmap.Height, bitmap.Data.Length);
    }

    // ── 固定快照 + 文档构造 ─────────────────────────────────────────────────

    private sealed record GoldenCase(
        string Name,
        string TemplateKindName,
        TemplateKind Kind,
        IReadOnlyList<LayoutItem> Items,
        LayoutTotals Totals);

    private static IReadOnlyList<GoldenCase> BuildCases()
    {
        var item1 = new LayoutItem
        {
            DetailId = Guid.Parse("11111111-1111-1111-1111-111111111111"),
            LineNo = 1,
            DishName = LayoutTestFixtures.Localized(("zh-CN", "黑胡椒牛肉粒")),
            Taste = LayoutTestFixtures.Localized(("zh-CN", "加一点辣椒炒")),
            Qty = 1m,
            Unit = "份",
            TableNo = LayoutTestFixtures.Localized(("zh-CN", "思乐vip19")),
        };
        var item2 = new LayoutItem
        {
            DetailId = Guid.Parse("22222222-2222-2222-2222-222222222222"),
            LineNo = 2,
            DishName = LayoutTestFixtures.Localized(("zh-CN", "宫保鸡丁")),
            Taste = LayoutTestFixtures.Localized(("zh-CN", "少辣")),
            Qty = 2m,
            Unit = "份",
            TableNo = LayoutTestFixtures.Localized(("zh-CN", "思乐vip19")),
        };
        var item3 = new LayoutItem
        {
            DetailId = Guid.Parse("33333333-3333-3333-3333-333333333333"),
            LineNo = 3,
            DishName = LayoutTestFixtures.Localized(("zh-CN", "鲜麻青椒牛油锅底附毛肚鸭肠黄喉")),
            Qty = 1m,
            Unit = "份",
            TableNo = LayoutTestFixtures.Localized(("zh-CN", "思乐vip19")),
        };

        return
        [
            new("OrderSummary-Mm58", "OrderSummary", TemplateKind.OrderSummary, [item1, item2, item3], new LayoutTotals(ItemCount: 3, TotalQty: 4m)),
            new("ItemSummary-Mm58", "ItemSummary", TemplateKind.ItemSummary, [item1, item2, item3], new LayoutTotals(ItemCount: 1, TotalQty: 4m)),
            new("ItemSlip-Mm58", "ItemSlip", TemplateKind.ItemSlip, [item1], new LayoutTotals(ItemCount: 1, TotalQty: 1m)),
        ];
    }

    private static LayoutDocument BuildDocument(GoldenCase goldenCase, string paperWidth = "Mm58")
    {
        var seed = PrintTemplateSeeds.All.Single(s => s.TemplateKind == goldenCase.TemplateKindName);
        var tree = TemplateParser.Parse(seed.BodyJson, seed.TemplateKind, TemplateTestData.ZhCnKeys).Tree!;

        return new LayoutDocument
        {
            Template = tree,
            TemplateKind = goldenCase.Kind,
            TasteLayout = TemplateTasteLayout.OwnLine,
            LangMode = TemplateLangMode.Single,
            EffectivePrimaryLang = "zh-CN",
            SecondaryLang = null,
            DualLayout = TemplateDualLayout.SecondLine,
            // 固定用随包 Noto（不依赖本机 Windows 字体）→ 跨机器确定性。
            FontBindings = LayoutTestFixtures.BundledBindings,
            PaperWidth = paperWidth,
            RenderMode = PrintRenderMode.Image,
            StoreMainLang = "zh-CN",
            StoreDefaultLang = "zh-CN",
            LanguagePacks = LayoutTestFixtures.Packs,
            Meta = LayoutTestFixtures.Meta(),
            Items = goldenCase.Items,
            Totals = goldenCase.Totals,
        };
    }

    private static (LayoutPage Page, OneBppBitmap Bitmap, byte[] Bytes) Render(GoldenCase goldenCase)
    {
        var doc = BuildDocument(goldenCase);
        var page = LayoutTestFixtures.Engine.Layout(doc);
        var bitmap = Renderer.Render(page);
        return (page, bitmap, bitmap.Data);
    }

    private static string GoldenPath(string fileName) =>
        Path.Combine(LayoutTestFixtures.RepoRoot, "tests", "Kds.Printing.Tests", "Golden", fileName);
}
