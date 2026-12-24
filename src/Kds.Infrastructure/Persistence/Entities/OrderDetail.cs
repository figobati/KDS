namespace Kds.Infrastructure.Persistence.Entities;

using Kds.Core.Domain.Enums;

/// <summary>
/// 订单明细（主键命名例外：DetailId）（§9.4）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class OrderDetail
{
    public Guid DetailId { get; set; }
    public Guid OrderId { get; set; }
    public Guid TableId { get; set; }
    public int LineNo { get; set; }
    public Guid? DishItemId { get; set; }
    public string DishName { get; set; } = null!;
    public string? Spec { get; set; }
    public string? Taste { get; set; }
    public string? Method { get; set; }
    public decimal Qty { get; set; }
    public decimal CompletedQty { get; set; }
    public decimal CancelledQty { get; set; }
    public decimal QtyStepSnapshot { get; set; }
    public string Unit { get; set; } = null!;
    public string? TableNo { get; set; }
    public int? TableSortOrder { get; set; }
    public bool IsGift { get; set; }
    public decimal GiftQty { get; set; }
    public bool IsCancel { get; set; }
    public bool IsRush { get; set; }
    public bool IsRemind { get; set; }
    public bool IsAdded { get; set; }
    public bool IsHold { get; set; }
    public bool IsFire { get; set; }
    public string? SpecialFlags { get; set; }
    public string? NoticeName { get; set; }
    public DateTimeOffset? NoticeAt { get; set; }
    public bool IsComboItem { get; set; }
    public string? ComboNo { get; set; }
    public string? ComboName { get; set; }
    public int? ComboSeq { get; set; }
    public int? ComboItemTotal { get; set; }
    public string? WaiterName { get; set; }
    public decimal? UnitPrice { get; set; }
    public decimal? Amount { get; set; }
    public int RemindCount { get; set; }
    public DateTimeOffset? RemindAt { get; set; }
    public string? RemindBy { get; set; }
    public DateTimeOffset? CancelAt { get; set; }
    public string? CancelBy { get; set; }
    public string? CancelReason { get; set; }
    public decimal VoidQty { get; set; }
    public int? VoidReasonCode { get; set; }
    public string? VoidRemark { get; set; }
    public DateTimeOffset? VoidAt { get; set; }
    public string? VoidBy { get; set; }
    public WorkflowStage WorkflowStage { get; set; }
    public StageStatus StageStatus { get; set; }
    public string StagePathSnapshot { get; set; } = null!;
    public string? StageStandardSeconds { get; set; }
    public DateTimeOffset? StageBeginTime { get; set; }
    public DateTimeOffset? StageCompleteTime { get; set; }
    public int? StageElapsedSeconds { get; set; }
    public DateTimeOffset StatusUpdatedAt { get; set; }
    public Stage? LastBumpStage { get; set; }
    public Guid? LastBumpTerminalId { get; set; }
    public string? LastBumpOperator { get; set; }
    public DateTimeOffset? LastBumpAt { get; set; }
    public Guid? CurrentStationId { get; set; }
    public string? SkippedStages { get; set; }
    public int NotifyState { get; set; }
    public int NotifyFlags { get; set; }
    public DateTimeOffset? FirstFireAt { get; set; }
    public DateTimeOffset? LastFireAt { get; set; }
    public int HoldCount { get; set; }
    public int HoldAccumSeconds { get; set; }
    public DateTimeOffset TotalWaitBeginTime { get; set; }
    public int TotalTimeoutSeconds { get; set; }
    public TimeoutSource TotalTimeoutSource { get; set; }
    public DateTimeOffset? ProducedAt { get; set; }
    public int? ProducedSeconds { get; set; }
    public bool IsTimeout { get; set; }
    public int? TimeoutSeconds { get; set; }
    public DateOnly BusinessDate { get; set; }
    public MealPeriod? MealPeriod { get; set; }
    public bool IsCrossDay { get; set; }
    public int CrossDayDays { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? ClosedReason { get; set; }
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
