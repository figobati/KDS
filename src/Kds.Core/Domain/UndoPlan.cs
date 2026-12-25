namespace Kds.Core.Domain;

using Kds.Core.Domain.Enums;

/// <summary>
/// 撤销的计划：回滚清单（设计 §5.5 / 03 §2.19.3）。
/// </summary>
/// <remarks>
/// 漏一项就出错账——尤其 <see cref="ClearProducedSnapshot"/>（漏清 = 幽灵超时）与
/// <see cref="ToStage"/> 必须取本操作的 <c>FromStage</c>（**不是「上一格」**，越级撤销才回得对）。
/// </remarks>
public sealed record UndoPlan
{
    /// <summary>写前主状态（= 被撤操作的 <c>ToStage</c>）。</summary>
    public required WorkflowStage FromStage { get; init; }

    /// <summary>回退目标（= 被撤操作的 <c>FromStage</c>）。</summary>
    public required WorkflowStage ToStage { get; init; }

    /// <summary>写后阶段状态：回退后一律回到 <see cref="StageStatus.Waiting"/>。</summary>
    public StageStatus ToStatus => StageStatus.Waiting;

    /// <summary>回滚的完成份数（<c>-= min(op.Qty, line.CompletedQty)</c>）。</summary>
    public required decimal RevertedQty { get; init; }

    /// <summary>清空 <c>StageCompleteTime</c>。</summary>
    public bool ClearsStageCompleteTime => true;

    /// <summary>清空 <c>StageElapsedSeconds</c>。</summary>
    public bool ClearsStageElapsed => true;

    /// <summary>清空 <c>ProducedAt</c> / <c>ProducedSeconds</c> / <c>IsTimeout</c> / <c>TimeoutSeconds</c>。</summary>
    public required bool ClearProducedSnapshot { get; init; }

    /// <summary>清空 <c>SkippedStages</c>（撤销越级操作时必须清）。</summary>
    public required bool ClearsSkippedStages { get; init; }

    /// <summary>
    /// 回退后的 <c>NotifyState</c>（如 <c>40→20</c>）；<see langword="null"/> = 不改。
    /// </summary>
    /// <remarks>
    /// <see cref="OperationSnapshot"/> 没有 <c>BeforeState</c> 列（既有共享类型不改），
    /// 由编排层从 <c>OperationLog</c> 读出后经 <c>beforeNotifyState</c> 传入。
    /// </remarks>
    public NotifyState? RestoredNotifyState { get; init; }

    /// <summary>取消已打印任务（<c>PrintJob.Status=Cancelled</c>；未打印任务作废）。</summary>
    public bool CancelsPrintJobs => true;

    /// <summary>发 <c>Item.Undo</c> 回执。</summary>
    public bool SendsItemUndo => true;

    /// <summary>推送 <c>LineReverted</c>（整批撤销时由编排层聚成 <c>BatchReverted</c>）。</summary>
    public bool PushesLineReverted => true;

    /// <summary>被撤操作标识（<c>OperationLog.Uid</c>）。</summary>
    public required Guid OperationUid { get; init; }

    /// <summary>被撤操作所属明细行。</summary>
    public required Guid DetailId { get; init; }

    /// <summary>
    /// 回执 <c>Item.Undo.UndoStage</c>（= 被撤操作实际到达的最后业务阶段，<see cref="Stage"/> 三值）。
    /// </summary>
    /// <remarks>
    /// <c>Done</c> 不是可发阶段（schema <c>Stage</c> 只有 Prep | Cook | Expo），
    /// 撤销 Done 行按 <see cref="WorkflowStageRules.ToUndoReceiptStage"/> 映射为 <see cref="Stage.Expo"/>。
    /// </remarks>
    public Stage UndoStage => WorkflowStageRules.ToUndoReceiptStage(FromStage);

    /// <summary>回执 <c>Item.Undo.RestoredStage</c>（= 被撤操作的 <c>FromStage</c>）。</summary>
    public WorkflowStage RestoredStage => ToStage;
}

/// <summary>
/// 撤销判定结果（设计 §5.5，铁律 E3：返回错误码，不抛异常）。
/// </summary>
public sealed record UndoDecision
{
    /// <summary>是否允许撤销。</summary>
    public required bool IsAllowed { get; init; }

    /// <summary>错误码；允许时为 <see cref="ErrorCode.Ok"/>。</summary>
    public required ErrorCode ErrorCode { get; init; }

    /// <summary>机器可读补充原因（如 <c>Terminal</c> / <c>MissingFromStage</c>）。</summary>
    public string? Reason { get; init; }

    /// <summary>允许时的回滚计划。</summary>
    public UndoPlan? Plan { get; init; }

    /// <summary>构造「允许」结果。</summary>
    /// <param name="plan">回滚计划。</param>
    public static UndoDecision Allow(UndoPlan plan) => new()
    {
        IsAllowed = true,
        ErrorCode = ErrorCode.Ok,
        Plan = plan,
    };

    /// <summary>构造「拒绝」结果。</summary>
    /// <param name="code">非成功错误码。</param>
    /// <param name="reason">机器可读补充原因。</param>
    public static UndoDecision Reject(ErrorCode code, string? reason = null) => new()
    {
        IsAllowed = false,
        ErrorCode = code,
        Reason = reason,
    };
}

/// <summary>整批撤销的一行输入（设计 §5.5 / 08 §10.5.4）：命令 + 操作快照 + 行快照。</summary>
/// <param name="Command">撤销命令。</param>
/// <param name="Operation">被撤操作快照。</param>
/// <param name="Line">行快照。</param>
public readonly record struct UndoBatchItem(UndoCommand Command, OperationSnapshot Operation, LineSnapshot Line);

/// <summary>整批撤销的单行结果。</summary>
/// <param name="OperationUid">被撤操作标识。</param>
/// <param name="Success">该行是否可撤。</param>
/// <param name="ErrorCode">不可撤时的错误码。</param>
/// <param name="Plan">可撤时的回滚计划（整批被拒时调用方不得使用）。</param>
public readonly record struct UndoItemResult(Guid OperationUid, bool Success, ErrorCode? ErrorCode, UndoPlan? Plan);

/// <summary>
/// 整批撤销判定结果（设计 §5.5「整批撤销是原子的」）。
/// </summary>
/// <remarks>
/// 批次内任一行不满足 → 整批 <see cref="ErrorCode.BatchUndoPartialBlocked"/>，
/// <see cref="Plans"/> 为空（一行都不撤）；逐行原因仍在 <see cref="Results"/> 里供界面提示。
/// </remarks>
public sealed record UndoBatchDecision
{
    /// <summary>整批是否允许撤销。</summary>
    public required bool IsAllowed { get; init; }

    /// <summary>错误码；整批允许时为 <see cref="ErrorCode.Ok"/>。</summary>
    public required ErrorCode ErrorCode { get; init; }

    /// <summary>机器可读补充原因（被拒时 = 首个失败行的线上错误码，便于界面直接展示）。</summary>
    public string? Reason { get; init; }

    /// <summary>逐行结果（顺序 = 入参顺序）。</summary>
    public IReadOnlyList<UndoItemResult> Results { get; init; } = [];

    /// <summary>可执行的回滚计划；整批被拒时为空。</summary>
    public IReadOnlyList<UndoPlan> Plans { get; init; } = [];
}
