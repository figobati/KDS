namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 沽清记录（§9.15b）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class SoldOutLog
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public Guid DishItemId { get; set; }
    public Guid? DishTypeId { get; set; }
    public string? DishNameSnapshot { get; set; }
    public string SoldOutType { get; set; } = null!;
    public decimal? LimitQty { get; set; }
    public decimal SoldQty { get; set; }
    public int ReasonCode { get; set; }
    public string? Remark { get; set; }
    public DateTimeOffset StartAt { get; set; }
    public DateTimeOffset? EndAt { get; set; }
    public string? EndReason { get; set; }
    public string Status { get; set; } = null!;
    public string? RequestedBy { get; set; }
    public string RequestedFrom { get; set; } = null!;
    public string? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public DateOnly BusinessDate { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool IsDeleted { get; set; }
}
