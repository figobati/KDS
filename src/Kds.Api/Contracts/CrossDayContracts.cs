namespace Kds.Api.Contracts;

using Kds.Core.Domain.Enums;

/// <summary>
/// 切换提示（设计 <c>docs/Design/archive-businessday-logs.md</c> §9.4）：<c>Show = CrossDayPromptOnSwitch &amp;&amp;
/// lastSwitch == effectiveToday &amp;&amp; OpenCount &gt; 0</c>；前端按 <c>BusinessDate</c> 去重（服务端无「已读」状态）。
/// </summary>
/// <param name="BusinessDate">当前有效营业日。</param>
/// <param name="OpenCount">仍挂着的跨日明细条数。</param>
/// <param name="Show">是否弹切换提示。</param>
public sealed record AdminCrossDaySwitchPromptDto(DateOnly BusinessDate, int OpenCount, bool Show);

/// <summary><c>GET /api/Admin/CrossDay/List</c> 条目（设计 §9.4）。</summary>
/// <param name="DetailId">明细 <c>Uid</c>。</param>
/// <param name="OrderId">订单主键。</param>
/// <param name="PosOrderNo">POS 订单号（JOIN <c>OrderHeader</c>）。</param>
/// <param name="TableNo">桌号（快照字段）。</param>
/// <param name="LineNo">POS 行号。</param>
/// <param name="DishName">菜品名。</param>
/// <param name="Qty">份数。</param>
/// <param name="CompletedQty">已完成份数。</param>
/// <param name="CancelledQty">已退份数。</param>
/// <param name="RemainingQty">剩余份数（<c>Qty − CancelledQty − CompletedQty</c>）。</param>
/// <param name="WorkflowStage">主状态文本（<c>Prep</c>/<c>Cook</c>/<c>Expo</c>/<c>Closed</c> 等）。</param>
/// <param name="StageStatus">阶段状态文本（<c>Closed</c> 行返回 <c>Completed</c>）。</param>
/// <param name="BusinessDate">明细所属营业日。</param>
/// <param name="IsCrossDay">是否跨日标记。</param>
/// <param name="CrossDayDays">跨日天数：<c>Open</c> 行 = 实时 <c>today − BusinessDate</c>；<c>Closed</c> 行 = 库内冻结值。</param>
/// <param name="ClosedAt">跨日清理时刻（仅 <c>Closed</c> 行）。</param>
/// <param name="ClosedReason">清理原因：<c>CrossDayAutoClose</c> / <c>CrossDayManual</c>（仅 <c>Closed</c> 行）。</param>
/// <param name="ClosedBy">最近一条 <c>OperationLog(Action='CrossDayClose')</c> 的 <c>OperatorName</c>（仅 <c>Closed</c> 行）。</param>
/// <param name="Version">行版本号。</param>
public sealed record AdminCrossDayListItemDto(
    Guid DetailId,
    Guid OrderId,
    string PosOrderNo,
    string? TableNo,
    int LineNo,
    string DishName,
    decimal Qty,
    decimal CompletedQty,
    decimal CancelledQty,
    decimal RemainingQty,
    string WorkflowStage,
    string StageStatus,
    DateOnly BusinessDate,
    bool IsCrossDay,
    int CrossDayDays,
    DateTimeOffset? ClosedAt,
    string? ClosedReason,
    string? ClosedBy,
    int Version);

/// <summary><c>GET /api/Admin/CrossDay/List?mode=Open|Closed</c> 响应（设计 §9.4）。</summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="BusinessDate">当前有效营业日（<c>max(BusinessDateOf(now), lastSwitch)</c>）。</param>
/// <param name="Mode">回显归一化后的模式：<c>Open</c> / <c>Closed</c>。</param>
/// <param name="Total">当前模式下的总条数。</param>
/// <param name="Page">页码（从 1 起）。</param>
/// <param name="PageSize">每页条数（1..200）。</param>
/// <param name="OpenCount">仍跨日挂着的条数（不受 <paramref name="Mode"/> 影响）。</param>
/// <param name="ClosedCount">已跨日清理的条数（不受 <paramref name="Mode"/> 影响）。</param>
/// <param name="SwitchPrompt">切换提示。</param>
/// <param name="Items">当前页条目。</param>
public sealed record AdminCrossDayListResponse(
    string ErrorCode,
    DateOnly BusinessDate,
    string Mode,
    int Total,
    int Page,
    int PageSize,
    int OpenCount,
    int ClosedCount,
    AdminCrossDaySwitchPromptDto SwitchPrompt,
    IReadOnlyList<AdminCrossDayListItemDto> Items);

/// <summary><c>POST /api/Admin/CrossDay/Resume</c> 请求（设计 §9.6）。</summary>
public sealed class AdminCrossDayResumeRequest
{
    /// <summary>要恢复的明细 <c>Uid</c> 列表（必填，非空，去重后 ≤500）。</summary>
    public IReadOnlyList<Guid>? DetailIds { get; init; }

    /// <summary>恢复人（可选，≤64；空 → 会话账号名 → 兜底 <c>Admin</c>）。</summary>
    public string? ResumedBy { get; init; }
}

/// <summary><c>POST /api/Admin/CrossDay/Resume</c> 响应条目（设计 §9.6）。</summary>
/// <param name="DetailId">明细 <c>Uid</c>。</param>
/// <param name="OrderId">订单主键。</param>
/// <param name="PosOrderNo">POS 订单号。</param>
/// <param name="LineNo">POS 行号。</param>
/// <param name="DishName">菜品名。</param>
/// <param name="Qty">份数。</param>
/// <param name="CompletedQty">已完成份数。</param>
/// <param name="CancelledQty">回扣后的已退份数。</param>
/// <param name="RemainingQty">还原后的剩余份数（<c>Qty − CancelledQty − CompletedQty</c>）。</param>
/// <param name="WorkflowStage">还原后的主状态文本（<c>Prep</c>/<c>Cook</c>/<c>Expo</c>）。</param>
/// <param name="StageStatus">还原后的阶段状态文本（<c>Waiting</c>）。</param>
/// <param name="BusinessDate">明细所属营业日。</param>
/// <param name="IsCrossDay">跨日标记（已清零 <see langword="false"/>）。</param>
/// <param name="CrossDayDays">跨日天数（已清零 0）。</param>
/// <param name="Version">还原后的版本号（<c>+1</c>）。</param>
public sealed record AdminCrossDayResumeItemDto(
    Guid DetailId,
    Guid OrderId,
    string PosOrderNo,
    int LineNo,
    string DishName,
    decimal Qty,
    decimal CompletedQty,
    decimal CancelledQty,
    decimal RemainingQty,
    string WorkflowStage,
    string StageStatus,
    DateOnly BusinessDate,
    bool IsCrossDay,
    int CrossDayDays,
    int Version);

/// <summary><c>POST /api/Admin/CrossDay/Resume</c> 响应（设计 §9.6）。</summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="ResumedCount">本次恢复条数。</param>
/// <param name="ResumedDetailIds">被恢复的明细 <c>Uid</c> 列表。</param>
/// <param name="Items">恢复后的明细快照。</param>
public sealed record AdminCrossDayResumeResponse(
    string ErrorCode,
    int ResumedCount,
    IReadOnlyList<Guid> ResumedDetailIds,
    IReadOnlyList<AdminCrossDayResumeItemDto> Items);
