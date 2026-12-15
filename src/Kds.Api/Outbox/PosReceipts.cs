namespace Kds.Api.Outbox;

using Kds.Api.Contracts;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// POS 回执的 <c>OutboxMessage</c> 工厂（PRD 08 §10.4 出站回执 / PRD 07 §9.14 字段口径）。
/// </summary>
/// <remarks>
/// <para>
/// <b>先落 Outbox 再发送</b>（PRD 08 §10.4「可靠性要求」①）：回执行在本卡与业务写在**同一个事务**里，
/// POS 不可达只影响出队，不影响 KDS 业务（④）。
/// </para>
/// <para>
/// <c>Payload</c> 存的是 PRD 08 §10.4 的 payload 对象（PascalCase），字段按
/// <c>docs/Prd/schema/outbound.schema.json</c> 的 required 集合给全：
/// <c>Item.Complete</c> 要 <c>PosOrderNo/LineNo/Stage/CompletedQty/Qty/RemainingQty/IsFullComplete/CompletedAt</c>，
/// <c>Item.Undo</c> 要 <c>PosOrderNo/LineNo/UndoStage/RestoredStage/OccurredAt</c>，
/// <c>Order.Done</c> 要 <c>PosOrderNo/CompletedAt</c>（schema 另给可选 <c>TotalElapsedSeconds</c>），
/// <c>Item.Cancelled</c> 要 <c>PosOrderNo/LineNo/CancelledQty/Qty/RemainingQty/IsFullCancel/CancelledAt</c>
/// （schema 另给可选 <c>DetailId/GiftQty/IsGift/Reason/Source</c>）。
/// </para>
/// <para>
/// <c>IdempotencyKey</c> 按 PRD「<c>DetailId + Stage</c>」口径再带一次操作 <c>Uid</c>：
/// 唯一索引在表上（<c>UX_Outbox_IdempotencyKey</c>），而同一明细同一工序可以合法地多次部分划单，
/// 只拼 <c>DetailId + Stage</c> 会把第二次写成唯一键冲突。
/// </para>
/// </remarks>
public static class PosReceipts
{
    /// <summary>回执目标：门店默认回执 POS。</summary>
    public const string TargetPos = "Pos";

    /// <summary>出站事件：某明细某工序划单完成（含部分完成）。</summary>
    public const string EventItemComplete = "Item.Complete";

    /// <summary>出站事件：撤销划单。</summary>
    public const string EventItemUndo = "Item.Undo";

    /// <summary>出站事件：整单全部明细到达终态。</summary>
    public const string EventOrderDone = "Order.Done";

    /// <summary>出站事件：退菜回执（仅 KDS 主动取消，PRD §10.4 / D14）。</summary>
    public const string EventItemCancelled = "Item.Cancelled";

    /// <summary>退菜来源：POS（schema <c>Source</c> 枚举）。</summary>
    public const string CancelSourcePos = "Pos";

    /// <summary>退菜来源：厨房屏（仅 <c>AllowKitchenCancel=1</c>）。</summary>
    public const string CancelSourceKitchen = "Kitchen";

    /// <summary>退菜来源：跨营业日清理（PRD §2.14；恒 <c>IsFullCancel=true</c>）。</summary>
    public const string CancelSourceCrossDayAutoClose = "CrossDayAutoClose";

    /// <summary>消息状态：待发送。</summary>
    public const string StatusPending = OutboxStatuses.Pending;

    /// <summary>
    /// 整单完成回执的幂等键（<c>Order.Done:{OrderId}</c>）：一张单只入队一次，
    /// 撤销后再划完也不重发；<c>UX_Outbox_IdempotencyKey</c> 唯一索引兜底。
    /// </summary>
    /// <param name="orderId">订单 <c>Uid</c>。</param>
    public static string OrderDoneIdempotencyKey(Guid orderId) => $"{EventOrderDone}:{orderId}";

