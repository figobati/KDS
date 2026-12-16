namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 桌台主数据（§9.7）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class DiningTable
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string? ExternalTableId { get; set; }
    public string TableCode { get; set; } = null!;
    public string? TableName { get; set; }
    public string? AreaName { get; set; }
    public int? SeatCount { get; set; }
    public int SortOrder { get; set; }
    public bool IsEnabled { get; set; }
    public bool IsAutoCreated { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
