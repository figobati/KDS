using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Templates;
using Xunit;

namespace Kds.Printing.Tests;

/// <summary>
/// 双输出模式裁决测试（设计 §7.2）：<c>RenderMode</c>（生效值）+ <c>RenderModeSource</c>；
/// 5 种强制路径（ForcedByFont / ForcedByLang(双语) / ForcedByLang(非 zh-CN) / ForcedByGraphics / ForcedByEncoding）
/// 各有正 + 反用例，并覆盖判定优先级与默认模板（<c>{}</c> → SimHei）一律 ForcedByFont。
/// </summary>
public sealed class RenderModeDeciderTests
{
    private static RenderModeRequest EscPosRequest(
        IReadOnlyDictionary<string, string>? bindings = null,
        TemplateLangMode langMode = TemplateLangMode.Single,
        string primaryLang = "zh-CN",
        string? secondaryLang = null,
        bool hasGraphics = false,
        params string[] texts)
    {
        return new RenderModeRequest
        {
            PrinterRenderMode = PrintRenderMode.EscPos,
            LangMode = langMode,
            EffectivePrimaryLang = primaryLang,
            SecondaryLang = secondaryLang,
            FontBindings = bindings ?? BuiltinBindings,
            HasGraphicsNode = hasGraphics,
            SnapshotTexts = texts,
        };
    }

    private static IReadOnlyDictionary<string, string> BuiltinBindings { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["*"] = FontCatalog.Builtin,
        };

