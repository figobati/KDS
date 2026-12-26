namespace Kds.Api.Outbox;

using System.Security.Cryptography;
using System.Text;
using Kds.Api.Contracts;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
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
/// （schema 另给可选 <c>DetailId/GiftQty/IsGift/Reason/Source</c>），
/// <c>Item.Void</c> 要 <c>PosOrderNo/LineNo/VoidQty/VoidedAt</c>（schema 另给可选
/// <c>DetailId/VoidReasonCode/VoidRemark/VoidedBy</c>），
/// <c>Item.UnableToCook</c> 要 <c>PosOrderNo/LineNo/Reason/RequestedAt</c>（schema 另给可选
/// <c>DetailId/RequestedBy</c>），
/// <c>Item.SoldOutRequest</c> 要 <c>Mode/Items[]</c>（<c>Items[]</c> 每项要 <c>Target</c>；schema 另给可选
/// <c>SoldOutType/LimitQty/EndAt</c> 与顶层 <c>ReasonCode/Remark/RequestedBy/RequestedAt/PosOrderNo</c>），
/// <c>Heartbeat</c> 要 <c>StoreId/SentAt</c>（schema 另给可选 <c>PendingOutboxCount/OldestPendingSeconds/DbHealthy</c>），
/// <c>Error</c> 要 <c>ErrorCode/ErrorMessage</c>（schema 另给可选 <c>EventId/TraceId</c>）。
/// </para>
/// <para>
/// <c>IdempotencyKey</c> 按 PRD「<c>DetailId + Stage</c>」口径再带一次操作 <c>Uid</c>：
/// 唯一索引在表上（<c>UX_Outbox_IdempotencyKey</c>），而同一明细同一工序可以合法地多次部分划单，
/// 只拼 <c>DetailId + Stage</c> 会把第二次写成唯一键冲突。报损 / 做不了 / 沽清申请同理：
/// 明细动作带 <c>DetailId + operationUid</c>，菜单动作带 <c>ItemCode（或目标 Uid）+ operationUid</c>。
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

    /// <summary>出站事件：报损回执（KDS 管理端发起作废，PRD 03 §2.17.4）。</summary>
    public const string EventItemVoid = "Item.Void";

    /// <summary>出站事件：做不了 / 沽清申请（厨房做不了，请 POS 决定是否退菜，PRD 08 §10.4）。</summary>
    public const string EventItemUnableToCook = "Item.UnableToCook";

    /// <summary>出站事件：沽清申请 / 沽清通知（菜单动作非订单动作，PRD 03 §2.18.3）。</summary>
    public const string EventItemSoldOutRequest = "Item.SoldOutRequest";

    /// <summary>沽清模式：请 POS 确认后生效（对应 <c>SoldOutMode=PosConfirm</c>）。</summary>
    public const string SoldOutModeRequest = "Request";

    /// <summary>沽清模式：KDS 已本地生效，请 POS 同步菜单（对应 <c>SoldOutMode=KdsDirect</c>）。</summary>
    public const string SoldOutModeNotify = "Notify";

    /// <summary>沽清时效：一直沽清直到人工恢复（默认）。</summary>
    public const string SoldOutTypeUntilManual = "UntilManual";

    /// <summary>沽清时效：到 <c>EndAt</c> 自动恢复。</summary>
    public const string SoldOutTypeUntilTime = "UntilTime";

    /// <summary>沽清时效：限量 <c>LimitQty</c> 份，售完自动沽清。</summary>
    public const string SoldOutTypeLimitedQty = "LimitedQty";

    /// <summary>
    /// <c>EventLog.ErrorCode</c> 告警码（设计 docs/Design/sold-out-void.md §6.2）：无未结束沽清记录、同品项同店同日已有
    /// <c>Ended</c> 且 <c>ended.EndAt &gt; (item.StartAt ?? 信封 Timestamp)</c> → 迟到 <c>Active</c> 回传忽略不落库。
    /// 只走 <c>EventLog.ErrorCode</c>，不进 HTTP <c>ErrorCode</c> 枚举。
    /// </summary>
    public const string AlertStaleSoldOutActive = "STALE_SOLDOUT_ACTIVE";

    /// <summary>
    /// <c>EventLog.ErrorCode</c> 告警码（§6.2 B）：无 <c>Requested</c>、同日有 <c>Ended</c> 且
    /// <c>ended.EndAt ≥ 信封 Timestamp</c> → 迟到 <c>Rejected</c> 回传忽略不落库。不入 HTTP <c>ErrorCode</c> 枚举。
    /// </summary>
    public const string AlertStaleSoldOutRejected = "STALE_SOLDOUT_REJECTED";

    /// <summary>
    /// <c>EventLog.ErrorCode</c> 告警码（§6.2 B）：无 <c>Requested</c>、同日已有 <c>Rejected</c> 记录 → 重复
    /// <c>Rejected</c> 回传忽略（幂等）不新建行。不入 HTTP <c>ErrorCode</c> 枚举。
    /// </summary>
    public const string AlertDuplicateSoldOutRejected = "DUPLICATE_SOLDOUT_REJECTED";

    /// <summary>
    /// <c>EventLog.ErrorCode</c> 告警码：<c>ITEM_SOLDOUT</c>（<c>common.schema.json#/$defs/ErrorCode</c> 闭集成员，
    /// 沽清相关冲突）；只作告警/出站 <c>Error</c> 载体，不入 HTTP <c>ErrorCode</c> 枚举。
    /// </summary>
    public const string AlertItemSoldOut = "ITEM_SOLDOUT";

    /// <summary>退菜来源：POS（schema <c>Source</c> 枚举）。</summary>
    public const string CancelSourcePos = "Pos";

    /// <summary>退菜来源：厨房屏（仅 <c>AllowKitchenCancel=1</c>）。</summary>
    public const string CancelSourceKitchen = "Kitchen";

    /// <summary>退菜来源：跨营业日清理（PRD §2.14；恒 <c>IsFullCancel=true</c>）。</summary>
    public const string CancelSourceCrossDayAutoClose = "CrossDayAutoClose";

    /// <summary>出站事件：定时心跳（供 POS 监控 KDS 存活与积压，PRD §10.4）。</summary>
    public const string EventHeartbeat = "Heartbeat";

    /// <summary>出站事件：事件处理失败通知（入站事件校验失败 / 业务拒绝，PRD §10.4）。</summary>
    public const string EventError = "Error";

    /// <summary><c>common.schema.json#/$defs/ErrorCode</c> 闭集（出站 <c>Error</c> 允许的线上错误码）。</summary>
    private static readonly HashSet<string> OutboundErrorCodes = new(StringComparer.Ordinal)
    {
        "VALIDATION_FAILED",
        "DUPLICATE_EVENT",
        "ORDER_NOT_FOUND",
        "DETAIL_NOT_FOUND",
        "DETAIL_CANCELLED",
        "DETAIL_CLOSED",
        "CANCEL_EXCEEDS_REMAINING",
        "VOID_EXCEEDS_COMPLETED",
        "VERSION_CONFLICT",
        "STAGE_INVALID",
        AlertItemSoldOut,
        "POS_CLOCK_SKEW",
        "UNKNOWN_NOTIFY_STATE",
        "POS_ROLE_UNMAPPED",
        "UNDO_WINDOW_EXPIRED",
        "UNDO_STATE_ADVANCED",
        "UNDO_ALREADY_REVERTED",
        "UNDO_CONFLICT",
        "AUTH_REQUIRED",
        "AUTH_FAILED",
        "FORBIDDEN",
        "INTERNAL_ERROR",
    };

    /// <summary>消息状态：待发送。</summary>
    public const string StatusPending = OutboxStatuses.Pending;

    /// <summary>
    /// 整单完成回执的幂等键（<c>Order.Done:{OrderId}</c>）：一张单只入队一次，
    /// 撤销后再划完也不重发；<c>UX_Outbox_IdempotencyKey</c> 唯一索引兜底。
    /// </summary>
    /// <param name="orderId">订单 <c>Uid</c>。</param>
    public static string OrderDoneIdempotencyKey(Guid orderId) => $"{EventOrderDone}:{orderId}";

    /// <summary>划单回执（<c>Item.Complete</c>）。</summary>
    /// <param name="storeId">门店编号。</param>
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
        string storeId,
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
    /// <param name="storeId">门店编号。</param>
    /// <param name="line">行快照。</param>
    /// <param name="posOrderNo">POS 订单号。</param>
    /// <param name="undoStage">被撤销的工序。</param>
    /// <param name="restoredStage">回退到的工序（<c>Pending</c> = 退回未开始）。</param>
    /// <param name="qty">被撤销的份数。</param>
    /// <param name="operationUid">被撤销的那次操作 <c>Uid</c>（幂等键的一部分）。</param>
    /// <param name="occurredAt">撤销发生时刻。</param>
    /// <param name="createdAt">入队时刻。</param>
    public static OutboxMessage ItemUndo(
        string storeId,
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
    /// <param name="storeId">门店编号。</param>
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
        string storeId,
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
    /// <param name="storeId">门店编号。</param>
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
        string storeId,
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

    /// <summary>
    /// 报损回执的幂等键（<c>Item.Void:{DetailId}:{operationUid}</c>）：同一次报损操作只入队一次，
    /// <c>UX_Outbox_IdempotencyKey</c> 唯一索引兜底；同一明细可合法地分多次报损，故必须带操作 <c>Uid</c>。
    /// </summary>
    /// <param name="detailId">明细 <c>Uid</c>。</param>
    /// <param name="operationUid">本次报损操作记录 <c>Uid</c>。</param>
    public static string ItemVoidIdempotencyKey(Guid detailId, Guid operationUid)
        => $"{EventItemVoid}:{detailId}:{operationUid}";

    /// <summary>报损回执（<c>Item.Void</c>，KDS 管理端发起作废）。</summary>
    /// <param name="storeId">门店编号。</param>
    /// <param name="line">行快照（报损前；取 <c>DetailId</c> / <c>LineNo</c>）。</param>
    /// <param name="posOrderNo">POS 订单号。</param>
    /// <param name="voidQty"><b>本次</b>报损份数（必须 &gt; 0，schema <c>PositiveQty</c>）。</param>
    /// <param name="voidReasonCode">报损原因序号（KDS 号段 <see cref="VoidReasonCode"/>，按整数写入 payload）。</param>
    /// <param name="voidRemark">报损备注（可选，schema maxLength 200）；<see langword="null"/> 不写入 payload。</param>
    /// <param name="voidedBy">操作人（可选，标注用不做权限判断，schema maxLength 64）；<see langword="null"/> 不写入 payload。</param>
    /// <param name="operationUid">本次报损操作记录 <c>Uid</c>（幂等键的一部分）。</param>
    /// <param name="voidedAt">报损时刻（Master 时钟）。</param>
    /// <param name="createdAt">入队时刻。</param>
    /// <remarks>
    /// <para>
    /// schema <c>required</c> 为 <c>PosOrderNo / LineNo / VoidQty / VoidedAt</c>；<c>DetailId</c> 为宽松透出字段。
    /// schema 的字段名是 <c>VoidedAt</c>（PRD 03 §2.17.4 示例写 <c>OccurredAt</c>），以 schema 为准。
    /// </para>
    /// <para>
    /// <b>TODO（触发点）</b>：管理端报损端点尚未实现（PRD 08 §10.5 管理端清单未列该路径）。接线时须满足 PRD 03 §2.17.4：
    /// <c>VoidQty ≤ CompletedQty − 已报损份数</c>（超出返 <c>VOID_EXCEEDS_COMPLETED</c>），报损写 <c>OrderDetail.VoidQty /
    /// VoidReasonCode</c> 与本回执在**同一事务**入队；原因由操作人填（<c>VoidReasonByKds=true</c>）。
    /// </para>
    /// </remarks>
    public static OutboxMessage ItemVoid(
        string storeId,
        in LineSnapshot line,
        string posOrderNo,
        decimal voidQty,
        VoidReasonCode voidReasonCode,
        string? voidRemark,
        string? voidedBy,
        Guid operationUid,
        DateTimeOffset voidedAt,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(posOrderNo);
        if (!QtyMath.IsPositive(voidQty))
        {
            throw new ArgumentOutOfRangeException(nameof(voidQty), voidQty, "报损份数必须为正数（schema PositiveQty）。");
        }

        var payload = new Dictionary<string, object?>
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = line.LineNo,
            ["DetailId"] = line.DetailId,
            ["VoidQty"] = voidQty,
            ["VoidReasonCode"] = (int)voidReasonCode,
            ["VoidedAt"] = voidedAt,
        };

        if (voidRemark is not null)
        {
            payload["VoidRemark"] = voidRemark;
        }

        if (voidedBy is not null)
        {
            payload["VoidedBy"] = voidedBy;
        }

        return Create(
            storeId,
            EventItemVoid,
            payload,
            ItemVoidIdempotencyKey(line.DetailId, operationUid),
            createdAt);
    }

    /// <summary>
    /// 做不了回执的幂等键（<c>Item.UnableToCook:{DetailId}:{operationUid}</c>）：同一次「做不了」只入队一次，
    /// <c>UX_Outbox_IdempotencyKey</c> 唯一索引兜底；同一明细可在不同时点再次点「做不了」，故必须带操作 <c>Uid</c>。
    /// </summary>
    /// <param name="detailId">明细 <c>Uid</c>。</param>
    /// <param name="operationUid">本次操作记录 <c>Uid</c>。</param>
    public static string ItemUnableToCookIdempotencyKey(Guid detailId, Guid operationUid)
        => $"{EventItemUnableToCook}:{detailId}:{operationUid}";

    /// <summary>做不了 / 沽清申请回执（<c>Item.UnableToCook</c>：厨房做不了，请 POS 决定是否退菜）。</summary>
    /// <param name="storeId">门店编号。</param>
    /// <param name="line">行快照（取 <c>DetailId</c> / <c>LineNo</c>）。</param>
    /// <param name="posOrderNo">POS 订单号。</param>
    /// <param name="reason">原因自由文本（必填，如「鲈鱼已售完」，schema maxLength 200）。</param>
    /// <param name="requestedBy">发起人（可选，屏账号；<see langword="null"/> 不写入 payload）。</param>
    /// <param name="operationUid">本次操作记录 <c>Uid</c>（幂等键的一部分）。</param>
    /// <param name="requestedAt">发起时刻（Master 时钟）。</param>
    /// <param name="createdAt">入队时刻。</param>
    /// <remarks>
    /// <para>
    /// schema <c>required</c> 为 <c>PosOrderNo / LineNo / Reason / RequestedAt</c>；<c>DetailId</c> 为宽松透出字段。
    /// 与报损 / 退菜不同：<c>Item.UnableToCook</c> **绝不让 KDS 自行改数量**（PRD 08 §10.4 / §4.7.2），
    /// 只把「做不了」的事实告诉 POS，由服务员决定是否退菜。
    /// </para>
    /// <para>
    /// <b>TODO（触发点）</b>：屏上「做不了」按钮（管理端报损端点 / 沽清端点均尚未实现）→ 入队。接线时须先看
    /// <c>SupportsUnableToCook</c> 能力位：POS 不支持时**隐藏按钮**，不产生本回执（PRD 08 §10.9）。
    /// </para>
    /// </remarks>
    public static OutboxMessage ItemUnableToCook(
        string storeId,
        in LineSnapshot line,
        string posOrderNo,
        string reason,
        string? requestedBy,
        Guid operationUid,
        DateTimeOffset requestedAt,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(posOrderNo);
        ArgumentNullException.ThrowIfNull(reason);

        var payload = new Dictionary<string, object?>
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = line.LineNo,
            ["DetailId"] = line.DetailId,
            ["Reason"] = reason,
            ["RequestedAt"] = requestedAt,
        };

        if (requestedBy is not null)
        {
            payload["RequestedBy"] = requestedBy;
        }

        return Create(
            storeId,
            EventItemUnableToCook,
            payload,
            ItemUnableToCookIdempotencyKey(line.DetailId, operationUid),
            createdAt);
    }

    /// <summary>
    /// 沽清申请 / 通知的幂等键（单条 <c>Item.SoldOutRequest:{ItemCode|目标Uid}:{operationUid}</c>；
    /// 批量 <c>Item.SoldOutRequest:Batch{n}:{目标指纹}:{operationUid}</c>）：同一次操作只入队一次，
    /// <c>UX_Outbox_IdempotencyKey</c> 唯一索引兜底。
    /// </summary>
    /// <param name="items">沽清目标列表（至少 1 项）。</param>
    /// <param name="operationUid">本次沽清操作记录 <c>Uid</c>。</param>
    /// <remarks>
    /// <para>
    /// 单条按卡上「<c>ItemCode</c> + <c>operationUid</c>」口径：优先 <c>ItemCode</c>，无编码时回落
    /// <c>DishItemId</c> / <c>DishTypeId</c> / <c>TypeCode</c>（最长 121 字符，在 <c>nvarchar(128)</c> 内）。
    /// </para>
    /// <para>
    /// 批量请求可能一次带多个品项，且 <c>ItemCode</c> 最长 64 —— 逐个拼上必超 128 字符上限。故批量取
    /// 「目标键按序排序后的 SHA-256 前 16 位十六进制」作指纹：长度有界、同批同键、异批异键。
    /// </para>
    /// </remarks>
    public static string ItemSoldOutRequestIdempotencyKey(IReadOnlyList<SoldOutRequestItem> items, Guid operationUid)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException("沽清申请至少需要一个品项目标（schema minItems: 1）。", nameof(items));
        }

        if (items.Count == 1)
        {
            return $"{EventItemSoldOutRequest}:{SoldOutItemKey(items[0])}:{operationUid}";
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', items.Select(SoldOutItemKey).OrderBy(key => key, StringComparer.Ordinal))));
        return $"{EventItemSoldOutRequest}:Batch{items.Count}:{Convert.ToHexString(hash.AsSpan(0, 8))}:{operationUid}";
    }

    /// <summary>沽清申请 / 沽清通知回执（<c>Item.SoldOutRequest</c>；菜单动作，非订单动作）。</summary>
    /// <param name="storeId">门店编号。</param>
    /// <param name="mode">模式：<see cref="SoldOutModeRequest"/>（PosConfirm 请 POS 确认）/
    /// <see cref="SoldOutModeNotify"/>（KdsDirect 已本地生效，请 POS 同步菜单）。</param>
    /// <param name="items">沽清目标列表（批量；至少 1 项，每项 <c>Target</c> 至少给一个目标字段）。</param>
    /// <param name="posOrderNo">可选关联订单号（通常缺省；schema 允许缺省，与其余事件不同）。</param>
    /// <param name="reasonCode">沽清原因序号（PRD 03 §2.18.6：0/10/20/30/40/50/99；可选）。</param>
    /// <param name="remark">备注（可选，schema maxLength 200）。</param>
    /// <param name="requestedBy">发起人（可选，屏账号或管理端账号，schema maxLength 64）。</param>
    /// <param name="requestedAt">发起时刻（Master 时钟）。</param>
    /// <param name="operationUid">本次沽清操作记录 <c>Uid</c>（幂等键的一部分）。</param>
    /// <param name="createdAt">入队时刻。</param>
    /// <remarks>
    /// <para>
    /// schema <c>required</c> 为 <c>Mode / Items</c>；每项 <c>Items[]</c> 的 <c>required</c> 为 <c>Target</c>，
    /// 可选 <c>SoldOutType / LimitQty / EndAt</c>；顶层可选 <c>ReasonCode / Remark / RequestedBy / RequestedAt / PosOrderNo</c>。
    /// 可选字段为 <see langword="null"/> 时一律不写入 payload（写 <c>null</c> 会违反 schema 的具体类型约束）。
    /// </para>
    /// <para>
    /// <b>TODO（触发点）</b>：`POST /api/Admin/SoldOuts`（PRD 08 §10.8.4）尚未实现。接线时按 <c>SoldOutMode</c> 分流：
    /// <c>PosConfirm</c> → <see cref="SoldOutModeRequest"/> 并入队；<c>KdsDirect</c> → 本地立即生效 + 以
    /// <see cref="SoldOutModeNotify"/> 入队；<c>PosOnly</c> → 拒绝（<c>SOLD_OUT_POS_ONLY</c>）；<c>SupportsSoldOut=false</c>
    /// 时 KdsDirect 不可用（PRD 08 §10.9）。本回执与 <c>SoldOutLog</c> 写入同一事务。
    /// </para>
    /// </remarks>
    public static OutboxMessage ItemSoldOutRequest(
        string storeId,
        string mode,
        IReadOnlyList<SoldOutRequestItem> items,
        string? posOrderNo,
        int? reasonCode,
        string? remark,
        string? requestedBy,
        DateTimeOffset requestedAt,
        Guid operationUid,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(mode);
        ArgumentNullException.ThrowIfNull(items);

        if (mode is not (SoldOutModeRequest or SoldOutModeNotify))
        {
            throw new ArgumentException(
                $"沽清模式只能是 {SoldOutModeRequest}（请 POS 确认）或 {SoldOutModeNotify}（已本地生效请同步菜单）。",
                nameof(mode));
        }

        if (items.Count == 0)
        {
            throw new ArgumentException("沽清申请至少需要一个品项目标（schema minItems: 1）。", nameof(items));
        }

        if (reasonCode is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(reasonCode), reasonCode, "沽清原因序号不能为负（schema minimum: 0）。");
        }

        var itemsPayload = new List<Dictionary<string, object?>>(items.Count);
        foreach (var item in items)
        {
            ArgumentNullException.ThrowIfNull(item);

            var target = new Dictionary<string, object?>();
            if (item.DishItemId is { } dishItemId)
            {
                target["DishItemId"] = dishItemId;
            }

            if (!string.IsNullOrEmpty(item.ItemCode))
            {
                target["ItemCode"] = item.ItemCode;
            }

            if (item.DishTypeId is { } dishTypeId)
            {
                target["DishTypeId"] = dishTypeId;
            }

            if (!string.IsNullOrEmpty(item.TypeCode))
            {
                target["TypeCode"] = item.TypeCode;
            }

            if (target.Count == 0)
            {
                throw new ArgumentException(
                    "沽清目标至少提供 DishItemId / ItemCode / DishTypeId / TypeCode 之一（schema Target minProperties: 1）。",
                    nameof(items));
            }

            var entry = new Dictionary<string, object?> { ["Target"] = target };
            if (item.SoldOutType is not null)
            {
                if (item.SoldOutType is not (SoldOutTypeUntilManual or SoldOutTypeUntilTime or SoldOutTypeLimitedQty))
                {
                    throw new ArgumentException(
                        $"未知沽清时效类型：{item.SoldOutType}（只允许 {SoldOutTypeUntilManual} / {SoldOutTypeUntilTime} / {SoldOutTypeLimitedQty}）。",
                        nameof(items));
                }

                entry["SoldOutType"] = item.SoldOutType;
            }

            if (item.LimitQty is { } limitQty)
            {
                if (!QtyMath.IsPositive(limitQty))
                {
                    throw new ArgumentOutOfRangeException(nameof(items), limitQty, "限量份数必须为正数（schema Qty + 业务口径「限量 N 份」）。");
                }

                entry["LimitQty"] = limitQty;
            }

            if (item.EndAt is { } endAt)
            {
                entry["EndAt"] = endAt;
            }

            itemsPayload.Add(entry);
        }

        var payload = new Dictionary<string, object?>
        {
            ["Mode"] = mode,
            ["Items"] = itemsPayload,
            ["RequestedAt"] = requestedAt,
        };

        if (reasonCode is { } code)
        {
            payload["ReasonCode"] = code;
        }

        if (remark is not null)
        {
            payload["Remark"] = remark;
        }

        if (requestedBy is not null)
        {
            payload["RequestedBy"] = requestedBy;
        }

        if (posOrderNo is not null)
        {
            payload["PosOrderNo"] = posOrderNo;
        }

        return Create(
            storeId,
            EventItemSoldOutRequest,
            payload,
            ItemSoldOutRequestIdempotencyKey(items, operationUid),
            createdAt);
    }

    /// <summary>沽清目标的幂等键片段：优先 <c>ItemCode</c>，否则按 <c>DishItemId</c> / <c>DishTypeId</c> / <c>TypeCode</c> 回落。</summary>
    private static string SoldOutItemKey(SoldOutRequestItem item)
    {
        if (!string.IsNullOrEmpty(item.ItemCode))
        {
            return item.ItemCode;
        }

        if (item.DishItemId is { } dishItemId)
        {
            return dishItemId.ToString();
        }

        if (item.DishTypeId is { } dishTypeId)
        {
            return dishTypeId.ToString();
        }

        if (!string.IsNullOrEmpty(item.TypeCode))
        {
            return item.TypeCode;
        }

        throw new ArgumentException(
            "沽清目标至少提供 DishItemId / ItemCode / DishTypeId / TypeCode 之一（schema Target minProperties: 1）。",
            nameof(item));
    }

    /// <summary>心跳回执的幂等键（<c>Heartbeat:{sentAt 秒级}:{operationUid}</c>）：每次心跳是一次独立发送，必须唯一。</summary>
    /// <param name="sentAt">心跳发送时刻。</param>
    /// <param name="operationUid">本次心跳操作 <c>Uid</c>。</param>
    public static string HeartbeatIdempotencyKey(DateTimeOffset sentAt, Guid operationUid)
        => $"{EventHeartbeat}:{sentAt.ToUnixTimeSeconds()}:{operationUid:N}";

    /// <summary>定时心跳回执（<c>Heartbeat</c>：供 POS 侧监控 KDS 存活与积压）。</summary>
    /// <param name="storeId">门店编号。</param>
    /// <param name="sentAt">心跳发送时刻（Master 时钟）。</param>
    /// <param name="pendingOutboxCount">待发表积压数（可选，schema <c>minimum: 0</c>；<see langword="null"/> 不写入 payload）。</param>
    /// <param name="oldestPendingSeconds">最老待发表滞留时长秒（可选，schema <c>minimum: 0</c>；<see langword="null"/> 不写入 payload）。</param>
    /// <param name="dbHealthy">数据库是否健康（可选；<see langword="null"/> 不写入 payload）。</param>
    /// <param name="operationUid">本次心跳操作 <c>Uid</c>（幂等键的一部分）。</param>
    /// <param name="createdAt">入队时刻。</param>
    /// <remarks>
    /// <para>
    /// schema <c>required</c> 为 <c>StoreId / SentAt</c>；可选 <c>PendingOutboxCount / OldestPendingSeconds / DbHealthy</c>，
    /// 可选字段为 <see langword="null"/> 时不写入 payload（写 <c>null</c> 会违反 schema 的具体类型约束）。
    /// </para>
    /// <para>
    /// <b>TODO（触发点）</b>：定时心跳调度器尚未实现（需随宿主后台服务周期性统计 Outbox 积压并入队）；
    /// 本卡只落工厂 + 单测，接线时按管理端配置的心跳周期触发，并复用 <see cref="EventHeartbeat"/>。
    /// </para>
    /// </remarks>
    public static OutboxMessage Heartbeat(
        string storeId,
        DateTimeOffset sentAt,
        int? pendingOutboxCount,
        int? oldestPendingSeconds,
        bool? dbHealthy,
        Guid operationUid,
        DateTimeOffset createdAt)
    {
        if (pendingOutboxCount is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pendingOutboxCount), pendingOutboxCount, "待发表积压数不能为负（schema minimum: 0）。");
        }

        if (oldestPendingSeconds is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(oldestPendingSeconds), oldestPendingSeconds, "最老待发表滞留时长不能为负（schema minimum: 0）。");
        }

        var payload = new Dictionary<string, object?>
        {
            ["StoreId"] = storeId,
            ["SentAt"] = sentAt,
        };

        if (pendingOutboxCount is { } count)
        {
            payload["PendingOutboxCount"] = count;
        }

        if (oldestPendingSeconds is { } seconds)
        {
            payload["OldestPendingSeconds"] = seconds;
        }

        if (dbHealthy is { } healthy)
        {
            payload["DbHealthy"] = healthy;
        }

        return Create(
            storeId,
            EventHeartbeat,
            payload,
            HeartbeatIdempotencyKey(sentAt, operationUid),
            createdAt);
    }

    /// <summary>出站错误回执的 <c>ErrorMessage</c> 最大长度（schema maxLength: 500）。</summary>
    public const int ErrorMessageMaxLength = 500;

    /// <summary>出站错误回执的 <c>TraceId</c> 最大长度（schema maxLength: 64）。</summary>
    public const int ErrorTraceIdMaxLength = 64;

    /// <summary>
    /// 错误回执的幂等键（<c>Error:{eventId:N|'-'}:{errorCode}:{operationUid}</c>）：同一次失败处理只入队一次，
    /// <c>UX_Outbox_IdempotencyKey</c> 唯一索引兜底；同一入站事件可因不同原因 / 不同次处理产生多条，故带操作 <c>Uid</c>。
    /// </summary>
    /// <param name="eventId">出错的入站事件 <c>EventId</c>（缺省用 <c>-</c>）。</param>
    /// <param name="errorCode">线上错误码（UPPER_SNAKE，须在 <c>common.schema.json#/$defs/ErrorCode</c> 闭集内）。</param>
    /// <param name="operationUid">本次失败处理操作 <c>Uid</c>。</param>
    public static string ErrorIdempotencyKey(Guid? eventId, string errorCode, Guid operationUid)
        => $"{EventError}:{eventId?.ToString("N") ?? "-"}:{errorCode}:{operationUid:N}";

    /// <summary>事件处理失败回执（<c>Error</c>：入站事件校验失败 / 业务拒绝时回执 POS）。</summary>
    /// <param name="storeId">门店编号。</param>
    /// <param name="eventId">出错的入站事件 <c>EventId</c>（可选；<see langword="null"/> 不写入 payload，用于信封本身不可解析的场景）。</param>
    /// <param name="errorCode">线上错误码（UPPER_SNAKE，须在 <c>common.schema.json#/$defs/ErrorCode</c> 闭集内）。</param>
    /// <param name="errorMessage">面向人的简短说明（必填，schema maxLength 500）。</param>
    /// <param name="traceId">链路追踪号（可选，schema maxLength 64；<see langword="null"/> 不写入 payload）。</param>
    /// <param name="operationUid">本次失败处理操作 <c>Uid</c>（幂等键的一部分）。</param>
    /// <param name="createdAt">入队时刻。</param>
    /// <remarks>
    /// <para>
    /// schema <c>required</c> 为 <c>ErrorCode / ErrorMessage</c>；可选 <c>EventId / TraceId</c>。错误码闭集见
    /// <c>common.schema.json#/$defs/ErrorCode</c>（22 个线上码，只增不改）。
    /// </para>
    /// <para>
    /// <b>TODO（触发点）</b>：<c>PosEventService</c> 处理入站事件失败（校验失败 / 业务拒绝）时尚未入队 Error 回执
    /// （本卡红线只改 Outbox/）。接线时注意：<c>DUPLICATE_EVENT</c> 是幂等命中不是失败，不回执 Error；
    /// 失败回执与事件日志落库同一事务，<c>ErrorMessage</c> 超长时截断到 500 字符。
    /// </para>
    /// </remarks>
    public static OutboxMessage Error(
        string storeId,
        Guid? eventId,
        string errorCode,
        string errorMessage,
        string? traceId,
        Guid operationUid,
        DateTimeOffset createdAt)
    {
        ArgumentNullException.ThrowIfNull(errorCode);
        ArgumentNullException.ThrowIfNull(errorMessage);

        if (!OutboundErrorCodes.Contains(errorCode))
        {
            throw new ArgumentException(
                $"未知出站错误码：{errorCode}（须在 common.schema.json#/$defs/ErrorCode 闭集内，UPPER_SNAKE）。",
                nameof(errorCode));
        }

        if (errorMessage.Length > ErrorMessageMaxLength)
        {
            throw new ArgumentException(
                $"错误说明长度 {errorMessage.Length} 超过 schema maxLength {ErrorMessageMaxLength}。",
                nameof(errorMessage));
        }

        if (traceId is not null && traceId.Length > ErrorTraceIdMaxLength)
        {
            throw new ArgumentException(
                $"TraceId 长度 {traceId.Length} 超过 schema maxLength {ErrorTraceIdMaxLength}，请先截断。",
                nameof(traceId));
        }

        var payload = new Dictionary<string, object?>
        {
            ["ErrorCode"] = errorCode,
            ["ErrorMessage"] = errorMessage,
        };

        if (eventId is { } id)
        {
            payload["EventId"] = id;
        }

        if (traceId is not null)
        {
            payload["TraceId"] = traceId;
        }

        return Create(
            storeId,
            EventError,
            payload,
            ErrorIdempotencyKey(eventId, errorCode, operationUid),
            createdAt);
    }

    private static OutboxMessage Create<T>(
        string storeId,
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
