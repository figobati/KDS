namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 打印模板（§9.19）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class PrintTemplate
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string TemplateName { get; set; } = null!;
    public string TemplateKind { get; set; } = null!;
    public string TasteLayout { get; set; } = null!;
    public string Lang { get; set; } = null!;
    public string BodyHtml { get; set; } = null!;
    public string? Variables { get; set; }
    public int Version { get; set; }
    public bool IsDefault { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
