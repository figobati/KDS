namespace Kds.Printing.Layout;

using System.Text.Json;
using Kds.Printing.Fonts;
using Kds.Printing.Templates;

/// <summary>
/// 本地化文本（快照中冻结的 <c>{"zh-CN":"…","en-US":"…"}</c> 或纯字符串输入），
/// 按设计 §6.2 的解析链取主 / 副语言文本。
/// </summary>
public sealed class LayoutLocalizedText
{
    private readonly string? _plain;
    private readonly IReadOnlyDictionary<string, string>? _values;

    private LayoutLocalizedText(string? plain, IReadOnlyDictionary<string, string>? values)
    {
        _plain = plain;
        _values = values;
    }

    /// <summary>空值（主语言解析为 <c>""</c>，副语言恒缺失）。</summary>
    public static LayoutLocalizedText Empty { get; } = new(null, null);

    /// <summary>
    /// 纯字符串输入（§6.2「纯字符串输入视作单语言值直接使用」）：主语言原样取用，副语言视为缺失
    /// （无独立译文 → 抑制副语言文本）。
    /// </summary>
    /// <param name="text">文本。</param>
    public static LayoutLocalizedText Plain(string? text) =>
        string.IsNullOrEmpty(text) ? Empty : new(text, null);

    /// <summary>
    /// 多语言字典（快照 LocalizedText 对象）。键为 BCP-47 语言码；空值键被丢弃。
    /// </summary>
    /// <param name="values">语言码 → 文本。</param>
    public static LayoutLocalizedText From(IReadOnlyDictionary<string, string>? values)
    {
        if (values is null || values.Count == 0)
            return Empty;

        var copy = new Dictionary<string, string>(values.Count, StringComparer.Ordinal);
        foreach (var pair in values)
        {
            if (!string.IsNullOrEmpty(pair.Key) && !string.IsNullOrEmpty(pair.Value))
                copy[pair.Key] = pair.Value;
        }

        return copy.Count == 0 ? Empty : new LayoutLocalizedText(null, copy);
    }

    /// <summary>是否无任何文本。</summary>
    public bool IsEmpty =>
        (_plain is null || _plain.Length == 0)
        && (_values is null || _values.Count == 0);

    /// <summary>
    /// 枚举该本地化文本的全部字面值（纯字符串输入为单值；多语言字典为所有非空取值，按 key 字典序）。
    /// <para>
    /// 供渲染模式裁决检查「快照任一字面文本含 GB18030 无法编码字符」（设计 §7.2 <c>ForcedByEncoding</c>）。
    /// </para>
    /// </summary>
    public IReadOnlyList<string> AllValues()
    {
        if (_plain is not null)
            return [_plain];
        if (_values is null || _values.Count == 0)
            return [];

        var list = new List<string>(_values.Count);
        foreach (var key in _values.Keys.OrderBy(k => k, StringComparer.Ordinal))
            list.Add(_values[key]);
        return list;
    }

    /// <summary>
    /// 主语言解析（§6.2）：
    /// <c>json[PrimaryLang]</c> → <c>json[StoreMainLang]</c> → <c>json[StoreDefaultLang]</c> →
    /// 按 key 字典序第一个非空 → <c>""</c>。
    /// </summary>
    /// <param name="primaryLang">生效主语言。</param>
    /// <param name="storeMainLang">门店主语言（<c>StoreConfig.MainLang</c>）。</param>
    /// <param name="storeDefaultLang">门店缺省语言（<c>StoreConfig.DefaultLang</c>）。</param>
    public string ResolvePrimary(string? primaryLang, string? storeMainLang, string? storeDefaultLang)
    {
        if (_plain is not null)
            return _plain;
        if (_values is null || _values.Count == 0)
            return string.Empty;

        if (TryNonEmpty(primaryLang, out var value)
            || TryNonEmpty(storeMainLang, out value)
            || TryNonEmpty(storeDefaultLang, out value))
        {
            return value;
        }

        foreach (var key in _values.Keys.OrderBy(k => k, StringComparer.Ordinal))
        {
            if (!string.IsNullOrEmpty(_values[key]))
                return _values[key];
        }

        return string.Empty;
    }

