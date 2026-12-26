namespace Kds.Printing.Snapshot;

using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

/// <summary>
/// 快照（设计 §9.3 全文 JSON）：冻结内容 + 模板副本 + 语言 + 字体 + 渲染模式裁决。
/// <para>
/// 写入 <c>PrintJob.ContentSnapshot</c>（TEXT）；补打（<c>ReRender=false</c>）直接复用本 JSON，
/// 不重读库、不重解析 —— POS 事后改名 / 模板改版都不影响已入队单据（§9.3 / §6.4 / B15）。
/// </para>
/// <para>
/// 本地化字段（<c>StationName</c> / <c>TableNo</c> / <c>DishName</c> / <c>Taste</c> / <c>Method</c> /
/// <c>ComboLabel</c> / 明细 <c>TableNo</c>）存**全部已有语言键**（<c>{"zh-CN":"…","en-US":"…"}</c>，原样冻结）；
/// 渲染期才按 <see cref="SnapshotLang"/> 选语言（§6.2）。快照不放任何凭据（无 <c>DeviceKey</c> / <c>ApiKey</c>）。
/// </para>
/// </summary>
public sealed record ContentSnapshot
{
    /// <summary>快照 schema 版本（V1 只认 1）。</summary>
    public int SchemaVersion { get; init; } = SnapshotSchema.Version;

    /// <summary>模板类：<c>OrderSummary</c> / <c>ItemSummary</c> / <c>ItemSlip</c>。</summary>
    public required string TemplateKind { get; init; }

    /// <summary>模板整树副本（不靠 <c>TemplateId + Version</c> 回查：模板原地改版、旧版不留存）。</summary>
    public required SnapshotTemplate Template { get; init; }

    /// <summary>纸宽：<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>（取自 <c>PrinterConfig.PaperWidth</c>）。</summary>
    public required string PaperWidth { get; init; }

    /// <summary>版面基线（列数 / 位图宽 / 列宽 dots）。</summary>
    public required SnapshotPage Page { get; init; }

    /// <summary>语言（单/双语）。</summary>
    public required SnapshotLang Lang { get; init; }

    /// <summary>字体（按语言绑定 + 回退链）。</summary>
    public required SnapshotFonts Fonts { get; init; }

    /// <summary>渲染模式生效值（<c>Image</c> / <c>EscPos</c>，写 <c>PrintJob.RenderMode</c>）。</summary>
    public string RenderMode { get; init; } = "Image";

    /// <summary>裁决原因（<c>Printer</c> / <c>ForcedByFont</c> / …，写 <c>PrintJob.RenderModeSource</c>）。</summary>
    public string RenderModeSource { get; init; } = "Printer";

    /// <summary>票头元信息。</summary>
    public required SnapshotMeta Meta { get; init; }

    /// <summary>本轮聚合明细集合。</summary>
    public IReadOnlyList<SnapshotItem> Items { get; init; } = [];

    /// <summary>合计（按模板口径）。</summary>
    public SnapshotTotals Totals { get; init; } = new();

