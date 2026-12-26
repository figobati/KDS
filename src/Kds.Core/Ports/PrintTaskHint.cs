namespace Kds.Core.Ports;

/// <summary>
/// 打印任务提示类别（设计 §9.1）：<see cref="Print"/> 正常出单；<see cref="Cancel"/> 作废未打印任务（撤销划单 / 退菜）。
/// </summary>
public enum PrintHintKind
{
    /// <summary>出单。</summary>
    Print = 0,

    /// <summary>作废（<c>Pending</c> / <c>Failed</c> → <c>Cancelled</c> + <c>ErrorCode=SOURCE_REVOKED</c>，已 <c>Success</c> 不动）。</summary>
    Cancel = 1,
}

/// <summary>
/// 打印任务提示（设计 §9.1）：<c>Core</c> 产出，<c>Infrastructure</c> 消费；纯内存 DTO，零 IO。
/// <para>
/// <c>Core</c> 只认识 <see cref="Stage"/> / <see cref="Trigger"/> 字符串与 Guid，
/// <b>不引用</b> <c>PrintTemplate</c> / <c>PrinterConfig</c>；路由（档口 × 阶段 × 触发点 → 模板 + 打印机）、
/// 模板聚合、快照裁剪都在打印侧（<c>Kds.Printing</c> + <c>Kds.Infrastructure</c>）完成（设计 §D11）。
/// </para>
/// </summary>
public sealed record PrintTaskHint
{
    /// <summary>提示类别：出单 / 作废。</summary>
    public required PrintHintKind Kind { get; init; }

    /// <summary>订单主键（聚合键来源之一）。</summary>
    public required Guid OrderId { get; init; }

    /// <summary>明细行主键（<see cref="PrintHintKind.Cancel"/> 必填；<see cref="PrintHintKind.Print"/> 视模板可空）。</summary>
    public Guid? DetailId { get; init; }

    /// <summary>完成阶段主档口（可由 <c>Core</c> 算出；空则用 <see cref="MatchedStationIds"/> 兜底路由）。</summary>
    public Guid? StationId { get; init; }

    /// <summary>兜底路由档口集合（按 Guid 升序稳定遍历）。</summary>
    public IReadOnlyList<Guid> MatchedStationIds { get; init; } = [];

    /// <summary>实际阶段：<c>Prep</c> / <c>Cook</c> / <c>Expo</c> / <c>*</c>（二态门店）。</summary>
    public string Stage { get; init; } = "*";

    /// <summary>触发点：<c>OnStageComplete</c> / <c>OnOrderDone</c> / <c>OnItemCancel</c> / <c>OnRemind</c>。</summary>
    public required string Trigger { get; init; }

    /// <summary>本次划单份数（<see cref="PrintHintKind.Cancel"/> 忽略）。</summary>
    public decimal Qty { get; init; }

    /// <summary>送单人（空 ⇒ 快照留空；<c>TerminalConfig.StaffName</c> 兜底由 hint 产出方做，hint 上无终端标识）。</summary>
    public string? OperatorName { get; init; }

    /// <summary>业务发生时刻（Master 时钟）。</summary>
    public DateTimeOffset OccurredAt { get; init; }

    /// <summary>批量划单批次号（<c>StageCompleteBatch</c> 同批共享；诊断用）。</summary>
    public Guid? BatchUid { get; init; }
}
