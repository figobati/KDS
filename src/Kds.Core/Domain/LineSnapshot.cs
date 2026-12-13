namespace Kds.Core.Domain;

using Kds.Core.Domain.Enums;

/// <summary>
/// 行快照（设计 §5.1）：策略的全部输入都来自它，热路径 **0 查库**。
/// </summary>
/// <remarks>
/// 字段与 <c>OrderDetail</c> 一一对应；<see cref="RemainingQty"/> / <see cref="IsTerminal"/> 是派生量，
/// 不落库、不建列（设计 §1.4）。
/// </remarks>
public readonly record struct LineSnapshot(
    Guid DetailId,
    Guid OrderId,
    Guid TableId,
    int LineNo,
    decimal Qty,
    decimal CompletedQty,
    decimal CancelledQty,
    decimal QtyStepSnapshot,
    WorkflowStage WorkflowStage,
    StageStatus StageStatus,
    string StagePathSnapshot,
    int Version,
    decimal? GiftQty,
    bool IsRush,
    bool IsRemind,
    bool IsHold,
    NotifyState NotifyState,
    DateTimeOffset? LastFireAt,
    DateTimeOffset? ProducedAt,
    int TotalTimeoutSeconds,
    Guid? CurrentStationId)
{
    /// <summary>剩余待制作份数（设计 §1.4：来自 <see cref="QtyMath.Remaining"/>，不落库）。</summary>
    public decimal RemainingQty => QtyMath.Remaining(Qty, CancelledQty, CompletedQty);

    /// <summary>是否终态（Done / Cancelled / Void / Closed）。</summary>
    public bool IsTerminal => WorkflowStageRules.IsTerminal(WorkflowStage);
}
