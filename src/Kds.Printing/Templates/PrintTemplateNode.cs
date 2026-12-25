namespace Kds.Printing.Templates;

/// <summary>模板树节点类型（设计 §4.2，V1 封闭 11 种）。</summary>
public enum TemplateNodeType
{
    /// <summary>纵向堆叠子节点。</summary>
    Column,

    /// <summary>横向并排子节点（内联，共用 baseline）。</summary>
    Row,

    /// <summary>静态文本（语言包 key + 占位符 Args）。</summary>
    Text,

    /// <summary>变量输出。</summary>
    Var,

    /// <summary>分隔线（Char 重复铺满整行）。</summary>
    Divider,

    /// <summary>空行。</summary>
    Spacer,

    /// <summary>循环集合（Items / TableRows）。</summary>
    Repeat,

    /// <summary>表头行。</summary>
    TableHeader,

    /// <summary>明细行。</summary>
    TableRow,

    /// <summary>做法续行（TasteLayout=OwnLine 用）。</summary>
    TasteLine,

    /// <summary>大字号块（ItemSlip 用）。</summary>
    ItemNameBlock,
}

/// <summary>对齐方式（通用 Props <c>Align</c>，缺省 <see cref="Left"/>）。</summary>
public enum TemplateAlign
{
    Left,
    Center,
    Right,
}

/// <summary><c>Repeat.Collection</c> 取值。</summary>
public enum TemplateRepeatCollection
{
    /// <summary>本轮聚合明细集合。</summary>
    Items,

    /// <summary><c>ItemSummary</c> 按桌台展开行。</summary>
    TableRows,
}

/// <summary>表格列（<c>TableHeader/TableRow.Columns</c> 元素）。</summary>
public enum TemplateColumn
{
    Dish,
    Table,
    Taste,
    Unit,
    Qty,
}

/// <summary><c>TableRow.WrapRule</c> 取值（缺省 <see cref="Auto"/>）。</summary>
public enum TemplateWrapRule
{
    Auto,
    Never,
}

/// <summary><c>ItemNameBlock.Variant</c> 取值。</summary>
public enum TemplateItemNameVariant
{
    Dish,
    Table,
    DishWithTaste,
}

/// <summary>
/// 一类模板树（设计 §4.2）：<c>BodyJson</c> 解析结果。
/// </summary>
/// <param name="SchemaVersion">模板树 schema 版本（V1 恒为 1）。</param>
/// <param name="Root">根节点。</param>
public sealed record TemplateTree(int SchemaVersion, PrintTemplateNode Root);

/// <summary>
/// 模板树节点（设计 §4.2）。11 种节点共用同一节点类：公共 Props + 各节点专有 Props 按
/// <see cref="Type"/> 取用（未用到的专有字段保持缺省值）。
/// <para>通用 Props 缺省值：<c>Size = 0</c>、<c>Align = Left</c>、<c>IndentCols = 0</c>、
/// <c>SuppressWhenEmpty = true</c>、<c>Dual = null</c>（自动，见设计 §6.3）。</para>
/// </summary>
public sealed class PrintTemplateNode
{
    /// <summary>Var.Format 的缺省日期时间格式（设计 §4.2）。</summary>
    public const string DefaultDateFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>Divider.Char 的缺省值（设计 §4.2）。</summary>
    public const string DefaultDividerChar = "- ";

    /// <summary>TasteLine.Prefix 的缺省值（设计 §4.2）。</summary>
    public const string DefaultTastePrefix = "-";

    /// <summary>Text.Args 为空时的共享空字典。</summary>
    public static readonly IReadOnlyDictionary<string, string> EmptyArgs =
        new Dictionary<string, string>(0);

    /// <summary>空列集合。</summary>
    public static readonly IReadOnlyList<TemplateColumn> EmptyColumns = [];

    // ── 结构 ────────────────────────────────────────────────────────────────

    /// <summary>节点类型（11 种之一）。</summary>
    public required TemplateNodeType Type { get; init; }

    /// <summary>子节点（仅 <c>Column/Row</c> 有意义，保持 JSON 中的顺序）。</summary>
    public IReadOnlyList<PrintTemplateNode> Children { get; init; } = [];

    /// <summary>子模板（仅 <c>Repeat</c> 有值）。</summary>
    public PrintTemplateNode? Child { get; init; }

    // ── 通用 Props（设计 §4.2 表，缺省值照抄） ──────────────────────────────

    /// <summary>字号档位（int 0–12，缺省 0）。</summary>
    public int Size { get; init; }

    /// <summary>对齐（缺省 <see cref="TemplateAlign.Left"/>）。</summary>
    public TemplateAlign Align { get; init; } = TemplateAlign.Left;

    /// <summary>左缩进列数（int 0–10，缺省 0；<c>TasteLine</c> 缺省 2）。</summary>
    public int IndentCols { get; init; }

    /// <summary>解析结果为空串时不输出该行（缺省 true）。</summary>
    public bool SuppressWhenEmpty { get; init; } = true;

    /// <summary>是否参与双语副行（缺省 null = 自动，见设计 §6.3；显式 false 可关闭）。</summary>
    public bool? Dual { get; init; }

    // ── 节点专有 Props（按 Type 取用） ──────────────────────────────────────

    /// <summary><c>Column</c>：列间隔 dots（int，缺省 0）。</summary>
    public int GapDots { get; init; }

    /// <summary><c>Text</c>：语言包 key（必填，<c>print.</c> 前缀）。</summary>
    public string? Key { get; init; }

    /// <summary><c>Text</c>：占位符填充表（<c>{占位符名: 变量名}</c>，保持 JSON 顺序）。</summary>
    public IReadOnlyDictionary<string, string> Args { get; init; } = EmptyArgs;

    /// <summary><c>Var</c>：变量名（必填，设计 §4.3）。</summary>
    public string? Name { get; init; }

    /// <summary><c>Var</c>：DateTime 格式（缺省 <see cref="DefaultDateFormat"/>）。</summary>
    public string? Format { get; init; }

    /// <summary><c>Divider</c>：重复字符（缺省 <see cref="DefaultDividerChar"/>）。</summary>
    public string? Char { get; init; }

    /// <summary><c>Spacer</c>：空行数（int ≥1，缺省 1）。</summary>
    public int Lines { get; init; } = 1;

    /// <summary><c>Repeat</c>：循环集合（必填）。</summary>
    public TemplateRepeatCollection? Collection { get; init; }

    /// <summary><c>TableHeader/TableRow</c>：列排列（保持 JSON 顺序）。</summary>
    public IReadOnlyList<TemplateColumn> Columns { get; init; } = EmptyColumns;

    /// <summary><c>TableRow</c>：折行规则（缺省 <see cref="TemplateWrapRule.Auto"/>）。</summary>
    public TemplateWrapRule WrapRule { get; init; } = TemplateWrapRule.Auto;

    /// <summary><c>TasteLine</c>：做法前缀（缺省 <see cref="DefaultTastePrefix"/>）。</summary>
    public string? Prefix { get; init; }

    /// <summary><c>ItemNameBlock</c>：块变体（必填）。</summary>
    public TemplateItemNameVariant? Variant { get; init; }

    /// <summary>
    /// <c>ItemNameBlock</c>：做法是否内联（缺省 <c>Variant = DishWithTaste</c> 时 true，否则 false）。
    /// </summary>
    public bool TasteInline { get; init; }
}
