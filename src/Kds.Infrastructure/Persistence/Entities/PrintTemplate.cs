namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 打印模板（§9.19；模板语言无关——本行只定单语/双语类型，具体语言在 <see cref="PrintRule"/> 绑定层选，见设计 §4.1 / D5）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class PrintTemplate
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string TemplateName { get; set; } = null!;

    /// <summary><c>OrderSummary</c> / <c>ItemSummary</c> / <c>ItemSlip</c>。</summary>
    public string TemplateKind { get; set; } = null!;

    /// <summary>做法排法：<c>OwnLine</c> / <c>Column</c> / <c>Inline</c>。</summary>
    public string TasteLayout { get; set; } = null!;

    /// <summary>模板树 JSON（SchemaVersion 1，封闭 11 种节点；原 <c>BodyHtml</c> 更名而来）。</summary>
    public string BodyJson { get; set; } = null!;

    /// <summary>字体按语言绑定 JSON，缺省 <c>'{}'</c>（键 = BCP-47 语言码或 <c>"*"</c>，值 = <c>FontCatalog</c> 的 FontId）。</summary>
    public string FontBindingsJson { get; set; } = "{}";

    /// <summary>语言模式：<c>Single</c>（默认）/ <c>Dual</c>（只定类型，不含具体语言）。</summary>
    public string LangMode { get; set; } = "Single";

    /// <summary>副语言排法：<c>SecondLine</c>（默认）/ <c>Parenthesis</c>。</summary>
    public string DualLayout { get; set; } = "SecondLine";

    /// <summary>模板里用到的变量清单 JSON 数组（保存时静态扫描得出，校验/查询用）。</summary>
    public string? Variables { get; set; }
    public int Version { get; set; }
    public bool IsDefault { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