    /// <summary>
    /// 副语言解析（§6.2）：<c>json[SecondaryLang]</c>；缺失、空、或与主语言结果逐字符相同
    /// （<c>string.Equals(ordinal)</c>）→ <see langword="null"/>（视为缺失 → 抑制副语言文本）。
    /// 纯字符串输入无独立译文 → 恒缺失。
    /// </summary>
    /// <param name="secondaryLang">生效副语言。</param>
    /// <param name="primaryText">主语言解析结果。</param>
    public string? ResolveSecondary(string? secondaryLang, string primaryText)
    {
        if (_plain is not null || _values is null || string.IsNullOrEmpty(secondaryLang))
            return null;
        if (!_values.TryGetValue(secondaryLang, out var value) || string.IsNullOrEmpty(value))
            return null;
        return string.Equals(value, primaryText, StringComparison.Ordinal) ? null : value;
    }

    private bool TryNonEmpty(string? lang, out string value)
    {
        if (!string.IsNullOrEmpty(lang) && _values!.TryGetValue(lang, out var found) && !string.IsNullOrEmpty(found))
        {
            value = found;
            return true;
        }

        value = string.Empty;
        return false;
    }
}

/// <summary>
/// 语言包集合（语言码 → key → 文本），供 <c>Text.Key</c> 与 <c>StageName</c> / <c>print.unit.default</c> 解析。
/// 回退链（§6.2）：目标语言 → 门店主语言 → 门店缺省语言 → <c>zh-CN</c> → key 原文（绝不空白/key 名）。
/// </summary>
public sealed class LayoutLanguagePacks
{
    private static readonly string[] FallbackOrder = ["zh-CN"];

    private readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _packs;

    /// <summary>构造语言包集合。</summary>
    /// <param name="packs">语言码 → (key → 文本)；<see langword="null"/> 等价空集。</param>
    public LayoutLanguagePacks(IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>>? packs)
    {
        var copy = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        if (packs is not null)
        {
            foreach (var pair in packs)
            {
                if (!string.IsNullOrEmpty(pair.Key) && pair.Value is not null)
                    copy[pair.Key] = pair.Value;
            }
        }

        _packs = copy;
    }

    /// <summary>空语言包集合（所有 key 解析回 key 原文）。</summary>
    public static LayoutLanguagePacks Empty { get; } = new(null);

    /// <summary>从一份语言包 JSON 文本构造（顶层对象：key → 字符串值；非字符串值忽略）。</summary>
    /// <param name="lang">语言码。</param>
    /// <param name="json">语言包 JSON 文本。</param>
    public static LayoutLanguagePacks FromJson(string lang, string json)
    {
        ArgumentNullException.ThrowIfNull(lang);
        ArgumentNullException.ThrowIfNull(json);

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("语言包文件顶层必须是 JSON 对象。");

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in document.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
                map[property.Name] = property.Value.GetString() ?? string.Empty;
        }

