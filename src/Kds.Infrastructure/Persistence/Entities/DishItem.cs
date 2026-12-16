namespace Kds.Infrastructure.Persistence.Entities;

using Kds.Core.Domain.Enums;

/// <summary>
/// 品项基础资料（§9.5）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class DishItem
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string ItemCode { get; set; } = null!;
    public string ItemName { get; set; } = null!;
    public string? SearchIndex { get; set; }
    public Guid? DishTypeId { get; set; }
    public SaleMode SaleMode { get; set; }
    public decimal QtyStep { get; set; }
    public string? Unit { get; set; }
    public int? TotalTimeoutSeconds { get; set; }
    public string? StageStandardSeconds { get; set; }
    public bool IsEnabled { get; set; }
    public int SortOrder { get; set; }
    public string? DefaultSpec { get; set; }
    public decimal? Price { get; set; }
    public bool IsSoldOut { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
