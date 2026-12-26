namespace Kds.Api.Services;

using System.Text.Json;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Rules;
using Kds.Printing.Snapshot;
using Kds.Printing.Templates;

/// <summary>样例模板描述（A8 预览按模板行 + 请求覆盖组装；A3 测试页用内置测试树）。</summary>
/// <param name="Uid">模板 <c>Uid</c>（测试页用 <see cref="Guid.Empty"/>）。</param>
/// <param name="Version">模板版本。</param>
/// <param name="TemplateKind"><c>OrderSummary</c> / <c>ItemSummary</c> / <c>ItemSlip</c>。</param>
/// <param name="TasteLayout"><c>OwnLine</c> / <c>Column</c> / <c>Inline</c>。</param>
/// <param name="LangMode"><c>Single</c> / <c>Dual</c>。</param>
/// <param name="PrimaryLang">主语言（空 ⇒ 门店主语言）。</param>
/// <param name="SecondaryLang">副语言。</param>
/// <param name="DualLayout"><c>SecondLine</c> / <c>Parenthesis</c>。</param>
/// <param name="FontBindingsJson">字体绑定 JSON 字符串。</param>
/// <param name="BodyJson">模板树 JSON。</param>
public sealed record PrintSampleTemplateInfo(
    Guid Uid,
    int Version,
    string TemplateKind,
    string TasteLayout,
    string LangMode,
    string? PrimaryLang,
    string? SecondaryLang,
    string DualLayout,
    string FontBindingsJson,
    JsonElement BodyJson);

/// <summary>
/// 打印样例快照构建（设计 §9.6 A3 测试页 / A8 预览）：内置样例数据 + 内置模板/现有模板，不读写 <c>PrintJob</c>。
/// </summary>
public sealed class PrintSampleSnapshots
{
    /// <summary>测试页模板名（内置，不落库）。</summary>
    public const string TestTemplateKind = nameof(TemplateKind.OrderSummary);

    /// <summary>内置测试模板树（OrderSummary 列集 Dish/Unit/Qty；标题 key = <c>print.test.sample</c>）。</summary>
    public const string TestTemplateBodyJson = """
{ "SchemaVersion": 1, "Root": { "Type": "Column", "Children": [
  { "Type": "Text", "Props": { "Key": "print.test.sample", "Size": 1, "Align": "Center" } },
  { "Type": "Divider", "Props": {} },
  { "Type": "Text", "Props": { "Key": "print.label.table", "Args": { "table": "TableNo" }, "Align": "Center" } },
  { "Type": "Text", "Props": { "Key": "print.label.printTime", "Args": { "time": "PrintTime" }, "Align": "Left" } },
  { "Type": "Divider", "Props": {} },
  { "Type": "TableHeader", "Props": { "Columns": ["Dish", "Unit", "Qty"] } },
  { "Type": "Repeat", "Props": { "Collection": "Items" }, "Child": { "Type": "Column", "Children": [
      { "Type": "TableRow", "Props": { "Columns": ["Dish", "Unit", "Qty"] } },
      { "Type": "TasteLine", "Props": { "IndentCols": 2, "Prefix": "-" } }
  ] } },
  { "Type": "Divider", "Props": {} }
] } }
""";

    private static readonly JsonElement TestTemplateBody = JsonDocument.Parse(TestTemplateBodyJson).RootElement.Clone();

    private readonly FontResolver _resolver;

    /// <summary>构造样例快照构建器。</summary>
    /// <param name="resolver">字体解析器（回退链与可用性告警）。</param>
    public PrintSampleSnapshots(FontResolver resolver)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <summary>内置测试模板描述（A3 测试页用）。</summary>
    public static PrintSampleTemplateInfo TestTemplate { get; } = new(
        Guid.Empty,
        1,
        TestTemplateKind,
        nameof(TemplateTasteLayout.OwnLine),
        nameof(TemplateLangMode.Single),
        null,
        null,
        nameof(TemplateDualLayout.SecondLine),
        TemplateVocabulary.DefaultFontBindingsJson,
        TestTemplateBody);

