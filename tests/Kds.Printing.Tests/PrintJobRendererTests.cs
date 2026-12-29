namespace Kds.Printing.Tests;

using System.Text;
using Kds.Printing.Layout;
using Kds.Printing.Queue;
using Kds.Printing.Rendering;
using Xunit;

/// <summary>
/// <see cref="PrintJobRenderer"/> 单测（快照 → 布局文档 → 字节流；设计 §3.1 / §7.3 / §8.1 备打提示）。
/// 覆盖：Image（GS v 0 分带 + ESC d 4）/ EscPos（ESC @ … ESC d 4 + GB18030）/ 备打页首提示（正+反）/ 确定性 / 内嵌语言包。
/// </summary>
public sealed class PrintJobRendererTests
{
    private static readonly Guid PrinterPrimary = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000001");
    private static readonly Guid PrinterFallback = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    private static readonly Encoding Gb18030 = CreateGb18030();

    private static Encoding CreateGb18030()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding("GB18030");
    }

    [Fact]
    public void Embedded_language_packs_cover_three_languages_and_banner_key()
    {
        var packs = PrintLanguagePacks.Embedded;
        Assert.Equal("** 备打：热菜打印机 **", packs.Resolve("print.banner.fallback", "zh-CN", "zh-CN", "zh-CN").Replace("{printer}", "热菜打印机"));
        Assert.Equal("** Fallback: {printer} **", packs.Resolve("print.banner.fallback", "en-US", "zh-CN", "zh-CN"));
        Assert.Equal("** 備打：{printer} **", packs.Resolve("print.banner.fallback", "zh-TW", "zh-CN", "zh-CN"));
        Assert.Equal("划菜单（热菜）", packs.Resolve("print.title.itemSlip", "zh-CN", "zh-CN", "zh-CN").Replace("{station}", "热菜"));
    }

    [Fact]
    public void Image_render_produces_gsv0_stream_with_feed_and_is_deterministic()
    {
        var draft = PrintRenderTestData.BuildItemSlipDraft(PrinterPrimary, renderMode: "Image");
        var renderer = PrintRenderTestData.CreateRenderer();

        var payload = renderer.Render(PrintRenderTestData.Input(draft));

        Assert.Equal(PrintPayload.ContentTypeRasterGsv0, payload.ContentType);
        Assert.Equal(384, payload.WidthDots);                 // 58mm = 384 dots
        Assert.True(payload.TotalRows > 0);
        Assert.Equal(PrintPayload.NetworkSuggestedChunkBytes, payload.SuggestedChunkBytes);
        Assert.Equal(GsV0Encoder.CommandPrefix, payload.Bytes[..4]);                 // GS v 0 头
        Assert.Equal(GsV0Encoder.Feed4Bytes, payload.Bytes[^3..]);                   // 末尾 ESC d 4
        Assert.Contains(payload.Bytes, b => b != 0);                                 // 非空白页

        // 确定性：同一快照两次渲染逐字节一致
        var again = renderer.Render(PrintRenderTestData.Input(draft));
        Assert.Equal(payload.Bytes, again.Bytes);
        Assert.Equal(payload.TotalRows, again.TotalRows);
    }

    [Fact]
    public void BuildDocument_maps_snapshot_meta_items_totals_and_seed_template()
    {
        var draft = PrintRenderTestData.BuildItemSlipDraft(PrinterPrimary, renderMode: "Image");
        var renderer = PrintRenderTestData.CreateRenderer();

        var document = renderer.BuildDocument(PrintRenderTestData.Input(draft));

        Assert.Equal(Templates.TemplateKind.ItemSlip, document.TemplateKind);
        Assert.Equal("zh-CN", document.EffectivePrimaryLang);
        Assert.Equal("Mm58", document.PaperWidth);
        Assert.Equal(PrintRenderMode.Image, document.RenderMode);
        var item = Assert.Single(document.Items);
        Assert.Equal("宫保鸡丁", item.DishName.ResolvePrimary("zh-CN", "zh-CN", "zh-CN"));
        Assert.Equal("少辣", item.Taste.ResolvePrimary("zh-CN", "zh-CN", "zh-CN"));
        Assert.Equal(1m, document.Totals.TotalQty);

        // 真实语言包：标题被解析为中文文案而不是 key 原文
        var rows = LayoutTestFixtures.RowTexts(LayoutTestFixtures.Engine.Layout(document));
        var flat = string.Join("\n", rows);
        Assert.Contains("划菜单（热菜）", flat);
        Assert.Contains("宫保鸡丁", flat);
        Assert.DoesNotContain("print.title.itemSlip", flat);
    }

    [Fact]
    public void Fallback_banner_is_injected_at_page_top_only_for_fallback_printer()
    {
        var draft = PrintRenderTestData.BuildItemSlipDraft(PrinterPrimary, renderMode: "Image");
        var renderer = PrintRenderTestData.CreateRenderer();

        // 反：正常打印（LastPrinterId 空）→ 无备打提示
        var normal = renderer.BuildDocument(PrintRenderTestData.Input(draft));
        var normalRows = LayoutTestFixtures.RowTexts(LayoutTestFixtures.Engine.Layout(normal));
        Assert.DoesNotContain(normalRows, r => r.Contains("备打", StringComparison.Ordinal));

        // 反：LastPrinterId == PrinterId（主打印机自己）→ 不算备打
        var samePrinter = renderer.BuildDocument(PrintRenderTestData.Input(draft, PrinterPrimary, "热菜打印机"));
        var sameRows = LayoutTestFixtures.RowTexts(LayoutTestFixtures.Engine.Layout(samePrinter));
        Assert.DoesNotContain(sameRows, r => r.Contains("备打", StringComparison.Ordinal));

        // 正：LastPrinterId != PrinterId → 页首第 1 行注入 print.banner.fallback（含备打打印机名）
        var fallback = renderer.BuildDocument(PrintRenderTestData.Input(draft, PrinterFallback, "备打打印机"));
        var fallbackRows = LayoutTestFixtures.RowTexts(LayoutTestFixtures.Engine.Layout(fallback));
        Assert.StartsWith("** 备打：备打打印机 **", fallbackRows[0]);
    }

    [Fact]
    public void Fallback_banner_appears_in_rendered_escpos_bytes()
    {
        var draft = PrintRenderTestData.BuildItemSlipDraft(
            PrinterPrimary,
            renderMode: "EscPos",
            bindingsJson: PrintRenderTestData.BuiltinBindingsJson);
        Assert.Equal("EscPos", draft.RenderMode);
        var renderer = PrintRenderTestData.CreateRenderer();

        var normal = renderer.Render(PrintRenderTestData.Input(draft));
        var fallback = renderer.Render(PrintRenderTestData.Input(draft, PrinterFallback, "备打打印机"));

        Assert.Equal(PrintPayload.ContentTypeEscPosStream, fallback.ContentType);
        var bannerBytes = Gb18030.GetBytes("** 备打：备打打印机 **");
        Assert.DoesNotContain(Encoding.Latin1.GetString(normal.Bytes), Encoding.Latin1.GetString(bannerBytes));
        Assert.Contains(Encoding.Latin1.GetString(bannerBytes), Encoding.Latin1.GetString(fallback.Bytes));
    }

    [Fact]
    public void EscPos_render_starts_with_init_uses_gb18030_and_ends_with_feed()
    {
        var draft = PrintRenderTestData.BuildItemSlipDraft(
            PrinterPrimary,
            renderMode: "EscPos",
            bindingsJson: PrintRenderTestData.BuiltinBindingsJson);
        var renderer = PrintRenderTestData.CreateRenderer();

        var payload = renderer.Render(PrintRenderTestData.Input(draft));

        Assert.Equal(PrintPayload.ContentTypeEscPosStream, payload.ContentType);
        Assert.Equal(384, payload.WidthDots);
        Assert.Equal(0, payload.TotalRows);
        Assert.Equal(EscPosRenderer.InitBytes, payload.Bytes[..2]);     // ESC @
        Assert.Equal(EscPosRenderer.FeedBytes, payload.Bytes[^3..]);    // ESC d 4

        var text = Gb18030.GetString(payload.Bytes);
        Assert.Contains("宫保鸡丁", text);
        Assert.Contains("划菜单（热菜）", text);
    }

    [Fact]
    public void Reprint_footer_is_injected_only_when_print_index_above_one()
    {
        var draft = PrintRenderTestData.BuildItemSlipDraft(PrinterPrimary, renderMode: "Image");
        var renderer = PrintRenderTestData.CreateRenderer();

        // 反：首打（PrintIndex=1）无补打标识
        var first = renderer.BuildDocument(PrintRenderTestData.Input(draft) with { PrintIndex = 1, Trigger = "OnStageComplete" });
        var firstRows = LayoutTestFixtures.RowTexts(LayoutTestFixtures.Engine.Layout(first));
        Assert.DoesNotContain(firstRows, r => r.Contains("补打", StringComparison.Ordinal));

        // 反：测试页（Trigger=Test, PrintIndex=1）不写补打标识（设计 §9.6 A3 末条）
        var test = renderer.BuildDocument(PrintRenderTestData.Input(draft) with { PrintIndex = 1, Trigger = "Test" });
        var testRows = LayoutTestFixtures.RowTexts(LayoutTestFixtures.Engine.Layout(test));
        Assert.DoesNotContain(testRows, r => r.Contains("补打", StringComparison.Ordinal));

        // 正：补打（PrintIndex=2）页脚注入 print.footer.reprint（第 2 次打印（补打））
        var reprint = renderer.BuildDocument(PrintRenderTestData.Input(draft) with { PrintIndex = 2, Trigger = "OnStageComplete" });
        var reprintRows = LayoutTestFixtures.RowTexts(LayoutTestFixtures.Engine.Layout(reprint));
        Assert.Contains(reprintRows, r => r.Contains("** 第 2 次打印（补打）**", StringComparison.Ordinal));
        Assert.Contains("补打", reprintRows[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Unknown_render_mode_or_broken_snapshot_throws()
    {
        var draft = PrintRenderTestData.BuildItemSlipDraft(PrinterPrimary, renderMode: "Image");
        var renderer = PrintRenderTestData.CreateRenderer();

        var badMode = PrintRenderTestData.Input(draft) with { RenderMode = "Pdf" };
        Assert.Throws<InvalidOperationException>(() => renderer.Render(badMode));

        var badSnapshot = PrintRenderTestData.Input(draft) with { ContentSnapshot = "not-json" };
        Assert.ThrowsAny<Exception>(() => renderer.BuildDocument(badSnapshot));
    }
}
