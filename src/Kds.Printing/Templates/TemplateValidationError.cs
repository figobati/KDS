namespace Kds.Printing.Templates;

/// <summary>
/// 模板校验错误（设计 §4.4）：<see cref="Reason"/> 为契约字符串（<c>Reason=...</c> 原样返回给管理端），
/// <see cref="Path"/> 指向出错节点/属性（如 <c>Root.Children[4].Props.Size</c>），无节点定位时为 null。
/// </summary>
/// <param name="Reason">契约 Reason 字符串（取值见 <see cref="TemplateValidationReasons"/>）。</param>
/// <param name="Path">出错位置（诊断用，可为 null）。</param>
public sealed record TemplateValidationError(string Reason, string? Path = null);

/// <summary>
/// 模板校验 Reason 契约常量（设计 §4.4 逐条照抄；参数化后缀由本类工厂方法拼装）。
/// </summary>
public static class TemplateValidationReasons
{
    // ── §4.4-1 BodyJson 结构 / 节点 / Props（设计未定名的结构错误，统一以 Template 前缀命名） ──

    /// <summary><c>BodyJson</c> 为空或不是合法 JSON 对象。</summary>
    public const string BodyInvalid = "TemplateBodyInvalid";

    /// <summary><c>SchemaVersion</c> 不是受支持的值（V1 只认 1）——格式 <c>TemplateSchemaVersionUnsupported:{version}</c>。</summary>
    public const string SchemaVersionUnsupported = "TemplateSchemaVersionUnsupported";

    /// <summary>必填属性缺失——格式 <c>TemplatePropRequired:{prop}</c>。</summary>
    public const string PropRequired = "TemplatePropRequired";

    /// <summary>属性取值/类型不合法——格式 <c>TemplatePropInvalid:{prop}</c>。</summary>
    public const string PropInvalid = "TemplatePropInvalid";

    /// <summary>未知属性——格式 <c>TemplatePropUnknown:{prop}</c>。</summary>
    public const string PropUnknown = "TemplatePropUnknown";

    /// <summary>未知节点类型——格式 <c>TemplateNodeUnknown:{type}</c>（设计 §4.2）。</summary>
    public const string NodeUnknown = "TemplateNodeUnknown";

    /// <summary>V1 未实现节点（Barcode/Qr）——格式 <c>TemplateNodeUnsupported:{type}</c>（设计 §4.2 / C9 / Q5）。</summary>
    public const string NodeUnsupported = "TemplateNodeUnsupported";

    // ── §4.4-2 变量 / 语言包 key ────────────────────────────────────────────

    /// <summary>未知变量——格式 <c>TemplateVariableUnknown:{name}</c>（设计 §4.3 末）。</summary>
    public const string VariableUnknown = "TemplateVariableUnknown";

    /// <summary>未知语言包 key——格式 <c>TemplateKeyUnknown:{key}</c>（设计 §4.4-2）。</summary>
    public const string KeyUnknown = "TemplateKeyUnknown";

    // ── §4.4-3 列宽超限 ─────────────────────────────────────────────────────

    /// <summary>列不在该 TemplateKind 允许列集内——格式 <c>TemplateColumnNotAllowed:{col}</c>（设计 §4.4-3）。</summary>
    public const string ColumnNotAllowed = "TemplateColumnNotAllowed";

    // ── §4.4-4 模板字段枚举（设计未定名，统一以字段名命名） ────────────────

    /// <summary><c>TemplateKind</c> 不在 3 值内——格式 <c>TemplateKindInvalid:{value}</c>。</summary>
    public const string TemplateKindInvalid = "TemplateKindInvalid";

    /// <summary><c>TasteLayout</c> 不在 3 值内——格式 <c>TasteLayoutInvalid:{value}</c>。</summary>
    public const string TasteLayoutInvalid = "TasteLayoutInvalid";

    /// <summary><c>LangMode</c> 不是 Single/Dual——格式 <c>LangModeInvalid:{value}</c>。</summary>
    public const string LangModeInvalid = "LangModeInvalid";

    /// <summary><c>DualLayout</c> 不是 SecondLine/Parenthesis——格式 <c>DualLayoutInvalid:{value}</c>。</summary>
    public const string DualLayoutInvalid = "DualLayoutInvalid";

    // ── 绑定层（PrintRule）语言校验共用 Reason（设计 §4.4-5 / B23） ───────────
    // 模板语言无关后，这组 Reason 由 PrintRule 保存校验（PrintRuleSaveValidator）抛出；
    // 契约串只增不改，常量位置保留在模板校验契约类下供两端共用。

