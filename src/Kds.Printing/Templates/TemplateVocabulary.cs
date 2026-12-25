using System.Diagnostics.CodeAnalysis;

namespace Kds.Printing.Templates;

/// <summary>模板类型（<c>PrintTemplate.TemplateKind</c>，3 值）。</summary>
public enum TemplateKind
{
    /// <summary>整桌划菜汇总单（票样①）。</summary>
    OrderSummary,

    /// <summary>划菜汇总单（按品项，票样②）。</summary>
    ItemSummary,

    /// <summary>划菜单（单条明细，票样③）。</summary>
    ItemSlip,
}

/// <summary>做法排法（<c>PrintTemplate.TasteLayout</c>，3 值；表字段，不是树字段）。</summary>
public enum TemplateTasteLayout
{
    OwnLine,
    Column,
    Inline,
}

/// <summary>单/双语开关（<c>PrintTemplate.LangMode</c>，缺省 <see cref="Single"/>）。</summary>
public enum TemplateLangMode
{
    Single,
    Dual,
}

/// <summary>副语言排法（<c>PrintTemplate.DualLayout</c>，缺省 <see cref="SecondLine"/>）。</summary>
public enum TemplateDualLayout
{
    SecondLine,
    Parenthesis,
}

/// <summary>变量取值类型（设计 §4.3 类型列）。</summary>
public enum TemplateVariableKind
{
    /// <summary>文本（含本地化文本）。</summary>
    Text,

    /// <summary>小数（<c>Qty</c> / <c>TotalQty</c>）。</summary>
    Number,

    /// <summary>整数（<c>OrderSeq</c> / <c>ItemCount</c> / <c>PrintIndex</c>）。</summary>
    Integer,

    /// <summary>时间/时长（<c>OrderCreateTime</c> / <c>PrintTime</c> / <c>WaitDuration</c>）。</summary>
    Time,
}

/// <summary>变量表条目（设计 §4.3 全表）。</summary>
/// <param name="Name">变量名（<c>Var.Name</c> / <c>Text.Args</c> 值）。</param>
/// <param name="Kind">取值类型。</param>
/// <param name="IsLocalized">是否为 <c>LocalizedText</c> 变量（设计 §6.3 双语自动判定用）。</param>
public sealed record TemplateVariable(string Name, TemplateVariableKind Kind, bool IsLocalized);

/// <summary>
/// 模板树词表（设计 §4.2 / §4.3 / §4.4）：变量表、语言码、各 TemplateKind 的允许列集。
/// </summary>
public static class TemplateVocabulary
{
    /// <summary>模板树 schema 版本（V1 只认 1）。</summary>
    public const int SchemaVersion = 1;

    /// <summary>静态文本 key 必填前缀（设计 §4.4-2）。</summary>
    public const string KeyPrefix = "print.";

    /// <summary>基准语言（语言包存在性校验基准，设计 §4.4-2）。</summary>
    public const string BaseLang = "zh-CN";

    /// <summary>V1 支持的 BCP-47 语言码（设计 §4.4-5）。</summary>
    public static IReadOnlyList<string> SupportedLangs { get; } = ["zh-CN", "zh-TW", "en-US"];

    /// <summary>缺省 <c>LangMode</c>（DDL 默认 <c>'Single'</c>）。</summary>
    public const string DefaultLangMode = "Single";

    /// <summary>缺省 <c>DualLayout</c>（DDL 默认 <c>'SecondLine'</c>）。</summary>
    public const string DefaultDualLayout = "SecondLine";

    /// <summary>缺省 <c>FontBindingsJson</c>（DDL 默认 <c>'{}'</c>）。</summary>
    public const string DefaultFontBindingsJson = "{}";

    /// <summary>变量表全表（设计 §4.3，24 个变量）。</summary>
    public static IReadOnlyList<TemplateVariable> Variables { get; } =
    [
        new("StoreName", TemplateVariableKind.Text, false),
        new("StationName", TemplateVariableKind.Text, true),
        new("StageName", TemplateVariableKind.Text, true),
        new("TableNo", TemplateVariableKind.Text, true),
        new("TableNos", TemplateVariableKind.Text, true),
        new("PosOrderNo", TemplateVariableKind.Text, false),
        new("OrderSeq", TemplateVariableKind.Integer, false),
        new("DishName", TemplateVariableKind.Text, true),
        new("Qty", TemplateVariableKind.Number, false),
        new("Unit", TemplateVariableKind.Text, false),
        new("Spec", TemplateVariableKind.Text, false),
        new("Remark", TemplateVariableKind.Text, false),
        new("Taste", TemplateVariableKind.Text, true),
        new("Method", TemplateVariableKind.Text, true),
        new("DishNameWithTaste", TemplateVariableKind.Text, true),
        new("ComboLabel", TemplateVariableKind.Text, true),
        new("TotalQty", TemplateVariableKind.Number, false),
        new("ItemCount", TemplateVariableKind.Integer, false),
        new("OperatorName", TemplateVariableKind.Text, false),
        new("OrderCreateTime", TemplateVariableKind.Time, false),
        new("PrintTime", TemplateVariableKind.Time, false),
        new("WaitDuration", TemplateVariableKind.Time, false),
        new("Flags", TemplateVariableKind.Text, false),
        new("PrintIndex", TemplateVariableKind.Integer, false),
    ];

