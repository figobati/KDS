namespace Kds.Api.Contracts;

/// <summary>管理端报损行条目（<c>GET /api/Admin/Voids</c> 三用一表；设计 <c>docs/Design/sold-out-void.md</c> §5.5.1）。</summary>
/// <remarks>
/// <c>VoidableQty = max(0, CompletedQty − VoidQty)</c>（终态行 <c>Void</c> / <c>Cancelled</c> / <c>Closed</c> 恒 0）。
/// <c>VoidReasonCode = null</c> 表示 POS 发起报损未带原因（待归因，走 <c>POST /api/Admin/voids/{detailId}/Reason</c> 补填）。
/// </remarks>
/// <param name="DetailId">明细 <c>Uid</c>（<c>OrderDetail.DetailId</c>）。</param>
/// <param name="OrderId">订单 <c>Uid</c>。</param>
/// <param name="PosOrderNo">POS 订单号（<c>OrderHeader</c> JOIN）。</param>
/// <param name="TableNo">桌号（<c>OrderDetail.TableNo</c>，可空）。</param>
/// <param name="LineNo">行号。</param>
/// <param name="DishItemId">品项 <c>Uid</c>（可空）。</param>
/// <param name="DishName">品名。</param>
/// <param name="Qty">整行份数。</param>
/// <param name="CompletedQty">已完成份数。</param>
/// <param name="CancelledQty">已退份数。</param>
/// <param name="VoidQty">已报损份数。</param>
/// <param name="VoidableQty">可报损份数（<c>max(0, CompletedQty − VoidQty)</c>；终态行为 0）。</param>
/// <param name="VoidReasonCode">报损原因序号（<see langword="null"/> = 待归因）。</param>
/// <param name="VoidRemark">报损备注。</param>
/// <param name="VoidAt">报损时刻。</param>
/// <param name="VoidBy">报损人。</param>
/// <param name="WorkflowStage">工序：<c>Pending</c> / <c>Prep</c> / <c>Cook</c> / <c>Expo</c> / <c>Done</c> / <c>Void</c> / <c>Cancelled</c> / <c>Closed</c>。</param>
/// <param name="BusinessDate">营业日（<c>yyyy-MM-dd</c>）。</param>
public sealed record AdminVoidLineDto(
    Guid DetailId,
    Guid OrderId,
    string PosOrderNo,
    string? TableNo,
    int LineNo,
    Guid? DishItemId,
    string DishName,
    decimal Qty,
    decimal CompletedQty,
    decimal CancelledQty,
    decimal VoidQty,
    decimal VoidableQty,
    int? VoidReasonCode,
    string? VoidRemark,
    DateTimeOffset? VoidAt,
    string? VoidBy,
    string WorkflowStage,
    string BusinessDate);

/// <summary><c>POST /api/Admin/voids/{detailId:guid}/Reason</c> 请求：补填 / 纠正报损原因（设计 §5.5.2）。</summary>
/// <remarks>
/// <see cref="VoidReasonCode"/> 缺省 → <c>VoidReasonCodeRequired</c>；不在 <see cref="Kds.Core.Domain.Enums.VoidReasonCode"/> 枚举
/// → <c>UnknownVoidReasonCode:{n}</c>；<c>99</c>（其它）且 <see cref="VoidRemark"/> 空 → <c>VoidRemarkRequired</c>；
/// <see cref="VoidRemark"/> &gt; 200 → <c>VoidRemarkTooLong</c>。
/// 备注 <see langword="null"/>/空串 = 不改（保留现值）；本端点不改 <c>VoidBy</c> / <c>VoidAt</c> / <c>VoidQty</c>，不入队 Outbox。
/// </remarks>
public sealed class AdminVoidReasonRequest
{
    /// <summary>报损原因序号（必填；<c>VoidReasonCode</c> 枚举：0/10/20/30/40/50/60/70/99）。</summary>
    public int? VoidReasonCode { get; init; }

    /// <summary>报损备注（可选，≤200；原因 <c>99</c> 时必填）。</summary>
    public string? VoidRemark { get; init; }
}
