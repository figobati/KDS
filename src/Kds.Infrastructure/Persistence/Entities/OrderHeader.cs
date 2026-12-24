namespace Kds.Infrastructure.Persistence.Entities;

using Kds.Core.Domain.Enums;

/// <summary>
/// 订单主表（主键命名例外：OrderId）（§9.3）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class OrderHeader
{
    public Guid OrderId { get; set; }
    public string StoreId { get; set; } = null!;
    public string PosOrderNo { get; set; } = null!;
    public OrderType OrderType { get; set; }
    public int? GuestCount { get; set; }
    public string? TableUids { get; set; }
    public string? PosSource { get; set; }
    public bool IsSharedTable { get; set; }
    public bool IsHeld { get; set; }
    public DateTimeOffset OrderCreateTime { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateOnly BusinessDate { get; set; }
    public MealPeriod? MealPeriod { get; set; }
    public string? Remark { get; set; }
    public string? NoticeName { get; set; }
    public DateTimeOffset? NoticeAt { get; set; }
    public OrderStatus OrderStatus { get; set; }
    public int Version { get; set; }
    public DateTimeOffset? HqUploadedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