    private static readonly Dictionary<string, TemplateVariable> VariablesByName =
        Variables.ToDictionary(v => v.Name, StringComparer.Ordinal);

    /// <summary>变量名是否属于 §4.3 全表（严格：大小写敏感）。</summary>
    /// <param name="name">变量名。</param>
    public static bool IsKnownVariable(string? name) =>
        !string.IsNullOrEmpty(name) && VariablesByName.ContainsKey(name);

    /// <summary>按名取变量元数据。</summary>
    /// <param name="name">变量名。</param>
    /// <param name="variable">命中时的元数据。</param>
    public static bool TryGetVariable(string? name, [NotNullWhen(true)] out TemplateVariable? variable)
    {
        variable = null;
        return !string.IsNullOrEmpty(name) && VariablesByName.TryGetValue(name, out variable);
    }

    /// <summary>语言码是否为 V1 支持值（严格：大小写敏感）。</summary>
    /// <param name="lang">BCP-47 语言码。</param>
    public static bool IsSupportedLang(string? lang) =>
        !string.IsNullOrEmpty(lang) && SupportedLangs.Contains(lang, StringComparer.Ordinal);

    /// <summary>列名是否合法（<c>Dish/Table/Taste/Unit/Qty</c>）。</summary>
    /// <param name="col">列名。</param>
    public static bool IsKnownColumn(string? col) =>
        col is nameof(TemplateColumn.Dish)
            or nameof(TemplateColumn.Table)
            or nameof(TemplateColumn.Taste)
            or nameof(TemplateColumn.Unit)
            or nameof(TemplateColumn.Qty);

    /// <summary>
    /// 该 <see cref="TemplateKind"/> 允许的列集（设计 §4.4-3）。
    /// <para><c>ItemSlip</c> 不允许表格节点 → 空集；<c>OrderSummary</c> = Dish/Unit/Qty；
    /// <c>ItemSummary</c> = Table/Taste/Unit/Qty。</para>
    /// </summary>
    /// <param name="kind">模板类。</param>
    public static IReadOnlyList<TemplateColumn> AllowedColumns(TemplateKind kind) => kind switch
    {
        TemplateKind.OrderSummary => [TemplateColumn.Dish, TemplateColumn.Unit, TemplateColumn.Qty],
        TemplateKind.ItemSummary => [TemplateColumn.Table, TemplateColumn.Taste, TemplateColumn.Unit, TemplateColumn.Qty],
        _ => [],
    };

    /// <summary>解析 <c>TemplateKind</c> 字符串。</summary>
    public static bool TryParseTemplateKind(string? value, out TemplateKind kind) =>
        TryParseEnum(value, out kind);

    /// <summary>解析 <c>TasteLayout</c> 字符串。</summary>
    public static bool TryParseTasteLayout(string? value, out TemplateTasteLayout layout) =>
        TryParseEnum(value, out layout);

    /// <summary>解析 <c>LangMode</c> 字符串。</summary>
    public static bool TryParseLangMode(string? value, out TemplateLangMode mode) =>
        TryParseEnum(value, out mode);

    /// <summary>解析 <c>DualLayout</c> 字符串。</summary>
    public static bool TryParseDualLayout(string? value, out TemplateDualLayout layout) =>
        TryParseEnum(value, out layout);

    /// <summary>解析 <c>Collection</c> 字符串。</summary>
    public static bool TryParseRepeatCollection(string? value, out TemplateRepeatCollection collection) =>
        TryParseEnum(value, out collection);

    /// <summary>解析 <c>WrapRule</c> 字符串。</summary>
    public static bool TryParseWrapRule(string? value, out TemplateWrapRule rule) =>
        TryParseEnum(value, out rule);

    /// <summary>解析 <c>Variant</c> 字符串。</summary>
    public static bool TryParseItemNameVariant(string? value, out TemplateItemNameVariant variant) =>
        TryParseEnum(value, out variant);

    /// <summary>解析 <c>Align</c> 字符串。</summary>
    public static bool TryParseAlign(string? value, out TemplateAlign align) =>
        TryParseEnum(value, out align);

    // 严格枚举解析：只认 PascalCase 名称，不认数字/大小写变体/前后空白。
    private static bool TryParseEnum<TEnum>(string? value, out TEnum result)
        where TEnum : struct, Enum
    {
        result = default;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var name in Enum.GetNames<TEnum>())
        {
            if (string.Equals(name, value, StringComparison.Ordinal))
            {
                result = Enum.Parse<TEnum>(name, ignoreCase: false);
                return true;
            }
        }

        return false;
    }
}
