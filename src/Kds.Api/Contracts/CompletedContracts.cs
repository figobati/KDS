namespace Kds.Api.Contracts;

/// <summary>
/// <c>GET /api/Terminal/{terminalId}/Completed</c> 响应（PRD 06 §181 ③ / PRD 08 §10.5.5 / PRD 04 §3.9）。
/// </summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="BusinessDate">查询的营业日（原样回显；客户端不得用本机日期）。</param>
/// <param name="Total">当前筛选条件下的总条数（半退行按两条计）。</param>
/// <param name="Page">当前页（从 1 起）。</param>
/// <param name="PageSize">每页条数（服务端兜底上限 200）。</param>
/// <param name="Items">已完成条目（完成时间倒序）。</param>
public sealed record CompletedResponse(
    string ErrorCode,
    DateOnly BusinessDate,
    int Total,
    int Page,
    int PageSize,
    IReadOnlyList<CompletedItemDto> Items);

/// <summary>
/// 已完成视图条目（字段对齐 PRD 08 §10.5.5 + 任务卡 <c>CompletedItemDto</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <c>TerminalMark</c> 区分三种终止标记：<c>Done</c>（正常完成）/ <c>Cancelled</c>（退菜直入，D14）/ <c>Closed</c>（跨日清理）。
/// <c>Void</c>（报损）不进本视图（PRD 03 §2.15.1：作业屏不可见），故本视图不会出现 <c>Void</c> 行；
/// <see cref="IsVoid"/> 表示该行是否含报损份数（<c>VoidQty &gt; 0</c>）。
/// </para>
/// <para>
/// <b>半退行</b>：同一明细可能出现两条（<c>Cancelled</c> 退 N 份 + <c>Done</c> 完成 M 份，PRD 04 §3.9）——
/// 两条的 <see cref="DetailId"/> 相同，按 <see cref="TerminalMark"/> 区分。
/// </para>
/// <para>
/// <see cref="Undoable"/> / <see cref="UndoBlockedReason"/> 为**服务端实时计算**（PRD 03 §2.19.1 四条），
/// 不沿用写入时的 <c>OperationLog.IsUndoable</c>。
/// </para>
/// </remarks>
/// <param name="DetailId">明细行主键。</param>
/// <param name="OrderId">订单主键。</param>
/// <param name="PosOrderNo">POS 订单号。</param>
/// <param name="LineNo">行号（POS <c>LineNo</c>）。</param>
/// <param name="DishName">菜品名（单语）。</param>
/// <param name="TableNo">桌号（PRD 08 §10.5.5 字段名）。</param>
/// <param name="TableCode">桌台编码（任务卡字段名；与 <see cref="TableNo"/> 同源）。</param>
/// <param name="Qty">本条目份数：<c>Done</c> = 完成份数；<c>Cancelled</c> = 退菜份数；<c>Closed</c> = 未退份数。</param>
/// <param name="CompletedQty">完成份数（<c>Cancelled</c> 行恒为 0）。</param>
/// <param name="TerminalMark">终止标记：<c>Done</c> / <c>Cancelled</c> / <c>Closed</c>。</param>
/// <param name="Stage">工序（完成于哪道工序 = 最后划单的 <c>LastBumpStage</c>；无则回落 <c>WorkflowStage</c>）。</param>
/// <param name="CancelReason">退菜原因（仅 <c>Cancelled</c> 行）。</param>
/// <param name="CancelAt">退菜时刻（仅 <c>Cancelled</c> 行）。</param>
/// <param name="CancelBy">退菜来源 / 操作人（仅 <c>Cancelled</c> 行）。</param>
/// <param name="CompletedAt">完成 / 退菜 / 清理时刻（排序键，倒序）。</param>
/// <param name="ClosedAt">跨日清理时刻（仅 <c>Closed</c> 行）。</param>
/// <param name="Undoable">服务端实时判定的可撤销性。</param>
/// <param name="UndoBlockedReason">不可撤原因（可撤时为 <see langword="null"/>）。</param>
/// <param name="DoneByOperator">最后划单操作人。</param>
/// <param name="DoneByTerminalId">最后划单终端（PRD 字段名）。</param>
/// <param name="TerminalId">最后划单终端（任务卡字段名；与 <see cref="DoneByTerminalId"/> 同源）。</param>
/// <param name="IsSelfCompleted">是否本机完成（<c>TerminalMark = Done</c> 且最后划单终端 = 本屏）。</param>
/// <param name="IsVoid">该行是否含报损份数（<c>VoidQty &gt; 0</c>）。</param>
public sealed record CompletedItemDto(
    Guid DetailId,
    Guid OrderId,
    string PosOrderNo,
    int LineNo,
    string DishName,
    string? TableNo,
    string? TableCode,
    decimal Qty,
    decimal CompletedQty,
    string TerminalMark,
    string? Stage,
    string? CancelReason,
    DateTimeOffset? CancelAt,
    string? CancelBy,
    DateTimeOffset CompletedAt,
    DateTimeOffset? ClosedAt,
    bool Undoable,
    string? UndoBlockedReason,
    string? DoneByOperator,
    Guid? DoneByTerminalId,
    Guid? TerminalId,
    bool IsSelfCompleted,
    bool IsVoid);
