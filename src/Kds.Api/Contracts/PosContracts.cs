namespace Kds.Api.Contracts;

/// <summary>
/// 入站事件受理结果（<c>POST /api/Pos/Events</c> 200 响应）。
/// </summary>
/// <remarks>
/// 同一 <c>EventId</c> 重复投递时原样返回首次受理结果（幂等，PRD 08 §10.2 / §10.3），
/// 因此本对象也整体序列化进 <c>OperationLog.AfterState</c> 作为「首次结果」的持久化载体。
/// </remarks>
/// <param name="ErrorCode">线上错误码（成功恒为 <c>OK</c>，PRD 08 §10.6）。</param>
/// <param name="EventId">事件幂等键（信封 <c>EventId</c>）。</param>
/// <param name="EventType">事件类型（本端点当前为 <c>Order.Create</c>）。</param>
/// <param name="OrderId">新建订单主键（<c>OrderHeader.OrderId</c>）。</param>
/// <param name="PosOrderNo">POS 订单号。</param>
/// <param name="DetailIds">新建明细主键（按 <c>Lines</c> 顺序，一行 = 一个 POS <c>LineNo</c>）。</param>
/// <param name="DetailCount">新建明细数。</param>
/// <param name="ProcessedAt">Master 受理时刻（秒级，Master 时钟）。</param>
public sealed record PosEventResponse(
    string ErrorCode,
    Guid EventId,
    string EventType,
    Guid OrderId,
    string PosOrderNo,
    IReadOnlyList<Guid> DetailIds,
    int DetailCount,
    DateTimeOffset ProcessedAt);
