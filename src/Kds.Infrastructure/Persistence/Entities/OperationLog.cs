namespace Kds.Infrastructure.Persistence.Entities;

using Kds.Core.Domain.Enums;

/// <summary>
/// 操作日志（撤销能力依赖 FromStage/ToStage/VersionAt）（§9.12）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class OperationLog
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public Guid? TerminalId { get; set; }
    public string? OperatorName { get; set; }
    public string Action { get; set; } = null!;
    public Guid? OrderId { get; set; }
    public Guid? DetailId { get; set; }
    public WorkflowStage? Stage { get; set; }
    public WorkflowStage? FromStage { get; set; }
    public WorkflowStage? ToStage { get; set; }
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    public decimal? Qty { get; set; }
    public int? VersionAt { get; set; }
    public bool IsUndoable { get; set; }
    public DateTimeOffset? RevertedAt { get; set; }
    public string? RevertedBy { get; set; }
    public Guid? BatchUid { get; set; }
    public Guid? RedoOfOperationUid { get; set; }
    public DateTimeOffset? RedoAt { get; set; }
    public Guid? ClientEventId { get; set; }
    public string? BeforeState { get; set; }
    public string? AfterState { get; set; }
    public string Result { get; set; } = null!;
    public string? Remark { get; set; }
    /// <summary>运行期告警 / 降级码（分号分隔、去重、稳定序；无 = NULL）。设计 stage-no-station-degradation §4.5。</summary>
    public string? WarningCodes { get; set; }
    public DateOnly? BusinessDate { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
