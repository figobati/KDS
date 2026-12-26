namespace Kds.Printing.Snapshot;

using System.Text.Json;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Rendering;
using Kds.Printing.Rules;
using Kds.Printing.Templates;

/// <summary>快照裁剪的一条明细输入：库行 + 本次份数（<c>hint.Qty</c>，无则 <c>OrderDetail.Qty</c>）。</summary>
public sealed record PrintSnapshotItemCrop
{
    /// <summary><c>OrderDetail</c> 行。</summary>
    public required SnapshotOrderDetailRow Detail { get; init; }

    /// <summary>本次份数（触发当次 <c>hint.Qty</c>；≤0 时取 <c>OrderDetail.Qty</c>）。</summary>
    public required decimal Qty { get; init; }
}

/// <summary>快照裁剪输入（设计 §9.3：一个 <c>PrintJob</c> 的全部冻结素材）。</summary>
public sealed record PrintSnapshotCrop
{
    /// <summary>模板类（决定 <c>Totals</c> 口径与列宽表）。</summary>
    public required TemplateKind Kind { get; init; }

    /// <summary>命中规则指向的模板行。</summary>
    public required SnapshotPrintTemplateRow Template { get; init; }

    /// <summary>命中规则行（<c>PrintRule.PrimaryLang</c> / <c>SecondaryLang</c>：模板语言无关，语言在绑定层选）。</summary>
    public required SnapshotPrintRuleRow Rule { get; init; }

    /// <summary>命中规则指向的打印机行。</summary>
    public required SnapshotPrinterConfigRow Printer { get; init; }

    /// <summary>门店配置行（<c>StoreName</c> / <c>MainLang</c> / <c>DefaultLang</c>）。</summary>
    public required SnapshotStoreRow Store { get; init; }

    /// <summary>订单主表行（<c>PosOrderNo</c> / <c>OrderCreateTime</c> / <c>OrderSeq</c>）。</summary>
    public required SnapshotOrderRow Order { get; init; }

    /// <summary>触发档口（规则上的 <c>StationId</c>；取 <c>Station.Name</c> 作 <c>Meta.StationName</c>）。</summary>
    public required Guid StationId { get; init; }

    /// <summary>hint.Stage 原样（<c>Prep</c> / <c>Cook</c> / <c>Expo</c> / <c>*</c>）。</summary>
    public string Stage { get; init; } = PrintRuleStage.All;

    /// <summary>送单人（<c>hint.OperatorName</c>，空则 <c>""</c>）。</summary>
    public string OperatorName { get; init; } = string.Empty;

    /// <summary>快照生成时刻（Master 时钟；落快照按秒级）。</summary>
    public DateTimeOffset PrintTime { get; init; }

    /// <summary><c>PrintIndex</c>（自动任务恒 1）。</summary>
    public int PrintIndex { get; init; } = 1;

    /// <summary>本轮聚合的明细集合（顺序即快照顺序）。</summary>
    public required IReadOnlyList<PrintSnapshotItemCrop> Items { get; init; }

    /// <summary>按模板口径的 <c>Totals.ItemCount</c>。</summary>
    public required int ItemCount { get; init; }

    /// <summary>按模板口径的 <c>Totals.TotalQty</c>。</summary>
    public required decimal TotalQty { get; init; }

    /// <summary>同批批量读的原始行（桌台 / 档口 / 联台 / 品项来源）。</summary>
    public required SnapshotRows Rows { get; init; }
}

/// <summary>
/// 快照裁剪器（设计 §9.3 / §6.4 / §5.1 / §6.2）：把库行 + 语言/字体配置裁剪成 <see cref="ContentSnapshot"/>。
/// <para>
/// 纯内存、无 IO、无时钟读取（时间由调用方传入）——同一输入两次调用必得同一快照（补打 <c>ReRender=false</c> 逐字节一致的前提）。
/// </para>
/// <para>
/// <b>双语冻结</b>：每个本地化字段保留**全部已有语言键**（<c>{"zh-CN":"…","en-US":"…"}</c>），
/// 纯文本输入按门店主语言冻结为单键对象（渲染期 §6.2 的解析链仍能命中）；
/// <c>Lang</c> / <c>Fonts</c> 冻结单/双语与字体绑定的生效值（语言取 <c>PrintRule.PrimaryLang ?? StoreConfig.MainLang</c>）。
/// </para>
/// <para>
/// <b>Warnings</b>：<c>FontUnavailable:{FontId}</c>（回退链上任一字体本机不可用）+
/// <c>SecondaryMissing:{SecondaryLang}</c>（双语生效但存在缺副语言译文的字段，同 job 去重）。
/// </para>
/// </summary>
public sealed class PrintSnapshotBuilder
{
    private readonly FontResolver _fontResolver;

