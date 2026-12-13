namespace Kds.Api.Outbox;

using Kds.Api.Contracts;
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
/// <c>Item.Undo</c> 要 <c>PosOrderNo/LineNo/UndoStage/RestoredStage/OccurredAt</c>。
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

    /// <summary>消息状态：待发送。</summary>
    public const string StatusPending = OutboxStatuses.Pending;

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

        return Create(storeId, EventItemComplete, payload, line.DetailId, stage, operationUid, createdAt);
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

        return Create(storeId, EventItemUndo, payload, line.DetailId, undoStage, operationUid, createdAt);
    }

    private static OutboxMessage Create<T>(
        Guid storeId,
        string eventType,
        T payload,
        Guid detailId,
        string stage,
        Guid operationUid,
        DateTimeOffset createdAt) => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TargetKind = TargetPos,
            EventType = eventType,
            Payload = WireJson.Serialize(payload),
            IdempotencyKey = $"{eventType}:{detailId:N}:{stage}:{operationUid:N}",
            Status = StatusPending,
            RetryCount = 0,
            NextRetryAt = null,
            LastError = null,
            CreatedAt = createdAt,
            SentAt = null,
        };
}