    /// <summary>划单回执（<c>Item.Complete</c>）。</summary>
    /// <param name="storeId">门店 <c>Uid</c>。</param>
    /// <param name="terminalId">操作终端 <c>Uid</c>。</param>
    /// <param name="line">行快照（变更**前**的快照 + 本次份数由调用方给）。</param>
    /// <param name="posOrderNo">POS 订单号（本次写路径一次性取到，保证不出现空号回执）。</param>
    /// <param name="stage">本次完成的工序。</param>
    /// <param name="completedQty">**本次**完成份数（不是累计）。</param>
    /// <param name="remainingQty">剩余未完成份数。</param>
    /// <param name="isFullComplete">本阶段是否全量完成。</param>
    /// <param name="stationId">当前阶段主档口。</param>
    /// <param name="completedAt">完成时刻（Master 时钟）。</param>
    /// <param name="stageElapsedSeconds">本阶段耗时。</param>
    /// <param name="skippedStages">越级完成被跳过的工序（V1 恒空，字段留给 V2 手动流转）。</param>
    /// <param name="operationUid">本次操作记录 <c>Uid</c>（幂等键的一部分）。</param>
    /// <param name="createdAt">入队时刻。</param>
    public static OutboxMessage ItemComplete(
        Guid storeId,
        Guid terminalId,
        in LineSnapshot line,
        string posOrderNo,
        string stage,
        decimal completedQty,
        decimal remainingQty,
        bool isFullComplete,
        Guid? stationId,
        DateTimeOffset completedAt,
        int? stageElapsedSeconds,
        IReadOnlyList<string> skippedStages,
        Guid operationUid,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(posOrderNo);
        ArgumentNullException.ThrowIfNull(stage);

        var payload = new
        {
            PosOrderNo = posOrderNo,
            LineNo = line.LineNo,
            DetailId = line.DetailId,
            Stage = stage,
            CompletedQty = completedQty,
            Qty = line.Qty,
            RemainingQty = remainingQty,
            IsFullComplete = isFullComplete,
            GiftQty = line.GiftQty,
            IsGift = (line.GiftQty ?? 0m) > 0m,
            TerminalId = terminalId,
            StationId = stationId,
            CompletedAt = completedAt,
            StageElapsedSeconds = stageElapsedSeconds,
            SkippedStages = skippedStages,
        };

        return Create(
            storeId,
            EventItemComplete,
            payload,
            $"{EventItemComplete}:{line.DetailId:N}:{stage}:{operationUid:N}",
            createdAt);
    }

    /// <summary>撤销回执（<c>Item.Undo</c>）。</summary>
    /// <param name="storeId">门店 <c>Uid</c>。</param>
    /// <param name="line">行快照。</param>
    /// <param name="posOrderNo">POS 订单号。</param>
    /// <param name="undoStage">被撤销的工序。</param>
    /// <param name="restoredStage">回退到的工序（<c>Pending</c> = 退回未开始）。</param>
    /// <param name="qty">被撤销的份数。</param>
    /// <param name="operationUid">被撤销的那次操作 <c>Uid</c>（幂等键的一部分）。</param>
    /// <param name="occurredAt">撤销发生时刻。</param>
    /// <param name="createdAt">入队时刻。</param>
    public static OutboxMessage ItemUndo(
        Guid storeId,
        in LineSnapshot line,
        string posOrderNo,
        string undoStage,
        string restoredStage,
        decimal qty,
        Guid operationUid,
        DateTimeOffset occurredAt,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(posOrderNo);
        ArgumentNullException.ThrowIfNull(undoStage);
        ArgumentNullException.ThrowIfNull(restoredStage);

        var payload = new
        {
            PosOrderNo = posOrderNo,
            LineNo = line.LineNo,
            DetailId = line.DetailId,
            UndoStage = undoStage,
            RestoredStage = restoredStage,
            Qty = qty,
            OccurredAt = occurredAt,
        };

        return Create(
            storeId,
            EventItemUndo,
            payload,
            $"{EventItemUndo}:{line.DetailId:N}:{undoStage}:{operationUid:N}",
            createdAt);
    }

    /// <summary>整单完成回执（<c>Order.Done</c>）：整单全部明细到达终态时发一次。</summary>
    /// <param name="storeId">门店 <c>Uid</c>。</param>
    /// <param name="orderId">订单 <c>Uid</c>。</param>
    /// <param name="posOrderNo">POS 订单号。</param>
    /// <param name="completedAt">整单完成时刻（Master 时钟）。</param>
    /// <param name="detailCount">订单明细行数（<c>OrderDetail</c> 行数）。</param>
    /// <param name="totalElapsedSeconds">整单总耗时（下单 → 完成），无法计算时为 <see langword="null"/>。</param>
    /// <param name="createdAt">入队时刻。</param>
    /// <remarks>
    /// schema 的 <c>required</c> 是 <c>PosOrderNo</c> / <c>CompletedAt</c>，另给可选 <c>TotalElapsedSeconds</c>；
    /// <c>OrderId</c> / <c>DetailCount</c> 是出站宽松（<c>additionalProperties: true</c>）下的透出字段。
    /// 幂等键固定 <c>Order.Done:{OrderId}</c>（见 <see cref="OrderDoneIdempotencyKey"/>）。
    /// </remarks>
    public static OutboxMessage OrderDone(
        Guid storeId,
        Guid orderId,
        string posOrderNo,
        DateTimeOffset completedAt,
        int detailCount,
        int? totalElapsedSeconds,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(posOrderNo);

        var payload = new
        {
            PosOrderNo = posOrderNo,
            OrderId = orderId,
            CompletedAt = completedAt,
            TotalElapsedSeconds = totalElapsedSeconds,
            DetailCount = detailCount,
        };

        return Create(storeId, EventOrderDone, payload, OrderDoneIdempotencyKey(orderId), createdAt);
    }