    /// <summary>构造快照裁剪器。</summary>
    /// <param name="fontResolver">字体解析器（判本机字体可用性 → <c>FontUnavailable</c> 告警）；缺省 <see cref="FontResolver.Default"/>。</param>
    public PrintSnapshotBuilder(FontResolver? fontResolver = null)
    {
        _fontResolver = fontResolver ?? FontResolver.Default;
    }

    /// <summary>裁剪快照（<see cref="ContentSnapshot.RenderMode"/> 由调用方裁决后回填）。</summary>
    /// <param name="crop">裁剪输入。</param>
    public ContentSnapshot Build(PrintSnapshotCrop crop)
    {
        ArgumentNullException.ThrowIfNull(crop);
        ArgumentNullException.ThrowIfNull(crop.Items);
        ArgumentNullException.ThrowIfNull(crop.Rows);

        var store = crop.Store;
        var mainLang = string.IsNullOrWhiteSpace(store.MainLang) ? FontCatalog.LangZhCn : store.MainLang!.Trim();
        var defaultLang = string.IsNullOrWhiteSpace(store.DefaultLang) ? mainLang : store.DefaultLang!.Trim();

        var template = crop.Template;
        var rule = crop.Rule;
        var langMode = string.IsNullOrWhiteSpace(template.LangMode) ? TemplateVocabulary.DefaultLangMode : template.LangMode!;
        var dualRequested = string.Equals(langMode, nameof(TemplateLangMode.Dual), StringComparison.Ordinal);
        // 设计 D5：模板语言无关——具体语言取绑定层 PrintRule；PrimaryLang 空 ⇒ 生效值 = StoreConfig.MainLang。
        var primaryLang = string.IsNullOrWhiteSpace(rule.PrimaryLang) ? mainLang : rule.PrimaryLang!.Trim();
        var secondaryLang = dualRequested && !string.IsNullOrWhiteSpace(rule.SecondaryLang)
            ? rule.SecondaryLang!.Trim()
            : null;

        // §6.2 副语言抑制：SecondaryLang 缺失或与主语言 ordinal 相同 → 视为单语（历史行兜底，保存期已拦截 B23）。
        var dualActive = dualRequested
            && secondaryLang is not null
            && !string.Equals(secondaryLang, primaryLang, StringComparison.Ordinal);
        if (!dualActive)
            secondaryLang = null;

        var dualLayout = string.IsNullOrWhiteSpace(template.DualLayout) ? TemplateVocabulary.DefaultDualLayout : template.DualLayout!;
        var bindings = ParseFontBindings(template.FontBindingsJson);
        var fontBindingsElement = ParseJsonOrRaw(template.FontBindingsJson, EmptyObjectJson);
        var bodyElement = ParseJsonOrRaw(template.BodyJson, null);

        var fontPrimary = RenderModeDecider.EffectiveBinding(bindings, primaryLang);
        var fontPrimaryChain = _fontResolver.ResolveChain(primaryLang, bindings);
        var fontSecondary = dualActive ? RenderModeDecider.EffectiveBinding(bindings, secondaryLang) : null;
        var fontSecondaryChain = dualActive ? _fontResolver.ResolveChain(secondaryLang, bindings) : [];

        var paperWidth = PrintPaperWidth.IsAllowed(crop.Printer.PaperWidth)
            ? crop.Printer.PaperWidth!
            : PrintPaperWidth.Mm58;
        var layout = PaperLayout.For(paperWidth);

        var tables = crop.Rows.Tables
            .Select(static t => (Id: SnapshotRowValues.GuidOrNull(t.Uid), Row: t))
            .Where(static pair => pair.Id is not null)
            .GroupBy(static pair => pair.Id!.Value)
            .ToDictionary(static g => g.Key, static g => g.First().Row);

        var rels = crop.Rows.TableRels
            .Where(static r => !SnapshotRowValues.BoolOrFalse(r.IsDeleted))
            .Select(static r => (OrderId: SnapshotRowValues.GuidOrNull(r.OrderId), TableId: SnapshotRowValues.GuidOrNull(r.TableId), Row: r))
            .Where(static pair => pair.OrderId is not null && pair.TableId is not null)
            .ToList();

        // ---- Items ----
        var itemTables = new List<IReadOnlyDictionary<string, string>>(crop.Items.Count);
        foreach (var item in crop.Items)
        {
            var detail = item.Detail;
            itemTables.Add(ResolveItemTableDisplay(detail, crop.Order, tables, rels, mainLang));
        }

        var items = new List<SnapshotItem>(crop.Items.Count);
        for (var index = 0; index < crop.Items.Count; index++)
        {
            var detail = crop.Items[index].Detail;
            var qty = crop.Items[index].Qty > 0m ? crop.Items[index].Qty : SnapshotRowValues.DecimalOr(detail.Qty);
            items.Add(new SnapshotItem
            {
                DetailId = SnapshotRowValues.GuidOrEmpty(detail.DetailId),
                LineNo = SnapshotRowValues.IntOr(detail.LineNo),
                DishName = SnapshotLocalizedValues.Required(detail.DishName, mainLang),
                Taste = SnapshotLocalizedValues.Parse(detail.Taste, mainLang),
                Method = SnapshotLocalizedValues.Parse(detail.Method, mainLang),
                Qty = qty,
                Unit = detail.Unit ?? string.Empty,
                Spec = string.IsNullOrEmpty(detail.Spec) ? null : detail.Spec,
                Remark = null,
                ComboLabel = BuildComboLabel(detail, mainLang),
                TableNo = itemTables[index],
                Flags = ItemFlags(detail),
            });
        }

        // ---- Meta：桌台显示名（联台 A05+A06）----
        // PRD KDS-12 §16.5 显示优先级：DiningTable.TableName → DiningTable.TableCode → OrderTableRel.TableCodeSnapshot。
        // 联台（同单多条 Active 关联）→ 按关联排序把各桌显示名用 '+' 连接（TableNo 与 TableNos 同值，TableNos 仅联台非空）。
        var activeRels = rels
            .Where(rel => rel.OrderId == SnapshotRowValues.GuidOrNull(crop.Order.OrderId)
                && string.Equals(rel.Row.Status, "Active", StringComparison.Ordinal))
            .OrderBy(rel => SnapshotRowValues.IntOr(rel.Row.SortOrderSnapshot))
            .ThenBy(rel => rel.TableId!.Value)
            .ToList();
        var orderTableDisplays = activeRels
            .Select(rel => DisplayOfTable(rel.TableId!.Value, null, rel.Row, tables, mainLang))
            .ToList();
        var isMultiTable = activeRels.Count > 1;
        var metaTableNo = isMultiTable
            ? JoinDisplays(orderTableDisplays, mainLang)
            : itemTables.Count > 0
                ? JoinDisplays(itemTables, mainLang)
                : JoinDisplays(orderTableDisplays, mainLang);
        var tableNos = isMultiTable ? metaTableNo : null;

        // ---- Meta：档口名 ----
        var stationRow = crop.Rows.Stations
            .Select(static s => (Id: SnapshotRowValues.GuidOrNull(s.Uid), Row: s))
            .FirstOrDefault(pair => pair.Id == crop.StationId)
            .Row;
        var stationName = SnapshotLocalizedValues.Required(stationRow?.Name, mainLang);

        var printTime = TruncateToSeconds(crop.PrintTime);
        var orderCreateTime = SnapshotRowValues.DateTimeOffsetOrNull(crop.Order.OrderCreateTime);
        var waitSeconds = orderCreateTime is null
            ? 0
            : Math.Max(0, (int)(printTime - orderCreateTime.Value).TotalSeconds);

        var meta = new SnapshotMeta
        {
            StoreName = store.StoreName ?? string.Empty,
            StationName = stationName,
            Stage = string.Equals(crop.Stage, PrintRuleStage.All, StringComparison.Ordinal) ? null : crop.Stage,
            TableNo = metaTableNo,
            TableNos = tableNos,
            PosOrderNo = crop.Order.PosOrderNo ?? string.Empty,
            OrderSeq = SnapshotRowValues.IntOr(crop.Order.OrderSeq),
            OperatorName = crop.OperatorName ?? string.Empty,
            PrintTime = printTime,
            OrderCreateTime = orderCreateTime,
            WaitDurationSeconds = waitSeconds,
            PrintIndex = crop.PrintIndex,
            Flags = MetaFlags(items),
        };

        // ---- Warnings ----
        var warnings = new List<string>();
        AddFontWarnings(warnings, fontPrimaryChain);
        if (dualActive)
            AddFontWarnings(warnings, fontSecondaryChain);
        if (dualActive)
        {
            var secondary = secondaryLang!;
            var missing = AnySecondaryMissing(meta, items, primaryLang, secondary, mainLang, defaultLang);
            if (missing)
                warnings.Add($"SecondaryMissing:{secondary}");
        }

        return new ContentSnapshot
        {
            SchemaVersion = SnapshotSchema.Version,
            TemplateKind = crop.Kind.ToString(),
            Template = new SnapshotTemplate
            {
                Uid = SnapshotRowValues.GuidOrEmpty(template.Uid),
                Version = SnapshotRowValues.IntOr(template.Version, 1),
                TasteLayout = string.IsNullOrWhiteSpace(template.TasteLayout) ? nameof(TemplateTasteLayout.OwnLine) : template.TasteLayout!,
                LangMode = langMode,
                DualLayout = dualLayout,
                FontBindingsJson = fontBindingsElement,
                BodyJson = bodyElement,
            },
            PaperWidth = paperWidth,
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
            Totals = new SnapshotTotals(crop.ItemCount, crop.TotalQty),
            Warnings = warnings,
        };
    }