    /// <summary><c>LangMode=Dual</c> 时 <c>PrintRule.SecondaryLang</c> 未填（设计 §4.4-5 / B23）。</summary>
    public const string SecondaryLangRequired = "SecondaryLangRequired";

    /// <summary><c>PrintRule.SecondaryLang</c> 与生效 <c>PrimaryLang</c> 相同（设计 §4.4-5 / B23）。</summary>
    public const string SecondaryLangSameAsPrimary = "SecondaryLangSameAsPrimary";

    /// <summary>语言码不受支持——格式 <c>LangNotSupported:{code}</c>（设计 §4.4-5）。</summary>
    public const string LangNotSupported = "LangNotSupported";

    // ── §4.4-6 / §4.4-7 字体绑定 ────────────────────────────────────────────

    /// <summary>未知字体——格式 <c>FontUnknown:{id}</c>（设计 §4.4-6）。</summary>
    public const string FontUnknown = "FontUnknown";

    /// <summary>字体不含绑定语言的覆盖——格式 <c>FontLangUnsupported:{fontId}:{lang}</c>（设计 §4.4-6）。</summary>
    public const string FontLangUnsupported = "FontLangUnsupported";

    /// <summary>字体文件不在本机（仅 Warning，不拒绝保存）——格式 <c>FontUnavailable:{fontId}</c>（设计 §4.4-7）。</summary>
    public const string FontUnavailable = "FontUnavailable";

    /// <summary><c>TemplateSchemaVersionUnsupported:{version}</c>。</summary>
    public static string SchemaVersionUnsupportedFor(object? version) => $"{SchemaVersionUnsupported}:{version}";

    /// <summary><c>TemplatePropRequired:{prop}</c>。</summary>
    public static string Required(string prop) => $"{PropRequired}:{prop}";

    /// <summary><c>TemplatePropInvalid:{prop}</c>。</summary>
    public static string Invalid(string prop) => $"{PropInvalid}:{prop}";

    /// <summary><c>TemplatePropUnknown:{prop}</c>。</summary>
    public static string UnknownProp(string prop) => $"{PropUnknown}:{prop}";

    /// <summary><c>TemplateNodeUnknown:{type}</c>。</summary>
    public static string UnknownNode(string? type) => $"{NodeUnknown}:{type}";

    /// <summary><c>TemplateNodeUnsupported:{type}</c>（<c>Barcode</c> / <c>Qr</c>）。</summary>
    public static string UnsupportedNode(string type) => $"{NodeUnsupported}:{type}";

    /// <summary><c>TemplateVariableUnknown:{name}</c>。</summary>
    public static string UnknownVariable(string name) => $"{VariableUnknown}:{name}";

    /// <summary><c>TemplateKeyUnknown:{key}</c>。</summary>
    public static string UnknownKey(string? key) => $"{KeyUnknown}:{key}";

    /// <summary><c>TemplateColumnNotAllowed:{col}</c>。</summary>
    public static string ColumnNotAllowedFor(string col) => $"{ColumnNotAllowed}:{col}";

    /// <summary><c>TemplateKindInvalid:{value}</c>。</summary>
    public static string TemplateKindInvalidFor(string? value) => $"{TemplateKindInvalid}:{value}";

    /// <summary><c>TasteLayoutInvalid:{value}</c>。</summary>
    public static string TasteLayoutInvalidFor(string? value) => $"{TasteLayoutInvalid}:{value}";

    /// <summary><c>LangModeInvalid:{value}</c>。</summary>
    public static string LangModeInvalidFor(string? value) => $"{LangModeInvalid}:{value}";

    /// <summary><c>DualLayoutInvalid:{value}</c>。</summary>
    public static string DualLayoutInvalidFor(string? value) => $"{DualLayoutInvalid}:{value}";

    /// <summary><c>LangNotSupported:{code}</c>。</summary>
    public static string LangNotSupportedFor(string? code) => $"{LangNotSupported}:{code}";

    /// <summary><c>FontUnknown:{id}</c>。</summary>
    public static string FontUnknownFor(string? id) => $"{FontUnknown}:{id}";

    /// <summary><c>FontLangUnsupported:{fontId}:{lang}</c>。</summary>
    public static string FontLangUnsupportedFor(string fontId, string lang) => $"{FontLangUnsupported}:{fontId}:{lang}";

    /// <summary><c>FontUnavailable:{fontId}</c>（Warning）。</summary>
    public static string FontUnavailableFor(string fontId) => $"{FontUnavailable}:{fontId}";
}
