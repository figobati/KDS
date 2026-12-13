namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 订单-桌台关联（业务键 (OrderId, TableId) = 卡片分组键）（§9.8）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class OrderTableRel
{
    public Guid Uid { get; set; }
    public Guid OrderId { get; set; }
    public Guid TableId { get; set; }
    public string? TableCodeSnapshot { get; set; }
    public int? SortOrderSnapshot { get; set; }
    public string? AreaNameSnapshot { get; set; }
    public string Status { get; set; } = null!;
    public DateTimeOffset? OpenedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