    /// <summary>快照期告警（<c>FontUnavailable:{FontId}</c> / <c>SecondaryMissing:{SecondaryLang}</c>，同 job 去重）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>
    /// 快照中全部字面文本（<c>Meta</c> / <c>Items</c> 的纯文本与 <c>LocalizedText</c> 全语言取值），
    /// 供渲染模式裁决检查「任一字面文本含 GB18030 无法编码字符」（设计 §7.2 <c>ForcedByEncoding</c>）。
    /// </summary>
    /// <returns>非空字面文本（保序）。</returns>
    public IReadOnlyList<string> AllLiteralTexts()
    {
        var texts = new List<string>();

        Add(texts, Meta.StoreName);
        AddLocalized(texts, Meta.StationName);
        AddLocalized(texts, Meta.TableNo);
        AddLocalized(texts, Meta.TableNos);
        Add(texts, Meta.PosOrderNo);
        Add(texts, Meta.OperatorName);
        Add(texts, Meta.Flags);

        foreach (var item in Items)
        {
            AddLocalized(texts, item.DishName);
            AddLocalized(texts, item.Taste);
            AddLocalized(texts, item.Method);
            Add(texts, item.Unit);
            Add(texts, item.Spec);
            Add(texts, item.Remark);
            AddLocalized(texts, item.ComboLabel);
            AddLocalized(texts, item.TableNo);
            Add(texts, item.Flags);
        }

        return texts;

        static void Add(List<string> target, string? value)
        {
            if (!string.IsNullOrEmpty(value))
                target.Add(value);
        }

        static void AddLocalized(List<string> target, IReadOnlyDictionary<string, string>? values)
        {
            if (values is null || values.Count == 0)
                return;
            foreach (var key in values.Keys.OrderBy(static k => k, StringComparer.Ordinal))
            {
                var value = values[key];
                if (!string.IsNullOrEmpty(value))
                    target.Add(value);
            }
        }
    }
}

/// <summary>快照 schema 常量。</summary>
public static class SnapshotSchema
{
    /// <summary>快照 schema 版本（V1 = 1）。</summary>
    public const int Version = 1;
}

/// <summary>快照里的模板副本（设计 §9.3 <c>Template</c>）。</summary>
public sealed record SnapshotTemplate
{
    /// <summary>模板 <c>Uid</c>（仅作溯源）。</summary>
    public required Guid Uid { get; init; }

    /// <summary>模板 <c>Version</c>（仅作溯源）。</summary>
    public required int Version { get; init; }

    /// <summary><c>PrintTemplate.TasteLayout</c>：<c>OwnLine</c> / <c>Column</c> / <c>Inline</c>。</summary>
    public required string TasteLayout { get; init; }

    /// <summary><c>PrintTemplate.LangMode</c>：<c>Single</c> / <c>Dual</c>。</summary>
    public required string LangMode { get; init; }

    /// <summary><c>PrintTemplate.PrimaryLang</c>（空 ⇒ 门店 <c>MainLang</c>）。</summary>
    public string? PrimaryLang { get; init; }

    /// <summary><c>PrintTemplate.SecondaryLang</c>（<c>Dual</c> 时非空）。</summary>
    public string? SecondaryLang { get; init; }

    /// <summary><c>PrintTemplate.DualLayout</c>：<c>SecondLine</c> / <c>Parenthesis</c>。</summary>
    public required string DualLayout { get; init; }

    /// <summary><c>FontBindingsJson</c> 解析后的 JSON 对象（<c>{}</c> ⇒ 走 <c>DefaultForLang</c>）。</summary>
    public required JsonElement FontBindingsJson { get; init; }

    /// <summary><c>BodyJson</c> 解析后的模板树 JSON（解析失败时原样冻结为字符串，不抛异常）。</summary>
    public required JsonElement BodyJson { get; init; }
}

/// <summary>版面基线（设计 §9.3 <c>Page</c>）。</summary>
/// <param name="Columns">半角列数（58mm=32 / 76mm=40 / 80mm=48）。</param>
/// <param name="WidthDots">位图宽度（dots）。</param>
/// <param name="ColDot">每列宽（dots，恒 12）。</param>
public sealed record SnapshotPage(int Columns, int WidthDots, int ColDot);

/// <summary>快照语言（设计 §6.4 / §9.3 <c>Lang</c>）。</summary>
public sealed record SnapshotLang
{
    /// <summary><c>Single</c> / <c>Dual</c>（模板 <c>LangMode</c> 的生效值）。</summary>
    public required string Mode { get; init; }

    /// <summary>生效主语言（<c>PrimaryLang ?? StoreConfig.MainLang</c>）。</summary>
    public required string Primary { get; init; }

    /// <summary>生效副语言（仅 <c>Dual</c> 有意义，否则 <see langword="null"/>）。</summary>
    public string? Secondary { get; init; }