        return new LayoutLanguagePacks(new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal)
        {
            [lang] = map,
        });
    }

    /// <summary>合并另一组语言包（后者覆盖前者的同名语言码）。</summary>
    /// <param name="other">要并入的语言包。</param>
    public LayoutLanguagePacks With(LayoutLanguagePacks other)
    {
        ArgumentNullException.ThrowIfNull(other);
        var merged = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var pair in _packs)
            merged[pair.Key] = pair.Value;
        foreach (var pair in other._packs)
            merged[pair.Key] = pair.Value;
        return new LayoutLanguagePacks(merged);
    }

    /// <summary>
    /// 解析 key 在指定语言下的文本（回退链：<paramref name="lang"/> → <paramref name="storeMainLang"/>
    /// → <paramref name="storeDefaultLang"/> → <c>zh-CN</c> → key 原文）。
    /// </summary>
    /// <param name="key">语言包 key。</param>
    /// <param name="lang">目标语言。</param>
    /// <param name="storeMainLang">门店主语言。</param>
    /// <param name="storeDefaultLang">门店缺省语言。</param>
    public string Resolve(string key, string? lang, string? storeMainLang, string? storeDefaultLang)
    {
        ArgumentNullException.ThrowIfNull(key);

        foreach (var candidate in new[] { lang, storeMainLang, storeDefaultLang })
        {
            if (!string.IsNullOrEmpty(candidate)
                && _packs.TryGetValue(candidate, out var pack)
                && pack.TryGetValue(key, out var value)
                && !string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        foreach (var fallback in FallbackOrder)
        {
            if (_packs.TryGetValue(fallback, out var pack)
                && pack.TryGetValue(key, out var value)
                && !string.IsNullOrEmpty(value))
            {
                return value;
            }
        }

        return key;
    }
}

/// <summary>快照 <c>Meta</c>（设计 §4.3 变量表的非明细来源）。</summary>
public sealed record LayoutMeta
{
    /// <summary><c>StoreName</c>。</summary>
    public string StoreName { get; init; } = string.Empty;

    /// <summary><c>StationName</c>（本地化，触发档口）。</summary>
    public LayoutLocalizedText StationName { get; init; } = LayoutLocalizedText.Empty;

    /// <summary><c>Stage</c>（<c>Prep</c> / <c>Cook</c> / <c>Expo</c>；<c>StageName</c> 取语言包 <c>status.stage.{Stage}</c>）。</summary>
    public string? Stage { get; init; }

    /// <summary><c>TableNo</c>（桌台显示名，本地化）。</summary>
    public LayoutLocalizedText TableNo { get; init; } = LayoutLocalizedText.Empty;

    /// <summary><c>TableNos</c>（联台桌名，本地化）；为 <see langword="null"/> 时取 <see cref="TableNo"/>。</summary>
    public LayoutLocalizedText? TableNos { get; init; }

    /// <summary><c>PosOrderNo</c>。</summary>
    public string PosOrderNo { get; init; } = string.Empty;

    /// <summary><c>OrderSeq</c>。</summary>
    public int OrderSeq { get; init; }

    /// <summary><c>OperatorName</c>（送单人）。</summary>
    public string OperatorName { get; init; } = string.Empty;

    /// <summary><c>OrderCreateTime</c>。</summary>
    public DateTimeOffset? OrderCreateTime { get; init; }

    /// <summary><c>PrintTime</c>。</summary>
    public DateTimeOffset? PrintTime { get; init; }

    /// <summary><c>WaitDuration</c>（等待时长）。</summary>
    public TimeSpan? WaitDuration { get; init; }

    /// <summary><c>PrintIndex</c>。</summary>
    public int PrintIndex { get; init; } = 1;

    /// <summary><c>Flags</c>（退菜/赠菜/加急/催菜标记串）。</summary>
    public string Flags { get; init; } = string.Empty;
}

/// <summary>快照 <c>Items[]</c> 的一条明细（设计 §4.3 / §9.3）。</summary>
public sealed record LayoutItem
{
    /// <summary>明细 Uid。</summary>
    public Guid DetailId { get; init; }

    /// <summary>POS 行号。</summary>
    public int LineNo { get; init; }

    /// <summary><c>DishName</c>（本地化）。</summary>
    public LayoutLocalizedText DishName { get; init; } = LayoutLocalizedText.Empty;

    /// <summary><c>DishName</c> 主语言为空时的回退名（<c>MergeBaseName</c>，纯文本）。</summary>
    public string? MergeBaseName { get; init; }

    /// <summary><c>Taste</c>（做法，本地化或纯文本）。</summary>
    public LayoutLocalizedText Taste { get; init; } = LayoutLocalizedText.Empty;

    /// <summary><c>Method</c>（做法方式，本地化或纯文本）。</summary>
    public LayoutLocalizedText Method { get; init; } = LayoutLocalizedText.Empty;

    /// <summary><c>Qty</c> / <c>TotalQty</c>（本行份数）。</summary>
    public decimal Qty { get; init; }

    /// <summary><c>Unit</c>（空 ⇒ 语言包 <c>print.unit.default</c>）。</summary>
    public string Unit { get; init; } = string.Empty;

    /// <summary><c>Spec</c>。</summary>
    public string? Spec { get; init; }

    /// <summary><c>Remark</c>。</summary>
    public string? Remark { get; init; }

    /// <summary><c>ComboLabel</c>（本地化）。</summary>
    public LayoutLocalizedText ComboLabel { get; init; } = LayoutLocalizedText.Empty;

    /// <summary>该明细所在桌台显示名（本地化；<c>ItemSummary</c> 按桌台展开行用）。</summary>
    public LayoutLocalizedText TableNo { get; init; } = LayoutLocalizedText.Empty;

    /// <summary><c>Flags</c>（该行标记串）。</summary>
    public string Flags { get; init; } = string.Empty;
}

/// <summary>快照 <c>Totals</c>（设计 §4.3：<c>ItemCount</c> / <c>TotalQty</c> 的按模板口径值）。</summary>
/// <param name="ItemCount">涉及明细行数（OrderSummary）/ 涉及品项数（ItemSummary 恒 1）。</param>
/// <param name="TotalQty">本行份数（OrderSummary/ItemSlip）/ 该品项跨桌总份数（ItemSummary）。</param>
public sealed record LayoutTotals(int ItemCount = 0, decimal TotalQty = 0m);

/// <summary>
/// 布局输入文档（设计 §3.1 <c>ResolvedDocument</c> 的布局侧视图）：模板树 + 语言/字体/纸张配置
/// + 快照 Meta/Items/Totals + 语言包。由快照/渲染卡组装并喂给 <see cref="LayoutEngine"/>。
/// </summary>
public sealed class LayoutDocument
{
    /// <summary>模板树（<see cref="TemplateTree"/>，<c>TemplateParser</c> 解析结果）。</summary>
    public required TemplateTree Template { get; init; }

    /// <summary>模板类（决定 §3.5 列宽表与 Totals 口径）。</summary>
    public required TemplateKind TemplateKind { get; init; }

    /// <summary><c>PrintTemplate.TasteLayout</c>（表字段，默认 <see cref="TemplateTasteLayout.OwnLine"/>）。</summary>
    public TemplateTasteLayout TasteLayout { get; init; } = TemplateTasteLayout.OwnLine;

    /// <summary><c>PrintTemplate.LangMode</c>（默认 <see cref="TemplateLangMode.Single"/>）。</summary>
    public TemplateLangMode LangMode { get; init; } = TemplateLangMode.Single;

    /// <summary>生效主语言（<c>PrimaryLang ?? StoreConfig.MainLang</c>）。</summary>
    public string EffectivePrimaryLang { get; init; } = FontCatalog.LangZhCn;

    /// <summary>生效副语言（<c>LangMode = Dual</c> 时使用）。</summary>
    public string? SecondaryLang { get; init; }

    /// <summary><c>PrintTemplate.DualLayout</c>（默认 <see cref="TemplateDualLayout.SecondLine"/>）。</summary>
    public TemplateDualLayout DualLayout { get; init; } = TemplateDualLayout.SecondLine;

    /// <summary><c>FontBindingsJson</c> 反序列化结果（<c>FontCatalog</c> 默认绑定用空字典）。</summary>
    public IReadOnlyDictionary<string, string> FontBindings { get; init; } = new Dictionary<string, string>(0);

    /// <summary>纸宽取值（<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>）。</summary>
    public string PaperWidth { get; init; } = Rules.PrintPaperWidth.Mm58;

    /// <summary>输出模式（Image / EscPos；布局只决定度量口径与 run 字体标识）。</summary>
    public PrintRenderMode RenderMode { get; init; } = PrintRenderMode.Image;

    /// <summary><c>StoreConfig.MainLang</c>（主语言解析链第二级）。</summary>
    public string StoreMainLang { get; init; } = FontCatalog.LangZhCn;

    /// <summary><c>StoreConfig.DefaultLang</c>（主语言解析链第三级）。</summary>
    public string StoreDefaultLang { get; init; } = FontCatalog.LangZhCn;

    /// <summary>语言包集合（<c>Text.Key</c> / <c>print.header.*</c> / <c>print.unit.default</c> / <c>status.stage.*</c>）。</summary>
    public LayoutLanguagePacks LanguagePacks { get; init; } = LayoutLanguagePacks.Empty;

    /// <summary>快照 Meta。</summary>
    public LayoutMeta Meta { get; init; } = new();

    /// <summary>本轮聚合明细集合（<c>Repeat.Items</c> / <c>Repeat.TableRows</c> 的遍历源）。</summary>
    public IReadOnlyList<LayoutItem> Items { get; init; } = [];

    /// <summary>快照 Totals。</summary>
    public LayoutTotals Totals { get; init; } = new();
}
