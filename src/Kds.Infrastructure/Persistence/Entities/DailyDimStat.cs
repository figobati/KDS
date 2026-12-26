namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 维度日统计（档口 / 档口×阶段 / 品项 / 品项×档口 / 订单类型 / 餐段 / 区域 / 时段）（§9.23）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class DailyDimStat
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public DateOnly StatDate { get; set; }
    public string Dimension { get; set; } = null!;
    public string DimKey { get; set; } = null!;
    public string? DimNameSnapshot { get; set; }
    public int OrderCount { get; set; }
    public int DetailCount { get; set; }
    public decimal TotalQty { get; set; }
    public decimal OutputQty { get; set; }
    public decimal CancelledQty { get; set; }
    public decimal CancelledAmount { get; set; }
    public int CancelledAmountCount { get; set; }
    public int RemindCount { get; set; }
    public decimal RemindQty { get; set; }
    public decimal TimeoutQty { get; set; }
    public decimal VoidQty { get; set; }
    public decimal VoidAmount { get; set; }
    public int VoidAmountCount { get; set; }
    public int? AvgElapsedSeconds { get; set; }
    public long SumElapsedSeconds { get; set; }
    public int ElapsedCount { get; set; }
    public int? P50ElapsedSeconds { get; set; }
    public int? P90ElapsedSeconds { get; set; }
    public int TimeoutCount { get; set; }
    public int CancelledCount { get; set; }
    public int DoneCount { get; set; }
    public int GiftCount { get; set; }
    public decimal GiftQty { get; set; }
    public DateTimeOffset? HqUploadedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public int CalcVersion { get; set; }
}
