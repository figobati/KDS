namespace Kds.Printing.Tests;

using Kds.Printing;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Templates;
using Xunit;

/// <summary>布局 / 折行测试公共夹具：真实语言包、随包 Noto 字体（确定性）、模板树构造与样例数据。</summary>
internal static class LayoutTestFixtures
{
    /// <summary>仓库根目录（定位 docs/Design/lang/*.json）。</summary>
    public static string RepoRoot { get; } = FindRepoRoot();

    /// <summary>真实三语语言包（zh-CN / en-US / zh-TW）。</summary>
    public static LayoutLanguagePacks Packs { get; } = LoadPacks();

    /// <summary>只用随包字体（不依赖本机 Windows 字体，跨机器确定性）。</summary>
    public static FontResolver Resolver { get; } = new(string.Empty, string.Empty, TestFonts.BundledDir);

    public static TextWidthMeasurer Measurer { get; } = new(Resolver);

    public static LineBreaker Breaker { get; } = new(Measurer);

    public static LayoutEngine Engine { get; } = new(Measurer, Resolver);

    /// <summary>随包字体绑定（三语各绑随包 Noto，避免 FontUnavailable 告警）。</summary>
    public static IReadOnlyDictionary<string, string> BundledBindings { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["zh-CN"] = FontCatalog.NotoSansSC,
            ["en-US"] = FontCatalog.NotoSansLatin,
            ["zh-TW"] = FontCatalog.NotoSansTC,
        };

    /// <summary>EscPos 样式（度量 = GBK 列宽 × 12，确定性：ASCII 12 dots / CJK 24 dots）。</summary>
    public static TextRunStyle EscPosStyle(int size = 0, decimal fontScale = 1m) => new()
    {
        RenderMode = PrintRenderMode.EscPos,
        Lang = FontCatalog.LangZhCn,
        Size = size,
        FontScale = fontScale,
    };

    /// <summary>Image 样式（随包 Noto 绑定）。</summary>
    public static TextRunStyle ImageStyle(int size = 0, string lang = FontCatalog.LangZhCn, decimal fontScale = 1m) => new()
    {
        RenderMode = PrintRenderMode.Image,
        Lang = lang,
        Size = size,
        FontScale = fontScale,
        FontBinding = BundledBindings,
    };