    /// <summary>
    /// 构建 A3 测试页快照：内置测试数据 + 中文样张 <c>print.test.sample</c>，纸宽取打印机。
    /// </summary>
    /// <param name="storeName">门店名。</param>
    /// <param name="mainLang">门店主语言。</param>
    /// <param name="stationName">档口名（打印机所属档口；可空）。</param>
    /// <param name="paperWidth">纸宽（<c>Mm58</c>/<c>Mm76</c>/<c>Mm80</c>）。</param>
    /// <param name="now">当前时刻（秒级）。</param>
    /// <param name="warnings">输出：字体可用性告警。</param>
    public ContentSnapshot BuildTestSnapshot(
        string storeName,
        string mainLang,
        string? stationName,
        string paperWidth,
        DateTimeOffset now,
        out IReadOnlyList<string> warnings)
    {
        var table = Localized("测试桌", "Test Table");
        var item = new SnapshotItem
        {
            DetailId = Guid.NewGuid(),
            LineNo = 1,
            DishName = Localized("黑胡椒牛肉粒", "Black Pepper Beef"),
            Taste = Localized("加一点辣椒炒", "With chili"),
            Qty = 1m,
            Unit = "份",
            TableNo = table,
        };

        var label = string.IsNullOrWhiteSpace(stationName) ? "测试档口" : stationName!;
        var meta = new SnapshotMeta
        {
            StoreName = storeName,
            StationName = Localized(label, "Test Station"),
            TableNo = table,
            PosOrderNo = "TEST",
            OrderSeq = 0,
            OperatorName = "System",
            PrintTime = now,
            OrderCreateTime = now,
            WaitDurationSeconds = 0,
            PrintIndex = 1,
            Flags = string.Empty,
        };

        return Build(
            TestTemplate,
            paperWidth,
            mainLang,
            meta,
            [item],
            new SnapshotTotals(1, 1m),
            out warnings);
    }

    /// <summary>预览样例固定打印时刻（B24 确定性：同一请求两次 PNG 字节一致，样例不得取墙上时钟）。</summary>
    public static readonly DateTimeOffset PreviewSampleTime = new(2026, 12, 26, 11, 14, 42, TimeSpan.FromHours(8));

    /// <summary>
    /// 构建 A8 预览快照：内置样例（中文长菜名 + 英文名 + 做法 + 套餐子项 + 联台桌名）。
    /// </summary>
    /// <param name="template">模板（含请求覆盖后的语言/排法/纸宽/树）。</param>
    /// <param name="storeName">门店名。</param>
    /// <param name="mainLang">门店主语言。</param>
    /// <param name="paperWidth">纸宽（已校验）。</param>
    /// <param name="warnings">输出：字体可用性 / 副语言缺失告警。</param>
    public ContentSnapshot BuildPreviewSnapshot(
        PrintSampleTemplateInfo template,
        string storeName,
        string mainLang,
        string paperWidth,
        out IReadOnlyList<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(template);

        var linkedTable = Localized("A05+A06", "A05+A06");
        var items = new List<SnapshotItem>(3)
        {
            new()
            {
                DetailId = Guid.NewGuid(),
                LineNo = 1,
                DishName = Localized("鲜麻青椒牛油锅底附毛肚鸭肠黄喉", "Sichuan Pepper Beef Hot Pot"),
                Taste = Localized("加一点辣椒炒", "Stir-fried with a little chili"),
                Qty = 1m,
                Unit = "份",
                Spec = "大份",
                ComboLabel = Localized("套餐", "Combo"),
                TableNo = linkedTable,
            },
            new()
            {
                DetailId = Guid.NewGuid(),
                LineNo = 2,
                DishName = Localized("黑胡椒牛肉粒", "Black Pepper Beef"),
                Qty = 1m,
                Unit = "份",
                TableNo = linkedTable,
            },
            new()
            {
                DetailId = Guid.NewGuid(),
                LineNo = 3,
                DishName = Localized("宫保鸡丁", "Kung Pao Chicken"),
                Taste = new Dictionary<string, string>(StringComparer.Ordinal) { ["zh-CN"] = "少辣" },
                Qty = 2m,
                Unit = "份",
                TableNo = linkedTable,
            },
        };

        var meta = new SnapshotMeta
        {
            StoreName = storeName,
            StationName = Localized("热菜档口", "Hot Wok"),
            TableNo = linkedTable,
            TableNos = linkedTable,
            PosOrderNo = "2026122611144200002",
            OrderSeq = 12,
            OperatorName = "kkn",
            PrintTime = PreviewSampleTime,
            OrderCreateTime = PreviewSampleTime.AddSeconds(-305),
            WaitDurationSeconds = 305,
            PrintIndex = 1,
            Flags = string.Empty,
        };

        return Build(template, paperWidth, mainLang, meta, items, new SnapshotTotals(3, 4m), out warnings);
    }