    private static readonly JsonElement EmptyObjectJson = ParseJsonOrRaw("{}", null);

    /// <summary>截断到秒级（AGENTS：写库统一秒级精度；补打比对要求确定）。</summary>
    /// <param name="value">原始时刻。</param>
    public static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
        => new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

    /// <summary>解析模板 <c>FontBindingsJson</c> 为字典（非法 / 空 → 空字典 ⇒ 走 <c>DefaultForLang</c>）。</summary>
    /// <param name="json">绑定 JSON 原文。</param>
    public static IReadOnlyDictionary<string, string> ParseFontBindings(string? json)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
            return map;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return map;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(property.Name))
                    map[property.Name] = property.Value.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return map;
    }

    /// <summary>把库里的 JSON 文本转为 <see cref="JsonElement"/>；非法 JSON 冻结为字符串原文（不抛异常）。</summary>
    /// <param name="json">JSON 原文。</param>
    /// <param name="fallback">空值时的回退元素（<see langword="null"/> ⇒ 空对象 <c>{}</c>）。</param>
    public static JsonElement ParseJsonOrRaw(string? json, JsonElement? fallback)
    {
        if (string.IsNullOrWhiteSpace(json))
            return fallback ?? EmptyObjectJson;

        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(json);
        }
    }

    /// <summary>明细桌台显示名（定位到单台：用该明细的 <c>TableId</c>）。</summary>
    private static IReadOnlyDictionary<string, string> ResolveItemTableDisplay(
        SnapshotOrderDetailRow detail,
        SnapshotOrderRow order,
        IReadOnlyDictionary<Guid, SnapshotTableRow> tables,
        IReadOnlyList<(Guid? OrderId, Guid? TableId, SnapshotOrderTableRelRow Row)> rels,
        string mainLang)
    {
        var tableId = SnapshotRowValues.GuidOrNull(detail.TableId);
        var orderId = SnapshotRowValues.GuidOrNull(detail.OrderId) ?? SnapshotRowValues.GuidOrNull(order.OrderId);
        var rel = rels.FirstOrDefault(pair => pair.OrderId == orderId && pair.TableId == tableId).Row;
        return DisplayOfTable(tableId, detail, rel, tables, mainLang);
    }

    /// <summary>
    /// 桌台显示名（PRD KDS-12 §16.5 写死优先级）：<c>DiningTable.TableName</c>（本地化）→
    /// <c>DiningTable.TableCode</c> → <c>OrderTableRel.TableCodeSnapshot</c> → 明细 <c>TableNo</c>（POS 快照兜底）。
    /// </summary>
    private static IReadOnlyDictionary<string, string> DisplayOfTable(
        Guid? tableId,
        SnapshotOrderDetailRow? detail,
        SnapshotOrderTableRelRow? rel,
        IReadOnlyDictionary<Guid, SnapshotTableRow> tables,
        string mainLang)
    {
        SnapshotTableRow? table = null;
        if (tableId is not null)
            tables.TryGetValue(tableId.Value, out table);

        var name = SnapshotLocalizedValues.Parse(table?.TableName, mainLang);
        if (name is not null)
            return name;

        var code = !string.IsNullOrWhiteSpace(table?.TableCode)
            ? table!.TableCode
            : !string.IsNullOrWhiteSpace(rel?.TableCodeSnapshot)
                ? rel!.TableCodeSnapshot
                : detail?.TableNo;
        return string.IsNullOrWhiteSpace(code)
            ? SnapshotValues.EmptyLocalized
            : new Dictionary<string, string>(1, StringComparer.Ordinal) { [mainLang] = code! };
    }

    /// <summary>多个桌台显示名合并（联台 <c>A05+A06</c>；单台原样返回）。</summary>
    private static IReadOnlyDictionary<string, string> JoinDisplays(
        IReadOnlyList<IReadOnlyDictionary<string, string>> displays,
        string mainLang)
    {
        if (displays.Count == 0)
            return SnapshotValues.EmptyLocalized;
        if (displays.Count == 1)
            return displays[0];

        var langs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var display in displays)
        {
            foreach (var key in display.Keys)
                langs.Add(key);
        }

        if (langs.Count == 0)
            return SnapshotValues.EmptyLocalized;

        langs.Add(mainLang);
        var joined = new Dictionary<string, string>(langs.Count, StringComparer.Ordinal);
        foreach (var lang in langs)
        {
            var parts = new List<string>(displays.Count);
            foreach (var display in displays)
            {
                if (display.TryGetValue(lang, out var value) && !string.IsNullOrEmpty(value))
                {
                    parts.Add(value);
                }
                else if (display.TryGetValue(mainLang, out var mainValue) && !string.IsNullOrEmpty(mainValue))
                {
                    parts.Add(mainValue);
                }
            }

            if (parts.Count > 0)
                joined[lang] = string.Join("+", parts);
        }

        return joined.Count == 0 ? SnapshotValues.EmptyLocalized : joined;
    }

    /// <summary>套餐标注：<c>{ComboName} {ComboSeq}/{ComboItemTotal}</c>（<c>ComboNo</c> 空 ⇒ <see langword="null"/>）。</summary>
    private static IReadOnlyDictionary<string, string>? BuildComboLabel(SnapshotOrderDetailRow detail, string mainLang)
    {
        var hasComboNo = !string.IsNullOrWhiteSpace(detail.ComboNo);
        var names = SnapshotLocalizedValues.Parse(detail.ComboName, mainLang);
        if (!hasComboNo && names is null)
            return null;

        var seq = SnapshotRowValues.IntOr(detail.ComboSeq, 0);
        var total = SnapshotRowValues.IntOr(detail.ComboItemTotal, 0);
        var suffix = seq > 0 && total > 0 ? $"{seq}/{total}" : null;

        if (names is null)
            return suffix is null
                ? null
                : new Dictionary<string, string>(1, StringComparer.Ordinal) { [mainLang] = suffix };

        var label = new Dictionary<string, string>(names.Count, StringComparer.Ordinal);
        foreach (var (lang, name) in names)
        {
            var text = string.IsNullOrEmpty(name)
                ? (suffix ?? string.Empty)
                : (suffix is null ? name : $"{name} {suffix}");
            if (!string.IsNullOrEmpty(text))
                label[lang] = text;
        }

        return label.Count == 0 ? null : label;
    }

    /// <summary>单行标记串（退菜 / 赠菜 / 加急 / 催菜，固定顺序，"/" 连接）。</summary>
    private static string ItemFlags(SnapshotOrderDetailRow detail)
    {
        var flags = new List<string>(4);
        if (SnapshotRowValues.BoolOrFalse(detail.IsCancel) || SnapshotRowValues.DecimalOr(detail.VoidQty) > 0m)
            flags.Add("退菜");
        if (SnapshotRowValues.BoolOrFalse(detail.IsGift))
            flags.Add("赠菜");
        if (SnapshotRowValues.BoolOrFalse(detail.IsRush))
            flags.Add("加急");
        if (SnapshotRowValues.BoolOrFalse(detail.IsRemind))
            flags.Add("催菜");
        return flags.Count == 0 ? string.Empty : string.Join("/", flags);
    }

    /// <summary>整单标记串：聚合明细标记的并集（固定顺序去重）。</summary>
    private static string MetaFlags(IReadOnlyList<SnapshotItem> items)
    {
        var ordered = new[] { "退菜", "赠菜", "加急", "催菜" };
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.Flags))
                continue;
            foreach (var part in item.Flags.Split('/', StringSplitOptions.RemoveEmptyEntries))
                present.Add(part);
        }

        var flags = ordered.Where(present.Contains).ToList();
        return flags.Count == 0 ? string.Empty : string.Join("/", flags);
    }

    private void AddFontWarnings(List<string> warnings, IReadOnlyList<string> chain)
    {
        foreach (var fontId in chain)
        {
            if (string.IsNullOrEmpty(fontId))
                continue;
            if (_fontResolver.IsAvailable(fontId))
                continue;
            var warning = $"FontUnavailable:{fontId}";
            if (!warnings.Contains(warning, StringComparer.Ordinal))
                warnings.Add(warning);
        }
    }

    /// <summary>
    /// §6.2 副语言缺失判定：双语生效时，任一有主语言文本的本地化字段缺独立副语言译文（或译文与主语言逐字符相同）
    /// → 记一次 <c>SecondaryMissing:{SecondaryLang}</c>（整 job 去重）。
    /// </summary>
    private static bool AnySecondaryMissing(
        SnapshotMeta meta,
        IReadOnlyList<SnapshotItem> items,
        string primaryLang,
        string secondaryLang,
        string mainLang,
        string defaultLang)
    {
        var fields = new List<IReadOnlyDictionary<string, string>?>(2 + (items.Count * 5))
        {
            meta.StationName,
            meta.TableNo,
            meta.TableNos,
        };
        foreach (var item in items)
        {
            fields.Add(item.DishName);
            fields.Add(item.Taste);
            fields.Add(item.Method);
            fields.Add(item.ComboLabel);
            fields.Add(item.TableNo);
        }

        foreach (var field in fields)
        {
            if (field is null || field.Count == 0)
                continue;
            var localized = LayoutLocalizedText.From(field);
            var primary = localized.ResolvePrimary(primaryLang, mainLang, defaultLang);
            if (string.IsNullOrEmpty(primary))
                continue;
            var secondary = localized.ResolveSecondary(secondaryLang, primary);
            if (string.IsNullOrEmpty(secondary))
                return true;
        }

        return false;
    }
}