    /// <summary>把单个节点 JSON 包成 SchemaVersion=1 模板树并解析（断言解析通过）。</summary>
    public static TemplateTree Tree(string rootNodeJson, string kind, bool checkKeys = true)
    {
        var body = $$"""{"SchemaVersion": 1, "Root": {{rootNodeJson}}}""";
        var result = TemplateParser.Parse(body, kind, checkKeys ? TemplateTestData.ZhCnKeys : null);
        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => e.Reason)));
        return result.Tree!;
    }

    /// <summary>默认 Meta（zh-CN 桌台「思乐vip19」/ en-US「SiLe VIP19」，固定时间）。</summary>
    public static LayoutMeta Meta(bool withEnglish = false) => new()
    {
        StoreName = "测试门店",
        StationName = withEnglish
            ? Localized(("zh-CN", "热菜"), ("en-US", "Hot Wok"))
            : Localized(("zh-CN", "热菜")),
        Stage = "Cook",
        TableNo = withEnglish
            ? Localized(("zh-CN", "思乐vip19"), ("en-US", "SiLe VIP19"))
            : Localized(("zh-CN", "思乐vip19")),
        PosOrderNo = "20261226001",
        OrderSeq = 1,
        OperatorName = "kkn",
        OrderCreateTime = new DateTimeOffset(2026, 12, 26, 11, 9, 37, TimeSpan.FromHours(8)),
        PrintTime = new DateTimeOffset(2026, 12, 26, 11, 14, 42, TimeSpan.FromHours(8)),
        PrintIndex = 1,
        Flags = string.Empty,
    };

    /// <summary>构造本地化文本。</summary>
    public static LayoutLocalizedText Localized(params (string Lang, string Text)[] values)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (lang, text) in values)
            dict[lang] = text;
        return LayoutLocalizedText.From(dict);
    }

    /// <summary>构造一条明细。</summary>
    public static LayoutItem Item(
        string dishZh,
        string? dishEn = null,
        string? tasteZh = null,
        string? tasteEn = null,
        decimal qty = 1m,
        string unit = "份",
        string? tableZh = "A05",
        string? tableEn = null)
    {
        return new LayoutItem
        {
            DetailId = Guid.NewGuid(),
            LineNo = 1,
            DishName = dishEn is null ? Localized(("zh-CN", dishZh)) : Localized(("zh-CN", dishZh), ("en-US", dishEn)),
            Taste = tasteEn is null
                ? (tasteZh is null ? LayoutLocalizedText.Empty : Localized(("zh-CN", tasteZh)))
                : Localized(("zh-CN", tasteZh ?? string.Empty), ("en-US", tasteEn)),
            Qty = qty,
            Unit = unit,
            TableNo = tableZh is null
                ? LayoutLocalizedText.Empty
                : (tableEn is null ? Localized(("zh-CN", tableZh)) : Localized(("zh-CN", tableZh), ("en-US", tableEn))),
        };
    }

    /// <summary>构造布局文档。</summary>
    public static LayoutDocument Document(
        TemplateTree tree,
        TemplateKind kind,
        IReadOnlyList<LayoutItem>? items = null,
        string paperWidth = "Mm58",
        TemplateTasteLayout tasteLayout = TemplateTasteLayout.OwnLine,
        TemplateLangMode langMode = TemplateLangMode.Single,
        string? secondaryLang = null,
        TemplateDualLayout dualLayout = TemplateDualLayout.SecondLine,
        LayoutMeta? meta = null,
        LayoutTotals? totals = null,
        IReadOnlyDictionary<string, string>? fontBindings = null,
        PrintRenderMode renderMode = PrintRenderMode.Image,
        string primaryLang = "zh-CN")
    {
        var list = items ?? [Item("黑胡椒牛肉粒")];
        return new LayoutDocument
        {
            Template = tree,
            TemplateKind = kind,
            TasteLayout = tasteLayout,
            LangMode = langMode,
            EffectivePrimaryLang = primaryLang,
            SecondaryLang = secondaryLang,
            DualLayout = dualLayout,
            FontBindings = fontBindings ?? BundledBindings,
            PaperWidth = paperWidth,
            RenderMode = renderMode,
            StoreMainLang = "zh-CN",
            StoreDefaultLang = "zh-CN",
            LanguagePacks = Packs,
            Meta = meta ?? Meta(),
            Items = list,
            Totals = totals ?? new LayoutTotals(ItemCount: list.Count, TotalQty: list.Sum(i => i.Qty)),
        };
    }

    /// <summary>布局并返回页。</summary>
    public static LayoutPage Layout(LayoutDocument document) => Engine.Layout(document);

    /// <summary>拼出页内所有行的纯文本（按行）。</summary>
    public static IReadOnlyList<string> RowTexts(LayoutPage page) =>
        page.Rows.Select(r => string.Concat(r.Runs.Select(x => x.Text))).ToList();

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "docs", "Design", "lang", "zh-CN.json")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new FileNotFoundException("找不到 docs/Design/lang/zh-CN.json（测试需在仓库内运行）");
    }

    private static LayoutLanguagePacks LoadPacks()
    {
        var dir = Path.Combine(RepoRoot, "docs", "Design", "lang");
        return LayoutLanguagePacks
            .FromJson("zh-CN", File.ReadAllText(Path.Combine(dir, "zh-CN.json")))
            .With(LayoutLanguagePacks.FromJson("en-US", File.ReadAllText(Path.Combine(dir, "en-US.json"))))
            .With(LayoutLanguagePacks.FromJson("zh-TW", File.ReadAllText(Path.Combine(dir, "zh-TW.json"))));
    }
}