    /// <summary>副语言排法：<c>SecondLine</c> / <c>Parenthesis</c>。</summary>
    public required string DualLayout { get; init; }

    /// <summary>
    /// 副语言缺失静默抑制位（设计 §6.4 只给出默认值 <see langword="false"/>，未定义触发条件；
    /// 本卡固定输出 <see langword="false"/> 并保留字段名 —— 副语言抑制恒生效，缺失告警走 <see cref="ContentSnapshot.Warnings"/>）。
    /// </summary>
    public bool QuietSecondary { get; init; }
}

/// <summary>快照字体（设计 §5.1 / §6.4 / §9.3 <c>Fonts</c>）。</summary>
public sealed record SnapshotFonts
{
    /// <summary>主语言生效绑定（<c>binding[Primary]</c> → <c>binding["*"]</c> → <c>DefaultForLang</c>）。</summary>
    public required string Primary { get; init; }

    /// <summary>副语言生效绑定（单语为 <see langword="null"/>）。</summary>
    public string? Secondary { get; init; }

    /// <summary>主语言回退链（<c>ResolveChain</c>：绑定 → 随包 Noto → <c>NotoSansSC</c> / <c>NotoSansLatin</c>，不含 <c>Builtin</c>）。</summary>
    public IReadOnlyList<string> PrimaryChain { get; init; } = [];

    /// <summary>副语言回退链（单语为空）。</summary>
    public IReadOnlyList<string> SecondaryChain { get; init; } = [];
}

/// <summary>快照 <c>Meta</c>（设计 §4.3 变量表 + §9.3）。</summary>
public sealed record SnapshotMeta
{
    /// <summary><c>StoreConfig.StoreName</c>。</summary>
    public string StoreName { get; init; } = string.Empty;

    /// <summary>触发档口名（<c>Station.Name</c>，本地化）。</summary>
    public IReadOnlyDictionary<string, string> StationName { get; init; } = SnapshotValues.EmptyLocalized;

    /// <summary>阶段（<c>Prep</c> / <c>Cook</c> / <c>Expo</c>；二态门店 <c>*</c> 为 <see langword="null"/>）。</summary>
    public string? Stage { get; init; }

    /// <summary>桌台显示名（<c>TableName</c> → <c>TableCode</c>；联台 <c>A05+A06</c>，本地化）。</summary>
    public IReadOnlyDictionary<string, string> TableNo { get; init; } = SnapshotValues.EmptyLocalized;

    /// <summary>联台桌名（本地化；单台为 <see langword="null"/> ⇒ 渲染取 <see cref="TableNo"/>）。</summary>
    public IReadOnlyDictionary<string, string>? TableNos { get; init; }

    /// <summary><c>OrderHeader.PosOrderNo</c>。</summary>
    public string PosOrderNo { get; init; } = string.Empty;

    /// <summary>当日订单序号（<c>OrderHeader</c> 无该列，由同 <c>BusinessDate</c> 内订单序派生，见 <c>SnapshotReader</c>）。</summary>
    public int OrderSeq { get; init; }

    /// <summary>送单人（<c>hint.OperatorName</c> → 空）。</summary>
    public string OperatorName { get; init; } = string.Empty;

    /// <summary>快照生成时刻（秒级）。</summary>
    public DateTimeOffset? PrintTime { get; init; }

    /// <summary><c>OrderHeader.OrderCreateTime</c>。</summary>
    public DateTimeOffset? OrderCreateTime { get; init; }

    /// <summary>等待时长（秒，<c>PrintTime - OrderCreateTime</c>，非负）。</summary>
    public int WaitDurationSeconds { get; init; }

    /// <summary>自动任务恒 1（补打 <c>MAX+1</c> 在补打卡）。</summary>
    public int PrintIndex { get; init; } = 1;

    /// <summary>标记串（退菜/赠菜/加急/催菜，空则 <c>""</c>）。</summary>
    public string Flags { get; init; } = string.Empty;
}

