namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 门店日统计（L3，永久保留）（§9.22）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class DailyStoreStat
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public DateOnly StatDate { get; set; }
    public int OrderCount { get; set; }
    public int DetailCount { get; set; }
    public decimal TotalQty { get; set; }
    public decimal OutputQty { get; set; }
    public int CancelledCount { get; set; }
    public decimal CancelledQty { get; set; }
    public decimal CancelledAmount { get; set; }
    public int CancelledAmountCount { get; set; }
    public int DoneCount { get; set; }
    public int RemindCount { get; set; }
    public decimal RemindQty { get; set; }
    public int GiftCount { get; set; }
    public decimal GiftQty { get; set; }
    public int GuestCount { get; set; }
    public int TableCount { get; set; }
    public int AvgElapsedSeconds { get; set; }
    public long SumElapsedSeconds { get; set; }
    public int ElapsedCount { get; set; }
    public int? P50ElapsedSeconds { get; set; }
    public int? P90ElapsedSeconds { get; set; }
    public int? MaxElapsedSeconds { get; set; }
    public string? ElapsedBuckets { get; set; }
    public int TimeoutCount { get; set; }
    public decimal TimeoutQty { get; set; }
    public decimal TimeoutRate { get; set; }
    public long? SumWaitBeforeBumpSeconds { get; set; }
    public int SkipDoneCount { get; set; }
    public int VoidCount { get; set; }
    public decimal VoidQty { get; set; }
    public decimal VoidAmount { get; set; }
    public int VoidAmountCount { get; set; }
    public int UndoCount { get; set; }
    public decimal UndoRate { get; set; }
    public int CrossDayOpenCount { get; set; }
    public int CrossDayClosedCount { get; set; }
    public DateTimeOffset? HqUploadedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public int CalcVersion { get; set; }
}