/// <summary>快照本地化字段解析（§6.2「纯字符串输入视作单语言值直接使用」+ §9.3「原样冻结全部语言键」）。</summary>
internal static class SnapshotLocalizedValues
{
    /// <summary>解析本地化字段；空值返回 <see langword="null"/>。</summary>
    /// <param name="raw">库里的原文（LocalizedText JSON 或纯文本）。</param>
    /// <param name="fallbackLang">纯文本输入冻结时使用的语言键（门店主语言）。</param>
    public static IReadOnlyDictionary<string, string>? Parse(string? raw, string fallbackLang)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('{'))
        {
            var parsed = TryParseObject(trimmed);
            if (parsed is not null)
                return parsed.Count == 0 ? null : parsed;
        }

        var lang = string.IsNullOrWhiteSpace(fallbackLang) ? FontCatalog.LangZhCn : fallbackLang;
        return new Dictionary<string, string>(1, StringComparer.Ordinal) { [lang] = raw };
    }

    /// <summary>解析本地化字段；空值返回空对象 <c>{}</c>（非空字段用 <c>Required</c> 语义）。</summary>
    /// <param name="raw">库里的原文。</param>
    /// <param name="fallbackLang">纯文本输入冻结时使用的语言键。</param>
    public static IReadOnlyDictionary<string, string> Required(string? raw, string fallbackLang)
        => Parse(raw, fallbackLang) ?? SnapshotValues.EmptyLocalized;

    private static Dictionary<string, string>? TryParseObject(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(property.Name))
                {
                    values[property.Name] = property.Value.GetString() ?? string.Empty;
                }
                else if (property.Value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }
                else
                {
                    // 非 string→string 契约 → 整份当纯文本（不猜结构、不丢内容）
                    return null;
                }
            }

            // 键序规范化（Ordinal 升序）：同一输入两次调用产出逐字节一致的 JSON
            return new Dictionary<string, string>(
                values.OrderBy(static pair => pair.Key, StringComparer.Ordinal).ToDictionary(static pair => pair.Key, static pair => pair.Value, StringComparer.Ordinal),
                StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            // 非法 UTF-16（孤立代理项）无法按 string 读出 → 整份当纯文本兜底（不抛异常、不中断划单事务）
            return null;
        }
    }
}