/// <summary>快照 <c>Items[]</c> 的一条明细（设计 §9.3）。</summary>
public sealed record SnapshotItem
{
    /// <summary>明细 <c>Uid</c>。</summary>
    public Guid DetailId { get; init; }

    /// <summary>POS 行号。</summary>
    public int LineNo { get; init; }

    /// <summary>菜名（本地化，全部语言键）。</summary>
    public IReadOnlyDictionary<string, string> DishName { get; init; } = SnapshotValues.EmptyLocalized;

    /// <summary>做法（本地化；空为 <see langword="null"/>）。</summary>
    public IReadOnlyDictionary<string, string>? Taste { get; init; }

    /// <summary>方式（本地化；空为 <see langword="null"/>）。</summary>
    public IReadOnlyDictionary<string, string>? Method { get; init; }

    /// <summary>本次份数（<c>hint.Qty</c>，无则 <c>OrderDetail.Qty</c>）。</summary>
    public decimal Qty { get; init; }

    /// <summary>单位（空 ⇒ 渲染期取语言包 <c>print.unit.default</c>）。</summary>
    public string Unit { get; init; } = string.Empty;

    /// <summary>规格。</summary>
    public string? Spec { get; init; }

    /// <summary>备注（<c>OrderDetail</c> 无该列，恒 <see langword="null"/>，按 §9.3 契约保留字段）。</summary>
    public string? Remark { get; init; }

    /// <summary>套餐标注（本地化；<c>ComboNo</c> 空 ⇒ <see langword="null"/>）。</summary>
    public IReadOnlyDictionary<string, string>? ComboLabel { get; init; }

    /// <summary>该明细所在桌台显示名（本地化；<c>ItemSummary</c> 按桌台展开行用）。</summary>
    public IReadOnlyDictionary<string, string> TableNo { get; init; } = SnapshotValues.EmptyLocalized;

    /// <summary>该行标记串（退菜/赠菜/加急/催菜）。</summary>
    public string Flags { get; init; } = string.Empty;
}

/// <summary>快照 <c>Totals</c>（设计 §4.3 / §9.3）。</summary>
/// <param name="ItemCount">涉及明细行数（<c>OrderSummary</c>）/ 涉及品项数（<c>ItemSummary</c> 恒 1）/ 1（<c>ItemSlip</c>）。</param>
/// <param name="TotalQty">本行份数（<c>OrderSummary</c> / <c>ItemSlip</c>）/ 该品项本次总份数（<c>ItemSummary</c>）。</param>
public sealed record SnapshotTotals(int ItemCount = 0, decimal TotalQty = 0m);

/// <summary>快照公共常量/空值。</summary>
public static class SnapshotValues
{
    /// <summary>空本地化对象（<c>{}</c>）。</summary>
    public static IReadOnlyDictionary<string, string> EmptyLocalized { get; } =
        new Dictionary<string, string>(0, StringComparer.Ordinal);
}

/// <summary>
/// 快照 JSON 序列化口径（<c>PrintJob.ContentSnapshot</c>）：中文原样 UTF-8（与 <c>LocalizedText</c> 落库同口径），
/// 不忽略 <see langword="null"/>（§9.3 契约里 <c>Secondary</c> / <c>Taste</c> / <c>Method</c> 等按 <c>null</c> 显式输出）。
/// </summary>
public static class ContentSnapshotJson
{
    /// <summary>序列化选项（PascalCase 属性名即契约字段名，字典键原样保留）。</summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>序列化成 <c>PrintJob.ContentSnapshot</c> 文本。</summary>
    /// <param name="snapshot">快照。</param>
    public static string Serialize(ContentSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return JsonSerializer.Serialize(snapshot, Options);
    }

    /// <summary>反序列化（补打 <c>ReRender=false</c> / 渲染期读快照）。</summary>
    /// <param name="json">快照 JSON 文本。</param>
    public static ContentSnapshot? Deserialize(string? json)
        => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ContentSnapshot>(json, Options);
}