    private ContentSnapshot Build(
        PrintSampleTemplateInfo template,
        string paperWidth,
        string mainLang,
        SnapshotMeta meta,
        IReadOnlyList<SnapshotItem> items,
        SnapshotTotals totals,
        out IReadOnlyList<string> warnings)
    {
        var effectiveMain = string.IsNullOrWhiteSpace(mainLang) ? FontCatalog.LangZhCn : mainLang.Trim();
        var langMode = string.IsNullOrWhiteSpace(template.LangMode) ? TemplateVocabulary.DefaultLangMode : template.LangMode;
        var dualRequested = string.Equals(langMode, nameof(TemplateLangMode.Dual), StringComparison.Ordinal);
        var primaryLang = string.IsNullOrWhiteSpace(template.PrimaryLang) ? effectiveMain : template.PrimaryLang!.Trim();
        var secondaryLang = dualRequested && !string.IsNullOrWhiteSpace(template.SecondaryLang)
            ? template.SecondaryLang!.Trim()
            : null;
        var dualActive = dualRequested
            && secondaryLang is not null
            && !string.Equals(secondaryLang, primaryLang, StringComparison.Ordinal);
        if (!dualActive)
            secondaryLang = null;

        var dualLayout = string.IsNullOrWhiteSpace(template.DualLayout) ? TemplateVocabulary.DefaultDualLayout : template.DualLayout;
        var bindings = PrintSnapshotBuilder.ParseFontBindings(template.FontBindingsJson);
        var fontBindingsElement = PrintSnapshotBuilder.ParseJsonOrRaw(template.FontBindingsJson, JsonDocument.Parse("{}").RootElement.Clone());

        var fontPrimary = RenderModeDecider.EffectiveBinding(bindings, primaryLang);
        var fontPrimaryChain = _resolver.ResolveChain(primaryLang, bindings);
        var fontSecondary = dualActive ? RenderModeDecider.EffectiveBinding(bindings, secondaryLang) : null;
        var fontSecondaryChain = dualActive ? _resolver.ResolveChain(secondaryLang, bindings) : [];

        var width = PrintPaperWidth.IsAllowed(paperWidth) ? paperWidth : PrintPaperWidth.Mm58;
        var layout = PaperLayout.For(width);

        var warningList = new List<string>();
        AddFontWarnings(warningList, fontPrimaryChain);
        if (dualActive)
            AddFontWarnings(warningList, fontSecondaryChain);
        if (dualActive && AnySecondaryMissing(meta, items, primaryLang, secondaryLang!))
            warningList.Add($"SecondaryMissing:{secondaryLang}");
        warnings = warningList;

        return new ContentSnapshot
        {
            SchemaVersion = SnapshotSchema.Version,
            TemplateKind = template.TemplateKind,
            Template = new SnapshotTemplate
            {
                Uid = template.Uid,
                Version = template.Version,
                TasteLayout = string.IsNullOrWhiteSpace(template.TasteLayout) ? nameof(TemplateTasteLayout.OwnLine) : template.TasteLayout,
                LangMode = langMode,
                PrimaryLang = string.IsNullOrWhiteSpace(template.PrimaryLang) ? null : template.PrimaryLang,
                SecondaryLang = string.IsNullOrWhiteSpace(template.SecondaryLang) ? null : template.SecondaryLang,
                DualLayout = dualLayout,
                FontBindingsJson = fontBindingsElement,
                BodyJson = template.BodyJson,
            },
            PaperWidth = width,
            Page = new SnapshotPage(layout.Columns, layout.WidthDots, layout.ColDot),
            Lang = new SnapshotLang
            {
                Mode = dualActive ? nameof(TemplateLangMode.Dual) : nameof(TemplateLangMode.Single),
                Primary = primaryLang,
                Secondary = secondaryLang,
                DualLayout = dualLayout,
                QuietSecondary = false,
            },
            Fonts = new SnapshotFonts
            {
                Primary = fontPrimary,
                Secondary = fontSecondary,
                PrimaryChain = fontPrimaryChain,
                SecondaryChain = fontSecondaryChain,
            },
            Meta = meta,
            Items = items,
            Totals = totals,
            Warnings = warningList,
        };
    }

    private void AddFontWarnings(List<string> warnings, IReadOnlyList<string> chain)
    {
        foreach (var fontId in chain)
        {
            if (FontCatalog.TryGet(fontId, out _) && !_resolver.IsAvailable(fontId))
            {
                var warning = $"FontUnavailable:{fontId}";
                if (!warnings.Contains(warning, StringComparer.Ordinal))
                    warnings.Add(warning);
            }
        }
    }

    private static bool AnySecondaryMissing(
        SnapshotMeta meta,
        IReadOnlyList<SnapshotItem> items,
        string primaryLang,
        string secondaryLang)
    {
        bool Missing(IReadOnlyDictionary<string, string>? values)
        {
            if (values is null || values.Count == 0)
                return false;
            if (!values.TryGetValue(primaryLang, out var primary) || string.IsNullOrEmpty(primary))
                return false;
            return !values.TryGetValue(secondaryLang, out var secondary)
                || string.IsNullOrEmpty(secondary)
                || string.Equals(secondary, primary, StringComparison.Ordinal);
        }

        if (Missing(meta.StationName) || Missing(meta.TableNo) || Missing(meta.TableNos))
            return true;

        foreach (var item in items)
        {
            if (Missing(item.DishName) || Missing(item.Taste) || Missing(item.Method) || Missing(item.ComboLabel) || Missing(item.TableNo))
                return true;
        }

        return false;
    }

    private static IReadOnlyDictionary<string, string> Localized(string zhCn, string enUs) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["zh-CN"] = zhCn,
            ["en-US"] = enUs,
        };
}