    /// <summary>
    /// 退菜回执的幂等键（<c>Item.Cancelled:{DetailId}:{operationUid}</c>）：同一次退菜操作只入队一次，
    /// <c>UX_Outbox_IdempotencyKey</c> 唯一索引兜底；同一明细可合法地多次部分退，故必须带操作 <c>Uid</c>。
    /// </summary>
    /// <param name="detailId">明细 <c>Uid</c>。</param>
    /// <param name="operationUid">本次退菜操作记录 <c>Uid</c>。</param>
    public static string ItemCancelledIdempotencyKey(Guid detailId, Guid operationUid)
        => $"{EventItemCancelled}:{detailId}:{operationUid}";

    /// <summary>退菜回执（<c>Item.Cancelled</c>）。</summary>
    /// <param name="storeId">门店 <c>Uid</c>。</param>
    /// <param name="line">行快照（退菜**前**的快照；累计已退份数取 <see cref="LineSnapshot.CancelledQty"/>）。</param>
    /// <param name="posOrderNo">POS 订单号。</param>
    /// <param name="cancelledQty"><b>本次</b>退份数。</param>
    /// <param name="reason">退菜原因（可选，schema <c>Reason</c>）。</param>
    /// <param name="source">退菜来源（可选，取 <see cref="CancelSourcePos"/> / <see cref="CancelSourceKitchen"/> /
    /// <see cref="CancelSourceCrossDayAutoClose"/>）。</param>
    /// <param name="operationUid">本次退菜操作记录 <c>Uid</c>（幂等键的一部分）。</param>
    /// <param name="cancelledAt">退菜时刻（Master 时钟）。</param>
    /// <param name="createdAt">入队时刻。</param>
    /// <remarks>
    /// <para>
    /// <c>RemainingQty</c> 按 D14 口径由快照与本次退数推导：
    /// <c>Qty − (CancelledQty + cancelledQty) − CompletedQty</c>；
    /// <c>IsFullCancel</c> 按 PRD §10.4 补注「同理 IsFullCancel 看 RemainingQty」由 <c>RemainingQty = 0</c> 派生，
    /// 不接受调用方另传布尔，避免与份数不一致。
    /// </para>
    /// <para>
    /// 出站 schema 宽松（<c>additionalProperties: true</c>）但可选字段的类型仍是具体类型：
    /// <c>Reason</c> / <c>Source</c> 为 <see langword="null"/> 时不写入 payload（写 <c>null</c> 会违反 schema 的
    /// <c>type: string</c>）。
    /// </para>
    /// <para>
    /// <b>TODO（触发点）</b>：入站 <c>Item.Remove</c> 尚未实现，本卡只落工厂 + 单测。接线时注意 PRD v6.99 / D14：
    /// <c>Item.Cancelled</c> 只用于 KDS 主动取消（跨日清理 <c>Source=CrossDayAutoClose</c>、<c>IsFullCancel=true</c>；
    /// <c>AllowKitchenCancel=1</c> 时 <c>Source=Kitchen</c>），POS 发起的 <c>Item.Remove</c> 不回执。
    /// </para>
    /// </remarks>
    public static OutboxMessage ItemCancelled(
        Guid storeId,
        in LineSnapshot line,
        string posOrderNo,
        decimal cancelledQty,
        string? reason,
        string? source,
        Guid operationUid,
        DateTimeOffset cancelledAt,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(posOrderNo);

        var remainingQty = QtyMath.Remaining(line.Qty, line.CancelledQty + cancelledQty, line.CompletedQty);
        var isFullCancel = QtyMath.IsZero(remainingQty);

        var payload = new Dictionary<string, object?>
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = line.LineNo,
            ["DetailId"] = line.DetailId,
            ["CancelledQty"] = cancelledQty,
            ["Qty"] = line.Qty,
            ["RemainingQty"] = remainingQty,
            ["IsFullCancel"] = isFullCancel,
            ["IsGift"] = (line.GiftQty ?? 0m) > 0m,
            ["CancelledAt"] = cancelledAt,
        };

        if (line.GiftQty is { } giftQty)
        {
            payload["GiftQty"] = giftQty;
        }

        if (reason is not null)
        {
            payload["Reason"] = reason;
        }

        if (source is not null)
        {
            payload["Source"] = source;
        }

        return Create(
            storeId,
            EventItemCancelled,
            payload,
            ItemCancelledIdempotencyKey(line.DetailId, operationUid),
            createdAt);
    }

    private static OutboxMessage Create<T>(
        Guid storeId,
        string eventType,
        T payload,
        string idempotencyKey,
        DateTimeOffset createdAt) => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TargetKind = TargetPos,
            EventType = eventType,
            Payload = WireJson.Serialize(payload),
            IdempotencyKey = idempotencyKey,
            Status = StatusPending,
            RetryCount = 0,
            NextRetryAt = null,
            LastError = null,
            CreatedAt = createdAt,
            SentAt = null,
        };
}
