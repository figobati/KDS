namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 品项类型 / 品类（§9.6）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class DishType
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string TypeCode { get; set; } = null!;
    public string TypeName { get; set; } = null!;
    public Guid? ParentTypeId { get; set; }
    public int SortOrder { get; set; }
    public string? DefaultStagePath { get; set; }
    public string? DefaultStageStandardSeconds { get; set; }
    public int? DefaultTotalTimeoutSeconds { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