    private static IReadOnlyDictionary<string, string> Bindings(params (string Lang, string Font)[] pairs)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (lang, font) in pairs)
            dict[lang] = font;
        return dict;
    }

    // ── 打印机配置为 Image ──────────────────────────────────────────────────

    [Fact]
    public void PrinterImage_AlwaysImage_WithSourcePrinter()
    {
        var request = EscPosRequest() with { PrinterRenderMode = PrintRenderMode.Image };

        var decision = RenderModeDecider.Decide(request);

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.Printer, decision.Source);
        Assert.Equal("Image", decision.RenderModeName);
        Assert.Equal("Printer", decision.SourceName);
    }

    // ── 全部条件满足 → 保持 EscPos ──────────────────────────────────────────

    [Fact]
    public void EscPos_BuiltinSingleZhCn_NoGraphics_Encodable_StaysEscPos()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(texts: ["黑胡椒牛肉粒", "份", "1"]));

        Assert.Equal(PrintRenderMode.EscPos, decision.RenderMode);
        Assert.Equal(RenderModeSource.Printer, decision.Source);
        Assert.Equal("EscPos", decision.RenderModeName);
    }

    [Fact]
    public void EscPos_WildcardBuiltin_StaysEscPos()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(bindings: Bindings(("*", FontCatalog.Builtin))));

        Assert.Equal(new RenderModeDecision(PrintRenderMode.EscPos, RenderModeSource.Printer), decision);
    }

    [Fact]
    public void EscPos_ExplicitZhCnBuiltin_OverridesWildcard_StaysEscPos()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(bindings: Bindings(
            ("zh-CN", FontCatalog.Builtin),
            ("*", FontCatalog.SimHei))));

        Assert.Equal(PrintRenderMode.EscPos, decision.RenderMode);
        Assert.Equal(RenderModeSource.Printer, decision.Source);
    }

    // ── ForcedByFont ────────────────────────────────────────────────────────

    [Fact]
    public void ForcedByFont_DefaultEmptyBindings_ResolvesSimHei_ForcesImage()
    {
        // 默认模板 FontBindingsJson={} 走 DefaultForLang(zh-CN)=SimHei → 一律 ForcedByFont。
        var decision = RenderModeDecider.Decide(EscPosRequest(bindings: new Dictionary<string, string>(0)));

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByFont, decision.Source);
    }

    [Theory]
    [InlineData("SimSun")]
    [InlineData("SimHei")]
    [InlineData("MicrosoftYaHei")]
    [InlineData("LiSu")]
    [InlineData("KaiTi")]
    [InlineData("Arial")]
    [InlineData("TimesNewRoman")]
    [InlineData("NotoSansSC")]
    [InlineData("NotoSansTC")]
    [InlineData("NotoSansLatin")]
    public void ForcedByFont_AnyNonBuiltinFont_ForcesImage(string fontId)
    {
        // 字体验收写死：非 Builtin 字体（宋体/黑体/雅黑/隶书/楷体/Arial/Times/Noto）一律强制 Image。
        var decision = RenderModeDecider.Decide(EscPosRequest(bindings: Bindings(("zh-CN", fontId))));

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByFont, decision.Source);
    }

    [Fact]
    public void ForcedByFont_OnlyUnrenderedLanguageNonBuiltin_DoesNotForce()
    {
        // Single + zh-CN：en-US 不参与渲染，其 Arial 绑定不触发 ForcedByFont。
        var decision = RenderModeDecider.Decide(EscPosRequest(bindings: Bindings(
            ("zh-CN", FontCatalog.Builtin),
            ("en-US", FontCatalog.Arial))));

        Assert.Equal(PrintRenderMode.EscPos, decision.RenderMode);
        Assert.Equal(RenderModeSource.Printer, decision.Source);
    }

    [Fact]
    public void ForcedByFont_DualSecondaryNonBuiltin_ForcesByFont_BeforeByLang()
    {
        // Dual 时副语言也会被渲染 → 副语言绑定 Arial 命中 ForcedByFont（字体判定优先于双语判定）。
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("zh-CN", FontCatalog.Builtin), ("en-US", FontCatalog.Arial)),
            langMode: TemplateLangMode.Dual,
            secondaryLang: "en-US"));

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByFont, decision.Source);
    }

    [Fact]
    public void ForcedByFont_UnknownFontId_IsTreatedAsNonBuiltin()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(bindings: Bindings(("zh-CN", "NoSuchFont"))));

        Assert.Equal(RenderModeSource.ForcedByFont, decision.Source);
    }

    // ── ForcedByLang（Dual）─────────────────────────────────────────────────

    [Fact]
    public void ForcedByLang_Dual_AllBuiltin_ForcesImage()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("zh-CN", FontCatalog.Builtin), ("en-US", FontCatalog.Builtin)),
            langMode: TemplateLangMode.Dual,
            secondaryLang: "en-US"));

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByLang, decision.Source);
    }

    [Fact]
    public void ForcedByLang_Dual_SecondaryMissing_StillForcesImage()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("zh-CN", FontCatalog.Builtin)),
            langMode: TemplateLangMode.Dual,
            secondaryLang: null));

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByLang, decision.Source);
    }

    [Fact]
    public void ForcedByLang_SingleSameBindings_StaysEscPos()
    {
        // 反例：仅 LangMode 不同（Single）→ 不强制。
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("zh-CN", FontCatalog.Builtin), ("en-US", FontCatalog.Builtin)),
            langMode: TemplateLangMode.Single));

        Assert.Equal(PrintRenderMode.EscPos, decision.RenderMode);
    }

    // ── ForcedByLang（主语言 != zh-CN）──────────────────────────────────────

    [Fact]
    public void ForcedByLang_NonZhCnPrimary_WithBuiltinBinding_ForcesImage()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("en-US", FontCatalog.Builtin)),
            primaryLang: "en-US"));

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByLang, decision.Source);
    }

    [Fact]
    public void ForcedByLang_ZhTwPrimary_WithBuiltinBinding_ForcesImage()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("zh-TW", FontCatalog.Builtin)),
            primaryLang: "zh-TW"));

        Assert.Equal(RenderModeSource.ForcedByLang, decision.Source);
    }

    [Fact]
    public void ForcedByLang_ZhCnPrimary_StaysEscPos()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(primaryLang: "zh-CN"));

        Assert.Equal(PrintRenderMode.EscPos, decision.RenderMode);
    }

    // ── ForcedByGraphics ────────────────────────────────────────────────────

    [Fact]
    public void ForcedByGraphics_GraphicsNode_ForcesImage()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(hasGraphics: true));

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByGraphics, decision.Source);
    }

    [Fact]
    public void ForcedByGraphics_NoGraphicsNode_StaysEscPos()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(hasGraphics: false));

        Assert.Equal(PrintRenderMode.EscPos, decision.RenderMode);
    }

    // ── ForcedByEncoding ────────────────────────────────────────────────────

    [Fact]
    public void ForcedByEncoding_UnencodableLoneSurrogate_ForcesImage()
    {
        // .NET GB18030 严格编码下，孤立代理项无法编码（EncoderFallbackException）。
        var decision = RenderModeDecider.Decide(EscPosRequest(texts: ["正常菜名", "\uD800锅包肉"]));

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByEncoding, decision.Source);
    }

    [Fact]
    public void ForcedByEncoding_ChineseAsciiEmoji_AllEncodable_StaysEscPos()
    {
        // 反例：中文 / ASCII / emoji（GB18030 4 字节）均可编码。
        var decision = RenderModeDecider.Decide(EscPosRequest(texts: ["黑胡椒牛肉粒", "Arial 123", "😀", "①℃¥"]));

        Assert.Equal(PrintRenderMode.EscPos, decision.RenderMode);
    }

    // ── 判定优先级（顺序写死：字体 → 双语 → 图形 → 主语言 → 编码）────────────

    [Fact]
    public void Precedence_FontBeatsEverything()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("zh-CN", FontCatalog.SimHei), ("en-US", FontCatalog.Arial)),
            langMode: TemplateLangMode.Dual,
            primaryLang: "zz-ZZ",
            secondaryLang: "en-US",
            hasGraphics: true,
            texts: ["\uD800"]));

        Assert.Equal(RenderModeSource.ForcedByFont, decision.Source);
    }

    [Fact]
    public void Precedence_DualBeatsGraphicsLangAndEncoding()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("*", FontCatalog.Builtin)),
            langMode: TemplateLangMode.Dual,
            primaryLang: "zz-ZZ",
            secondaryLang: "en-US",
            hasGraphics: true,
            texts: ["\uD800"]));

        Assert.Equal(RenderModeSource.ForcedByLang, decision.Source);
    }

    [Fact]
    public void Precedence_GraphicsBeatsPrimaryLangAndEncoding()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("*", FontCatalog.Builtin)),
            primaryLang: "en-US",
            hasGraphics: true,
            texts: ["\uD800"]));

        Assert.Equal(RenderModeSource.ForcedByGraphics, decision.Source);
    }

    [Fact]
    public void Precedence_PrimaryLangBeatsEncoding()
    {
        var decision = RenderModeDecider.Decide(EscPosRequest(
            bindings: Bindings(("*", FontCatalog.Builtin)),
            primaryLang: "en-US",
            texts: ["\uD800"]));

        Assert.Equal(RenderModeSource.ForcedByLang, decision.Source);
    }

    // ── EffectiveBinding（§5.2：binding[lang] → binding["*"] → DefaultForLang）─

    [Fact]
    public void EffectiveBinding_LangThenWildcardThenDefault()
    {
        Assert.Equal(
            FontCatalog.Builtin,
            RenderModeDecider.EffectiveBinding(Bindings(("zh-CN", FontCatalog.Builtin), ("*", FontCatalog.SimHei)), "zh-CN"));
        Assert.Equal(
            FontCatalog.SimHei,
            RenderModeDecider.EffectiveBinding(Bindings(("*", FontCatalog.SimHei)), "zh-CN"));
        Assert.Equal(
            FontCatalog.SimHei,
            RenderModeDecider.EffectiveBinding(new Dictionary<string, string>(0), "zh-CN"));
        Assert.Equal(
            FontCatalog.Arial,
            RenderModeDecider.EffectiveBinding(new Dictionary<string, string>(0), "en-US"));
        Assert.Equal(
            FontCatalog.NotoSansTC,
            RenderModeDecider.EffectiveBinding(new Dictionary<string, string>(0), "zh-TW"));
        Assert.Equal(
            FontCatalog.NotoSansLatin,
            RenderModeDecider.EffectiveBinding(new Dictionary<string, string>(0), null));
        Assert.Equal(
            FontCatalog.SimHei,
            RenderModeDecider.EffectiveBinding(null, "zh-CN"));
    }

    // ── 通过 LayoutDocument 组装（含快照文本收集）───────────────────────────

    private static TemplateTree SimpleTree() => LayoutTestFixtures.Tree(
        """{ "Type": "Text", "Props": { "Key": "print.label.orderNo", "Args": { "no": "PosOrderNo" } } }""",
        "OrderSummary");

    private static LayoutDocument Doc(
        IReadOnlyDictionary<string, string> bindings,
        IReadOnlyList<LayoutItem>? items = null,
        TemplateLangMode langMode = TemplateLangMode.Single,
        string? secondaryLang = null,
        string primaryLang = "zh-CN")
    {
        var list = items ?? [LayoutTestFixtures.Item("黑胡椒牛肉粒")];
        return LayoutTestFixtures.Document(
            SimpleTree(),
            TemplateKind.OrderSummary,
            items: list,
            langMode: langMode,
            secondaryLang: secondaryLang,
            fontBindings: bindings,
            primaryLang: primaryLang,
            renderMode: PrintRenderMode.EscPos);
    }

    private static IReadOnlyDictionary<string, string> BuiltinDict { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["*"] = FontCatalog.Builtin };

    [Fact]
    public void DecideFromDocument_DefaultTemplateBindings_ForcesByFont()
    {
        // 默认模板：FontBindingsJson={} → SimHei → ForcedByFont。
        var doc = Doc(new Dictionary<string, string>(0));

        var decision = RenderModeDecider.Decide(doc, PrintRenderMode.EscPos);

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByFont, decision.Source);
    }

    [Fact]
    public void DecideFromDocument_WildcardBuiltin_SingleZhCn_StaysEscPos()
    {
        var doc = Doc(BuiltinDict);

        var decision = RenderModeDecider.Decide(doc, PrintRenderMode.EscPos);

        Assert.Equal(new RenderModeDecision(PrintRenderMode.EscPos, RenderModeSource.Printer), decision);
    }

    [Fact]
    public void DecideFromDocument_PrinterImage_StaysImagePrinter()
    {
        var doc = Doc(new Dictionary<string, string>(0));

        var decision = RenderModeDecider.Decide(doc, PrintRenderMode.Image);

        Assert.Equal(new RenderModeDecision(PrintRenderMode.Image, RenderModeSource.Printer), decision);
    }

    [Fact]
    public void DecideFromDocument_Dual_ForcesByLang()
    {
        var doc = Doc(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["zh-CN"] = FontCatalog.Builtin,
                ["en-US"] = FontCatalog.Builtin,
            },
            langMode: TemplateLangMode.Dual,
            secondaryLang: "en-US");

        var decision = RenderModeDecider.Decide(doc, PrintRenderMode.EscPos);

        Assert.Equal(RenderModeSource.ForcedByLang, decision.Source);
    }

    [Fact]
    public void DecideFromDocument_GraphicsOverride_ForcesByGraphics()
    {
        var doc = Doc(BuiltinDict);

        var decision = RenderModeDecider.Decide(doc, PrintRenderMode.EscPos, hasGraphicsNode: true);

        Assert.Equal(RenderModeSource.ForcedByGraphics, decision.Source);
    }

    [Fact]
    public void DecideFromDocument_UnencodableDishName_ForcesByEncoding()
    {
        var doc = Doc(BuiltinDict, items: [LayoutTestFixtures.Item("\uD800锅包肉")]);

        var decision = RenderModeDecider.Decide(doc, PrintRenderMode.EscPos);

        Assert.Equal(PrintRenderMode.Image, decision.RenderMode);
        Assert.Equal(RenderModeSource.ForcedByEncoding, decision.Source);
    }

    [Fact]
    public void DecideFromDocument_UnencodableSecondaryLanguageValue_AlsoForcesByEncoding()
    {
        // 「快照任一字面文本」：LocalizedText 全部语言取值都纳入（保守）。
        var item = LayoutTestFixtures.Item("宫保鸡丁", dishEn: "\uDC00Kung Pao");
        var doc = Doc(BuiltinDict, items: [item]);

        var decision = RenderModeDecider.Decide(doc, PrintRenderMode.EscPos);

        Assert.Equal(RenderModeSource.ForcedByEncoding, decision.Source);
    }

    [Fact]
    public void CollectSnapshotTexts_IncludesMetaAndItemsAllLocalizedValues()
    {
        var item = LayoutTestFixtures.Item("黑胡椒牛肉粒", dishEn: "Black Pepper Beef", tasteZh: "加一点辣椒炒", qty: 2m, unit: "份");
        var doc = Doc(BuiltinDict, items: [item]);

        var texts = RenderModeDecider.CollectSnapshotTexts(doc);

        Assert.Contains("测试门店", texts);
        Assert.Contains("热菜", texts);
        Assert.Contains("思乐vip19", texts);
        Assert.Contains("20261226001", texts);
        Assert.Contains("kkn", texts);
        Assert.Contains("黑胡椒牛肉粒", texts);
        Assert.Contains("Black Pepper Beef", texts);
        Assert.Contains("加一点辣椒炒", texts);
        Assert.Contains("份", texts);
    }

    [Fact]
    public void TemplateHasGraphicsNode_KnownNodes_IsFalse()
    {
        Assert.False(RenderModeDecider.TemplateHasGraphicsNode(SimpleTree()));
        Assert.False(RenderModeDecider.TemplateHasGraphicsNode(null));
    }

    [Fact]
    public void Decide_RejectsInvalidPrinterRenderMode()
    {
        var request = EscPosRequest() with { PrinterRenderMode = (PrintRenderMode)99 };

        Assert.Throws<ArgumentOutOfRangeException>(() => RenderModeDecider.Decide(request));
    }

    [Fact]
    public void Decision_SourceNames_MatchPrintJobWireValues()
    {
        Assert.Equal("Printer", RenderModeSource.Printer.ToString());
        Assert.Equal("ForcedByFont", RenderModeSource.ForcedByFont.ToString());
        Assert.Equal("ForcedByLang", RenderModeSource.ForcedByLang.ToString());
        Assert.Equal("ForcedByEncoding", RenderModeSource.ForcedByEncoding.ToString());
        Assert.Equal("ForcedByGraphics", RenderModeSource.ForcedByGraphics.ToString());
    }
}
