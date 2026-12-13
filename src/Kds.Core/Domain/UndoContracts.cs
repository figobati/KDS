namespace Kds.Core.Domain;

using Kds.Core.Domain.Enums;

/// <summary>撤销配置（设计 §2.7 / §5.5）。</summary>
/// <param name="EnableUndo">是否开启撤销。</param>
/// <param name="UndoWindowSeconds">撤销时间窗（默认 120，可配 30~1800）。</param>
/// <param name="Scope">撤销范围（按明细 / 仅最后一条）。</param>
/// <param name="RequireSameOperator">是否只允许撤自己的操作。</param>
/// <param name="PrintVoidSlip">撤销时是否打作废单。</param>
public readonly record struct UndoOptions(
    bool EnableUndo,
    int UndoWindowSeconds,
    UndoScope Scope,
    bool RequireSameOperator,
    bool PrintVoidSlip);

/// <summary>撤销命令（设计 §2.7）。</summary>
/// <param name="OperationUid">要撤销的操作记录标识。</param>
/// <param name="TerminalId">发起撤销的终端。</param>
/// <param name="OperatorName">发起撤销的操作员。</param>
/// <param name="ExpectedVersion">行乐观锁版本（快照版本）。</param>
/// <param name="ClientEventId">幂等键。</param>
/// <param name="OccurredAt">命令发生时刻。</param>
public readonly record struct UndoCommand(
    Guid OperationUid,
    Guid TerminalId,
    string? OperatorName,
    int ExpectedVersion,
    Guid ClientEventId,
    DateTimeOffset OccurredAt);

/// <summary>
/// 被撤销操作的历史快照（设计 §2.7，对应 <c>OperationLog</c> 行）。
/// </summary>
public sealed record OperationSnapshot(
    Guid Uid,
    Guid DetailId,
    Guid? TerminalId,
    string? OperatorName,
    WorkflowStage? FromStage,
    WorkflowStage? ToStage,
    StageStatus? FromStatus,
    StageStatus? ToStatus,
    decimal? Qty,
    int? VersionAt,
    DateTimeOffset OccurredAt,
    DateTimeOffset? RevertedAt,
    string? RedoOfOperationUid);
