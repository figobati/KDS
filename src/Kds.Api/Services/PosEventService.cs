namespace Kds.Api.Services;

using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Api.Realtime;
using Kds.Api.Reporting;
using Kds.Api.Snapshot;
using Kds.Api.Validation;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// POS 入站事件服务：schema 严格校验 → <c>EventId</c> 幂等 → 落库（<c>EventLog</c> + 订单三表 + <c>OperationLog</c>）→ 进内存投影。
/// </summary>
/// <remarks>
/// <para>
/// 承接 <c>Order.Create</c> / <c>Order.Update</c> / <c>Order.Cancel</c> / <c>Item.Remove</c> / <c>Item.Rename</c> /
/// <c>Order.Remind</c> / <c>Order.Rush</c> / <c>Order.Hold</c> / <c>Order.Release</c> / <c>Item.Notify</c> / <c>Order.Split</c> /
/// <c>Item.Notice</c> / <c>Order.Notice</c> /
/// <c>Menu.Sync</c> / <c>DiningTable.Sync</c> / <c>Station.Sync</c> / <c>Staff.Sync</c> /
/// <c>Item.Void</c> / <c>Item.SoldOut</c>
/// （PRD 08 §10.3），按信封 <c>EventType</c> 分发：一行 = 一个 POS <c>LineNo</c>（D13，不合并同品项多行）；
/// 新明细初始 <c>WorkflowStage = Prep</c>、<c>RemainingQty = Qty</c>（<c>CompletedQty</c> / <c>CancelledQty</c> 恒从 0 起）。
/// </para>
/// <para>
/// <c>Order.Update</c>（改单）：明细按 <c>LineNo</c> 匹配——存在则行全量覆盖（改数量 / 改备注 / 改规格），
/// 不存在则新增行（加菜，新行 <c>IsAdded = true</c>）；改数量不得低于 <c>CompletedQty + CancelledQty</c>（否则
/// <c>VALIDATION_FAILED</c>，Reason <c>QtyBelowCompleted</c>）；<c>PosOrderNo</c> 定位不到未归档订单 →
/// <c>ORDER_NOT_FOUND</c>（404）。
/// </para>
/// <para>
/// <c>Item.Remove</c>（退菜，按份，PRD 05 §4.7.2）：<c>CancelledQty += Qty</c>；<c>Qty ≤ RemainingQty</c>
/// （只能退未出品份，超退 → 409 <c>CANCEL_EXCEEDS_REMAINING</c>）；称重菜不可部分退（<c>WEIGHED_ITEM_NOT_SPLITTABLE</c>）；
/// 份数须符合 <c>QtyStepSnapshot</c>（<c>QTY_STEP_MISMATCH</c>）；退完剩余为 0 → 无出品置 <c>Cancelled</c>、
/// 已有出品置 <c>Done</c>（绕过各工序直达终态）。
/// </para>
/// <para>
/// <c>Item.Rename</c>（临时菜改名）：只改进行中明细的 <c>DishName</c>；终态行拒收（<c>DetailNotActive</c>）。
/// <c>Order.Cancel</c>（整单取消）：非终态明细全部置 <c>Cancelled</c>、未出品份计入 <c>CancelledQty</c>（<c>RemainingQty</c> 归零）、
/// 订单头 <c>OrderStatus = AllCancelled</c>，桌台关联置 <c>Closed</c>；已归档明细仅记日志。
/// </para>
/// <para>
/// 状态标记类事件（PRD 03 §2.16 / PRD 08 §10.3）：<c>Order.Remind</c> 置 <c>IsRemind</c> 并累加 <c>RemindCount</c>；
/// <c>Order.Rush</c> 置 <c>IsRush</c>；<c>Order.Hold</c> / <c>Order.Release</c> 扇出到全部非终态明细
/// （<c>NotifyState=30/20</c>、<c>HoldCount</c>、<c>LastFireAt=OccurredAt</c>、已用时长归 0 / 从 0 重新计时）；
/// 两者都到达时按 <c>OccurredAt</c> 后到者生效，<c>HoldCount</c> 只在「从非等叫进入等叫」时 +1。
/// <c>Item.Notify</c>（单菜级）按号段更新 <c>NotifyState</c>（单调递增，唯一例外 <c>Held(30) → Fired(20)</c>），
/// 未知序号忽略 + 告警（<c>UNKNOWN_NOTIFY_STATE</c> 记入 <c>EventLog.ErrorCode</c> 与告警日志）而不拒收整单。
/// </para>
/// <para>
/// <c>Item.Notice</c> / <c>Order.Notice</c>（显示专用通用通知）：<c>NoticeName</c> 由 POS 自定义（任意条），原样显示、不解析、
/// 不映射固定语义、不白名单丢弃；只落最新通知名（按 <c>OccurredAt</c> 后到者生效）并进内存投影，
/// **不动计时（FirstFireAt/LastFireAt/HoldAccumSeconds）、不动 NotifyState、不改 WorkflowStage、不动 CompletedQty/VoidQty**；
/// 幂等同其它事件（<c>EventId</c>），无出站回执。
/// </para>
/// <para>
/// <c>Order.Split</c>（拆单 / 并台 / 换桌，PRD 08 §10.3）：以 <c>Tables</c> 为全量真值重建源单 <c>OrderTableRel</c>
/// （集合外旧关联置 <c>Closed</c>、集合内复用/重开 <c>Active</c> 并刷快照、新增的开新关联），明细改挂并刷新
/// <c>TableNo</c> / <c>TableSortOrder</c>；带 <c>Moves</c>（<c>LineNo → ToTableId</c>）时为拆单：被列出的明细迁到
/// 派生新单（<c>PosOrderNo = {源单号}-S{n}</c>，新 <c>OrderId</c>），新单桌台关联 = <c>Moves[].ToTableId</c> 去重。
/// </para>
/// <para>
/// 幂等口径：<c>EventLog.EventId</c> 唯一索引 + 处理前查重；重复投递返回首次结果（存于
/// <c>OperationLog.AfterState</c>，<c>ClientEventId</c> = <c>EventId</c>），不重复创建订单。
/// </para>
/// <para>
/// 投影：提交后把新明细行经 <see cref="RevisionJournal"/> 写入 <see cref="MasterSnapshot"/> 并推进
/// <c>Revision</c>，作业屏的 <c>ActiveItems</c> 与 <c>Poll</c> 增量立即可见（不另造广播通道）。
/// </para>
/// </remarks>
public sealed class PosEventService(
    MasterSnapshot snapshot,
    KdsDbContext db,
    RevisionJournal journal,
    InboundSchemaValidator schemaValidator,
    IOptions<PosCapabilities> posCapabilities,
    ILogger<PosEventService> logger,
    ReportDirtyTracker dirtyTracker)
{
    private const string ActionOrderCreate = "OrderCreate";
    private const string ActionOrderUpdate = "OrderUpdate";
    private const string ActionOrderCancel = "OrderCancel";
    private const string ActionItemRemove = "ItemRemove";
    private const string ActionItemRename = "ItemRename";
    private const string ActionOrderRemind = "OrderRemind";
    private const string ActionOrderRush = "OrderRush";
    private const string ActionOrderHold = "OrderHold";
    private const string ActionOrderRelease = "OrderRelease";
    private const string ActionItemNotify = "ItemNotify";
    private const string ActionItemNotice = "ItemNotice";
    private const string ActionOrderNotice = "OrderNotice";
    private const string ActionOrderSplit = "OrderSplit";
    private const string ActionMenuSync = "MenuSync";
    private const string ActionDiningTableSync = "DiningTableSync";
    private const string ActionStationSync = "StationSync";
    private const string ActionStaffSync = "StaffSync";
    private const string ActionItemVoid = "ItemVoid";
    private const string ActionItemSoldOut = "ItemSoldOut";
    private const string ActionLineAdded = "LineCreated";
    private const string ActionLineUpdated = "LineUpdated";
    private const string ActionLineRenamed = "LineRenamed";
    private const string ActionLineCancelled = "LineCancelled";
    private const string ActionLineReminded = "LineReminded";
    private const string ActionLineRushed = "LineRushed";
    private const string ActionLineHeld = "LineHeld";
    private const string ActionLineReleased = "LineReleased";
    private const string ActionLineNotified = "LineNotified";
    private const string ActionLineNoticed = "LineNoticed";
    private const string ActionLineOrderNoticed = "LineOrderNoticed";
    private const string ActionLineMoved = "LineMoved";
    private const string ActionLineSplit = "LineSplit";
    private const string ActionLineVoided = "LineVoided";
    private const string WarningUnknownNotifyState = "UNKNOWN_NOTIFY_STATE";
    private const string WarningUnknownVoidReason = "UNKNOWN_VOID_REASON";
    private const string WarningUnknownSoldOutReason = "UNKNOWN_SOLDOUT_REASON";
    private const string UpdatedByLimitReached = "PosEvent:LimitReached";
    private const string SoldOutModePosOnly = "PosOnly";
    private const string SoldOutModeDefault = "PosConfirm";
    private const string ProcessStatusProcessed = "Processed";
    private const string ProcessStatusFailed = "Failed";
    private const string ResultSuccess = "Success";
    private const string DefaultStagePath = "Prep,Cook,Expo";
    private const string DefaultUnit = "份";

    /// <summary>
    /// 补推甄别 E2 拒收阈值：<c>Order.Create</c> 的 <c>OrderCreateTime</c> 早于接收时刻超过 96h → 404 <c>ORDER_NOT_FOUND</c>（Reason=OrderTooOld）。
    /// 契约常量（docs/POS-补推甄别契约.md §4 <c>Kds:RejectAgeHours = 96</c> = 72h 补推上限 + 24h 时钟宽容）；不进 StoreConfig、不改 DDL。
    /// </summary>
    private static readonly TimeSpan RejectOrderAge = TimeSpan.FromHours(96);

    /// <summary>LocalizedText 落库序列化口径：中文原样 UTF-8（不做 \u 转义，PRD 07 §9.16 / SeedData 同口径）。</summary>
    private static readonly JsonSerializerOptions LocalizedTextWriteOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    /// <summary>受理一条入站事件报文（原始 JSON 文本）。</summary>
    /// <param name="requestBody">请求体原文。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PosEventResponse>> HandleAsync(
        string requestBody,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var outcome = await HandleCoreAsync(requestBody, now, cancellationToken).ConfigureAwait(false);
        if (!outcome.IsSuccess)
        {
            await TryEnqueueErrorReceiptAsync(requestBody, outcome.Error!, now, cancellationToken).ConfigureAwait(false);
        }

        return outcome;
    }

    private async Task<ApiOutcome<PosEventResponse>> HandleCoreAsync(
        string requestBody,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(requestBody))
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, "EmptyBody"));
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(requestBody);
        }
        catch (JsonException)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, "MalformedJson"));
        }

        using (document)
        {
            var root = document.RootElement;
            if (!TryReadEventType(root, out var eventType))
            {
                return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, "$.EventType: missing"));
            }

            IReadOnlyList<SchemaViolation>? violations = eventType switch
            {
                InboundSchemaValidator.OrderCreate => schemaValidator.ValidateOrderCreate(root),
                InboundSchemaValidator.OrderUpdate => schemaValidator.ValidateOrderUpdate(root),
                InboundSchemaValidator.ItemRemove => schemaValidator.ValidateItemRemove(root),
                InboundSchemaValidator.ItemRename => schemaValidator.ValidateItemRename(root),
                InboundSchemaValidator.OrderCancel => schemaValidator.ValidateOrderCancel(root),
                InboundSchemaValidator.OrderRemind => schemaValidator.ValidateOrderRemind(root),
                InboundSchemaValidator.OrderRush => schemaValidator.ValidateOrderRush(root),
                InboundSchemaValidator.OrderHold => schemaValidator.ValidateOrderHold(root),
                InboundSchemaValidator.OrderRelease => schemaValidator.ValidateOrderRelease(root),
                InboundSchemaValidator.ItemNotify => schemaValidator.ValidateItemNotify(root),
                InboundSchemaValidator.ItemNotice => schemaValidator.ValidateItemNotice(root),
                InboundSchemaValidator.OrderNotice => schemaValidator.ValidateOrderNotice(root),
                InboundSchemaValidator.OrderSplit => schemaValidator.ValidateOrderSplit(root),
                InboundSchemaValidator.MenuSync => schemaValidator.ValidateMenuSync(root),
                InboundSchemaValidator.DiningTableSync => schemaValidator.ValidateDiningTableSync(root),
                InboundSchemaValidator.StationSync => schemaValidator.ValidateStationSync(root),
                InboundSchemaValidator.StaffSync => schemaValidator.ValidateStaffSync(root),
                InboundSchemaValidator.ItemVoid => schemaValidator.ValidateItemVoid(root),
                InboundSchemaValidator.ItemSoldOut => schemaValidator.ValidateItemSoldOut(root),
                _ => null,
            };

            if (violations is null)
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "UnsupportedEventType:" + eventType));
            }

            if (violations.Count > 0)
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, InboundSchemaValidator.FormatReason(violations)));
            }

            // 单店强校验（D10）：入站信封 StoreId 必须与本店 StoreConfig.StoreId 逐字符一致（Ordinal），不一致拒收整条事件。
            var inboundStoreId = root.GetProperty("StoreId").GetString()!;
            var configuredStoreId = snapshot.Store.StoreId;
            if (string.IsNullOrEmpty(configuredStoreId))
            {
                configuredStoreId = await db.StoreConfigs.AsNoTracking()
                    .OrderBy(config => config.Uid).Select(config => config.StoreId)
                    .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(configuredStoreId))
            {
                return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.InternalError, "StoreConfigMissing"));
            }

            if (!string.Equals(inboundStoreId, configuredStoreId, StringComparison.Ordinal))
            {
                return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, "StoreIdMismatch"));
            }

            return eventType switch
            {
                InboundSchemaValidator.OrderUpdate => await ProcessUpdateAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.ItemRemove => await ProcessRemoveAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.ItemRename => await ProcessRenameAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.OrderCancel => await ProcessCancelAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.OrderRemind => await ProcessRemindAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.OrderRush => await ProcessRushAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.OrderHold => await ProcessHoldAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.OrderRelease => await ProcessReleaseAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.ItemNotify => await ProcessItemNotifyAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.ItemNotice => await ProcessItemNoticeAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.OrderNotice => await ProcessOrderNoticeAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.OrderSplit => await ProcessSplitAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.MenuSync => await ProcessMenuSyncAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.DiningTableSync => await ProcessDiningTableSyncAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.StationSync => await ProcessStationSyncAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.StaffSync => await ProcessStaffSyncAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.ItemVoid => await ProcessVoidAsync(root, now, cancellationToken).ConfigureAwait(false),
                InboundSchemaValidator.ItemSoldOut => await ProcessSoldOutAsync(root, now, cancellationToken).ConfigureAwait(false),
                _ => await ProcessCreateAsync(root, now, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private static bool TryReadEventType(JsonElement root, out string eventType)
    {
        eventType = string.Empty;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("EventType", out var element)
            || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        eventType = element.GetString()!;
        return true;
    }

    private async Task<ApiOutcome<PosEventResponse>> ProcessCreateAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        // 幂等：同 EventId 重复投递返回首次结果（EventLog 唯一索引 + 处理前查重）。
        var existingLog = await db.EventLogs
            .FirstOrDefaultAsync(log => log.EventId == eventId, cancellationToken)
            .ConfigureAwait(false);

        if (existingLog is not null
            && !string.Equals(existingLog.ProcessStatus, ProcessStatusFailed, StringComparison.OrdinalIgnoreCase))
        {
            var first = await ReadFirstResultAsync(eventId, ActionOrderCreate, cancellationToken).ConfigureAwait(false);
            if (first is not null)
            {
                return ApiOutcome<PosEventResponse>.Ok(first);
            }

            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.DuplicateEvent, "FirstResultMissing"));
        }

        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var mainLang = string.IsNullOrWhiteSpace(storeConfig?.MainLang) ? "zh-CN" : storeConfig.MainLang;
        var businessDayStartHour = storeConfig?.BusinessDayStartHour ?? 6;
        var defaultTimeoutSeconds = storeConfig?.DefaultTotalTimeoutSeconds ?? 0;

        // ---- Payload 解析（schema 已校验字段类型/必填/严格拒收多余字段）----
        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var orderTypeRaw = payload.GetProperty("OrderType").GetString()!;
        if (!Enum.TryParse<OrderType>(orderTypeRaw, ignoreCase: false, out var orderType) || !Enum.IsDefined(orderType))
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, "UnknownOrderType:" + orderTypeRaw));
        }

        var guestCount = payload.TryGetProperty("GuestCount", out var guestElement) ? guestElement.GetInt32() : (int?)null;
        var orderCreateTime = TruncateToSeconds(ParseTimestamp(payload.GetProperty("OrderCreateTime").GetString()!));
        var isSharedTable = payload.TryGetProperty("IsSharedTable", out var sharedElement) && sharedElement.GetBoolean();
        var remark = payload.TryGetProperty("Remark", out var remarkElement)
            ? ResolveLocalized(remarkElement, mainLang)
            : null;
        var tables = ParseTables(payload.GetProperty("Tables"));
        var lines = ParseLines(payload.GetProperty("Lines"));

        if (tables.Select(table => table.TableId).Distinct().Count() != tables.Count)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, "DuplicateTableId"));
        }

        var tableIdSet = tables.Select(table => table.TableId).ToHashSet();
        var preparedLines = new List<PreparedLine>(lines.Count);
        foreach (var line in lines)
        {
            // 赠菜口径（PRD 08 §10.3）：GiftQty 缺省时 IsGift=true → GiftQty=Qty，否则 0；IsGift 为派生位。
            var giftQty = line.GiftQty ?? (line.IsGift ? line.Qty : 0m);
            if (giftQty > line.Qty)
            {
                return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.GiftQtyExceedsQty, "LineNo:" + line.LineNo));
            }

            if (line.SourceTableId is { } sourceTableId
                && sourceTableId != Guid.Empty
                && !tableIdSet.Contains(sourceTableId))
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, $"UnknownSourceTable:LineNo:{line.LineNo}"));
            }

            preparedLines.Add(new PreparedLine(line, giftQty));
        }

        // 补推甄别 E1（docs/POS-补推甄别契约.md §6.2）：同 PosOrderNo 取主库「任意状态」订单（不再排除 Archived）。
        // 命中已归档 → 404 ORDER_NOT_FOUND（Reason=OrderArchived），不再撞 UX_OrderHeader_Store_PosNo 抛 500；
        // 命中非归档 → 维持 400 VALIDATION_FAILED（PosOrderNoAlreadyExists，合并/更新归 Order.Update）。
        var existingOrder = await db.OrderHeaders
            .AsNoTracking()
            .Where(order => !order.IsDeleted && order.PosOrderNo == posOrderNo)
            .OrderBy(order => order.OrderId)
            .Select(order => new { order.OrderStatus })
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (existingOrder is not null)
        {
            if (existingOrder.OrderStatus == OrderStatus.Archived)
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.OrderNotFound, "OrderArchived"));
            }

            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.ValidationFailed, "PosOrderNoAlreadyExists:" + posOrderNo));
        }

        // 补推甄别 E2（契约 §6.2）：OrderCreateTime 早于接收时刻 96h → 404 ORDER_NOT_FOUND（Reason=OrderTooOld）。
        // 落点：EventId 幂等查重之后、任何业务写之前；不建单、不落 OrderHeader/OrderDetail/OrderTableRel/OperationLog。
        // 严格「>」：恰好 96h 不拒；now 按接收时刻秒级截断后比较（全服务统一秒级精度，OrderCreateTime 已截断）。
        if (TruncateToSeconds(now) - orderCreateTime > RejectOrderAge)
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.OrderNotFound, "OrderTooOld"));
        }

        // 叠台校验（PRD 08 §10.6）：同桌台已有 Active 关联且未声明拼桌 → TABLE_OCCUPIED。
        if (!isSharedTable)
        {
            var occupiedTableIds = tables.Select(table => table.TableId).Where(id => id != Guid.Empty).ToList();
            if (occupiedTableIds.Count > 0)
            {
                var occupied = await db.OrderTableRels
                    .AsNoTracking()
                    .AnyAsync(
                        relation => !relation.IsDeleted
                            && relation.Status == "Active"
                            && occupiedTableIds.Contains(relation.TableId),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (occupied)
                {
                    return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.TableOccupied, "TableOccupied"));
                }
            }
        }

        // 参考数据：循环前一次取全量 → 内存字典（铁律 7：循环体内不发 SQL）。
        var dishItems = await db.DishItems
            .AsNoTracking()
            .Where(item => !item.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var dishTypes = await db.DishTypes
            .AsNoTracking()
            .Where(type => !type.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var dishByCode = new Dictionary<string, DishItem>(StringComparer.OrdinalIgnoreCase);
        var dishById = new Dictionary<Guid, DishItem>();
        foreach (var dishItem in dishItems)
        {
            dishById[dishItem.Uid] = dishItem;
            if (!string.IsNullOrWhiteSpace(dishItem.ItemCode))
            {
                dishByCode.TryAdd(dishItem.ItemCode, dishItem);
            }
        }

        var typeById = new Dictionary<Guid, DishType>(dishTypes.Count);
        foreach (var dishType in dishTypes)
        {
            typeById[dishType.Uid] = dishType;
        }

        // ---- 组装聚合：OrderHeader + OrderTableRel + OrderDetail ----
        var writtenAt = TruncateToSeconds(now);
        // 营业日 / 餐段快照按「下单时间」计算（PRD 03 §2.13.2 规则 1-2、§2.13.3），不按接收时刻：
        // 停机补推 / 跨零点场景按 ReceivedAt 会把昨天单记进今天日报。
        var businessDate = BusinessDateOf(orderCreateTime, businessDayStartHour);
        var mealPeriod = ResolveMealPeriod(orderCreateTime, businessDayStartHour, storeConfig?.MealPeriods);
        var orderId = Guid.NewGuid();
        const string createdBy = "PosEvent:Order.Create";

        var resolvedTables = new List<ResolvedTable>(tables.Count);
        foreach (var table in tables)
        {
            var tableState = table.TableId == Guid.Empty
                ? null
                : snapshot.TryGetTable(table.TableId, out var foundTable) ? foundTable : null;

            resolvedTables.Add(new ResolvedTable(
                table.TableId,
                table.TableCode,
                table.SortOrder ?? tableState?.SortOrder,
                table.AreaName ?? tableState?.AreaName));
        }

        if (resolvedTables.Count == 0)
        {
            // 无桌台（Tables: []）：按内部 Guid.Empty 无桌台约定补占位，与 TableId="" 表示行为一致。
            resolvedTables.Add(new ResolvedTable(Guid.Empty, string.Empty, null, null));
        }

        var anyRealTable = resolvedTables.Any(table => table.TableId != Guid.Empty);
        var header = new OrderHeader
        {
            OrderId = orderId,
            StoreId = storeId,
            PosOrderNo = posOrderNo,
            OrderType = orderType,
            GuestCount = guestCount,
            TableUids = anyRealTable ? string.Join(',', resolvedTables.Select(table => table.TableId.ToString("D"))) : null,
            PosSource = posSource,
            IsSharedTable = isSharedTable,
            IsHeld = false,
            OrderCreateTime = orderCreateTime,
            ReceivedAt = writtenAt,
            BusinessDate = businessDate,
            MealPeriod = mealPeriod,
            Remark = remark,
            OrderStatus = OrderStatus.Normal,
            Version = 1,
            CreatedAt = writtenAt,
            CreatedBy = createdBy,
            UpdatedAt = writtenAt,
            UpdatedBy = createdBy,
            IsDeleted = false,
        };

        var relationByTableId = new Dictionary<Guid, OrderTableRel>(resolvedTables.Count);
        foreach (var table in resolvedTables)
        {
            relationByTableId[table.TableId] = new OrderTableRel
            {
                Uid = Guid.NewGuid(),
                OrderId = orderId,
                TableId = table.TableId,
                TableCodeSnapshot = table.TableCode,
                SortOrderSnapshot = table.SortOrder,
                AreaNameSnapshot = table.AreaName,
                Status = "Active",
                OpenedAt = orderCreateTime,
                CreatedAt = writtenAt,
                CreatedBy = createdBy,
                UpdatedAt = writtenAt,
                UpdatedBy = createdBy,
                IsDeleted = false,
            };
        }

        var builtDetails = new List<BuiltLine>(preparedLines.Count);
        foreach (var prepared in preparedLines)
        {
            builtDetails.Add(BuildNewDetail(
                prepared.Line,
                prepared.GiftQty,
                orderId,
                fireAt: orderCreateTime,
                writtenAt,
                businessDate,
                isAdded: false,
                createdBy,
                resolvedTables,
                relationByTableId,
                dishByCode,
                dishById,
                typeById,
                defaultTimeoutSeconds));
        }

        // 限量扣减挂点（设计 §8.2）：按 DishItemId 汇总本次 Qty（含赠菜；退菜/报损不回补，D4）。
        // 异常只记 Warning、不影响订单落库；outbox 与订单同一事务提交。
        var createDeductionLines = new List<(Guid DishItemId, decimal Qty)>(builtDetails.Count);
        var createSoldOutDishIds = new List<Guid>();
        foreach (var built in builtDetails)
        {
            if (built.Detail.DishItemId is not { } builtDishId)
            {
                continue;
            }

            createDeductionLines.Add((builtDishId, built.Detail.Qty));
            if (built.Dish is { IsSoldOut: true })
            {
                createSoldOutDishIds.Add(builtDishId);
            }
        }

        var createSoldOutWarnings = createSoldOutDishIds.Distinct().ToList();
        var createCrossingDishIds = await TryApplyLimitedQtyDeductionAsync(
                storeId, createDeductionLines, storeConfig, writtenAt, cancellationToken)
            .ConfigureAwait(false);

        var detailIds = builtDetails.Select(built => built.Detail.DetailId).ToList();
        // 诊断码 DISH_ITEM_NOT_FOUND（设计 stage-no-station-degradation §4.5 写点 B）：该事件里存在 dish is null 的明细
        // → 事件级去重落 OrderCreate 那笔 OperationLog.WarningCodes；不拒单、不进屏端（屏端只认 STAGE_NO_STATION）。
        var createDishNotFoundDetails = builtDetails
            .Where(built => built.Dish is null)
            .Select(built => built.Detail)
            .ToList();
        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            orderId,
            posOrderNo,
            detailIds,
            detailIds.Count,
            writtenAt);

        var eventLog = existingLog ?? new EventLog
        {
            Uid = Guid.NewGuid(),
            EventId = eventId,
            CreatedAt = writtenAt,
        };
        eventLog.StoreId = storeId;
        eventLog.EventType = eventType;
        eventLog.PosSource = posSource;
        eventLog.Payload = payloadRaw;
        eventLog.ProtocolVersion = protocolVersion;
        eventLog.SourceTimestamp = sourceTimestamp;
        eventLog.ProcessStatus = ProcessStatusProcessed;
        eventLog.ErrorCode = null;
        eventLog.ErrorMessage = null;
        eventLog.ReceivedAt = writtenAt;
        eventLog.ProcessedAt = writtenAt;

        // B29：沽清中菜下单 → 接受（绝不拒单）但 EventLog 记 Warning ITEM_SOLDOUT。
        if (createSoldOutWarnings.Count > 0)
        {
            eventLog.ErrorCode = PosReceipts.AlertItemSoldOut;
            eventLog.ErrorMessage = "ItemSoldOut:" + string.Join(",", createSoldOutWarnings.Select(id => id.ToString("N")));
            logger.LogWarning(
                "{WarningCode}：order={PosOrderNo} dishes={Dishes}（沽清中菜下单已接受）",
                PosReceipts.AlertItemSoldOut,
                posOrderNo,
                string.Join(",", createSoldOutWarnings));
        }

        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionOrderCreate,
            OrderId = orderId,
            DetailId = null,
            Qty = detailIds.Count,
            VersionAt = 1,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            WarningCodes = createDishNotFoundDetails.Count > 0 ? StageWarningCodes.DishItemNotFound : null,
            Remark = posOrderNo,
            BusinessDate = businessDate,
            OccurredAt = TruncateToSeconds(sourceTimestamp),
            CreatedAt = writtenAt,
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (existingLog is null)
            {
                db.EventLogs.Add(eventLog);
            }

            db.OrderHeaders.Add(header);
            db.OrderTableRels.AddRange(relationByTableId.Values);
            db.OrderDetails.AddRange(builtDetails.Select(built => built.Detail));
            db.OperationLogs.Add(operationLog);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();

            // 并发重复投递：唯一索引兜底，后到者改走幂等返回首次结果
            var winner = await db.EventLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(log => log.EventId == eventId, cancellationToken)
                .ConfigureAwait(false);
            if (winner is not null
                && !string.Equals(winner.ProcessStatus, ProcessStatusFailed, StringComparison.OrdinalIgnoreCase))
            {
                var first = await ReadFirstResultAsync(eventId, ActionOrderCreate, cancellationToken).ConfigureAwait(false);
                if (first is not null)
                {
                    return ApiOutcome<PosEventResponse>.Ok(first);
                }
            }

            logger.LogError(
                exception,
                "Order.Create 落库失败：eventId={EventId} posOrderNo={PosOrderNo}",
                eventId,
                posOrderNo);
            throw;
        }

        // 报表 L3 脏日挂点（设计 §4.5，只登记不改业务）：新行落在旧营业日（含补推旧营业日）→ 登记脏日；
        // 当日 / 未来日由 ReportDirtyTracker.Mark 内部直接忽略（B23）。
        dirtyTracker.Mark(businessDate, BusinessDateOf(now, businessDayStartHour));

        // 提交后进内存投影：新明细对 ActiveItems / Poll 增量立即可见（红线 1：屏端 0 查库）。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        var storeState = snapshot.Store;
        foreach (var built in builtDetails)
        {
            var lineState = BuildLineState(
                built.Detail,
                built.Dish,
                built.Relation,
                orderType,
                orderCreateTime,
                storeState,
                stationRules,
                now,
                header.NoticeName);
            journal.Record(null, lineState, ActionLineAdded, writtenAt, snapshot.UpdateLine);
        }

        if (createCrossingDishIds.Count > 0 || createSoldOutWarnings.Count > 0)
        {
            await TryReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation(
            "Order.Create 已受理：eventId={EventId} posOrderNo={PosOrderNo} orderId={OrderId} lines={Lines}",
            eventId,
            posOrderNo,
            orderId,
            detailIds.Count);

        foreach (var missing in createDishNotFoundDetails)
        {
            logger.LogWarning(
                "{WarningCode} PosOrderNo={PosOrderNo} LineNo={LineNo} DishItemId={DishItemId} DishName={DishName}",
                StageWarningCodes.DishItemNotFound,
                posOrderNo,
                missing.LineNo,
                missing.DishItemId,
                missing.DishName);
        }

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    private async Task<ApiOutcome<PosEventResponse>> ProcessUpdateAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        // 幂等：同 EventId 重复投递返回首次结果（与 Order.Create 同模式）。
        var existingLog = await db.EventLogs
            .FirstOrDefaultAsync(log => log.EventId == eventId, cancellationToken)
            .ConfigureAwait(false);

        if (existingLog is not null
            && !string.Equals(existingLog.ProcessStatus, ProcessStatusFailed, StringComparison.OrdinalIgnoreCase))
        {
            var first = await ReadFirstResultAsync(eventId, ActionOrderUpdate, cancellationToken).ConfigureAwait(false);
            if (first is not null)
            {
                return ApiOutcome<PosEventResponse>.Ok(first);
            }

            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.DuplicateEvent, "FirstResultMissing"));
        }

        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var mainLang = string.IsNullOrWhiteSpace(storeConfig?.MainLang) ? "zh-CN" : storeConfig.MainLang;
        var businessDayStartHour = storeConfig?.BusinessDayStartHour ?? 6;
        var defaultTimeoutSeconds = storeConfig?.DefaultTotalTimeoutSeconds ?? 0;

        // ---- Payload 解析（Order.Update 变体已严格校验）----
        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var hasGuestCount = payload.TryGetProperty("GuestCount", out var guestElement);
        var guestCount = hasGuestCount ? guestElement.GetInt32() : (int?)null;
        var hasRemark = payload.TryGetProperty("Remark", out var remarkElement);
        var remark = hasRemark ? ResolveLocalized(remarkElement, mainLang) : null;
        var lines = ParseLines(payload.GetProperty("Lines"));

        // Order.Update 的 Payload.Tables 可选（schema 允许）：仅用于老单加菜回退时的按码匹配（TableId → TableCode）。
        var payloadTableCodes = new Dictionary<Guid, string>();
        if (payload.TryGetProperty("Tables", out var updateTablesElement))
        {
            foreach (var payloadTable in ParseTables(updateTablesElement))
            {
                if (payloadTable.TableId != Guid.Empty && !string.IsNullOrWhiteSpace(payloadTable.TableCode))
                {
                    payloadTableCodes[payloadTable.TableId] = payloadTable.TableCode;
                }
            }
        }

        // 改单对象：同 PosOrderNo 且未归档；找不到 → ORDER_NOT_FOUND（404）。
        // 注意：SQLite provider 不支持 DateTimeOffset 的 ORDER BY（见 journal 坑），排序键只用 Guid / int。
        var header = await db.OrderHeaders
            .Where(order => !order.IsDeleted
                && order.PosOrderNo == posOrderNo
                && order.OrderStatus != OrderStatus.Archived)
            .OrderBy(order => order.OrderId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var details = await db.OrderDetails
            .Where(detail => detail.OrderId == header.OrderId && !detail.IsDeleted)
            .OrderBy(detail => detail.LineNo)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var detailByLineNo = new Dictionary<int, OrderDetail>(details.Count);
        foreach (var detail in details)
        {
            detailByLineNo[detail.LineNo] = detail;
        }

        var relations = await db.OrderTableRels
            .AsNoTracking()
            .Where(relation => relation.OrderId == header.OrderId && !relation.IsDeleted)
            .OrderBy(relation => relation.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var relationByTableId = new Dictionary<Guid, OrderTableRel>(relations.Count);
        var resolvedTables = new List<ResolvedTable>(relations.Count);
        foreach (var relation in relations)
        {
            relationByTableId[relation.TableId] = relation;
            resolvedTables.Add(new ResolvedTable(
                relation.TableId,
                relation.TableCodeSnapshot ?? string.Empty,
                relation.SortOrderSnapshot,
                relation.AreaNameSnapshot));
        }

        if (resolvedTables.Count == 0)
        {
            // Order.Create 至少写一条关联；理论上不会走到这里，兜底成无桌台。
            resolvedTables.Add(new ResolvedTable(Guid.Empty, string.Empty, null, null));
        }

        // 参考数据：循环前一次取全量 → 内存字典（铁律 7：循环体内不发 SQL）。
        var dishItems = await db.DishItems
            .AsNoTracking()
            .Where(item => !item.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var dishTypes = await db.DishTypes
            .AsNoTracking()
            .Where(type => !type.IsDeleted)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var dishByCode = new Dictionary<string, DishItem>(StringComparer.OrdinalIgnoreCase);
        var dishById = new Dictionary<Guid, DishItem>();
        foreach (var dishItem in dishItems)
        {
            dishById[dishItem.Uid] = dishItem;
            if (!string.IsNullOrWhiteSpace(dishItem.ItemCode))
            {
                dishByCode.TryAdd(dishItem.ItemCode, dishItem);
            }
        }

        var typeById = new Dictionary<Guid, DishType>(dishTypes.Count);
        foreach (var dishType in dishTypes)
        {
            typeById[dishType.Uid] = dishType;
        }

        // ---- 逐行匹配：LineNo 存在 → 行全量覆盖；不存在 → 新增（加菜）----
        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Order.Update";
        var businessDate = header.BusinessDate;
        var orderCreateTime = header.OrderCreateTime;

        var pendingChanges = new List<PendingLineChange>(lines.Count);
        var affectedDetailIds = new List<Guid>(lines.Count);
        var seenLineNos = new HashSet<int>();

        foreach (var line in lines)
        {
            if (!seenLineNos.Add(line.LineNo))
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "DuplicateLineNo:" + line.LineNo));
            }

            // 赠菜口径同 Order.Create：GiftQty 缺省时 IsGift=true → GiftQty=Qty，否则 0；IsGift 为派生位。
            var giftQty = line.GiftQty ?? (line.IsGift ? line.Qty : 0m);
            if (giftQty > line.Qty)
            {
                return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.GiftQtyExceedsQty, "LineNo:" + line.LineNo));
            }

            if (detailByLineNo.TryGetValue(line.LineNo, out var existingDetail))
            {
                var floorQty = existingDetail.CompletedQty + existingDetail.CancelledQty;
                if (line.Qty < floorQty)
                {
                    // 改数量不得低于已完成 + 已取消：明确 4xx 拒收，不改库、不记 EventLog。
                    return ApiOutcome<PosEventResponse>.Fail(ApiError.From(
                        ErrorCode.ValidationFailed,
                        $"QtyBelowCompleted:LineNo:{line.LineNo}:Qty={line.Qty}:Completed={existingDetail.CompletedQty}:Cancelled={existingDetail.CancelledQty}"));
                }

                LineState? beforeLine = snapshot.TryGetLine(existingDetail.DetailId, out var currentLine)
                    ? currentLine
                    : null;

                var dish = ResolveDish(line, dishByCode, dishById);
                if (dish is null
                    && existingDetail.DishItemId is { } existingDishId
                    && dishById.TryGetValue(existingDishId, out var existingDish))
                {
                    // POS 改单省略品项标识时保留原品项关联（否则投影站口匹配会丢，行从作业屏消失）。
                    dish = existingDish;
                }

                ApplyLineToExisting(existingDetail, line, giftQty, dish, writtenAt, updatedBy);
                relationByTableId.TryGetValue(existingDetail.TableId, out var relation);
                pendingChanges.Add(new PendingLineChange(existingDetail, dish, relation, beforeLine, IsNew: false));
                affectedDetailIds.Add(existingDetail.DetailId);
            }
            else
            {
                var effectiveLine = line;
                if (line.SourceTableId is { } sourceTableId
                    && sourceTableId != Guid.Empty
                    && !relationByTableId.ContainsKey(sourceTableId))
                {
                    // 老单加菜兼容（t_125cec18）：老单 OrderTableRel.TableId 存的是 UID 化前的旧标识（OrderZhuoTai.UID），
                    // POS 现发 SourceTableId = BaseZhuoTai.UID，对不上 → 只读侧回退匹配（不改老单 rel.TableId、不迁移）。
                    payloadTableCodes.TryGetValue(sourceTableId, out var payloadTableCode);
                    var fallbackRelation = ResolveLegacySourceTableRelation(payloadTableCode, relations);
                    if (fallbackRelation is null)
                    {
                        return ApiOutcome<PosEventResponse>.Fail(
                            ApiError.From(ErrorCode.ValidationFailed, $"UnknownSourceTable:LineNo:{line.LineNo}"));
                    }

                    logger.LogInformation(
                        "Order.Update 老单回退命中：posOrderNo={PosOrderNo} lineNo={LineNo} sourceTableId={SourceTableId} relationTableId={RelationTableId}",
                        posOrderNo,
                        line.LineNo,
                        sourceTableId,
                        fallbackRelation.TableId);

                    // 回退命中后改挂到命中的 relation，后续走 BuildNewDetail 原逻辑（变量/幂等/限量扣减/沽清行为不变）。
                    effectiveLine = line with { SourceTableId = fallbackRelation.TableId };
                }

                var built = BuildNewDetail(
                    effectiveLine,
                    giftQty,
                    header.OrderId,
                    fireAt: writtenAt,
                    writtenAt,
                    businessDate,
                    isAdded: true,
                    updatedBy,
                    resolvedTables,
                    relationByTableId,
                    dishByCode,
                    dishById,
                    typeById,
                    defaultTimeoutSeconds);
                pendingChanges.Add(new PendingLineChange(built.Detail, built.Dish, built.Relation, Before: null, IsNew: true));
                affectedDetailIds.Add(built.Detail.DetailId);
            }
        }

        // 限量扣减挂点（设计 §8.2）：Order.Update 只算新增（加菜）明细；改既有行数量不重复扣。
        var updateDeductionLines = new List<(Guid DishItemId, decimal Qty)>();
        var updateSoldOutDishIds = new List<Guid>();
        foreach (var pending in pendingChanges)
        {
            if (!pending.IsNew || pending.Detail.DishItemId is not { } addedDishId)
            {
                continue;
            }

            updateDeductionLines.Add((addedDishId, pending.Detail.Qty));
            if (pending.Dish is { IsSoldOut: true })
            {
                updateSoldOutDishIds.Add(addedDishId);
            }
        }

        var updateSoldOutWarnings = updateSoldOutDishIds.Distinct().ToList();
        var updateCrossingDishIds = await TryApplyLimitedQtyDeductionAsync(
                storeId, updateDeductionLines, storeConfig, writtenAt, cancellationToken)
            .ConfigureAwait(false);

        // ---- 订单头：GuestCount / Remark 仅当报文携带时覆盖 ----
        if (hasGuestCount)
        {
            header.GuestCount = guestCount;
        }

        if (hasRemark)
        {
            header.Remark = remark;
        }

        header.Version += 1;
        header.UpdatedAt = writtenAt;
        header.UpdatedBy = updatedBy;

        // 诊断码 DISH_ITEM_NOT_FOUND（设计 stage-no-station-degradation §4.5 写点 B）：本事件新建的明细里存在 dish is null
        // → 事件级去重落该笔 OperationLog.WarningCodes（Action=OrderUpdate；加菜新建行的留痕就是这一笔）。
        var updateDishNotFoundDetails = pendingChanges
            .Where(pending => pending.IsNew && pending.Dish is null)
            .Select(pending => pending.Detail)
            .ToList();

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            affectedDetailIds,
            affectedDetailIds.Count,
            writtenAt);

        var eventLog = existingLog ?? new EventLog
        {
            Uid = Guid.NewGuid(),
            EventId = eventId,
            CreatedAt = writtenAt,
        };
        eventLog.StoreId = storeId;
        eventLog.EventType = eventType;
        eventLog.PosSource = posSource;
        eventLog.Payload = payloadRaw;
        eventLog.ProtocolVersion = protocolVersion;
        eventLog.SourceTimestamp = sourceTimestamp;
        eventLog.ProcessStatus = ProcessStatusProcessed;
        eventLog.ErrorCode = null;
        eventLog.ErrorMessage = null;
        eventLog.ReceivedAt = writtenAt;
        eventLog.ProcessedAt = writtenAt;

        // B29：沽清中加菜 → 接受但 EventLog 记 Warning ITEM_SOLDOUT。
        if (updateSoldOutWarnings.Count > 0)
        {
            eventLog.ErrorCode = PosReceipts.AlertItemSoldOut;
            eventLog.ErrorMessage = "ItemSoldOut:" + string.Join(",", updateSoldOutWarnings.Select(id => id.ToString("N")));
            logger.LogWarning(
                "{WarningCode}：order={PosOrderNo} dishes={Dishes}（沽清中菜下单已接受）",
                PosReceipts.AlertItemSoldOut,
                posOrderNo,
                string.Join(",", updateSoldOutWarnings));
        }

        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionOrderUpdate,
            OrderId = header.OrderId,
            DetailId = null,
            Qty = affectedDetailIds.Count,
            VersionAt = header.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            WarningCodes = updateDishNotFoundDetails.Count > 0 ? StageWarningCodes.DishItemNotFound : null,
            Remark = posOrderNo,
            BusinessDate = businessDate,
            OccurredAt = TruncateToSeconds(sourceTimestamp),
            CreatedAt = writtenAt,
        };

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (existingLog is null)
            {
                db.EventLogs.Add(eventLog);
            }

            foreach (var pending in pendingChanges)
            {
                if (pending.IsNew)
                {
                    db.OrderDetails.Add(pending.Detail);
                }
            }

            db.OperationLogs.Add(operationLog);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();

            // 并发重复投递：唯一索引兜底，后到者改走幂等返回首次结果。
            var winner = await db.EventLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(log => log.EventId == eventId, cancellationToken)
                .ConfigureAwait(false);
            if (winner is not null
                && !string.Equals(winner.ProcessStatus, ProcessStatusFailed, StringComparison.OrdinalIgnoreCase))
            {
                var first = await ReadFirstResultAsync(eventId, ActionOrderUpdate, cancellationToken).ConfigureAwait(false);
                if (first is not null)
                {
                    return ApiOutcome<PosEventResponse>.Ok(first);
                }
            }

            logger.LogError(
                exception,
                "Order.Update 落库失败：eventId={EventId} posOrderNo={PosOrderNo}",
                eventId,
                posOrderNo);
            throw;
        }

        // 报表 L3 脏日挂点（设计 §4.5，只登记不改业务）：改价 / 加菜 / 改名改的是历史营业日明细 → 登记脏日（当日忽略）。
        var updateToday = BusinessDateOf(now, businessDayStartHour);
        foreach (var pending in pendingChanges)
        {
            dirtyTracker.Mark(pending.Detail.BusinessDate, updateToday);
        }

        // 提交后进内存投影：新增 / 变更行对 ActiveItems 与 Poll 增量立即可见（红线 1：屏端 0 查库）。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        var storeState = snapshot.Store;
        foreach (var pending in pendingChanges)
        {
            var lineState = BuildLineState(
                pending.Detail,
                pending.Dish,
                pending.Relation,
                header.OrderType,
                orderCreateTime,
                storeState,
                stationRules,
                now,
                header.NoticeName);
            var action = pending.IsNew ? ActionLineAdded : ActionLineUpdated;
            journal.Record(pending.Before, lineState, action, writtenAt, snapshot.UpdateLine);
        }

        if (updateCrossingDishIds.Count > 0 || updateSoldOutWarnings.Count > 0)
        {
            await TryReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation(
            "Order.Update 已受理：eventId={EventId} posOrderNo={PosOrderNo} orderId={OrderId} lines={Lines}",
            eventId,
            posOrderNo,
            header.OrderId,
            affectedDetailIds.Count);

        foreach (var missing in updateDishNotFoundDetails)
        {
            logger.LogWarning(
                "{WarningCode} PosOrderNo={PosOrderNo} LineNo={LineNo} DishItemId={DishItemId} DishName={DishName}",
                StageWarningCodes.DishItemNotFound,
                posOrderNo,
                missing.LineNo,
                missing.DishItemId,
                missing.DishName);
        }

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Item.Remove</c>：退菜（按份，PRD 05 §4.7.2）。</summary>
    private async Task<ApiOutcome<PosEventResponse>> ProcessRemoveAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionItemRemove, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var lineNo = payload.GetProperty("LineNo").GetInt32();
        var qty = payload.GetProperty("Qty").GetDecimal();
        var reason = OptionalString(payload, "Reason");
        var cancelledAt = payload.TryGetProperty("CancelledAt", out var cancelledAtElement)
            ? TruncateToSeconds(ParseTimestamp(cancelledAtElement.GetString()!))
            : (DateTimeOffset?)null;

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var detail = await db.OrderDetails
            .FirstOrDefaultAsync(
                item => item.OrderId == header.OrderId && item.LineNo == lineNo && !item.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);
        if (detail is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.DetailNotFound, $"PosOrderNo:{posOrderNo}:LineNo:{lineNo}"));
        }

        if (detail.WorkflowStage == WorkflowStage.Closed)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.DetailClosed, $"LineNo:{lineNo}"));
        }

        var step = detail.QtyStepSnapshot;
        if (QtyMath.IsPositive(step) && !QtyMath.IsMultipleOf(qty, step))
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.QtyStepMismatch, $"LineNo:{lineNo}:Qty={qty}:Step={step}"));
        }

        // 终态行（Done / Cancelled / Void）剩余可退量恒视为 0：只能退未出品份。
        var remaining = WorkflowStageRules.TryGetStage(detail.WorkflowStage, out _)
            ? QtyMath.Remaining(detail.Qty, detail.CancelledQty, detail.CompletedQty)
            : 0m;
        if (!QtyMath.IsPositive(remaining) || qty > remaining + QtyMath.Tolerance)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(
                ErrorCode.CancelExceedsRemaining,
                $"LineNo:{lineNo}:Qty={qty}:Remaining={remaining}"));
        }

        var dish = await FindDishAsync(detail.DishItemId, cancellationToken).ConfigureAwait(false);
        if ((dish?.SaleMode ?? SaleMode.ByPiece) == SaleMode.ByWeight && !QtyMath.IsZero(qty - remaining))
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.WeighedItemNotSplittable, $"LineNo:{lineNo}:Qty={qty}:Remaining={remaining}"));
        }

        var relation = await db.OrderTableRels
            .AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.OrderId == header.OrderId && item.TableId == detail.TableId && !item.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);

        LineState? beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;

        // ---- 应用退菜（按份累加；剩余为 0 → 绕过各工序直达终态）----
        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Item.Remove";
        detail.CancelledQty = QtyMath.Normalize(detail.CancelledQty + qty);
        detail.IsCancel = QtyMath.IsZero(detail.CancelledQty - detail.Qty);
        detail.CancelAt = cancelledAt ?? writtenAt;
        detail.CancelBy = updatedBy;
        detail.CancelReason = reason;
        var remainingAfter = QtyMath.Remaining(detail.Qty, detail.CancelledQty, detail.CompletedQty);
        if (!QtyMath.IsPositive(remainingAfter))
        {
            // PRD 05 §4.7.2：整行退（无出品）→ Cancelled；退完且已有出品 → Done。
            detail.WorkflowStage = QtyMath.IsPositive(detail.CompletedQty) ? WorkflowStage.Done : WorkflowStage.Cancelled;
            detail.StageStatus = StageStatus.Completed;
            detail.StatusUpdatedAt = writtenAt;

            // 清零挂点（设计 archive-businessday-logs §9.1）：POS 退菜进入终态 Cancelled/Done → 跨日标记清零
            detail.IsCrossDay = false;
            detail.CrossDayDays = 0;
        }

        detail.Version += 1;
        detail.UpdatedAt = writtenAt;
        detail.UpdatedBy = updatedBy;

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            [detail.DetailId],
            1,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionItemRemove,
            OrderId = header.OrderId,
            DetailId = detail.DetailId,
            Qty = qty,
            VersionAt = detail.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = TruncateToSeconds(sourceTimestamp),
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionItemRemove,
                "Item.Remove",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 报表 L3 脏日挂点（设计 §4.5，只登记不改业务）：退菜改的是 detail.BusinessDate 营业日 → 登记脏日（当日忽略）。
        dirtyTracker.Mark(
            detail.BusinessDate,
            await ResolveTodayBusinessDateAsync(now, cancellationToken).ConfigureAwait(false));

        // 退菜触发点（PRD 05 §4.7.3 / D14，v6.99 定案）：POS 发起的 Item.Remove **不回执** Item.Cancelled
        // （POS 是发起方，重复回执有双方重复扣减风险）；Item.Cancelled 只用于 KDS 主动取消（跨日清理），
        // 且 PosReceipts 尚未实现该工厂 —— TODO：由跨日清理 / 出站卡补 PosReceipts.ItemCancelled，
        // 在 KDS 主动取消处同事务入队 Outbox。

        // 提交后进内存投影：部分退 → 行仍在屏上（份数减少）；整行退 → 终态行对作业屏不可见（增量落 DeletedDetails）。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        var updatedLine = BuildLineState(
            detail,
            dish,
            relation,
            header.OrderType,
            header.OrderCreateTime,
            snapshot.Store,
            stationRules,
            now,
            header.NoticeName);
        journal.Record(beforeLine, updatedLine, ActionLineCancelled, writtenAt, snapshot.UpdateLine);

        logger.LogInformation(
            "Item.Remove 已受理：eventId={EventId} posOrderNo={PosOrderNo} lineNo={LineNo} qty={Qty} cancelled={CancelledQty} remaining={RemainingQty}",
            eventId,
            posOrderNo,
            lineNo,
            qty,
            detail.CancelledQty,
            remainingAfter);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Item.Rename</c>：临时菜改名（只改进行中明细，历史归档不改）。</summary>
    private async Task<ApiOutcome<PosEventResponse>> ProcessRenameAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionItemRename, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var lineNo = payload.GetProperty("LineNo").GetInt32();
        var dishName = payload.GetProperty("DishName").GetString()!;

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var detail = await db.OrderDetails
            .FirstOrDefaultAsync(
                item => item.OrderId == header.OrderId && item.LineNo == lineNo && !item.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);
        if (detail is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.DetailNotFound, $"PosOrderNo:{posOrderNo}:LineNo:{lineNo}"));
        }

        if (detail.WorkflowStage == WorkflowStage.Closed)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.DetailClosed, $"LineNo:{lineNo}"));
        }

        if (!WorkflowStageRules.TryGetStage(detail.WorkflowStage, out _))
        {
            // schema：只改进行中明细，历史归档不改 → 终态行明确拒收。
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(
                ErrorCode.ValidationFailed,
                $"DetailNotActive:LineNo:{lineNo}:Stage={detail.WorkflowStage}"));
        }

        var dish = await FindDishAsync(detail.DishItemId, cancellationToken).ConfigureAwait(false);
        var relation = await db.OrderTableRels
            .AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.OrderId == header.OrderId && item.TableId == detail.TableId && !item.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);

        LineState? beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Item.Rename";
        detail.DishName = dishName;
        detail.Version += 1;
        detail.UpdatedAt = writtenAt;
        detail.UpdatedBy = updatedBy;

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            [detail.DetailId],
            1,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionItemRename,
            OrderId = header.OrderId,
            DetailId = detail.DetailId,
            Qty = detail.Qty,
            VersionAt = detail.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = TruncateToSeconds(sourceTimestamp),
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionItemRename,
                "Item.Rename",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 提交后进内存投影：MergeBaseName 随 DishName 更新 → 作业屏显示新名（合菜归集按名字，D3）。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        var updatedLine = BuildLineState(
            detail,
            dish,
            relation,
            header.OrderType,
            header.OrderCreateTime,
            snapshot.Store,
            stationRules,
            now,
            header.NoticeName);
        journal.Record(beforeLine, updatedLine, ActionLineRenamed, writtenAt, snapshot.UpdateLine);

        logger.LogInformation(
            "Item.Rename 已受理：eventId={EventId} posOrderNo={PosOrderNo} lineNo={LineNo} dishName={DishName}",
            eventId,
            posOrderNo,
            lineNo,
            dishName);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Order.Cancel</c>：整单取消（非终态明细全部置 <c>Cancelled</c>，已归档明细仅记日志）。</summary>
    private async Task<ApiOutcome<PosEventResponse>> ProcessCancelAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionOrderCancel, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var reason = OptionalString(payload, "Reason");

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var details = await db.OrderDetails
            .Where(detail => detail.OrderId == header.OrderId && !detail.IsDeleted)
            .OrderBy(detail => detail.LineNo)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var relations = await db.OrderTableRels
            .Where(relation => relation.OrderId == header.OrderId && !relation.IsDeleted)
            .OrderBy(relation => relation.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var relationByTableId = new Dictionary<Guid, OrderTableRel>(relations.Count);
        foreach (var relation in relations)
        {
            relationByTableId[relation.TableId] = relation;
        }

        // 参考数据：循环前一次取全量 → 内存字典（铁律 7：循环体内不发 SQL）。
        var dishIds = details
            .Where(detail => detail.DishItemId is not null)
            .Select(detail => detail.DishItemId!.Value)
            .Distinct()
            .ToList();
        var dishItems = dishIds.Count == 0
            ? []
            : await db.DishItems.AsNoTracking().Where(item => dishIds.Contains(item.Uid)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var dishById = new Dictionary<Guid, DishItem>(dishItems.Count);
        foreach (var dishItem in dishItems)
        {
            dishById[dishItem.Uid] = dishItem;
        }

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Order.Cancel";
        var affectedDetailIds = new List<Guid>(details.Count);
        var pendingLines = new List<PendingCancelledLine>(details.Count);
        var beforeLines = new Dictionary<Guid, LineState?>(details.Count);

        foreach (var detail in details)
        {
            if (!WorkflowStageRules.TryGetStage(detail.WorkflowStage, out _))
            {
                // 已归档 / 已终态明细仅记日志，不改状态（schema OrderCancel 描述）。
                continue;
            }

            LineState? beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;

            // 未出品份全部计入 CancelledQty → RemainingQty 归零；已出品份保留在 CompletedQty。
            var cancelQty = QtyMath.Normalize(detail.Qty - detail.CompletedQty);
            if (cancelQty > detail.CancelledQty)
            {
                detail.CancelledQty = cancelQty;
            }

            detail.IsCancel = QtyMath.IsZero(detail.CancelledQty - detail.Qty);
            detail.CancelAt = writtenAt;
            detail.CancelBy = updatedBy;
            detail.CancelReason = reason;
            detail.WorkflowStage = WorkflowStage.Cancelled;
            detail.StageStatus = StageStatus.Completed;
            detail.StatusUpdatedAt = writtenAt;
            detail.Version += 1;
            detail.UpdatedAt = writtenAt;
            detail.UpdatedBy = updatedBy;

            // 清零挂点（设计 archive-businessday-logs §9.1）：整单取消进入终态 Cancelled → 跨日标记清零
            detail.IsCrossDay = false;
            detail.CrossDayDays = 0;

            relationByTableId.TryGetValue(detail.TableId, out var relation);
            dishById.TryGetValue(detail.DishItemId ?? Guid.Empty, out var dish);
            pendingLines.Add(new PendingCancelledLine(detail, dish, relation));
            beforeLines[detail.DetailId] = beforeLine;
            affectedDetailIds.Add(detail.DetailId);
        }

        // 订单头：整单取消（PRD 07 OrderStatus 枚举 = AllCancelled）；桌台关联置 Closed（撤台）。
        header.OrderStatus = OrderStatus.AllCancelled;
        header.Version += 1;
        header.UpdatedAt = writtenAt;
        header.UpdatedBy = updatedBy;

        foreach (var relation in relations)
        {
            if (!string.Equals(relation.Status, "Active", StringComparison.Ordinal))
            {
                continue;
            }

            relation.Status = "Closed";
            relation.UpdatedAt = writtenAt;
            relation.UpdatedBy = updatedBy;
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            affectedDetailIds,
            affectedDetailIds.Count,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionOrderCancel,
            OrderId = header.OrderId,
            DetailId = null,
            Qty = affectedDetailIds.Count,
            VersionAt = header.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = TruncateToSeconds(sourceTimestamp),
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionOrderCancel,
                "Order.Cancel",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 提交后进内存投影：明细全部落 Cancelled 终态 → 作业屏 ActiveItems 消失、Poll 增量落 DeletedDetails。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        var storeState = snapshot.Store;
        foreach (var pending in pendingLines)
        {
            var lineState = BuildLineState(
                pending.Detail,
                pending.Dish,
                pending.Relation,
                header.OrderType,
                header.OrderCreateTime,
                storeState,
                stationRules,
                now,
                header.NoticeName);
            journal.Record(beforeLines[pending.Detail.DetailId], lineState, ActionLineCancelled, writtenAt, snapshot.UpdateLine);
        }

        logger.LogInformation(
            "Order.Cancel 已受理：eventId={EventId} posOrderNo={PosOrderNo} orderId={OrderId} cancelledLines={Lines}",
            eventId,
            posOrderNo,
            header.OrderId,
            affectedDetailIds.Count);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Order.Remind</c>：催菜（整单或按 <c>LineNo</c> 单行；<c>Count</c> 默认 1，累加 <c>RemindCount</c>）。</summary>
    private async Task<ApiOutcome<PosEventResponse>> ProcessRemindAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionOrderRemind, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var hasLineNo = payload.TryGetProperty("LineNo", out var lineElement);
        var lineNo = hasLineNo ? lineElement.GetInt32() : (int?)null;
        var count = payload.TryGetProperty("Count", out var countElement) ? countElement.GetInt32() : 1;

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var (details, relationByTableId, dishById) = await LoadOrderDetailsAsync(header, cancellationToken).ConfigureAwait(false);

        List<OrderDetail> targets;
        if (lineNo is { } targetLineNo)
        {
            var target = details.FirstOrDefault(detail => detail.LineNo == targetLineNo);
            if (target is null)
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.DetailNotFound, $"PosOrderNo:{posOrderNo}:LineNo:{targetLineNo}"));
            }

            if (!WorkflowStageRules.TryGetStage(target.WorkflowStage, out _))
            {
                return ApiOutcome<PosEventResponse>.Fail(ApiError.From(
                    ErrorCode.ValidationFailed,
                    $"DetailNotActive:LineNo:{targetLineNo}:Stage={target.WorkflowStage}"));
            }

            targets = [target];
        }
        else
        {
            targets = details
                .Where(detail => WorkflowStageRules.TryGetStage(detail.WorkflowStage, out _))
                .ToList();
        }

        var writtenAt = TruncateToSeconds(now);
        var occurredAt = TruncateToSeconds(sourceTimestamp);
        const string updatedBy = "PosEvent:Order.Remind";
        var beforeLines = new Dictionary<Guid, LineState?>(targets.Count);
        var affectedDetailIds = new List<Guid>(targets.Count);
        foreach (var detail in targets)
        {
            beforeLines[detail.DetailId] = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;
            detail.IsRemind = true;
            detail.RemindCount += count;
            detail.RemindAt = occurredAt;
            detail.RemindBy = updatedBy;
            detail.NotifyFlags |= (int)NotifyFlags.Remind;
            detail.Version += 1;
            detail.UpdatedAt = writtenAt;
            detail.UpdatedBy = updatedBy;
            affectedDetailIds.Add(detail.DetailId);
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            affectedDetailIds,
            affectedDetailIds.Count,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var singleTarget = lineNo is not null && targets.Count == 1;
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionOrderRemind,
            OrderId = header.OrderId,
            DetailId = singleTarget ? targets[0].DetailId : null,
            Qty = singleTarget ? count : affectedDetailIds.Count,
            VersionAt = singleTarget ? targets[0].Version : header.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = occurredAt,
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionOrderRemind,
                "Order.Remind",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 报表 L3 脏日挂点（设计 §4.5，只登记不改业务）：催单累加 RemindQty / RemindCount → 登记脏日（当日忽略）。
        var remindToday = await ResolveTodayBusinessDateAsync(now, cancellationToken).ConfigureAwait(false);
        foreach (var detail in targets)
        {
            dirtyTracker.Mark(detail.BusinessDate, remindToday);
        }

        // 提交后进内存投影：催菜徽标（IsRemind、MergeKey 催菜位）在作业屏立即可见。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        foreach (var detail in targets)
        {
            relationByTableId.TryGetValue(detail.TableId, out var relation);
            dishById.TryGetValue(detail.DishItemId ?? Guid.Empty, out var dish);
            RecordLineProjection(
                header,
                detail,
                dish,
                relation,
                beforeLines[detail.DetailId],
                ActionLineReminded,
                writtenAt,
                now,
                stationRules);
        }

        logger.LogInformation(
            "Order.Remind 已受理：eventId={EventId} posOrderNo={PosOrderNo} lineNo={LineNo} count={Count} affected={Affected}",
            eventId,
            posOrderNo,
            lineNo,
            count,
            affectedDetailIds.Count);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Order.Rush</c>：加急（整单或按 <c>LineNo</c> 单行）。</summary>
    private async Task<ApiOutcome<PosEventResponse>> ProcessRushAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionOrderRush, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var hasLineNo = payload.TryGetProperty("LineNo", out var lineElement);
        var lineNo = hasLineNo ? lineElement.GetInt32() : (int?)null;

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var (details, relationByTableId, dishById) = await LoadOrderDetailsAsync(header, cancellationToken).ConfigureAwait(false);

        List<OrderDetail> targets;
        if (lineNo is { } targetLineNo)
        {
            var target = details.FirstOrDefault(detail => detail.LineNo == targetLineNo);
            if (target is null)
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.DetailNotFound, $"PosOrderNo:{posOrderNo}:LineNo:{targetLineNo}"));
            }

            if (!WorkflowStageRules.TryGetStage(target.WorkflowStage, out _))
            {
                return ApiOutcome<PosEventResponse>.Fail(ApiError.From(
                    ErrorCode.ValidationFailed,
                    $"DetailNotActive:LineNo:{targetLineNo}:Stage={target.WorkflowStage}"));
            }

            targets = [target];
        }
        else
        {
            targets = details
                .Where(detail => WorkflowStageRules.TryGetStage(detail.WorkflowStage, out _))
                .ToList();
        }

        var writtenAt = TruncateToSeconds(now);
        var occurredAt = TruncateToSeconds(sourceTimestamp);
        const string updatedBy = "PosEvent:Order.Rush";
        var beforeLines = new Dictionary<Guid, LineState?>(targets.Count);
        var affectedDetailIds = new List<Guid>(targets.Count);
        foreach (var detail in targets)
        {
            beforeLines[detail.DetailId] = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;
            detail.IsRush = true;
            detail.NotifyFlags |= (int)NotifyFlags.Rush;
            detail.Version += 1;
            detail.UpdatedAt = writtenAt;
            detail.UpdatedBy = updatedBy;
            affectedDetailIds.Add(detail.DetailId);
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            affectedDetailIds,
            affectedDetailIds.Count,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var singleTarget = lineNo is not null && targets.Count == 1;
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionOrderRush,
            OrderId = header.OrderId,
            DetailId = singleTarget ? targets[0].DetailId : null,
            Qty = affectedDetailIds.Count,
            VersionAt = singleTarget ? targets[0].Version : header.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = occurredAt,
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionOrderRush,
                "Order.Rush",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 提交后进内存投影：加急徽标（IsRush、MergeKey 加急位）在作业屏立即可见。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        foreach (var detail in targets)
        {
            relationByTableId.TryGetValue(detail.TableId, out var relation);
            dishById.TryGetValue(detail.DishItemId ?? Guid.Empty, out var dish);
            RecordLineProjection(
                header,
                detail,
                dish,
                relation,
                beforeLines[detail.DetailId],
                ActionLineRushed,
                writtenAt,
                now,
                stationRules);
        }

        logger.LogInformation(
            "Order.Rush 已受理：eventId={EventId} posOrderNo={PosOrderNo} lineNo={LineNo} affected={Affected}",
            eventId,
            posOrderNo,
            lineNo,
            affectedDetailIds.Count);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Order.Hold</c>：等叫（扇出到该单全部非终态明细，PRD 03 §2.16.3）。</summary>
    private async Task<ApiOutcome<PosEventResponse>> ProcessHoldAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionOrderHold, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var reason = OptionalString(payload, "Reason");
        var occurredAt = payload.TryGetProperty("OccurredAt", out var occurredElement)
            ? TruncateToSeconds(ParseTimestamp(occurredElement.GetString()!))
            : TruncateToSeconds(sourceTimestamp);

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var (details, relationByTableId, dishById) = await LoadOrderDetailsAsync(header, cancellationToken).ConfigureAwait(false);

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Order.Hold";
        var affectedDetailIds = new List<Guid>(details.Count);
        var pendingLines = new List<PendingMarkedLine>(details.Count);
        var beforeLines = new Dictionary<Guid, LineState?>(details.Count);

        foreach (var detail in details)
        {
            // 扇出只作用于非终态明细（终态行不动）。
            if (!WorkflowStageRules.TryGetStage(detail.WorkflowStage, out _))
            {
                continue;
            }

            // 覆盖规则（PRD 08 §10.3）：已有更晚的起菜 / 等叫事件 → 旧 Hold 忽略。
            if ((!detail.IsHold && detail.LastFireAt is { } lastFire && occurredAt < lastFire)
                || (detail.IsHold && occurredAt < detail.StatusUpdatedAt))
            {
                continue;
            }

            LineState? beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;

            // HoldCount 只在「从非等叫进入等叫」时 +1（重复等叫不累加）。
            var wasHeld = detail.IsHold || detail.NotifyState == (int)NotifyState.Held;
            if (!wasHeld)
            {
                detail.HoldCount += 1;
            }

            detail.IsHold = true;
            detail.NotifyState = (int)NotifyState.Held;
            detail.StatusUpdatedAt = occurredAt;
            detail.Version += 1;
            detail.UpdatedAt = writtenAt;
            detail.UpdatedBy = updatedBy;

            relationByTableId.TryGetValue(detail.TableId, out var relation);
            dishById.TryGetValue(detail.DishItemId ?? Guid.Empty, out var dish);
            pendingLines.Add(new PendingMarkedLine(detail, dish, relation));
            beforeLines[detail.DetailId] = beforeLine;
            affectedDetailIds.Add(detail.DetailId);
        }

        header.IsHeld = true;
        header.Version += 1;
        header.UpdatedAt = writtenAt;
        header.UpdatedBy = updatedBy;

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            affectedDetailIds,
            affectedDetailIds.Count,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionOrderHold,
            OrderId = header.OrderId,
            DetailId = null,
            Qty = affectedDetailIds.Count,
            VersionAt = header.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = occurredAt,
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionOrderHold,
                "Order.Hold",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 提交后进内存投影：等叫标记可见且已用时长归 0（TimeoutPolicy 对 IsHold 返回 0）。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        foreach (var pending in pendingLines)
        {
            RecordLineProjection(
                header,
                pending.Detail,
                pending.Dish,
                pending.Relation,
                beforeLines[pending.Detail.DetailId],
                ActionLineHeld,
                writtenAt,
                now,
                stationRules);
        }

        logger.LogInformation(
            "Order.Hold 已受理：eventId={EventId} posOrderNo={PosOrderNo} reason={Reason} heldLines={Lines}",
            eventId,
            posOrderNo,
            reason,
            affectedDetailIds.Count);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Order.Release</c>：起菜 / 取消等叫（扇出到全部非终态明细，从 0 重新计时）。</summary>
    private async Task<ApiOutcome<PosEventResponse>> ProcessReleaseAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionOrderRelease, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var occurredAt = payload.TryGetProperty("OccurredAt", out var occurredElement)
            ? TruncateToSeconds(ParseTimestamp(occurredElement.GetString()!))
            : TruncateToSeconds(sourceTimestamp);

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var (details, relationByTableId, dishById) = await LoadOrderDetailsAsync(header, cancellationToken).ConfigureAwait(false);

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Order.Release";
        var affectedDetailIds = new List<Guid>(details.Count);
        var pendingLines = new List<PendingMarkedLine>(details.Count);
        var beforeLines = new Dictionary<Guid, LineState?>(details.Count);

        foreach (var detail in details)
        {
            if (!WorkflowStageRules.TryGetStage(detail.WorkflowStage, out _))
            {
                continue;
            }

            // 覆盖规则（PRD 08 §10.3）：等叫中来了更早的 Release，或非等叫时早于最近起菜 → 旧事件忽略。
            if ((detail.IsHold && occurredAt < detail.StatusUpdatedAt)
                || (!detail.IsHold && detail.LastFireAt is { } lastFire && occurredAt < lastFire))
            {
                continue;
            }

            LineState? beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;

            detail.IsHold = false;
            detail.NotifyState = (int)NotifyState.Fired;
            detail.IsFire = true;
            detail.FirstFireAt ??= occurredAt;
            detail.LastFireAt = occurredAt;
            detail.StatusUpdatedAt = writtenAt;
            detail.Version += 1;
            detail.UpdatedAt = writtenAt;
            detail.UpdatedBy = updatedBy;

            relationByTableId.TryGetValue(detail.TableId, out var relation);
            dishById.TryGetValue(detail.DishItemId ?? Guid.Empty, out var dish);
            pendingLines.Add(new PendingMarkedLine(detail, dish, relation));
            beforeLines[detail.DetailId] = beforeLine;
            affectedDetailIds.Add(detail.DetailId);
        }

        header.IsHeld = false;
        header.Version += 1;
        header.UpdatedAt = writtenAt;
        header.UpdatedBy = updatedBy;

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            affectedDetailIds,
            affectedDetailIds.Count,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionOrderRelease,
            OrderId = header.OrderId,
            DetailId = null,
            Qty = affectedDetailIds.Count,
            VersionAt = header.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = occurredAt,
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionOrderRelease,
                "Order.Release",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 提交后进内存投影：等叫标记清除，等待时长从 OccurredAt 重新计时。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        foreach (var pending in pendingLines)
        {
            RecordLineProjection(
                header,
                pending.Detail,
                pending.Dish,
                pending.Relation,
                beforeLines[pending.Detail.DetailId],
                ActionLineReleased,
                writtenAt,
                now,
                stationRules);
        }

        logger.LogInformation(
            "Order.Release 已受理：eventId={EventId} posOrderNo={PosOrderNo} occurredAt={OccurredAt} firedLines={Lines}",
            eventId,
            posOrderNo,
            occurredAt,
            affectedDetailIds.Count);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Item.Notify</c>：通知单状态（单菜级；PRD 03 §2.16）。</summary>
    private async Task<ApiOutcome<PosEventResponse>> ProcessItemNotifyAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionItemNotify, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var lineNo = payload.GetProperty("LineNo").GetInt32();
        var notifyState = payload.GetProperty("NotifyState").GetInt32();
        var hasNotifyFlags = payload.TryGetProperty("NotifyFlags", out var notifyFlagsElement);
        var notifyFlags = hasNotifyFlags ? notifyFlagsElement.GetInt32() : 0;
        var occurredAt = TruncateToSeconds(ParseTimestamp(payload.GetProperty("OccurredAt").GetString()!));
        var remark = OptionalString(payload, "Remark");

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var detail = await db.OrderDetails
            .FirstOrDefaultAsync(
                item => item.OrderId == header.OrderId && item.LineNo == lineNo && !item.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);
        if (detail is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.DetailNotFound, $"PosOrderNo:{posOrderNo}:LineNo:{lineNo}"));
        }

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Item.Notify";
        var incomingState = (NotifyState)notifyState;
        var isKnownState = Enum.IsDefined(incomingState);
        var warningCode = (string?)null;
        var warningMessage = (string?)null;
        var detailModified = false;
        LineState? beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;

        if (!isKnownState)
        {
            // PRD 03 §2.16.6 / 红线 4：未知序号「忽略 + 告警」而非拒收整单。
            logger.LogWarning(
                "{WarningCode}：posOrderNo={PosOrderNo} lineNo={LineNo} notifyState={NotifyState} remark={Remark}",
                WarningUnknownNotifyState,
                posOrderNo,
                lineNo,
                notifyState,
                remark);
            warningCode = WarningUnknownNotifyState;
            warningMessage = $"UnknownNotifyState:{notifyState}";
        }
        else
        {
            if (hasNotifyFlags)
            {
                var knownFlags = notifyFlags & (int)(NotifyFlags.Remind | NotifyFlags.Rush | NotifyFlags.Gift | NotifyFlags.Booked);
                if (detail.NotifyFlags != knownFlags)
                {
                    detail.NotifyFlags = knownFlags;
                    detailModified = true;
                }

                var isRemind = (knownFlags & (int)NotifyFlags.Remind) != 0;
                var isRush = (knownFlags & (int)NotifyFlags.Rush) != 0;
                if (detail.IsRemind != isRemind)
                {
                    detail.IsRemind = isRemind;
                    detailModified = true;
                }

                if (detail.IsRush != isRush)
                {
                    detail.IsRush = isRush;
                    detailModified = true;
                }
            }

            var currentState = (NotifyState)detail.NotifyState;

            // OccurredAt 后到者生效：已有更晚的等叫 / 起菜事件 → 旧事件忽略。
            var isStale = (detail.IsHold && occurredAt < detail.StatusUpdatedAt)
                || (incomingState != NotifyState.Placed
                    && detail.LastFireAt is { } lastFireAt
                    && occurredAt < lastFireAt);

            // §2.16.4 单调性：序号只增；唯一例外 Held(30) → Fired(20)。
            var isAllowed = !isStale
                && (incomingState == currentState
                    || (int)incomingState > (int)currentState
                    || (incomingState == NotifyState.Fired && currentState == NotifyState.Held));

            if (isAllowed)
            {
                switch (incomingState)
                {
                    case NotifyState.Placed:
                        if (detail.NotifyState != (int)NotifyState.Placed)
                        {
                            detail.NotifyState = (int)NotifyState.Placed;
                            detailModified = true;
                        }

                        break;
                    case NotifyState.Fired:
                        detail.NotifyState = (int)NotifyState.Fired;
                        detail.IsHold = false;
                        detail.IsFire = true;
                        detail.FirstFireAt ??= occurredAt;
                        detail.LastFireAt = occurredAt;
                        detail.StatusUpdatedAt = writtenAt;
                        detailModified = true;
                        break;
                    case NotifyState.Held:
                        var wasHeld = detail.IsHold || detail.NotifyState == (int)NotifyState.Held;
                        detail.NotifyState = (int)NotifyState.Held;
                        if (!wasHeld)
                        {
                            detail.HoldCount += 1;
                        }

                        detail.IsHold = true;
                        detail.StatusUpdatedAt = occurredAt;
                        detailModified = true;
                        break;
                    case NotifyState.Produced:
                        detail.NotifyState = (int)NotifyState.Produced;
                        detail.IsHold = false;
                        detail.ProducedAt = occurredAt;
                        detail.ProducedSeconds = ComputeProducedSeconds(detail, occurredAt, header.OrderCreateTime);
                        detail.StatusUpdatedAt = writtenAt;
                        detailModified = true;
                        break;
                    default:
                        detail.NotifyState = notifyState;
                        detail.StatusUpdatedAt = writtenAt;
                        detailModified = true;
                        break;
                }

                if (detailModified)
                {
                    detail.Version += 1;
                    detail.UpdatedAt = writtenAt;
                    detail.UpdatedBy = updatedBy;
                }
            }
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            [detail.DetailId],
            1,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        eventLog.ErrorCode = warningCode;
        eventLog.ErrorMessage = warningMessage;

        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionItemNotify,
            OrderId = header.OrderId,
            DetailId = detail.DetailId,
            Qty = detail.Qty,
            VersionAt = detail.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = occurredAt,
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionItemNotify,
                "Item.Notify",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        if (detailModified)
        {
            var dish = await FindDishAsync(detail.DishItemId, cancellationToken).ConfigureAwait(false);
            var relation = await db.OrderTableRels
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    item => item.OrderId == header.OrderId && item.TableId == detail.TableId && !item.IsDeleted,
                    cancellationToken)
                .ConfigureAwait(false);
            var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
            RecordLineProjection(
                header,
                detail,
                dish,
                relation,
                beforeLine,
                ActionLineNotified,
                writtenAt,
                now,
                stationRules);
        }

        logger.LogInformation(
            "Item.Notify 已受理：eventId={EventId} posOrderNo={PosOrderNo} lineNo={LineNo} notifyState={NotifyState} applied={Applied}",
            eventId,
            posOrderNo,
            lineNo,
            notifyState,
            detailModified);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Item.Notice</c>：通用单品通知（显示专用；NoticeName 原样显示，不碰状态机与计时）。</summary>
    /// <remarks>
    /// 校验 <c>PosOrderNo</c> 存在（→ 404 <c>ORDER_NOT_FOUND</c>）与 <c>LineNo</c> 存在（→ 404 <c>DETAIL_NOT_FOUND</c>）；
    /// 只写明细的 <c>NoticeName</c> / <c>NoticeAt</c>（按 <c>OccurredAt</c> 后到者生效，旧事件仍受理留档但不覆盖），
    /// 硬约束：不动 <c>FirstFireAt</c>/<c>LastFireAt</c>/<c>HoldAccumSeconds</c>、不动 <c>NotifyState</c>、
    /// 不改 <c>WorkflowStage</c>、不动 <c>CompletedQty</c>/<c>VoidQty</c>。幂等按 <c>EventId</c>（<see cref="BeginEventAsync"/>）。
    /// </remarks>
    private async Task<ApiOutcome<PosEventResponse>> ProcessItemNoticeAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionItemNotice, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var lineNo = payload.GetProperty("LineNo").GetInt32();
        var noticeName = NormalizeNoticeName(payload.GetProperty("NoticeName").GetString()!);
        var occurredAt = TruncateToSeconds(ParseTimestamp(payload.GetProperty("OccurredAt").GetString()!));

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var detail = await db.OrderDetails
            .FirstOrDefaultAsync(
                item => item.OrderId == header.OrderId && item.LineNo == lineNo && !item.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);
        if (detail is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.DetailNotFound, $"PosOrderNo:{posOrderNo}:LineNo:{lineNo}"));
        }

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Item.Notice";

        // 「最新 NoticeName」口径：OccurredAt 后到者生效（同刻按到达先后，后到者胜）；旧事件仍受理留档但不覆盖。
        var applied = detail.NoticeAt is null || occurredAt >= detail.NoticeAt;
        if (applied)
        {
            detail.NoticeName = noticeName;
            detail.NoticeAt = occurredAt;
            detail.Version += 1;
            detail.UpdatedAt = writtenAt;
            detail.UpdatedBy = updatedBy;
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            [detail.DetailId],
            1,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionItemNotice,
            OrderId = header.OrderId,
            DetailId = detail.DetailId,
            Qty = detail.Qty,
            VersionAt = detail.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = occurredAt,
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionItemNotice,
                "Item.Notice",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        if (applied)
        {
            // 提交后进内存投影：行仍在作业屏（非终态）才更新投影；已终态 / Done 行只留库，屏上不显示（隐藏口径）。
            var beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;
            if (beforeLine is not null)
            {
                var dish = await FindDishAsync(detail.DishItemId, cancellationToken).ConfigureAwait(false);
                var relation = await db.OrderTableRels
                    .AsNoTracking()
                    .FirstOrDefaultAsync(
                        item => item.OrderId == header.OrderId && item.TableId == detail.TableId && !item.IsDeleted,
                        cancellationToken)
                    .ConfigureAwait(false);
                var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
                RecordLineProjection(
                    header,
                    detail,
                    dish,
                    relation,
                    beforeLine,
                    ActionLineNoticed,
                    writtenAt,
                    now,
                    stationRules);
            }
        }

        logger.LogInformation(
            "Item.Notice 已受理：eventId={EventId} posOrderNo={PosOrderNo} lineNo={LineNo} noticeName={NoticeName} applied={Applied}",
            eventId,
            posOrderNo,
            lineNo,
            noticeName,
            applied);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Order.Notice</c>：通用整桌通知（显示专用；NoticeName 原样显示在订单卡，不碰状态机与计时）。</summary>
    /// <remarks>
    /// 校验 <c>PosOrderNo</c> 存在（→ 404 <c>ORDER_NOT_FOUND</c>）；只写订单头的 <c>NoticeName</c> / <c>NoticeAt</c>
    /// （按 <c>OccurredAt</c> 后到者生效），并把该单全部非终态行重新投影（订单卡整桌通知立即可见）。
    /// 幂等按 <c>EventId</c>；无出站回执。
    /// </remarks>
    private async Task<ApiOutcome<PosEventResponse>> ProcessOrderNoticeAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionOrderNotice, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var noticeName = NormalizeNoticeName(payload.GetProperty("NoticeName").GetString()!);
        var occurredAt = TruncateToSeconds(ParseTimestamp(payload.GetProperty("OccurredAt").GetString()!));

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var (details, relationByTableId, dishById) = await LoadOrderDetailsAsync(header, cancellationToken).ConfigureAwait(false);
        var targets = details
            .Where(detail => WorkflowStageRules.TryGetStage(detail.WorkflowStage, out _))
            .ToList();
        var affectedDetailIds = targets.Select(detail => detail.DetailId).ToList();

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Order.Notice";

        // 「最新 NoticeName」口径：OccurredAt 后到者生效；旧事件仍受理留档但不覆盖。
        var applied = header.NoticeAt is null || occurredAt >= header.NoticeAt;
        if (applied)
        {
            header.NoticeName = noticeName;
            header.NoticeAt = occurredAt;
            header.Version += 1;
            header.UpdatedAt = writtenAt;
            header.UpdatedBy = updatedBy;
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            affectedDetailIds,
            affectedDetailIds.Count,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionOrderNotice,
            OrderId = header.OrderId,
            DetailId = null,
            Qty = affectedDetailIds.Count,
            VersionAt = header.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = occurredAt,
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionOrderNotice,
                "Order.Notice",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        if (applied)
        {
            // 提交后进内存投影：该单在作业屏上的行都带上新整桌通知名（终态行不存在于投影，天然隐藏）。
            var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
            foreach (var detail in targets)
            {
                var beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;
                if (beforeLine is null)
                {
                    continue;
                }

                relationByTableId.TryGetValue(detail.TableId, out var relation);
                dishById.TryGetValue(detail.DishItemId ?? Guid.Empty, out var dish);
                RecordLineProjection(
                    header,
                    detail,
                    dish,
                    relation,
                    beforeLine,
                    ActionLineOrderNoticed,
                    writtenAt,
                    now,
                    stationRules);
            }
        }

        logger.LogInformation(
            "Order.Notice 已受理：eventId={EventId} posOrderNo={PosOrderNo} noticeName={NoticeName} affected={Affected} applied={Applied}",
            eventId,
            posOrderNo,
            noticeName,
            affectedDetailIds.Count,
            applied);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary>通知名超长截断（schema 已限 ≤200；这里兜底前向兼容，不解析、不映射、不白名单丢弃）。</summary>
    private static string NormalizeNoticeName(string noticeName)
        => noticeName.Length <= 200 ? noticeName : noticeName[..200];

    /// <summary><c>Order.Split</c>：拆单 / 并台 / 换桌（桌台归属变更，PRD 08 §10.3）。</summary>
    /// <remarks>
    /// 无 <c>Moves</c> = 换桌 / 并台 / 拆台：以 <c>Tables</c> 为全量真值重建源单桌台关联并改挂明细；
    /// 有 <c>Moves</c> = 拆单：<c>Moves</c> 列出的明细迁到派生新单（<c>PosOrderNo = {源单号}-S{n}</c>），其余明细留在源单。
    /// </remarks>
    private async Task<ApiOutcome<PosEventResponse>> ProcessSplitAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        // 幂等：同 EventId 重复投递返回首次结果（与 Order.Create 同模式）。
        var (existingLog, replay) = await BeginEventAsync(eventId, ActionOrderSplit, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var tables = ParseTables(payload.GetProperty("Tables"));
        var moves = payload.TryGetProperty("Moves", out var movesElement) && movesElement.ValueKind == JsonValueKind.Array
            ? ParseMoves(movesElement)
            : [];

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        // ---- Tables：去重 + 快照补齐（payload 优先，缺省回落内存桌台投影）----
        var resolvedTables = new List<ResolvedTable>(tables.Count);
        var tableById = new Dictionary<Guid, ResolvedTable>(tables.Count);
        foreach (var table in tables)
        {
            if (tableById.ContainsKey(table.TableId))
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "DuplicateTableId:" + table.TableId.ToString("D")));
            }

            var tableState = table.TableId != Guid.Empty && snapshot.TryGetTable(table.TableId, out var foundTable)
                ? foundTable
                : null;
            var resolved = new ResolvedTable(
                table.TableId,
                table.TableCode,
                table.SortOrder ?? tableState?.SortOrder,
                table.AreaName ?? tableState?.AreaName);
            resolvedTables.Add(resolved);
            tableById[table.TableId] = resolved;
        }

        if (resolvedTables.Count == 0)
        {
            // 无桌台（Tables: []）：源单清空桌台归属，按内部 Guid.Empty 无桌台约定补占位。
            var emptyTable = new ResolvedTable(Guid.Empty, string.Empty, null, null);
            resolvedTables.Add(emptyTable);
            tableById[Guid.Empty] = emptyTable;
        }

        // ---- 订单明细 + 全部桌台关联一次取全量（铁律 7：循环体内不发 SQL）----
        var details = await db.OrderDetails
            .Where(detail => detail.OrderId == header.OrderId && !detail.IsDeleted)
            .OrderBy(detail => detail.LineNo)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var detailByLineNo = new Dictionary<int, OrderDetail>(details.Count);
        foreach (var detail in details)
        {
            detailByLineNo[detail.LineNo] = detail;
        }

        // 关联行含历史 Closed / 软删行一并载入：UX_OrderTableRel_Order_Table 覆盖全部行，只能复用不能重插。
        var allRelations = await db.OrderTableRels
            .Where(relation => relation.OrderId == header.OrderId)
            .OrderBy(relation => relation.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var relationByTableId = new Dictionary<Guid, OrderTableRel>(allRelations.Count);
        foreach (var relation in allRelations)
        {
            relationByTableId[relation.TableId] = relation;
        }

        // ---- Moves 校验：行必须属于本单、目标桌台必须可解析、不得把全部明细迁走 ----
        var moveByLineNo = new Dictionary<int, Guid>(moves.Count);
        var moveTargetIds = new HashSet<Guid>();
        foreach (var move in moves)
        {
            if (!moveByLineNo.TryAdd(move.LineNo, move.ToTableId))
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "DuplicateMoveLineNo:" + move.LineNo));
            }

            if (!detailByLineNo.ContainsKey(move.LineNo))
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, $"UnknownMoveLineNo:{move.LineNo}"));
            }

            moveTargetIds.Add(move.ToTableId);
        }

        if (moveByLineNo.Count > 0 && moveByLineNo.Count >= details.Count)
        {
            // 拆单是「部分明细」迁移：整单迁出留给 POS 改单号 / Order.Create，避免留下空壳源单。
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.ValidationFailed, "MovesCoversAllLines"));
        }

        if (moveTargetIds.Contains(Guid.Empty) && !tableById.ContainsKey(Guid.Empty))
        {
            tableById[Guid.Empty] = new ResolvedTable(Guid.Empty, string.Empty, null, null);
        }

        var unresolved = moveTargetIds.Where(id => id != Guid.Empty && !tableById.ContainsKey(id)).ToList();
        if (unresolved.Count > 0)
        {
            foreach (var tableId in unresolved)
            {
                if (snapshot.TryGetTable(tableId, out var tableState))
                {
                    tableById[tableId] = new ResolvedTable(tableId, tableState.TableCode, tableState.SortOrder, tableState.AreaName);
                }
            }

            var stillMissing = unresolved.Where(id => !tableById.ContainsKey(id)).ToList();
            if (stillMissing.Count > 0)
            {
                var foundTables = await db.DiningTables
                    .AsNoTracking()
                    .Where(table => stillMissing.Contains(table.Uid) && !table.IsDeleted)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);
                foreach (var table in foundTables)
                {
                    tableById[table.Uid] = new ResolvedTable(table.Uid, table.TableCode, table.SortOrder, table.AreaName);
                }
            }
        }

        foreach (var move in moves)
        {
            if (!tableById.ContainsKey(move.ToTableId))
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, $"UnknownMoveTable:LineNo:{move.LineNo}"));
            }
        }

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Order.Split";
        var businessDate = header.BusinessDate;
        var orderCreateTime = header.OrderCreateTime;

        // ---- 拆单：派生新单 + 新单桌台关联（Tables 为源单变更后的桌台集合，新单桌台取 Moves[].ToTableId 去重）----
        var isSplit = moveByLineNo.Count > 0;
        OrderHeader? splitHeader = null;
        var splitOrderId = Guid.Empty;
        var splitRelationByTableId = new Dictionary<Guid, OrderTableRel>(moveTargetIds.Count);
        if (isSplit)
        {
            var derivedPosOrderNo = await NextSplitPosOrderNoAsync(header.StoreId, posOrderNo, cancellationToken).ConfigureAwait(false);
            splitOrderId = Guid.NewGuid();
            var splitRealTableIds = moveTargetIds.Where(id => id != Guid.Empty).Select(id => id.ToString("D")).ToList();
            splitHeader = new OrderHeader
            {
                OrderId = splitOrderId,
                StoreId = header.StoreId,
                PosOrderNo = derivedPosOrderNo,
                OrderType = header.OrderType,
                GuestCount = null,
                TableUids = splitRealTableIds.Count == 0 ? null : string.Join(',', splitRealTableIds),
                PosSource = posSource,
                IsSharedTable = header.IsSharedTable,
                IsHeld = false,
                OrderCreateTime = orderCreateTime,
                ReceivedAt = writtenAt,
                CompletedAt = null,
                BusinessDate = businessDate,
                MealPeriod = header.MealPeriod,
                Remark = header.Remark,
                OrderStatus = OrderStatus.Normal,
                Version = 1,
                CreatedAt = writtenAt,
                CreatedBy = updatedBy,
                UpdatedAt = writtenAt,
                UpdatedBy = updatedBy,
                IsDeleted = false,
            };
            foreach (var tableId in moveTargetIds)
            {
                var target = tableById[tableId];
                splitRelationByTableId[tableId] = new OrderTableRel
                {
                    Uid = Guid.NewGuid(),
                    OrderId = splitOrderId,
                    TableId = tableId,
                    TableCodeSnapshot = target.TableCode.Length == 0 ? null : target.TableCode,
                    SortOrderSnapshot = target.SortOrder,
                    AreaNameSnapshot = target.AreaName,
                    Status = "Active",
                    OpenedAt = writtenAt,
                    CreatedAt = writtenAt,
                    CreatedBy = updatedBy,
                    UpdatedAt = writtenAt,
                    UpdatedBy = updatedBy,
                    IsDeleted = false,
                };
            }
        }

        // ---- 源单桌台关联重建：集合外旧关联关（Closed），集合内复用 / 重开（Active）刷快照，新增的开新关联 ----
        foreach (var relation in allRelations)
        {
            if (relation.IsDeleted
                || tableById.ContainsKey(relation.TableId)
                || string.Equals(relation.Status, "Closed", StringComparison.Ordinal))
            {
                continue;
            }

            relation.Status = "Closed";
            relation.UpdatedAt = writtenAt;
            relation.UpdatedBy = updatedBy;
        }

        foreach (var table in resolvedTables)
        {
            if (relationByTableId.TryGetValue(table.TableId, out var relation))
            {
                if (!string.Equals(relation.Status, "Active", StringComparison.Ordinal) || relation.IsDeleted)
                {
                    relation.OpenedAt = writtenAt;
                }

                relation.Status = "Active";
                relation.IsDeleted = false;
                relation.TableCodeSnapshot = table.TableCode.Length == 0 ? null : table.TableCode;
                relation.SortOrderSnapshot = table.SortOrder;
                relation.AreaNameSnapshot = table.AreaName;
                relation.OpenedAt ??= writtenAt;
                relation.UpdatedAt = writtenAt;
                relation.UpdatedBy = updatedBy;
                continue;
            }

            relation = new OrderTableRel
            {
                Uid = Guid.NewGuid(),
                OrderId = header.OrderId,
                TableId = table.TableId,
                TableCodeSnapshot = table.TableCode.Length == 0 ? null : table.TableCode,
                SortOrderSnapshot = table.SortOrder,
                AreaNameSnapshot = table.AreaName,
                Status = "Active",
                OpenedAt = writtenAt,
                CreatedAt = writtenAt,
                CreatedBy = updatedBy,
                UpdatedAt = writtenAt,
                UpdatedBy = updatedBy,
                IsDeleted = false,
            };
            relationByTableId[table.TableId] = relation;
            db.OrderTableRels.Add(relation);
        }

        var sourceTableIds = resolvedTables.Where(table => table.TableId != Guid.Empty).Select(table => table.TableId.ToString("D")).ToList();
        header.TableUids = sourceTableIds.Count == 0 ? null : string.Join(',', sourceTableIds);
        header.Version += 1;
        header.UpdatedAt = writtenAt;
        header.UpdatedBy = updatedBy;

        // 品项字典一次取全量（投影站口匹配用；缺品项照常投影）。
        var dishIds = details.Where(detail => detail.DishItemId is not null).Select(detail => detail.DishItemId!.Value).Distinct().ToList();
        var dishItems = dishIds.Count == 0
            ? []
            : await db.DishItems.AsNoTracking().Where(item => dishIds.Contains(item.Uid)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var dishById = new Dictionary<Guid, DishItem>(dishItems.Count);
        foreach (var dishItem in dishItems)
        {
            dishById[dishItem.Uid] = dishItem;
        }

        // ---- 明细改挂：Moves 行迁到新单 + ToTableId；其余行跟随源单新桌台集合 ----
        var pendingChanges = new List<PendingLineChange>(details.Count);
        var affectedDetailIds = new List<Guid>(details.Count);
        foreach (var detail in details)
        {
            LineState? beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;
            DishItem? dish = detail.DishItemId is { } dishId && dishById.TryGetValue(dishId, out var foundDish) ? foundDish : null;

            if (moveByLineNo.TryGetValue(detail.LineNo, out var toTableId))
            {
                var target = tableById[toTableId];
                detail.OrderId = splitOrderId;
                detail.TableId = toTableId;
                detail.TableNo = target.TableCode.Length == 0 ? null : target.TableCode;
                detail.TableSortOrder = target.SortOrder;
                detail.Version += 1;
                detail.UpdatedAt = writtenAt;
                detail.UpdatedBy = updatedBy;
                splitRelationByTableId.TryGetValue(toTableId, out var splitRelation);
                pendingChanges.Add(new PendingLineChange(detail, dish, splitRelation, beforeLine, IsNew: false));
                affectedDetailIds.Add(detail.DetailId);
                continue;
            }

            var keptTable = tableById.TryGetValue(detail.TableId, out var resolvedKept) ? resolvedKept : resolvedTables[0];
            var targetCode = keptTable.TableCode.Length == 0 ? null : keptTable.TableCode;
            var tableChanged = detail.TableId != keptTable.TableId
                || detail.TableSortOrder != keptTable.SortOrder
                || (targetCode is not null && !string.Equals(detail.TableNo, targetCode, StringComparison.Ordinal));
            if (!tableChanged)
            {
                continue;
            }

            detail.TableId = keptTable.TableId;
            detail.TableNo = targetCode;
            detail.TableSortOrder = keptTable.SortOrder;
            detail.Version += 1;
            detail.UpdatedAt = writtenAt;
            detail.UpdatedBy = updatedBy;
            relationByTableId.TryGetValue(detail.TableId, out var relation);
            pendingChanges.Add(new PendingLineChange(detail, dish, relation, beforeLine, IsNew: false));
            affectedDetailIds.Add(detail.DetailId);
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            affectedDetailIds,
            affectedDetailIds.Count,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionOrderSplit,
            OrderId = header.OrderId,
            DetailId = null,
            Qty = affectedDetailIds.Count,
            VersionAt = header.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = businessDate,
            OccurredAt = TruncateToSeconds(sourceTimestamp),
            CreatedAt = writtenAt,
        };

        if (splitHeader is not null)
        {
            db.OrderHeaders.Add(splitHeader);
            db.OrderTableRels.AddRange(splitRelationByTableId.Values);
        }

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionOrderSplit,
                "Order.Split",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 提交后进内存投影：改挂明细按新 OrderId / TableId / 关联快照重算行投影 → ActiveItems 与 Poll 增量可见（红线 1）。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        var storeState = snapshot.Store;
        foreach (var pending in pendingChanges)
        {
            var movedToSplitOrder = splitHeader is not null && pending.Detail.OrderId == splitOrderId;
            if (pending.Before is null && !WorkflowStageRules.TryGetStage(pending.Detail.WorkflowStage, out _))
            {
                continue;
            }

            var lineState = BuildLineState(
                pending.Detail,
                pending.Dish,
                pending.Relation,
                header.OrderType,
                orderCreateTime,
                storeState,
                stationRules,
                now,
                movedToSplitOrder ? splitHeader!.NoticeName : header.NoticeName);
            var action = movedToSplitOrder ? ActionLineSplit : ActionLineMoved;
            journal.Record(pending.Before, lineState, action, writtenAt, snapshot.UpdateLine);
        }

        logger.LogInformation(
            "Order.Split 已受理：eventId={EventId} posOrderNo={PosOrderNo} orderId={OrderId} tables={Tables} moves={Moves} affected={Affected}",
            eventId,
            posOrderNo,
            header.OrderId,
            resolvedTables.Count,
            moveByLineNo.Count,
            affectedDetailIds.Count);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Menu.Sync</c>：品项基础资料同步（按 <c>ItemCode</c> upsert <c>DishItem</c>，<c>TypeCode</c> 缺失则建 <c>DishType</c>，<c>StagePath</c> 写 <c>Workflow(Scope=Item)</c>）。</summary>
    /// <remarks>不改进行中订单的快照明细（红线：快照字段以订单明细现成值为准）；提交后整体重载内存投影。<c>SyncMode=Full</c> 时先 upsert 清单内项（含 <c>IsDeleted=false</c> 复活），收尾软删本店清单外项（<c>IsDeleted=true</c>）；缺省 / <c>Incremental</c> 仅 upsert 清单内项。<c>Payload.Types[]</c>（可选）按 <c>TypeCode</c> 覆盖 <c>DishType.TypeName</c>（新建品类优先取报文名，缺省回落该 <c>TypeCode</c> 首条品项名；已存在品类仅在报文有效名与现值 raw 不等时改名，<c>Uid</c> 不变）；未提供 / 全空白 = 未下发，已存在品类保留原名。</remarks>
    private async Task<ApiOutcome<PosEventResponse>> ProcessMenuSyncAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionMenuSync, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var syncMode = OptionalString(payload, "SyncMode");
        var items = payload.GetProperty("Items");
        var typeNames = ReadTypeNames(payload);
        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Menu.Sync";

        // 先一次取全量（铁律 7：循环体内不发 SQL）
        var allDishes = await db.DishItems
            .Where(item => item.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var allTypes = await db.DishTypes
            .Where(item => item.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var allWorkflows = await db.Workflows
            .Where(item => item.StoreId == storeId && item.Scope == "Item")
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var dishByCode = new Dictionary<string, DishItem>(StringComparer.Ordinal);
        var dishById = new Dictionary<Guid, DishItem>();
        foreach (var dish in allDishes)
        {
            dishByCode[dish.ItemCode] = dish;
            dishById[dish.Uid] = dish;
        }

        var typeByCode = new Dictionary<string, DishType>(StringComparer.Ordinal);
        foreach (var type in allTypes)
        {
            typeByCode[type.TypeCode] = type;
        }

        var workflowByScopeId = new Dictionary<Guid, Workflow>();
        foreach (var workflow in allWorkflows)
        {
            workflowByScopeId[workflow.ScopeId] = workflow;
        }

        var affectedIds = new List<Guid>(items.GetArrayLength());
        var seenDishIds = new HashSet<Guid>();
        var renamedTypeCount = 0;
        foreach (var item in items.EnumerateArray())
        {
            var itemCode = item.GetProperty("ItemCode").GetString()!;
            var itemName = LocalizedTextRaw(item.GetProperty("ItemName"));
            var providedId = item.TryGetProperty("DishItemId", out var dishIdElement) ? dishIdElement.GetGuid() : (Guid?)null;

            DishItem? dish = null;
            if (!dishByCode.TryGetValue(itemCode, out dish) && providedId is { } lookupId && lookupId != Guid.Empty)
            {
                dishById.TryGetValue(lookupId, out dish);
            }

            if (dish is null)
            {
                var uid = providedId is { } newId && newId != Guid.Empty && !dishById.ContainsKey(newId)
                    ? newId
                    : Guid.NewGuid();
                dish = new DishItem
                {
                    Uid = uid,
                    StoreId = storeId,
                    ItemCode = itemCode,
                    ItemName = itemName,
                    SaleMode = SaleMode.ByPiece,
                    QtyStep = 1m,
                    IsEnabled = true,
                    SortOrder = 0,
                    CreatedAt = writtenAt,
                    CreatedBy = updatedBy,
                    UpdatedAt = writtenAt,
                    UpdatedBy = updatedBy,
                };
                db.DishItems.Add(dish);
            }
            else
            {
                dish.IsDeleted = false;
            }

            dish.ItemCode = itemCode;
            dish.ItemName = itemName;
            dish.UpdatedAt = writtenAt;
            dish.UpdatedBy = updatedBy;
            dishByCode[itemCode] = dish;
            dishById[dish.Uid] = dish;

            if (OptionalString(item, "TypeCode") is { Length: > 0 } typeCode)
            {
                if (!typeByCode.TryGetValue(typeCode, out var dishType))
                {
                    dishType = new DishType
                    {
                        Uid = Guid.NewGuid(),
                        StoreId = storeId,
                        TypeCode = typeCode,
                        TypeName = typeNames.TryGetValue(typeCode, out var given) ? given : itemName,
                        SortOrder = 0,
                        CreatedAt = writtenAt,
                        CreatedBy = updatedBy,
                        UpdatedAt = writtenAt,
                        UpdatedBy = updatedBy,
                    };
                    db.DishTypes.Add(dishType);
                    typeByCode[typeCode] = dishType;
                }
                else if (typeNames.TryGetValue(typeCode, out var renamed)
                    && !string.Equals(dishType.TypeName, renamed, StringComparison.Ordinal))
                {
                    // 改名只改 TypeName + UpdatedAt/UpdatedBy；Uid 不变（档口 IncludeTypeIds 等引用不失效）
                    dishType.TypeName = renamed;
                    dishType.UpdatedAt = writtenAt;
                    dishType.UpdatedBy = updatedBy;
                    renamedTypeCount++;
                }

                dish.DishTypeId = dishType.Uid;
            }

            if (item.TryGetProperty("SaleMode", out var saleModeElement)
                && Enum.TryParse<SaleMode>(saleModeElement.GetString(), ignoreCase: false, out var saleMode))
            {
                dish.SaleMode = saleMode;
            }

            if (item.TryGetProperty("QtyStep", out var qtyStepElement))
            {
                dish.QtyStep = qtyStepElement.GetDecimal();
            }

            if (item.TryGetProperty("Unit", out var unitElement))
            {
                dish.Unit = unitElement.GetString();
            }

            if (item.TryGetProperty("TotalTimeoutSeconds", out var timeoutElement))
            {
                dish.TotalTimeoutSeconds = timeoutElement.GetInt32();
            }

            if (item.TryGetProperty("StageStandardSeconds", out var standardElement))
            {
                dish.StageStandardSeconds = standardElement.GetString();
            }

            if (item.TryGetProperty("IsEnabled", out var enabledElement))
            {
                dish.IsEnabled = enabledElement.GetBoolean();
            }

            if (item.TryGetProperty("SortOrder", out var sortElement))
            {
                dish.SortOrder = sortElement.GetInt32();
            }

            if (OptionalString(item, "StagePath") is { Length: > 0 } stagePath)
            {
                if (workflowByScopeId.TryGetValue(dish.Uid, out var workflow))
                {
                    workflow.StagePath = stagePath;
                    workflow.IsEnabled = true;
                    workflow.IsDeleted = false;
                    workflow.UpdatedAt = writtenAt;
                    workflow.UpdatedBy = updatedBy;
                }
                else
                {
                    workflow = new Workflow
                    {
                        Uid = Guid.NewGuid(),
                        StoreId = storeId,
                        Scope = "Item",
                        ScopeId = dish.Uid,
                        StagePath = stagePath,
                        IsEnabled = true,
                        CreatedAt = writtenAt,
                        CreatedBy = updatedBy,
                        UpdatedAt = writtenAt,
                        UpdatedBy = updatedBy,
                    };
                    db.Workflows.Add(workflow);
                    workflowByScopeId[dish.Uid] = workflow;
                }
            }

            if (!affectedIds.Contains(dish.Uid))
            {
                affectedIds.Add(dish.Uid);
            }

            seenDishIds.Add(dish.Uid);
        }

        // Types[] 对已存在品类的改名不依赖 Items 引用（已存在品类即使本次清单未引用也照样改名）；
        // 未命中本店已有品类且未被 Items 引用的 TypeCode 在此忽略（不新建孤儿品类）。
        foreach (var (typeCode, given) in typeNames)
        {
            if (!typeByCode.TryGetValue(typeCode, out var existingType)
                || string.Equals(existingType.TypeName, given, StringComparison.Ordinal))
            {
                continue;
            }

            existingType.TypeName = given;
            existingType.UpdatedAt = writtenAt;
            existingType.UpdatedBy = updatedBy;
            renamedTypeCount++;
        }

        // Full 模式：本店不在本次清单内的品项 → 软删（IsDeleted=true，不硬删，历史订单快照仍可解析）
        if (string.Equals(syncMode, "Full", StringComparison.Ordinal))
        {
            foreach (var dish in allDishes)
            {
                if (!seenDishIds.Contains(dish.Uid) && !dish.IsDeleted)
                {
                    dish.IsDeleted = true;
                    dish.UpdatedAt = writtenAt;
                    dish.UpdatedBy = updatedBy;
                }
            }
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            Guid.Empty,
            string.Empty,
            affectedIds,
            affectedIds.Count,
            writtenAt);

        var writeOutcome = await FinalizeSyncAsync(
                existingLog,
                eventId,
                eventType,
                ActionMenuSync,
                posSource,
                payloadRaw,
                protocolVersion,
                storeId,
                sourceTimestamp,
                now,
                response,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        logger.LogInformation("Menu.Sync 已受理：eventId={EventId} items={Count}", eventId, affectedIds.Count);
        if (renamedTypeCount > 0)
        {
            logger.LogInformation("Menu.Sync 品类名更新 {Count} 个：eventId={EventId}", renamedTypeCount, eventId);
        }

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>DiningTable.Sync</c>：桌台基础资料同步（按 <c>ExternalTableId</c> → <c>Uid</c> → <c>TableCode</c> 认领 / upsert）。</summary>
    /// <remarks>
    /// 匹配顺序：<c>ExternalTableId</c> → <c>TableId</c>（Uid）→ <c>TableCode</c>（认领本地补录 / 自动创建行，回填
    /// <c>ExternalTableId</c>，Uid 不变）→ 新建（Uid = <c>TableId</c>）；禁止先删后插。
    /// 同步后刷新关联 <c>OrderTableRel</c> 的快照字段；改桌号不改挂明细（关联 UID 未变，PRD 08 §10.3）。
    /// <c>SyncMode=Full</c> 时先 upsert 清单内项（含 <c>IsDeleted=false</c> 复活），收尾软删本店清单外项（<c>IsDeleted=true</c>）；
    /// 仍被进行中订单引用（Active <c>OrderTableRel</c>）的桌台收尾跳过、不置删。
    /// </remarks>
    private async Task<ApiOutcome<PosEventResponse>> ProcessDiningTableSyncAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionDiningTableSync, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var syncMode = OptionalString(payload, "SyncMode");
        var tables = payload.GetProperty("Tables");
        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:DiningTable.Sync";

        // 先一次取全量（铁律 7：循环体内不发 SQL）
        var allTables = await db.DiningTables
            .Where(table => table.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var tableByUid = new Dictionary<Guid, DiningTable>();
        var tableByCode = new Dictionary<string, DiningTable>(StringComparer.Ordinal);
        var tableByExternal = new Dictionary<string, DiningTable>(StringComparer.Ordinal);
        foreach (var existing in allTables)
        {
            tableByUid[existing.Uid] = existing;
            tableByCode[existing.TableCode] = existing;
            if (!string.IsNullOrWhiteSpace(existing.ExternalTableId))
            {
                tableByExternal[existing.ExternalTableId] = existing;
            }
        }

        var affectedIds = new List<Guid>(tables.GetArrayLength());
        var touchedTables = new Dictionary<Guid, DiningTable>();
        foreach (var item in tables.EnumerateArray())
        {
            var tableId = item.GetProperty("TableId").GetGuid();
            var tableCode = item.GetProperty("TableCode").GetString()!;
            var externalId = OptionalString(item, "ExternalTableId");

            DiningTable? table = null;
            if (!string.IsNullOrWhiteSpace(externalId))
            {
                tableByExternal.TryGetValue(externalId, out table);
            }

            if (table is null && tableId != Guid.Empty)
            {
                tableByUid.TryGetValue(tableId, out table);
            }

            if (table is null)
            {
                tableByCode.TryGetValue(tableCode, out table);
            }

            if (table is null)
            {
                table = new DiningTable
                {
                    Uid = tableId != Guid.Empty && !tableByUid.ContainsKey(tableId) ? tableId : Guid.NewGuid(),
                    StoreId = storeId,
                    TableCode = tableCode,
                    SortOrder = 0,
                    IsEnabled = true,
                    IsAutoCreated = false,
                    CreatedAt = writtenAt,
                    CreatedBy = updatedBy,
                    UpdatedAt = writtenAt,
                    UpdatedBy = updatedBy,
                };
                db.DiningTables.Add(table);
            }
            else
            {
                table.IsDeleted = false;
            }

            var oldCode = table.TableCode;
            var oldExternal = table.ExternalTableId;
            table.TableCode = tableCode;
            if (externalId is not null)
            {
                table.ExternalTableId = externalId;
            }

            if (item.TryGetProperty("TableName", out var tableNameElement))
            {
                table.TableName = LocalizedTextRaw(tableNameElement);
            }

            if (item.TryGetProperty("AreaName", out var areaNameElement))
            {
                table.AreaName = areaNameElement.GetString();
            }

            if (item.TryGetProperty("SeatCount", out var seatCountElement))
            {
                table.SeatCount = seatCountElement.GetInt32();
            }

            if (item.TryGetProperty("SortOrder", out var sortOrderElement))
            {
                table.SortOrder = sortOrderElement.GetInt32();
            }

            if (item.TryGetProperty("IsEnabled", out var enabledElement))
            {
                table.IsEnabled = enabledElement.GetBoolean();
            }

            table.UpdatedAt = writtenAt;
            table.UpdatedBy = updatedBy;

            tableByUid[table.Uid] = table;
            if (oldCode is not null && !string.Equals(oldCode, table.TableCode, StringComparison.Ordinal))
            {
                tableByCode.Remove(oldCode);
            }

            tableByCode[table.TableCode] = table;
            if (!string.IsNullOrWhiteSpace(oldExternal)
                && !string.Equals(oldExternal, table.ExternalTableId, StringComparison.Ordinal))
            {
                tableByExternal.Remove(oldExternal);
            }

            if (!string.IsNullOrWhiteSpace(table.ExternalTableId))
            {
                tableByExternal[table.ExternalTableId] = table;
            }

            touchedTables[table.Uid] = table;
            if (!affectedIds.Contains(table.Uid))
            {
                affectedIds.Add(table.Uid);
            }
        }

        // Full 模式：本店不在本次清单内的桌台 → 软删（IsDeleted=true，不硬删，历史关联快照仍可解析）；
        // 例外：仍被进行中订单引用（OrderTableRel !IsDeleted && Status=Active）的桌台跳过、不置删，避免进行中订单看板卡受影响。
        if (string.Equals(syncMode, "Full", StringComparison.Ordinal))
        {
            var listedTableIds = touchedTables.Keys.ToHashSet();
            // 铁律 7：循环外一次取全量，收尾循环内只做内存判断、不发 SQL
            var activeRelationTableIds = (await db.OrderTableRels
                    .AsNoTracking()
                    .Where(relation => !relation.IsDeleted && relation.Status == "Active")
                    .Select(relation => relation.TableId)
                    .Distinct()
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false))
                .ToHashSet();

            foreach (var table in allTables)
            {
                if (listedTableIds.Contains(table.Uid) || table.IsDeleted || activeRelationTableIds.Contains(table.Uid))
                {
                    continue;
                }

                table.IsDeleted = true;
                table.UpdatedAt = writtenAt;
                table.UpdatedBy = updatedBy;
            }
        }

        // 刷新关联快照字段（不改明细：关联 UID 未变，不触发明细重投影）
        if (touchedTables.Count > 0)
        {
            var touchedIds = touchedTables.Keys.ToList();
            var relations = await db.OrderTableRels
                .Where(relation => !relation.IsDeleted && touchedIds.Contains(relation.TableId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var relation in relations)
            {
                if (!touchedTables.TryGetValue(relation.TableId, out var table))
                {
                    continue;
                }

                relation.TableCodeSnapshot = table.TableCode;
                relation.SortOrderSnapshot = table.SortOrder;
                relation.AreaNameSnapshot = table.AreaName;
                relation.UpdatedAt = writtenAt;
                relation.UpdatedBy = updatedBy;
            }
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            Guid.Empty,
            string.Empty,
            affectedIds,
            affectedIds.Count,
            writtenAt);

        var writeOutcome = await FinalizeSyncAsync(
                existingLog,
                eventId,
                eventType,
                ActionDiningTableSync,
                posSource,
                payloadRaw,
                protocolVersion,
                storeId,
                sourceTimestamp,
                now,
                response,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        logger.LogInformation("DiningTable.Sync 已受理：eventId={EventId} tables={Count}", eventId, affectedIds.Count);
        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Station.Sync</c>：档口基础资料同步（按 <c>StationCode</c> upsert）。</summary>
    /// <remarks>
    /// <c>Role</c> 是 schema 必填但 <c>Station</c> 表自 v7.13 已删该列（角色只属于屏幕 <c>TerminalConfig.Role</c> / <c>VisibleStages</c>），
    /// 此处只校验不落库。反选三字段按逗号分隔 GUID 规范格式 <c>,g1,g2,</c> 原样落库（投影时解析成 HashSet）。
    /// <c>SyncMode=Full</c> 时先 upsert 清单内项（含 <c>IsDeleted=false</c> 复活），收尾软删本店清单外项（<c>IsDeleted=true</c>）。
    /// </remarks>
    private async Task<ApiOutcome<PosEventResponse>> ProcessStationSyncAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionStationSync, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var syncMode = OptionalString(payload, "SyncMode");
        var stations = payload.GetProperty("Stations");
        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Station.Sync";

        // 先一次取全量（铁律 7：循环体内不发 SQL）
        var allStations = await db.Stations
            .Where(station => station.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var stationByCode = new Dictionary<string, Station>(StringComparer.Ordinal);
        foreach (var existing in allStations)
        {
            stationByCode[existing.StationCode] = existing;
        }

        var affectedIds = new List<Guid>(stations.GetArrayLength());
        var seenStationIds = new HashSet<Guid>();
        foreach (var item in stations.EnumerateArray())
        {
            var stationCode = item.GetProperty("StationCode").GetString()!;
            var name = LocalizedTextRaw(item.GetProperty("Name"));

            if (!stationByCode.TryGetValue(stationCode, out var station))
            {
                station = new Station
                {
                    Uid = Guid.NewGuid(),
                    StoreId = storeId,
                    StationCode = stationCode,
                    Name = name,
                    SortOrder = 0,
                    IsEnabled = true,
                    EnableVoice = true,
                    CreatedAt = writtenAt,
                    CreatedBy = updatedBy,
                    UpdatedAt = writtenAt,
                    UpdatedBy = updatedBy,
                };
                db.Stations.Add(station);
                stationByCode[stationCode] = station;
            }
            else
            {
                station.IsDeleted = false;
                station.Name = name;
                station.UpdatedAt = writtenAt;
                station.UpdatedBy = updatedBy;
            }

            if (item.TryGetProperty("SortOrder", out var sortOrderElement))
            {
                station.SortOrder = sortOrderElement.GetInt32();
            }

            if (item.TryGetProperty("IncludeTypeIds", out var includeTypesElement))
            {
                station.IncludeTypeIds = includeTypesElement.GetString();
            }

            if (item.TryGetProperty("ExcludeItemIds", out var excludeItemsElement))
            {
                station.ExcludeItemIds = excludeItemsElement.GetString();
            }

            if (item.TryGetProperty("IncludeItemIds", out var includeItemsElement))
            {
                station.IncludeItemIds = includeItemsElement.GetString();
            }

            if (item.TryGetProperty("IsEnabled", out var enabledElement))
            {
                station.IsEnabled = enabledElement.GetBoolean();
            }

            if (!affectedIds.Contains(station.Uid))
            {
                affectedIds.Add(station.Uid);
            }

            seenStationIds.Add(station.Uid);
        }

        // Full 模式：本店不在本次清单内的档口 → 软删（IsDeleted=true，不硬删）
        if (string.Equals(syncMode, "Full", StringComparison.Ordinal))
        {
            foreach (var station in allStations)
            {
                if (!seenStationIds.Contains(station.Uid) && !station.IsDeleted)
                {
                    station.IsDeleted = true;
                    station.UpdatedAt = writtenAt;
                    station.UpdatedBy = updatedBy;
                }
            }
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            Guid.Empty,
            string.Empty,
            affectedIds,
            affectedIds.Count,
            writtenAt);

        var writeOutcome = await FinalizeSyncAsync(
                existingLog,
                eventId,
                eventType,
                ActionStationSync,
                posSource,
                payloadRaw,
                protocolVersion,
                storeId,
                sourceTimestamp,
                now,
                response,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        logger.LogInformation("Station.Sync 已受理：eventId={EventId} stations={Count}", eventId, affectedIds.Count);
        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Staff.Sync</c>：员工同步（POS → KDS，只同步身份与角色映射，绝不同步密码，PRD 10 §13.11.11）。</summary>
    /// <remarks>
    /// 匹配键：<c>ExternalId</c> 优先，回退工号（<c>StaffNo</c> → <c>UserName</c>）；都不匹配则新建（<c>Source = Pos</c>、
    /// <c>MustChangePassword = true</c>）。<c>PosRole</c> 经 <c>StoreConfig.PosRoleMapJson</c> 映射，未映射的角色跳过该人
    /// （宁缺勿错）。<c>RoleOverriddenByAdmin = true</c> 时不覆盖角色。POS 停用 / 全量缺失 → <c>IsEnabled = false</c> +
    /// 撤销该账号全部未撤销会话（不物理删除）。密码 / PIN / <c>IsRosterVisible</c> 永不被覆盖。
    /// </remarks>
    private async Task<ApiOutcome<PosEventResponse>> ProcessStaffSyncAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionStaffSync, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var syncMode = payload.GetProperty("SyncMode").GetString()!;
        var staff = payload.GetProperty("Staff");
        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Staff.Sync";

        var storeConfig = await db.StoreConfigs
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var roleMap = ParsePosRoleMap(storeConfig?.PosRoleMapJson);

        // 先一次取全量（铁律 7：循环体内不发 SQL）
        var allAccounts = await db.UserAccounts
            .Where(account => account.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var accountByExternal = new Dictionary<string, UserAccount>(StringComparer.Ordinal);
        var accountByUserName = new Dictionary<string, UserAccount>(StringComparer.OrdinalIgnoreCase);
        foreach (var account in allAccounts)
        {
            if (!string.IsNullOrWhiteSpace(account.ExternalId))
            {
                accountByExternal[account.ExternalId] = account;
            }

            accountByUserName[account.UserName] = account;
        }

        var affectedIds = new List<Guid>();
        var seenExternals = new HashSet<string>(StringComparer.Ordinal);
        var accountsToRevoke = new Dictionary<Guid, UserAccount>();
        var skipped = 0;

        foreach (var member in staff.EnumerateArray())
        {
            var externalId = member.GetProperty("ExternalId").GetString()!;
            var staffNo = OptionalString(member, "StaffNo");
            var displayName = member.GetProperty("Name").GetString()!;
            var posRole = member.GetProperty("PosRole").GetString()!;
            var position = OptionalString(member, "Position");
            var phone = OptionalString(member, "Phone");
            var isActive = member.GetProperty("IsActive").GetBoolean();
            seenExternals.Add(externalId);

            if (!TryMapPosRole(roleMap, posRole, out var accountType, out var role))
            {
                skipped++;
                continue;
            }

            var userName = string.IsNullOrWhiteSpace(staffNo) ? externalId : staffNo;
            UserAccount? account = null;
            if (!string.IsNullOrWhiteSpace(externalId))
            {
                accountByExternal.TryGetValue(externalId, out account);
            }

            if (account is null)
            {
                accountByUserName.TryGetValue(userName, out account);
            }

            if (account is null)
            {
                account = new UserAccount
                {
                    Uid = Guid.NewGuid(),
                    StoreId = storeId,
                    UserName = userName,
                    DisplayName = displayName,
                    AccountType = accountType,
                    Role = role,
                    MustChangePassword = true,
                    IsEnabled = isActive,
                    IsRosterVisible = true,
                    FailedLoginCount = 0,
                    Source = "Pos",
                    ExternalId = externalId,
                    SyncedAt = writtenAt,
                    RoleOverriddenByAdmin = false,
                    CreatedAt = writtenAt,
                    CreatedBy = updatedBy,
                    UpdatedAt = writtenAt,
                    UpdatedBy = updatedBy,
                };
                db.UserAccounts.Add(account);
            }
            else
            {
                account.UserName = userName;
                account.Source = "Pos";
                account.ExternalId = externalId;
                account.SyncedAt = writtenAt;
                account.IsDeleted = false;
                if (!account.RoleOverriddenByAdmin)
                {
                    account.AccountType = accountType;
                    account.Role = role;
                }
            }

            account.DisplayName = displayName;
            if (position is not null)
            {
                account.Position = position;
            }

            if (phone is not null)
            {
                account.Phone = phone;
            }

            account.IsEnabled = isActive;
            account.UpdatedAt = writtenAt;
            account.UpdatedBy = updatedBy;
            accountByExternal[externalId] = account;
            accountByUserName[account.UserName] = account;

            if (!affectedIds.Contains(account.Uid))
            {
                affectedIds.Add(account.Uid);
            }

            if (!isActive)
            {
                accountsToRevoke[account.Uid] = account;
            }
        }

        // Full 模式：POS 侧已删除的 Pos 来源账号 → 停用（本地 Local 账号不动，不物理删除）
        if (string.Equals(syncMode, "Full", StringComparison.Ordinal))
        {
            foreach (var account in allAccounts)
            {
                if (string.Equals(account.Source, "Pos", StringComparison.Ordinal)
                    && account.IsEnabled
                    && (string.IsNullOrWhiteSpace(account.ExternalId) || !seenExternals.Contains(account.ExternalId)))
                {
                    account.IsEnabled = false;
                    account.UpdatedAt = writtenAt;
                    account.UpdatedBy = updatedBy;
                    accountsToRevoke[account.Uid] = account;
                    if (!affectedIds.Contains(account.Uid))
                    {
                        affectedIds.Add(account.Uid);
                    }
                }
            }
        }

        // 停用账号撤销全部未撤销会话（一次查询，铁律 7）
        if (accountsToRevoke.Count > 0)
        {
            var userIds = accountsToRevoke.Keys.ToList();
            var sessions = await db.UserSessions
                .Where(session => session.StoreId == storeId
                    && userIds.Contains(session.UserId)
                    && session.RevokedAt == null)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var session in sessions)
            {
                session.RevokedAt = writtenAt;
                session.RevokedReason = "StaffSync:Inactive";
            }
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            Guid.Empty,
            string.Empty,
            affectedIds,
            affectedIds.Count,
            writtenAt);

        var writeOutcome = await FinalizeSyncAsync(
                existingLog,
                eventId,
                eventType,
                ActionStaffSync,
                posSource,
                payloadRaw,
                protocolVersion,
                storeId,
                sourceTimestamp,
                now,
                response,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        logger.LogInformation(
            "Staff.Sync 已受理：eventId={EventId} syncMode={SyncMode} staff={Count} skippedUnmapped={Skipped}",
            eventId,
            syncMode,
            affectedIds.Count,
            skipped);
        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Item.Void</c>：报损（已出品后作废；PRD 03 §2.17.4）。</summary>
    /// <remarks>
    /// 不变量：<c>VoidQty ≤ CompletedQty − 已报损份数</c>（只能报损已划单 / 已出品的份），越界 → 409
    /// <c>VOID_EXCEEDS_COMPLETED</c>（不落库）。<c>VoidReasonCode</c> 缺省保持 <c>OrderDetail.VoidReasonCode</c> 原值
    /// （<c>null</c> = 待归因，不写 0/99）；填了合法序号直接采用；
    /// 未知序号归 <c>99 其他</c> + <c>EventLog.ErrorCode = UNKNOWN_VOID_REASON</c>（不拒收）。
    /// 全量报损（整行除已退外全部报完）→ <c>WorkflowStage = Void</c> 终态、<c>NotifyState = Voided(60)</c>，行从作业屏消失；
    /// 部分报损 → 行仍在屏上（剩余待制作份不变）。
    /// </remarks>
    private async Task<ApiOutcome<PosEventResponse>> ProcessVoidAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionItemVoid, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var posOrderNo = payload.GetProperty("PosOrderNo").GetString()!;
        var lineNo = payload.GetProperty("LineNo").GetInt32();
        var voidQty = payload.GetProperty("VoidQty").GetDecimal();
        var voidRemark = OptionalString(payload, "VoidRemark");
        var occurredAt = TruncateToSeconds(ParseTimestamp(payload.GetProperty("OccurredAt").GetString()!));

        var header = await FindActiveOrderAsync(posOrderNo, cancellationToken).ConfigureAwait(false);
        if (header is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + posOrderNo));
        }

        var detail = await db.OrderDetails
            .FirstOrDefaultAsync(
                item => item.OrderId == header.OrderId && item.LineNo == lineNo && !item.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);
        if (detail is null)
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.DetailNotFound, $"PosOrderNo:{posOrderNo}:LineNo:{lineNo}"));
        }

        if (detail.WorkflowStage == WorkflowStage.Closed)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.DetailClosed, $"LineNo:{lineNo}"));
        }

        if (detail.WorkflowStage == WorkflowStage.Cancelled)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.DetailCancelled, $"LineNo:{lineNo}"));
        }

        // 业务层不变量（PRD 03 §2.17.4）：VoidQty ≤ CompletedQty − 已报损份数；CompletedQty = 当前阶段已划份数
        // （Done 行即整行已出品份数 = Qty − CancelledQty）。Pending（CompletedQty = 0）不可报损。
        // 已整行报损（WorkflowStage=Void）的行再次报损 → 下方 qty 守卫自然拦（VoidQty 已等于 CompletedQty → Voidable=0
        // → 409 VOID_EXCEEDS_COMPLETED，不另设分支、沿用既有错误码与 Reason 口径，设计 §6.1）。
        var voidable = QtyMath.Normalize(detail.CompletedQty - detail.VoidQty);
        if (!QtyMath.IsPositive(voidable) || voidQty > voidable + QtyMath.Tolerance)
        {
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(
                ErrorCode.VoidExceedsCompleted,
                $"LineNo:{lineNo}:VoidQty={voidQty}:Voidable={voidable}"));
        }

        var dish = await FindDishAsync(detail.DishItemId, cancellationToken).ConfigureAwait(false);
        var relation = await db.OrderTableRels
            .AsNoTracking()
            .FirstOrDefaultAsync(
                item => item.OrderId == header.OrderId && item.TableId == detail.TableId && !item.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);

        LineState? beforeLine = snapshot.TryGetLine(detail.DetailId, out var currentLine) ? currentLine : null;

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Item.Void";
        var warningCode = (string?)null;
        var warningMessage = (string?)null;

        // VoidReasonCode 缺省 → 保持 OrderDetail.VoidReasonCode 原值（null = 待归因，不写 0/99；补归因走管理端端点）。
        if (payload.TryGetProperty("VoidReasonCode", out var reasonElement))
        {
            var rawReason = reasonElement.GetInt32();
            if (Enum.IsDefined(typeof(VoidReasonCode), rawReason))
            {
                detail.VoidReasonCode = rawReason;
            }
            else
            {
                detail.VoidReasonCode = (int)VoidReasonCode.Other;
                warningCode = WarningUnknownVoidReason;
                warningMessage = $"UnknownVoidReasonCode:{rawReason}";
                logger.LogWarning(
                    "{WarningCode}：posOrderNo={PosOrderNo} lineNo={LineNo} voidReasonCode={ReasonCode}",
                    WarningUnknownVoidReason,
                    posOrderNo,
                    lineNo,
                    rawReason);
            }
        }

        detail.VoidQty = QtyMath.Normalize(detail.VoidQty + voidQty);
        if (voidRemark is not null)
        {
            detail.VoidRemark = voidRemark;
        }

        detail.VoidAt = occurredAt;
        detail.VoidBy = updatedBy;

        // 全量报损：整行（除已退外）已全部报完 → 转 Void 终态（作业屏移除）；部分报损保持当前工序。
        var isFullVoid = QtyMath.IsZero(detail.Qty - detail.CancelledQty - detail.VoidQty);
        if (isFullVoid)
        {
            detail.WorkflowStage = WorkflowStage.Void;
            detail.StageStatus = StageStatus.Completed;
            detail.NotifyState = (int)NotifyState.Voided;
            detail.StatusUpdatedAt = writtenAt;

            // 清零挂点（设计 archive-businessday-logs §9.1）：入站报损整行进入终态 Void → 跨日标记清零
            detail.IsCrossDay = false;
            detail.CrossDayDays = 0;
        }

        detail.Version += 1;
        detail.UpdatedAt = writtenAt;
        detail.UpdatedBy = updatedBy;

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            header.OrderId,
            posOrderNo,
            [detail.DetailId],
            1,
            writtenAt);

        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        eventLog.ErrorCode = warningCode;
        eventLog.ErrorMessage = warningMessage;

        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = ActionItemVoid,
            OrderId = header.OrderId,
            DetailId = detail.DetailId,
            Qty = voidQty,
            VersionAt = detail.Version,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = posOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = occurredAt,
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                ActionItemVoid,
                "Item.Void",
                posOrderNo,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 报表 L3 脏日挂点（设计 §4.5，只登记不改业务）：POS 报损累加 VoidQty → 登记 detail.BusinessDate 脏日（当日忽略）。
        dirtyTracker.Mark(
            detail.BusinessDate,
            await ResolveTodayBusinessDateAsync(now, cancellationToken).ConfigureAwait(false));

        // 提交后进内存投影：全量报损 → 终态行对作业屏不可见（增量落 DeletedDetails）；部分报损 → 行 upsert。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        var updatedLine = BuildLineState(
            detail,
            dish,
            relation,
            header.OrderType,
            header.OrderCreateTime,
            snapshot.Store,
            stationRules,
            now,
            header.NoticeName);
        journal.Record(beforeLine, updatedLine, ActionLineVoided, writtenAt, snapshot.UpdateLine);

        logger.LogInformation(
            "Item.Void 已受理：eventId={EventId} posOrderNo={PosOrderNo} lineNo={LineNo} voidQty={VoidQty} totalVoid={TotalVoid} fullVoid={FullVoid}",
            eventId,
            posOrderNo,
            lineNo,
            voidQty,
            detail.VoidQty,
            isFullVoid);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary><c>Item.SoldOut</c>：沽清状态结果（POS → KDS；PRD 03 §2.18 / 设计 §6.2）。</summary>
    /// <remarks>
    /// 菜单动作不是订单动作（<c>PosOrderNo</c> 可缺省）；<c>Items[]</c> 批量，目标支持品项 / 品类
    /// （<c>DishItemId</c> / <c>ItemCode</c> / <c>DishTypeId</c> / <c>TypeCode</c>）。
    /// 对账矩阵（设计 docs/Design/sold-out-void.md §6.2）：
    /// <list type="bullet">
    /// <item><c>Active</c>：有 <c>Requested</c>（最早）→ 复用转 <c>Active</c>（<c>ApprovedAt=now</c>、<c>ApprovedBy</c> 只本次迁移写）；
    /// 仅 <c>Active</c> → 复用最早行刷新（不覆盖 <c>ApprovedBy/ApprovedAt</c>）；无未结束记录 → 同店同日有 <c>Ended</c> 且
    /// <c>ended.EndAt &gt; (item.StartAt ?? 信封 Timestamp)</c> → 迟到忽略 + <c>STALE_SOLDOUT_ACTIVE</c>，否则新建 <c>Active</c>。</item>
    /// <item><c>Rejected</c>：有 <c>Requested</c> → 复用转 <c>Rejected</c>；无 <c>Requested</c> 时 <c>Active</c> 不动；
    /// 同日已有 <c>Rejected</c> → <c>DUPLICATE_SOLDOUT_REJECTED</c>；同日 <c>Ended</c> 且 <c>ended.EndAt ≥ 信封 Timestamp</c> →
    /// <c>STALE_SOLDOUT_REJECTED</c>；其它 → 新建 <c>Rejected</c> 留痕行。</item>
    /// <item><c>Ended</c>：<c>cutoff = item.EndAt ?? 信封 Timestamp</c>；只收口 <c>StartAt ≤ cutoff</c> 的 <c>Requested/Active</c>
    /// （<c>EndAt=cutoff</c>、<c>EndReason=item.EndReason ?? InferEndReason</c>），新沽清不被迟到回传误关。</item>
    /// </list>
    /// <c>DishItem.IsSoldOut</c> 重算 = <c>SoldOutRules.ShouldFlipIsSoldOut(未删除未结束 SoldOutLog)</c>（D3：限量未耗尽不算已沽清）；
    /// 告警码只记 <c>EventLog.ErrorCode</c>（不进 HTTP <c>ErrorCode</c> 枚举）；提交后重载内存投影（作业屏行 <c>IsSoldOut</c> 立即可见）。
    /// </remarks>
    private async Task<ApiOutcome<PosEventResponse>> ProcessSoldOutAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetString()!;
        var sourceTimestamp = ParseTimestamp(root.GetProperty("Timestamp").GetString()!);
        var protocolVersion = root.GetProperty("ProtocolVersion").GetString()!;
        var payload = root.GetProperty("Payload");
        var payloadRaw = payload.GetRawText();

        var (existingLog, replay) = await BeginEventAsync(eventId, ActionItemSoldOut, cancellationToken).ConfigureAwait(false);
        if (replay is not null)
        {
            return replay;
        }

        var writtenAt = TruncateToSeconds(now);
        const string updatedBy = "PosEvent:Item.SoldOut";
        var remark = OptionalString(payload, "Remark");
        var requestedFromExplicit = OptionalString(payload, "RequestedFrom");
        var approvedBy = OptionalString(payload, "ApprovedBy");
        var posOrderNo = OptionalString(payload, "PosOrderNo") ?? string.Empty;

        int? payloadReasonCode = null;
        if (payload.TryGetProperty("ReasonCode", out var reasonElement))
        {
            var rawReason = reasonElement.GetInt32();
            if (rawReason is 0 or 10 or 20 or 30 or 40 or 50 or 99)
            {
                payloadReasonCode = rawReason;
            }
            else
            {
                payloadReasonCode = 99;
                logger.LogWarning(
                    "{WarningCode}：reasonCode={ReasonCode}",
                    WarningUnknownSoldOutReason,
                    rawReason);
            }
        }

        // 一次取全量（铁律 7：循环体内不发 SQL）：品项（可写）+ 品类（只读）+ 门店配置（营业日 / 主语言）。
        var dishes = await db.DishItems
            .Where(item => !item.IsDeleted && item.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var dishTypes = await db.DishTypes
            .AsNoTracking()
            .Where(item => !item.IsDeleted && item.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var businessDayStartHour = storeConfig?.BusinessDayStartHour ?? 6;
        var mainLang = storeConfig?.MainLang ?? snapshot.Store.MainLang;
        var businessDate = BusinessDateOf(writtenAt, businessDayStartHour);

        var dishById = new Dictionary<Guid, DishItem>(dishes.Count);
        var dishByCode = new Dictionary<string, DishItem>(StringComparer.Ordinal);
        foreach (var dish in dishes)
        {
            dishById[dish.Uid] = dish;
            if (!string.IsNullOrWhiteSpace(dish.ItemCode))
            {
                dishByCode.TryAdd(dish.ItemCode, dish);
            }
        }

        var typeIdByCode = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var type in dishTypes)
        {
            if (!string.IsNullOrWhiteSpace(type.TypeCode))
            {
                typeIdByCode.TryAdd(type.TypeCode, type.Uid);
            }
        }

        // ① 先整体解析 + 校验（任何一项非法整单拒收，不产生部分落库）
        var steps = new List<SoldOutStep>();
        var itemsElement = payload.GetProperty("Items");
        foreach (var item in itemsElement.EnumerateArray())
        {
            var status = item.GetProperty("Status").GetString()!;
            if (status is not ("Active" or "Rejected" or "Ended"))
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "UnsupportedStatus:" + status));
            }

            var soldOutType = OptionalString(item, "SoldOutType") ?? "UntilManual";
            if (soldOutType is not ("UntilManual" or "UntilTime" or "LimitedQty"))
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "SoldOutType:" + soldOutType));
            }

            var endReason = OptionalString(item, "EndReason");
            if (endReason is not null && endReason is not ("Manual" or "AutoTime" or "LimitReached" or "CrossDay"))
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "EndReason:" + endReason));
            }

            var limitQty = item.TryGetProperty("LimitQty", out var limitElement) ? limitElement.GetDecimal() : (decimal?)null;
            var soldQty = item.TryGetProperty("SoldQty", out var soldElement) ? soldElement.GetDecimal() : (decimal?)null;
            var startAt = item.TryGetProperty("StartAt", out var startElement)
                ? TruncateToSeconds(ParseTimestamp(startElement.GetString()!))
                : (DateTimeOffset?)null;
            var endAt = item.TryGetProperty("EndAt", out var endElement)
                ? TruncateToSeconds(ParseTimestamp(endElement.GetString()!))
                : (DateTimeOffset?)null;

            var target = item.GetProperty("Target");
            var resolved = new List<DishItem>();
            if (target.TryGetProperty("DishItemId", out var dishIdElement))
            {
                var targetDishId = dishIdElement.GetGuid();
                if (!dishById.TryGetValue(targetDishId, out var byId))
                {
                    return ApiOutcome<PosEventResponse>.Fail(
                        ApiError.From(ErrorCode.ValidationFailed, "TargetNotFound:DishItemId=" + targetDishId));
                }

                resolved.Add(byId);
            }
            else if (target.TryGetProperty("ItemCode", out var codeElement) && codeElement.GetString() is { Length: > 0 } itemCode)
            {
                if (!dishByCode.TryGetValue(itemCode, out var byCode))
                {
                    return ApiOutcome<PosEventResponse>.Fail(
                        ApiError.From(ErrorCode.ValidationFailed, "TargetNotFound:ItemCode=" + itemCode));
                }

                resolved.Add(byCode);
            }
            else if (target.TryGetProperty("DishTypeId", out var typeIdElement))
            {
                var targetTypeId = typeIdElement.GetGuid();
                resolved.AddRange(dishes.Where(dish => dish.DishTypeId == targetTypeId));
                if (resolved.Count == 0)
                {
                    return ApiOutcome<PosEventResponse>.Fail(
                        ApiError.From(ErrorCode.ValidationFailed, "TargetNotFound:DishTypeId=" + targetTypeId));
                }
            }
            else if (target.TryGetProperty("TypeCode", out var typeCodeElement) && typeCodeElement.GetString() is { Length: > 0 } typeCode)
            {
                if (!typeIdByCode.TryGetValue(typeCode, out var typeId))
                {
                    return ApiOutcome<PosEventResponse>.Fail(
                        ApiError.From(ErrorCode.ValidationFailed, "TargetNotFound:TypeCode=" + typeCode));
                }

                resolved.AddRange(dishes.Where(dish => dish.DishTypeId == typeId));
                if (resolved.Count == 0)
                {
                    return ApiOutcome<PosEventResponse>.Fail(
                        ApiError.From(ErrorCode.ValidationFailed, "TargetNotFound:TypeCode=" + typeCode));
                }
            }
            else
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "Target:empty"));
            }

            foreach (var dish in resolved.DistinctBy(dish => dish.Uid))
            {
                steps.Add(new SoldOutStep(dish, status, soldOutType, limitQty, soldQty, startAt, endAt, endReason));
            }
        }

        // ② 一次取该批品项的全部未结束沽清记录（Requested / Active）+ 同店同日已结束记录（Ended / Rejected），
        //    循环内纯内存维护（铁律 7：循环体内不发 SQL）。已结束记录供迟到/重复判定（设计 §6.2 A/B）。
        var affectedDishIds = steps.Select(step => step.Dish.Uid).Distinct().ToList();
        var openLogs = await db.SoldOutLogs
            .Where(log => !log.IsDeleted
                && log.StoreId == storeId
                && affectedDishIds.Contains(log.DishItemId)
                && (log.Status == "Requested" || log.Status == "Active"))
            .OrderBy(log => log.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var dayClosedLogs = await db.SoldOutLogs
            .Where(log => !log.IsDeleted
                && log.StoreId == storeId
                && affectedDishIds.Contains(log.DishItemId)
                && log.BusinessDate == businessDate
                && (log.Status == "Ended" || log.Status == "Rejected"))
            .OrderBy(log => log.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var openByDishId = new Dictionary<Guid, List<SoldOutLog>>();
        foreach (var log in openLogs)
        {
            if (!openByDishId.TryGetValue(log.DishItemId, out var list))
            {
                list = [];
                openByDishId[log.DishItemId] = list;
            }

            list.Add(log);
        }

        var affectedIds = new List<Guid>();
        var changedDishIds = new HashSet<Guid>();
        var warningCode = (string?)null;
        var warningMessage = (string?)null;
        foreach (var step in steps)
        {
            var dish = step.Dish;
            if (!affectedIds.Contains(dish.Uid))
            {
                affectedIds.Add(dish.Uid);
            }

            if (!openByDishId.TryGetValue(dish.Uid, out var open))
            {
                open = [];
                openByDishId[dish.Uid] = open;
            }

            switch (step.Status)
            {
                case "Active":
                {
                    // 匹配顺序（设计 §6.2 A）：Requested（最早）→ 仅 Active（最早，刷新）→ 无未结束记录时迟到判定 / 新建。
                    var requestedLog = open.FirstOrDefault(item => item.Status == "Requested");
                    var activeLog = requestedLog is null ? open.FirstOrDefault(item => item.Status == "Active") : null;
                    var log = requestedLog ?? activeLog;
                    if (log is not null)
                    {
                        var isTransition = requestedLog is not null;
                        log.Status = "Active";
                        log.SoldOutType = step.SoldOutType;
                        if (step.LimitQty is not null)
                        {
                            log.LimitQty = step.LimitQty;
                        }

                        if (step.SoldQty is not null)
                        {
                            log.SoldQty = step.SoldQty.Value;
                        }

                        if (step.StartAt is not null)
                        {
                            log.StartAt = step.StartAt.Value;
                        }

                        if (step.EndAt is not null)
                        {
                            log.EndAt = step.EndAt;
                        }

                        if (step.EndReason is not null)
                        {
                            log.EndReason = step.EndReason;
                        }

                        if (payloadReasonCode is not null)
                        {
                            log.ReasonCode = payloadReasonCode.Value;
                        }

                        if (remark is not null)
                        {
                            log.Remark = remark;
                        }

                        if (isTransition)
                        {
                            // ApprovedBy / ApprovedAt 只在 Requested → Active 这次迁移写；Active 刷新不覆盖（B37）。
                            if (requestedFromExplicit is not null)
                            {
                                log.RequestedFrom = requestedFromExplicit;
                            }

                            if (approvedBy is not null)
                            {
                                log.ApprovedBy = approvedBy;
                            }

                            log.ApprovedAt = writtenAt;
                        }

                        log.UpdatedAt = writtenAt;
                        break;
                    }

                    // 无未结束记录 → 迟到判定：同品项同店同日有 Ended 且 ended.EndAt > (item.StartAt ?? 信封 Timestamp)
                    // → 忽略（不建行、不翻 IsSoldOut）+ STALE_SOLDOUT_ACTIVE 告警（B30）。
                    var activeStartBoundary = step.StartAt ?? sourceTimestamp;
                    var staleActive = dayClosedLogs.Any(item => item.DishItemId == dish.Uid
                        && item.Status == "Ended"
                        && item.EndAt is { } endedAt
                        && endedAt > activeStartBoundary);
                    if (staleActive)
                    {
                        if (warningCode is null)
                        {
                            warningCode = PosReceipts.AlertStaleSoldOutActive;
                            warningMessage = $"StaleSoldOutActive:{dish.Uid:N}";
                        }

                        logger.LogWarning(
                            "{WarningCode}：dishItemId={DishItemId} startAt={StartAt} timestamp={Timestamp}（忽略迟到 Active 回传）",
                            PosReceipts.AlertStaleSoldOutActive,
                            dish.Uid,
                            activeStartBoundary,
                            sourceTimestamp);
                        break;
                    }

                    var createdLog = new SoldOutLog
                    {
                        Uid = Guid.NewGuid(),
                        StoreId = storeId,
                        DishItemId = dish.Uid,
                        DishTypeId = dish.DishTypeId,
                        DishNameSnapshot = ResolveDishNameSnapshot(dish.ItemName, mainLang),
                        SoldOutType = step.SoldOutType,
                        LimitQty = step.LimitQty,
                        SoldQty = step.SoldQty ?? 0m,
                        ReasonCode = payloadReasonCode ?? 0,
                        Remark = remark,
                        StartAt = step.StartAt ?? writtenAt,
                        EndAt = step.EndAt,
                        EndReason = step.EndReason,
                        Status = "Active",
                        RequestedBy = null,
                        RequestedFrom = requestedFromExplicit ?? "Pos",
                        ApprovedBy = approvedBy,
                        ApprovedAt = writtenAt,
                        BusinessDate = businessDate,
                        CreatedAt = writtenAt,
                        UpdatedAt = writtenAt,
                        IsDeleted = false,
                    };
                    db.SoldOutLogs.Add(createdLog);
                    open.Add(createdLog);
                    break;
                }

                case "Rejected":
                {
                    var requestedLog = open.FirstOrDefault(item => item.Status == "Requested");
                    if (requestedLog is not null)
                    {
                        requestedLog.Status = "Rejected";
                        requestedLog.EndAt = step.EndAt ?? writtenAt;
                        if (step.EndReason is not null)
                        {
                            requestedLog.EndReason = step.EndReason;
                        }

                        if (payloadReasonCode is not null)
                        {
                            requestedLog.ReasonCode = payloadReasonCode.Value;
                        }

                        if (remark is not null)
                        {
                            requestedLog.Remark = remark;
                        }

                        if (requestedFromExplicit is not null)
                        {
                            requestedLog.RequestedFrom = requestedFromExplicit;
                        }

                        requestedLog.UpdatedAt = writtenAt;
                        open.Remove(requestedLog);
                        break;
                    }

                    // 无 Requested：Active 行不动（否决只对申请有效，B35）→ 同日已有 Rejected（重复，B36）→
                    // 同日 Ended 且 ended.EndAt ≥ 信封 Timestamp（迟到）→ 其它新建 Rejected 留痕行。
                    var sameDishClosed = dayClosedLogs.Where(item => item.DishItemId == dish.Uid).ToList();
                    if (sameDishClosed.Any(item => item.Status == "Rejected"))
                    {
                        if (warningCode is null)
                        {
                            warningCode = PosReceipts.AlertDuplicateSoldOutRejected;
                            warningMessage = $"DuplicateSoldOutRejected:{dish.Uid:N}";
                        }

                        logger.LogWarning(
                            "{WarningCode}：dishItemId={DishItemId} timestamp={Timestamp}（忽略重复 Rejected 回传）",
                            PosReceipts.AlertDuplicateSoldOutRejected,
                            dish.Uid,
                            sourceTimestamp);
                        break;
                    }

                    var staleRejected = sameDishClosed.Any(item => item.Status == "Ended"
                        && item.EndAt is { } endedAt
                        && endedAt >= sourceTimestamp);
                    if (staleRejected)
                    {
                        if (warningCode is null)
                        {
                            warningCode = PosReceipts.AlertStaleSoldOutRejected;
                            warningMessage = $"StaleSoldOutRejected:{dish.Uid:N}";
                        }

                        logger.LogWarning(
                            "{WarningCode}：dishItemId={DishItemId} timestamp={Timestamp}（忽略迟到 Rejected 回传）",
                            PosReceipts.AlertStaleSoldOutRejected,
                            dish.Uid,
                            sourceTimestamp);
                        break;
                    }

                    var rejectedLog = new SoldOutLog
                    {
                        Uid = Guid.NewGuid(),
                        StoreId = storeId,
                        DishItemId = dish.Uid,
                        DishTypeId = dish.DishTypeId,
                        DishNameSnapshot = ResolveDishNameSnapshot(dish.ItemName, mainLang),
                        SoldOutType = step.SoldOutType,
                        LimitQty = step.LimitQty,
                        SoldQty = step.SoldQty ?? 0m,
                        ReasonCode = payloadReasonCode ?? 0,
                        Remark = remark,
                        StartAt = step.StartAt ?? writtenAt,
                        EndAt = step.EndAt ?? writtenAt,
                        EndReason = step.EndReason,
                        Status = "Rejected",
                        RequestedBy = null,
                        RequestedFrom = requestedFromExplicit ?? "Pos",
                        ApprovedBy = null,
                        ApprovedAt = null,
                        BusinessDate = businessDate,
                        CreatedAt = writtenAt,
                        UpdatedAt = writtenAt,
                        IsDeleted = false,
                    };
                    db.SoldOutLogs.Add(rejectedLog);
                    dayClosedLogs.Add(rejectedLog);
                    break;
                }

                default:
                {
                    // Ended：cutoff = item.EndAt ?? 信封 Timestamp；只收口 StartAt ≤ cutoff 的未结束记录
                    // （迟到回传不误关新沽清，B32）；EndReason 缺省按该行限量是否耗尽推断（B34）。
                    var cutoff = step.EndAt ?? sourceTimestamp;
                    foreach (var log in open.ToList())
                    {
                        if (!SoldOutRules.ShouldCloseOnEnded(log.StartAt, cutoff))
                        {
                            continue;
                        }

                        log.Status = "Ended";
                        log.EndAt = TruncateToSeconds(cutoff);
                        log.EndReason = SoldOutRules.InferEndReason(
                            step.EndReason is not null,
                            step.EndReason,
                            log.SoldOutType,
                            log.LimitQty,
                            log.SoldQty);
                        if (payloadReasonCode is not null)
                        {
                            log.ReasonCode = payloadReasonCode.Value;
                        }

                        if (remark is not null)
                        {
                            log.Remark = remark;
                        }

                        log.UpdatedAt = writtenAt;
                        open.Remove(log);
                    }

                    break;
                }
            }

            // D3 / 不变量 1：IsSoldOut == ShouldFlipIsSoldOut(该品项未删除未结束 SoldOutLog)；
            // Requested 与限量未耗尽的 Active 均不使 IsSoldOut=true（B38）。
            var shouldBeSoldOut = SoldOutRules.ShouldFlipIsSoldOut(
                open.Select(item => (item.Status, item.SoldOutType, item.LimitQty, item.SoldQty)));
            if (dish.IsSoldOut != shouldBeSoldOut)
            {
                dish.IsSoldOut = shouldBeSoldOut;
                dish.UpdatedAt = writtenAt;
                dish.UpdatedBy = updatedBy;
                changedDishIds.Add(dish.Uid);
            }
        }

        var response = new PosEventResponse(
            ErrorCode.Ok.ToWireName(),
            eventId,
            eventType,
            Guid.Empty,
            posOrderNo,
            affectedIds,
            affectedIds.Count,
            writtenAt);

        var writeOutcome = await FinalizeSyncAsync(
                existingLog,
                eventId,
                eventType,
                ActionItemSoldOut,
                posSource,
                payloadRaw,
                protocolVersion,
                storeId,
                sourceTimestamp,
                now,
                response,
                cancellationToken,
                warningCode,
                warningMessage)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        logger.LogInformation(
            "Item.SoldOut 已受理：eventId={EventId} items={Count} changedDishes={Changed}",
            eventId,
            affectedIds.Count,
            changedDishIds.Count);
        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    /// <summary>
    /// 限量扣减挂点（设计 <c>docs/Design/sold-out-void.md</c> §8.2）：按 <c>DishItemId</c> 汇总本次 <c>Qty</c>（含赠菜）
    /// → 一次查 Active 限量记录（铁律 7：循环内 0 SQL）→ 内存累加 <c>SoldQty</c> → 跨线品项翻
    /// <c>DishItem.IsSoldOut=true</c>（<c>UpdatedBy="PosEvent:LimitReached"</c>）并按需入队
    /// <c>Item.SoldOutRequest(Mode=Notify)</c>（同事务）。任何异常只记 Warning，不影响订单落库。
    /// </summary>
    /// <param name="storeId">门店编号。</param>
    /// <param name="lines">本次新增明细（<c>DishItemId</c>, <c>Qty</c>）。</param>
    /// <param name="storeConfig">门店配置（取 <c>SoldOutMode</c>）。</param>
    /// <param name="writtenAt">写入时刻（秒级截断）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本次「跨线」的 <c>DishItemId</c>（无跨线为空）。</returns>
    private async Task<List<Guid>> TryApplyLimitedQtyDeductionAsync(
        string storeId,
        IReadOnlyList<(Guid DishItemId, decimal Qty)> lines,
        StoreConfig? storeConfig,
        DateTimeOffset writtenAt,
        CancellationToken cancellationToken)
    {
        // 汇总：含赠菜（GiftQty 已计入 Qty）；退菜/报损不回补（D4）。
        var qtyByDish = new Dictionary<Guid, decimal>();
        foreach (var (dishItemId, qty) in lines)
        {
            if (dishItemId == Guid.Empty || qty <= 0m)
            {
                continue;
            }

            qtyByDish[dishItemId] = qtyByDish.TryGetValue(dishItemId, out var existing)
                ? existing + qty
                : qty;
        }

        if (qtyByDish.Count == 0)
        {
            return [];
        }

        try
        {
            var dishIds = qtyByDish.Keys.ToList();

            // 步骤 2：一次查询 Active 限量记录（铁律 7：循环内 0 SQL），按 Uid 稳定排序。
            var logs = await db.SoldOutLogs
                .Where(log => log.StoreId == storeId
                    && !log.IsDeleted
                    && log.Status == SoldOutRules.StatusActive
                    && log.SoldOutType == SoldOutRules.TypeLimitedQty
                    && dishIds.Contains(log.DishItemId))
                .OrderBy(log => log.Uid)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            if (logs.Count == 0)
            {
                return [];
            }

            // 步骤 3：内存累加 SoldQty；记录「本次跨线」品项（before < LimitQty && after >= LimitQty）。
            var pendingUpdates = new List<(SoldOutLog Log, decimal NewSoldQty)>(logs.Count);
            var crossingLogByDish = new Dictionary<Guid, SoldOutLog>();
            foreach (var log in logs)
            {
                var qty = qtyByDish[log.DishItemId];
                var before = log.SoldQty;
                var after = before + qty;
                pendingUpdates.Add((log, after));
                if (log.LimitQty is { } limit
                    && before < limit
                    && after >= limit
                    && !crossingLogByDish.ContainsKey(log.DishItemId))
                {
                    crossingLogByDish[log.DishItemId] = log;
                }
            }

            List<DishItem> crossingDishes = [];
            OutboxMessage? receipt = null;
            if (crossingLogByDish.Count > 0)
            {
                // 步骤 4：一次取跨线品项（tracked，不逐个查库）。
                var crossingDishIds = crossingLogByDish.Keys.ToList();
                crossingDishes = await db.DishItems
                    .Where(dish => !dish.IsDeleted && crossingDishIds.Contains(dish.Uid))
                    .OrderBy(dish => dish.Uid)
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

                // 步骤 5：SupportsSoldOut=true 且 SoldOutMode != "PosOnly" → 入队 1 条 Item.SoldOutRequest(Mode=Notify)。
                var soldOutMode = string.IsNullOrWhiteSpace(storeConfig?.SoldOutMode)
                    ? SoldOutModeDefault
                    : storeConfig.SoldOutMode.Trim();
                if (crossingDishes.Count > 0
                    && posCapabilities.Value.SupportsSoldOut
                    && !string.Equals(soldOutMode, SoldOutModePosOnly, StringComparison.OrdinalIgnoreCase))
                {
                    var receiptItems = new List<SoldOutRequestItem>(crossingDishes.Count);
                    foreach (var dish in crossingDishes)
                    {
                        var log = crossingLogByDish[dish.Uid];
                        receiptItems.Add(new SoldOutRequestItem(
                            DishItemId: dish.Uid,
                            ItemCode: string.IsNullOrWhiteSpace(dish.ItemCode) ? null : dish.ItemCode,
                            SoldOutType: SoldOutRules.TypeLimitedQty,
                            LimitQty: log.LimitQty));
                    }

                    var firstLog = crossingLogByDish[crossingDishes[0].Uid];
                    receipt = PosReceipts.ItemSoldOutRequest(
                        storeId,
                        PosReceipts.SoldOutModeNotify,
                        receiptItems,
                        posOrderNo: null,
                        reasonCode: firstLog.ReasonCode,
                        remark: null,
                        requestedBy: null,
                        requestedAt: writtenAt,
                        operationUid: Guid.NewGuid(),
                        createdAt: writtenAt);
                }
            }

            // 到这里所有可能抛异常的步骤已完成 → 落变更（纯赋值，随订单同一事务提交）。
            foreach (var (log, newSoldQty) in pendingUpdates)
            {
                log.SoldQty = newSoldQty;
                log.UpdatedAt = writtenAt;
            }

            foreach (var dish in crossingDishes)
            {
                dish.IsSoldOut = true;
                dish.UpdatedAt = writtenAt;
                dish.UpdatedBy = UpdatedByLimitReached;
            }

            if (receipt is not null)
            {
                db.OutboxMessages.Add(receipt);
            }

            return crossingDishes.Select(dish => dish.Uid).ToList();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(
                exception,
                "限量扣减失败（已忽略，不影响订单落库）：storeId={StoreId} dishes={Dishes}",
                storeId,
                qtyByDish.Count);
            return [];
        }
    }

    /// <summary>跨线沽清后重载内存投影（作业屏行 <c>IsSoldOut</c> 立即生效）；失败只记 Warning。</summary>
    private async Task TryReloadProjectionAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            var data = await SnapshotLoader.LoadAsync(db, now, cancellationToken).ConfigureAwait(false);
            snapshot.Load(data);
            journal.Reset(snapshot.Revision);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "沽清后重载投影失败（不影响订单落库）");
        }
    }

    /// <summary>品项名快照（LocalizedText JSON → 主语言单串；非法 / 空回退原文，截断至 200，不抛异常）。</summary>
    private static string? ResolveDishNameSnapshot(string? itemName, string mainLang)
    {
        if (string.IsNullOrWhiteSpace(itemName))
        {
            return itemName;
        }

        var name = itemName;
        try
        {
            using var document = JsonDocument.Parse(itemName);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && ResolveLocalized(document.RootElement, mainLang) is { Length: > 0 } localized)
            {
                name = localized;
            }
        }
        catch (JsonException)
        {
            // 非 JSON（历史纯文本品名）：原样截断
        }

        return name.Length <= 200 ? name : name[..200];
    }

    /// <summary>基础资料同步事件的统一收尾：同事务写 <c>EventLog</c> + <c>OperationLog</c> → 重载内存投影 → 重置增量基线。</summary>
    /// <param name="warningCode">非拒收告警码（只记 <c>EventLog.ErrorCode</c>，如 <c>STALE_SOLDOUT_ACTIVE</c>；缺省 null = 无告警）。</param>
    /// <param name="warningMessage">告警说明（写 <c>EventLog.ErrorMessage</c>）。</param>
    private async Task<ApiOutcome<PosEventResponse>?> FinalizeSyncAsync(
        EventLog? existingLog,
        Guid eventId,
        string eventType,
        string action,
        string posSource,
        string payloadRaw,
        string protocolVersion,
        string storeId,
        DateTimeOffset sourceTimestamp,
        DateTimeOffset now,
        PosEventResponse response,
        CancellationToken cancellationToken,
        string? warningCode = null,
        string? warningMessage = null)
    {
        var writtenAt = response.ProcessedAt;
        var eventLog = NewEventLog(
            existingLog,
            eventId,
            eventType,
            posSource,
            payloadRaw,
            protocolVersion,
            storeId,
            sourceTimestamp,
            writtenAt);
        eventLog.ErrorCode = warningCode;
        eventLog.ErrorMessage = warningMessage;
        var operationLog = new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = null,
            Action = action,
            OrderId = null,
            DetailId = null,
            IsUndoable = false,
            ClientEventId = eventId,
            AfterState = JsonSerializer.Serialize(response),
            Result = ResultSuccess,
            Remark = eventType,
            BusinessDate = null,
            OccurredAt = TruncateToSeconds(sourceTimestamp),
            CreatedAt = writtenAt,
        };

        var writeOutcome = await CommitWriteAsync(
                existingLog,
                eventLog,
                operationLog,
                response,
                action,
                eventType,
                string.Empty,
                cancellationToken)
            .ConfigureAwait(false);
        if (writeOutcome is not null)
        {
            return writeOutcome;
        }

        // 同步后整体重载投影（品项 / 档口 / 桌台 / 屏配置 / 行），并重置 Revision 环缓冲基线
        // —— 早于此刻的 sinceRevision 一律全量，屏端 / 管理端立即看到新资料。
        var data = await SnapshotLoader.LoadAsync(db, now, cancellationToken).ConfigureAwait(false);
        snapshot.Load(data);
        journal.Reset(snapshot.Revision);
        return null;
    }

    /// <summary>解析 <c>StoreConfig.PosRoleMapJson</c>（POS 角色 → KDS 角色）；非法 / 空 JSON 视为无映射。</summary>
    private static Dictionary<string, string> ParsePosRoleMap(string? json)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return map;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return map;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() is { Length: > 0 } value)
                {
                    map[property.Name] = value;
                }
            }
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        return map;
    }

    /// <summary>POS 角色 → KDS（AccountType, Role）；未映射 / 未知角色返回 <see langword="false"/>（不同步该人）。</summary>
    private static bool TryMapPosRole(
        IReadOnlyDictionary<string, string> roleMap,
        string posRole,
        out string accountType,
        out string? role)
    {
        accountType = "Operator";
        role = null;
        if (!roleMap.TryGetValue(posRole, out var mapped) || string.IsNullOrWhiteSpace(mapped))
        {
            return false;
        }

        if (string.Equals(mapped, "Owner", StringComparison.OrdinalIgnoreCase))
        {
            accountType = "Admin";
            role = "Owner";
            return true;
        }

        if (string.Equals(mapped, "Manager", StringComparison.OrdinalIgnoreCase))
        {
            accountType = "Admin";
            role = "Manager";
            return true;
        }

        if (string.Equals(mapped, "Viewer", StringComparison.OrdinalIgnoreCase))
        {
            accountType = "Admin";
            role = "Viewer";
            return true;
        }

        if (string.Equals(mapped, "Operator", StringComparison.OrdinalIgnoreCase))
        {
            accountType = "Operator";
            role = null;
            return true;
        }

        return false;
    }

    /// <summary>派生拆单新单号：<c>{源 PosOrderNo}-S{n}</c>（n 从 1 起取同店已存在最大序号 + 1，含归档/软删行避开唯一索引）。</summary>
    private async Task<string> NextSplitPosOrderNoAsync(string storeId, string posOrderNo, CancellationToken cancellationToken)
    {
        const int maxPosOrderNoLength = 64;
        const string suffix = "-S";
        var baseNo = posOrderNo.Length > maxPosOrderNoLength - suffix.Length - 4
            ? posOrderNo[..(maxPosOrderNoLength - suffix.Length - 4)]
            : posOrderNo;
        var prefix = baseNo + suffix;

        var candidates = await db.OrderHeaders
            .AsNoTracking()
            .Where(order => order.StoreId == storeId && order.PosOrderNo.StartsWith(prefix))
            .Select(order => order.PosOrderNo)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var maxSeq = 0;
        foreach (var candidate in candidates)
        {
            if (candidate.Length > prefix.Length
                && candidate.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(candidate.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
                && seq > maxSeq)
            {
                maxSeq = seq;
            }
        }

        return prefix + (maxSeq + 1).ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>按单号一次取全量明细 + 桌台关联 + 品项字典（铁律 7：循环体内不发 SQL）。</summary>
    private async Task<(List<OrderDetail> Details, Dictionary<Guid, OrderTableRel> Relations, Dictionary<Guid, DishItem> Dishes)>
        LoadOrderDetailsAsync(OrderHeader header, CancellationToken cancellationToken)
    {
        var details = await db.OrderDetails
            .Where(detail => detail.OrderId == header.OrderId && !detail.IsDeleted)
            .OrderBy(detail => detail.LineNo)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var relations = await db.OrderTableRels
            .AsNoTracking()
            .Where(relation => relation.OrderId == header.OrderId && !relation.IsDeleted)
            .OrderBy(relation => relation.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var relationByTableId = new Dictionary<Guid, OrderTableRel>(relations.Count);
        foreach (var relation in relations)
        {
            relationByTableId[relation.TableId] = relation;
        }

        var dishIds = details
            .Where(detail => detail.DishItemId is not null)
            .Select(detail => detail.DishItemId!.Value)
            .Distinct()
            .ToList();
        var dishItems = dishIds.Count == 0
            ? []
            : await db.DishItems.AsNoTracking().Where(item => dishIds.Contains(item.Uid)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var dishById = new Dictionary<Guid, DishItem>(dishItems.Count);
        foreach (var dishItem in dishItems)
        {
            dishById[dishItem.Uid] = dishItem;
        }

        return (details, relationByTableId, dishById);
    }

    private void RecordLineProjection(
        OrderHeader header,
        OrderDetail detail,
        DishItem? dish,
        OrderTableRel? relation,
        LineState? before,
        string action,
        DateTimeOffset writtenAt,
        DateTimeOffset now,
        IReadOnlyList<StationRule> stationRules)
    {
        var lineState = BuildLineState(
            detail,
            dish,
            relation,
            header.OrderType,
            header.OrderCreateTime,
            snapshot.Store,
            stationRules,
            now,
            header.NoticeName);
        journal.Record(before, lineState, action, writtenAt, snapshot.UpdateLine);
    }

    private static int? ComputeProducedSeconds(
        OrderDetail detail,
        DateTimeOffset producedAt,
        DateTimeOffset orderCreateTime)
    {
        var start = detail.LastFireAt ?? orderCreateTime;
        var seconds = (producedAt - start).TotalSeconds;
        return (int)Math.Max(0, Math.Round(seconds, MidpointRounding.AwayFromZero));
    }

    /// <summary>
    /// 入站事件处理失败回执（<c>Error</c>，OBS-2）：校验失败 / 业务拒绝时回执 POS（PRD 08 §10.4）。
    /// <c>DUPLICATE_EVENT</c> 是幂等命中不是失败，不回执；失败回执与业务失败互不影响（回执入队失败只告警）。
    /// </summary>
    private async Task TryEnqueueErrorReceiptAsync(
        string requestBody,
        ApiError error,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (string.Equals(error.ErrorCode, ErrorCode.DuplicateEvent.ToWireName(), StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            Guid? eventId = null;
            if (!string.IsNullOrWhiteSpace(requestBody))
            {
                try
                {
                    using var document = JsonDocument.Parse(requestBody);
                    eventId = TryReadEnvelopeGuid(document.RootElement, "EventId");
                }
                catch (JsonException)
                {
                    // 报文本身不可解析：EventId 缺省，仍按门店配置回执 Error
                }
            }

            // 失败路径可能留下未提交的被跟踪改动：先清跟踪器，保证只落 Error 回执一行（不落半截业务写）。
            db.ChangeTracker.Clear();

            // 回执 StoreId 一律写本店 StoreConfig.StoreId（不取信封值，避免串店）
            var storeId = snapshot.Store.StoreId;
            if (string.IsNullOrEmpty(storeId))
            {
                storeId = await db.StoreConfigs
                    .OrderBy(config => config.Uid)
                    .Select(config => config.StoreId)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(storeId))
            {
                logger.LogWarning("Error 回执跳过：库内没有门店配置（errorCode={ErrorCode}）", error.ErrorCode);
                return;
            }

            var writtenAt = TruncateToSeconds(now);
            var errorMessage = string.IsNullOrWhiteSpace(error.Reason)
                ? error.ErrorMessage
                : $"{error.ErrorMessage}: {error.Reason}";
            if (errorMessage.Length > PosReceipts.ErrorMessageMaxLength)
            {
                errorMessage = errorMessage[..PosReceipts.ErrorMessageMaxLength];
            }

            var receipt = PosReceipts.Error(
                storeId,
                eventId,
                MapOutboundErrorCode(error.ErrorCode),
                errorMessage,
                traceId: null,
                Guid.NewGuid(),
                writtenAt);
            db.OutboxMessages.Add(receipt);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "入站事件失败已入队 Error 回执：eventId={EventId} errorCode={ErrorCode} outboxUid={OutboxUid}",
                eventId,
                error.ErrorCode,
                receipt.Uid);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "入站事件失败回执入队失败（不掩盖原失败结果）");
        }
    }

    /// <summary>读取信封里的 Guid 字段（只用于 <c>EventId</c>；<c>StoreId</c> 已是 string，不走本方法）。</summary>
    private static Guid? TryReadEnvelopeGuid(JsonElement root, string propertyName)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(propertyName, out var element)
            && element.ValueKind == JsonValueKind.String
            && Guid.TryParse(element.GetString(), out var value)
            ? value
            : null;

    /// <summary>内部业务错误码 → 出站 <c>Error</c> 的线上码闭集（<c>common.schema.json#/$defs/ErrorCode</c>）。</summary>
    private static string MapOutboundErrorCode(string wireCode) => wireCode switch
    {
        "ORDER_NOT_FOUND" => "ORDER_NOT_FOUND",
        "DETAIL_NOT_FOUND" => "DETAIL_NOT_FOUND",
        "DETAIL_CLOSED" => "DETAIL_CLOSED",
        "DETAIL_CANCELLED" => "DETAIL_CANCELLED",
        "CANCEL_EXCEEDS_REMAINING" => "CANCEL_EXCEEDS_REMAINING",
        "VOID_EXCEEDS_COMPLETED" => "VOID_EXCEEDS_COMPLETED",
        "VERSION_CONFLICT" => "VERSION_CONFLICT",
        "INTERNAL_ERROR" => "INTERNAL_ERROR",
        _ => "VALIDATION_FAILED",
    };

    /// <summary>幂等检查：同 <c>EventId</c> 已处理 → 返回首次结果（仅 <c>Processed</c> 才算；失败事件允许重投）。</summary>
    private async Task<(EventLog? ExistingLog, ApiOutcome<PosEventResponse>? Replay)> BeginEventAsync(
        Guid eventId,
        string action,
        CancellationToken cancellationToken)
    {
        var existingLog = await db.EventLogs
            .FirstOrDefaultAsync(log => log.EventId == eventId, cancellationToken)
            .ConfigureAwait(false);

        if (existingLog is null
            || string.Equals(existingLog.ProcessStatus, ProcessStatusFailed, StringComparison.OrdinalIgnoreCase))
        {
            return (existingLog, null);
        }

        var first = await ReadFirstResultAsync(eventId, action, cancellationToken).ConfigureAwait(false);
        if (first is not null)
        {
            return (existingLog, ApiOutcome<PosEventResponse>.Ok(first));
        }

        return (existingLog, ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.DuplicateEvent, "FirstResultMissing")));
    }

    private async Task<OrderHeader?> FindActiveOrderAsync(string posOrderNo, CancellationToken cancellationToken)
        // SQLite provider 不支持 DateTimeOffset 的 ORDER BY（见 journal 坑），排序键只用 Guid / int。
        => await db.OrderHeaders
            .Where(order => !order.IsDeleted
                && order.PosOrderNo == posOrderNo
                && order.OrderStatus != OrderStatus.Archived)
            .OrderBy(order => order.OrderId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    private Task<DishItem?> FindDishAsync(Guid? dishItemId, CancellationToken cancellationToken)
        => dishItemId is { } id
            ? db.DishItems.AsNoTracking().FirstOrDefaultAsync(item => item.Uid == id, cancellationToken)
            : Task.FromResult<DishItem?>(null);

    private static EventLog NewEventLog(
        EventLog? existingLog,
        Guid eventId,
        string eventType,
        string posSource,
        string payloadRaw,
        string protocolVersion,
        string storeId,
        DateTimeOffset sourceTimestamp,
        DateTimeOffset writtenAt)
    {
        var eventLog = existingLog ?? new EventLog
        {
            Uid = Guid.NewGuid(),
            EventId = eventId,
            CreatedAt = writtenAt,
        };
        eventLog.StoreId = storeId;
        eventLog.EventType = eventType;
        eventLog.PosSource = posSource;
        eventLog.Payload = payloadRaw;
        eventLog.ProtocolVersion = protocolVersion;
        eventLog.SourceTimestamp = sourceTimestamp;
        eventLog.ProcessStatus = ProcessStatusProcessed;
        eventLog.ErrorCode = null;
        eventLog.ErrorMessage = null;
        eventLog.ReceivedAt = writtenAt;
        eventLog.ProcessedAt = writtenAt;
        return eventLog;
    }

    /// <summary>同事务提交 <c>EventLog</c> + 业务实体 + <c>OperationLog</c>；并发重复投递走幂等返回首次结果。</summary>
    private async Task<ApiOutcome<PosEventResponse>?> CommitWriteAsync(
        EventLog? existingLog,
        EventLog eventLog,
        OperationLog operationLog,
        PosEventResponse response,
        string action,
        string logLabel,
        string posOrderNo,
        CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (existingLog is null)
            {
                db.EventLogs.Add(eventLog);
            }

            db.OperationLogs.Add(operationLog);

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return null;
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return ApiOutcome<PosEventResponse>.Fail(ApiError.From(ErrorCode.VersionConflict, "DetailVersionChanged"));
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            db.ChangeTracker.Clear();

            // 并发重复投递：唯一索引兜底，后到者改走幂等返回首次结果。
            var winner = await db.EventLogs
                .AsNoTracking()
                .FirstOrDefaultAsync(log => log.EventId == eventLog.EventId, cancellationToken)
                .ConfigureAwait(false);
            if (winner is not null
                && !string.Equals(winner.ProcessStatus, ProcessStatusFailed, StringComparison.OrdinalIgnoreCase))
            {
                var first = await ReadFirstResultAsync(eventLog.EventId, action, cancellationToken).ConfigureAwait(false);
                if (first is not null)
                {
                    return ApiOutcome<PosEventResponse>.Ok(first);
                }
            }

            logger.LogError(
                exception,
                "{EventType} 落库失败：eventId={EventId} posOrderNo={PosOrderNo}",
                logLabel,
                eventLog.EventId,
                posOrderNo);
            throw;
        }
    }

    private static DishItem? ResolveDish(
        PosLine line,
        IReadOnlyDictionary<string, DishItem> dishByCode,
        IReadOnlyDictionary<Guid, DishItem> dishById)
    {
        DishItem? dish = null;
        if (!string.IsNullOrWhiteSpace(line.ItemCode))
        {
            dishByCode.TryGetValue(line.ItemCode, out dish);
        }

        if (dish is null && line.DishItemId is { } dishId)
        {
            dishById.TryGetValue(dishId, out dish);
        }

        return dish;
    }

    private static void ApplyLineToExisting(
        OrderDetail detail,
        PosLine line,
        decimal giftQty,
        DishItem? dish,
        DateTimeOffset writtenAt,
        string updatedBy)
    {
        detail.DishItemId = dish?.Uid ?? line.DishItemId ?? detail.DishItemId;
        detail.DishName = line.DishName;
        detail.Spec = line.Spec;
        detail.Taste = line.Taste;
        detail.Method = line.Method;
        detail.Qty = line.Qty;
        detail.Unit = line.Unit ?? (string.IsNullOrWhiteSpace(dish?.Unit) ? DefaultUnit : dish.Unit);
        detail.QtyStepSnapshot = line.QtyStep
            ?? (dish is { QtyStep: > 0m } ? dish.QtyStep : detail.QtyStepSnapshot);
        detail.IsGift = giftQty > 0m;
        detail.GiftQty = giftQty;
        detail.IsRush = line.IsRush;
        detail.SpecialFlags = line.SpecialFlags is { Count: > 0 } ? JsonSerializer.Serialize(line.SpecialFlags) : null;
        detail.IsComboItem = line.IsComboItem;
        detail.ComboNo = line.ComboNo;
        detail.ComboName = line.ComboName;
        detail.ComboSeq = line.ComboSeq;
        detail.ComboItemTotal = line.ComboItemTotal;
        detail.WaiterName = line.WaiterName;
        detail.UnitPrice = line.UnitPrice;
        detail.Amount = line.Amount;
        detail.Version += 1;
        detail.UpdatedAt = writtenAt;
        detail.UpdatedBy = updatedBy;
    }

    /// <summary>
    /// 老单加菜回退匹配（t_125cec18，只读侧兼容）：UID 化前建的老单 <c>OrderTableRel.TableId</c> 存的是旧标识
    /// （<c>OrderZhuoTai.UID</c>），POS 现在发 <c>SourceTableId = BaseZhuoTai.UID</c> 与关联对不上。
    /// 仅在 <c>relationByTableId</c> 未命中时调用；命中后不改老单 <c>TableId</c>、不迁移数据。
    /// </summary>
    /// <remarks>
    /// 优先级：① 按桌台码匹配 <c>TableCodeSnapshot</c>（<c>SourceTableId</c> 在本次报文 <c>Payload.Tables</c> 里
    /// 带出 <c>TableCode</c> 时可用，多桌台 / 拆台也能唯一挂对）；② 该单唯一 Active 关联（单桌台老单）。
    /// 多个 Active 关联且按码未命中 → 返回 <see langword="null"/>（调用方仍返回 400 UnknownSourceTable，无法唯一判定）。
    /// </remarks>
    private static OrderTableRel? ResolveLegacySourceTableRelation(
        string? payloadTableCode,
        IReadOnlyList<OrderTableRel> relations)
    {
        var activeRelations = relations.Where(relation => relation.Status == "Active").ToList();
        if (activeRelations.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(payloadTableCode))
        {
            OrderTableRel? codeMatched = null;
            var codeMatchCount = 0;
            foreach (var relation in activeRelations)
            {
                if (!string.Equals(relation.TableCodeSnapshot, payloadTableCode, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                codeMatched = relation;
                codeMatchCount++;
            }

            if (codeMatchCount == 1)
            {
                return codeMatched;
            }
        }

        return activeRelations.Count == 1 ? activeRelations[0] : null;
    }

    private static BuiltLine BuildNewDetail(
        PosLine line,
        decimal giftQty,
        Guid orderId,
        DateTimeOffset fireAt,
        DateTimeOffset writtenAt,
        DateOnly businessDate,
        bool isAdded,
        string createdBy,
        IReadOnlyList<ResolvedTable> resolvedTables,
        IReadOnlyDictionary<Guid, OrderTableRel> relationByTableId,
        IReadOnlyDictionary<string, DishItem> dishByCode,
        IReadOnlyDictionary<Guid, DishItem> dishById,
        IReadOnlyDictionary<Guid, DishType> typeById,
        int defaultTimeoutSeconds)
    {
        var dish = ResolveDish(line, dishByCode, dishById);
        var qtyStep = line.QtyStep ?? (dish is { QtyStep: > 0m } ? dish.QtyStep : 1m);
        var unit = line.Unit ?? (string.IsNullOrWhiteSpace(dish?.Unit) ? DefaultUnit : dish.Unit);
        DishType? dishType = null;
        if (dish?.DishTypeId is { } typeId)
        {
            typeById.TryGetValue(typeId, out dishType);
        }

        var stagePath = StagePathParser.Normalize(dishType?.DefaultStagePath ?? DefaultStagePath);
        var stageStandardSeconds = string.IsNullOrWhiteSpace(dish?.StageStandardSeconds)
            ? dishType?.DefaultStageStandardSeconds
            : dish.StageStandardSeconds;
        var totalTimeoutSeconds = dish?.TotalTimeoutSeconds is > 0
            ? dish.TotalTimeoutSeconds.Value
            : defaultTimeoutSeconds;
        var timeoutSource = dish?.TotalTimeoutSeconds is > 0 ? TimeoutSource.Item : TimeoutSource.Store;

        // 一行 = 一个 POS LineNo（D13）：明细归属桌台取 SourceTableId，缺省回落订单首桌。
        var lineTableId = line.SourceTableId is { } sourceTable && sourceTable != Guid.Empty
            ? sourceTable
            : resolvedTables[0].TableId;
        var lineTable = resolvedTables.FirstOrDefault(table => table.TableId == lineTableId) ?? resolvedTables[0];
        relationByTableId.TryGetValue(lineTable.TableId, out var relation);

        var detail = new OrderDetail
        {
            DetailId = Guid.NewGuid(),
            OrderId = orderId,
            TableId = lineTableId,
            LineNo = line.LineNo,
            DishItemId = dish?.Uid ?? line.DishItemId,
            DishName = line.DishName,
            Spec = line.Spec,
            Taste = line.Taste,
            Method = line.Method,
            Qty = line.Qty,
            CompletedQty = 0m,
            CancelledQty = 0m,
            QtyStepSnapshot = qtyStep,
            Unit = unit,
            TableNo = lineTable.TableCode,
            TableSortOrder = lineTable.SortOrder,
            IsGift = giftQty > 0m,
            GiftQty = giftQty,
            IsCancel = false,
            IsRush = line.IsRush,
            IsRemind = false,
            IsAdded = isAdded,
            IsHold = false,
            IsFire = false,
            SpecialFlags = line.SpecialFlags is { Count: > 0 } ? JsonSerializer.Serialize(line.SpecialFlags) : null,
            IsComboItem = line.IsComboItem,
            ComboNo = line.ComboNo,
            ComboName = line.ComboName,
            ComboSeq = line.ComboSeq,
            ComboItemTotal = line.ComboItemTotal,
            WaiterName = line.WaiterName,
            UnitPrice = line.UnitPrice,
            Amount = line.Amount,
            VoidQty = 0m,
            WorkflowStage = WorkflowStage.Prep,
            StageStatus = StageStatus.Waiting,
            StagePathSnapshot = stagePath.ToString(),
            StageStandardSeconds = stageStandardSeconds,
            StageBeginTime = fireAt,
            StageCompleteTime = null,
            StatusUpdatedAt = writtenAt,
            NotifyState = (int)NotifyState.Placed,
            NotifyFlags = 0,
            FirstFireAt = fireAt,
            LastFireAt = fireAt,
            TotalWaitBeginTime = fireAt,
            TotalTimeoutSeconds = totalTimeoutSeconds,
            TotalTimeoutSource = timeoutSource,
            BusinessDate = businessDate,
            Version = 1,
            CreatedAt = writtenAt,
            CreatedBy = createdBy,
            UpdatedAt = writtenAt,
            UpdatedBy = createdBy,
            IsDeleted = false,
        };

        return new BuiltLine(detail, dish, relation);
    }

    private async Task<PosEventResponse?> ReadFirstResultAsync(
        Guid eventId,
        string action,
        CancellationToken cancellationToken)
    {
        var operation = await db.OperationLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(
                log => log.ClientEventId == eventId && log.Action == action && log.Result == ResultSuccess,
                cancellationToken)
            .ConfigureAwait(false);

        if (operation?.AfterState is null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PosEventResponse>(operation.AfterState);
        }
        catch (JsonException exception)
        {
            logger.LogWarning(exception, "幂等记录解析失败：eventId={EventId}", eventId);
            return null;
        }
    }

    private LineState BuildLineState(
        OrderDetail detail,
        DishItem? dish,
        OrderTableRel? relation,
        OrderType orderType,
        DateTimeOffset orderCreateTime,
        StoreState store,
        IReadOnlyList<StationRule> stationRules,
        DateTimeOffset now,
        string? orderNoticeName = null)
    {
        var saleMode = dish?.SaleMode ?? SaleMode.ByPiece;
        var matched = dish is null
            ? new HashSet<Guid>()
            : StationMatcher
                .Match(stationRules, new ItemIdentity(dish.Uid, dish.DishTypeId ?? Guid.Empty))
                .Select(rule => rule.StationId)
                .ToHashSet();

        var timeoutInput = new LineTimeoutInput(
            detail.DetailId,
            detail.LastFireAt,
            orderCreateTime,
            detail.ProducedAt,
            detail.ProducedSeconds,
            detail.IsHold,
            detail.WorkflowStage,
            (NotifyState)detail.NotifyState,
            store.TreatPlacedAsFired);
        var isTimeoutNow = TimeoutPolicy
            .Evaluate(timeoutInput, detail.TotalTimeoutSeconds, store.WarnRatio, now)
            .IsTimeout;

        var lineSnapshot = new LineSnapshot(
            DetailId: detail.DetailId,
            OrderId: detail.OrderId,
            TableId: detail.TableId,
            LineNo: detail.LineNo,
            Qty: detail.Qty,
            CompletedQty: detail.CompletedQty,
            CancelledQty: detail.CancelledQty,
            QtyStepSnapshot: detail.QtyStepSnapshot,
            WorkflowStage: detail.WorkflowStage,
            StageStatus: detail.StageStatus,
            StagePathSnapshot: detail.StagePathSnapshot,
            Version: detail.Version,
            GiftQty: detail.GiftQty,
            IsRush: detail.IsRush,
            IsRemind: detail.IsRemind,
            IsHold: detail.IsHold,
            NotifyState: (NotifyState)detail.NotifyState,
            LastFireAt: detail.LastFireAt,
            ProducedAt: detail.ProducedAt,
            TotalTimeoutSeconds: detail.TotalTimeoutSeconds,
            CurrentStationId: detail.CurrentStationId,
            ProducedSeconds: detail.ProducedSeconds);

        var merge = new MergeKeyInput(
            DetailId: detail.DetailId,
            MergeBaseName: detail.DishName,
            Spec: detail.Spec,
            Taste: detail.Taste,
            Method: detail.Method,
            OrderId: detail.OrderId,
            OrderType: orderType,
            IsComboItem: detail.IsComboItem,
            IsTimeoutNow: isTimeoutNow,
            IsRushOrRemind: detail.IsRush || detail.IsRemind,
            IsHold: detail.IsHold,
            SaleMode: saleMode,
            SinglePortion: false);

        TableState? tableState = detail.TableId != Guid.Empty && snapshot.TryGetTable(detail.TableId, out var foundTable)
            ? foundTable
            : null;

        return new LineState(
            lineSnapshot,
            merge,
            matched,
            AreaName: relation?.AreaNameSnapshot ?? tableState?.AreaName,
            TableNo: detail.TableNo ?? relation?.TableCodeSnapshot ?? tableState?.TableCode,
            TableName: tableState?.TableName,
            OrderType: orderType,
            OrderCreateTime: orderCreateTime,
            SaleMode: saleMode,
            DishItemId: detail.DishItemId,
            IsTimeoutNow: isTimeoutNow,
            StageBeginTime: detail.StageBeginTime,
            StageCompleteTime: detail.StageCompleteTime,
            ItemNoticeName: detail.NoticeName,
            OrderNoticeName: orderNoticeName,
            TableSortOrder: detail.TableId == Guid.Empty ? null : (tableState?.SortOrder ?? detail.TableSortOrder),
            // 套餐字段（PRD 03 §2.12.2 / 08 §10.5.1）：与 SnapshotLoader 同口径（主语言解析 ComboName，空 → null）
            ComboNo: string.IsNullOrWhiteSpace(detail.ComboNo) ? null : detail.ComboNo.Trim(),
            ComboName: ResolveOptionalName(detail.ComboName, store.MainLang),
            ComboSeq: detail.ComboSeq);
    }

    /// <summary>
    /// 可选 LocalizedText 字段（<c>ComboName</c>）→ 门店主语言单串：空 / 解析不出返回 <see langword="null"/>（不回落 JSON 原文），
    /// 纯文本原样返回。口径对齐 <c>SnapshotLoader.ResolveNameOrNull</c>（<c>MergeBaseNameResolver</c>）。
    /// </summary>
    private static string? ResolveOptionalName(string? localizedJson, string? mainLang)
    {
        if (string.IsNullOrWhiteSpace(localizedJson))
        {
            return null;
        }

        var trimmed = localizedJson.Trim();
        if (!trimmed.StartsWith('{'))
        {
            return trimmed;
        }

        var name = MergeBaseNameResolver.Resolve(trimmed, mainLang);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    private static List<PosTable> ParseTables(JsonElement tablesElement)
    {
        var tables = new List<PosTable>(tablesElement.GetArrayLength());
        foreach (var item in tablesElement.EnumerateArray())
        {
            // 无桌台两种表示（Tables: [] 或 TableId 空串）统一映射到 Guid.Empty；
            // TableCode 空串保留 ""（而不是 null），避免下游读取时 NRE。
            var tableIdElement = item.GetProperty("TableId");
            var tableIdText = tableIdElement.GetString();
            var tableId = string.IsNullOrEmpty(tableIdText) ? Guid.Empty : tableIdElement.GetGuid();
            var tableCode = item.GetProperty("TableCode").GetString() ?? string.Empty;
            tables.Add(new PosTable(
                tableId,
                tableCode,
                item.TryGetProperty("SortOrder", out var sortOrder) ? sortOrder.GetInt32() : (int?)null,
                item.TryGetProperty("AreaName", out var areaName) ? areaName.GetString() : null));
        }

        return tables;
    }

    private static List<PosMove> ParseMoves(JsonElement movesElement)
    {
        var moves = new List<PosMove>(movesElement.GetArrayLength());
        foreach (var item in movesElement.EnumerateArray())
        {
            // ToTableId 空串 "" 与空 GUID 等价（无桌台目标），统一映射 Guid.Empty；非空保持原 GetGuid 校验。
            var toTableIdElement = item.GetProperty("ToTableId");
            var toTableIdText = toTableIdElement.GetString();
            var toTableId = string.IsNullOrEmpty(toTableIdText) ? Guid.Empty : toTableIdElement.GetGuid();
            moves.Add(new PosMove(
                item.GetProperty("LineNo").GetInt32(),
                toTableId));
        }

        return moves;
    }

    private static List<PosLine> ParseLines(JsonElement linesElement)
    {
        var lines = new List<PosLine>(linesElement.GetArrayLength());
        foreach (var item in linesElement.EnumerateArray())
        {
            List<string>? specialFlags = null;
            if (item.TryGetProperty("SpecialFlags", out var flagsElement) && flagsElement.ValueKind == JsonValueKind.Array)
            {
                specialFlags = [];
                foreach (var flag in flagsElement.EnumerateArray())
                {
                    if (flag.GetString() is { } value)
                    {
                        specialFlags.Add(value);
                    }
                }
            }

            lines.Add(new PosLine(
                LineNo: item.GetProperty("LineNo").GetInt32(),
                DishItemId: item.TryGetProperty("DishItemId", out var dishItemId) ? dishItemId.GetGuid() : null,
                ItemCode: item.TryGetProperty("ItemCode", out var itemCode) ? itemCode.GetString() : null,
                DishName: item.GetProperty("DishName").GetString()!,
                Spec: OptionalString(item, "Spec"),
                Taste: OptionalString(item, "Taste"),
                Method: OptionalString(item, "Method"),
                Qty: item.GetProperty("Qty").GetDecimal(),
                Unit: OptionalString(item, "Unit"),
                QtyStep: item.TryGetProperty("QtyStep", out var qtyStep) ? qtyStep.GetDecimal() : null,
                IsGift: item.TryGetProperty("IsGift", out var isGift) && isGift.GetBoolean(),
                GiftQty: item.TryGetProperty("GiftQty", out var giftQty) ? giftQty.GetDecimal() : null,
                IsRush: item.TryGetProperty("IsRush", out var isRush) && isRush.GetBoolean(),
                UnitPrice: item.TryGetProperty("UnitPrice", out var unitPrice) ? unitPrice.GetDecimal() : null,
                Amount: item.TryGetProperty("Amount", out var amount) ? amount.GetDecimal() : null,
                WaiterName: OptionalString(item, "WaiterName"),
                SourceTableId: item.TryGetProperty("SourceTableId", out var sourceTableId) ? sourceTableId.GetGuid() : null,
                IsComboItem: item.TryGetProperty("IsComboItem", out var isComboItem) && isComboItem.GetBoolean(),
                ComboNo: OptionalString(item, "ComboNo"),
                ComboName: OptionalString(item, "ComboName"),
                ComboSeq: item.TryGetProperty("ComboSeq", out var comboSeq) ? comboSeq.GetInt32() : null,
                ComboItemTotal: item.TryGetProperty("ComboItemTotal", out var comboTotal) ? comboTotal.GetInt32() : null,
                SpecialFlags: specialFlags));
        }

        return lines;
    }

    private static string? OptionalString(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>LocalizedText 落库文本：按主语言原样 UTF-8 序列化（不转义中文，PRD 07 §9.16），空对象回落原文。</summary>
    private static string LocalizedTextRaw(JsonElement localized)
        => localized.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Serialize(localized, LocalizedTextWriteOptions)
            : localized.GetRawText();

    /// <summary><c>Menu.Sync.Payload.Types[]</c>（可选）→ <c>TypeCode → TypeName 落库 raw</c> 字典：只收有效名（至少一个语言值 Trim 非空），同 <c>TypeCode</c> 后有效覆盖前有效；缺省 / 非数组 → 空字典。</summary>
    private static Dictionary<string, string> ReadTypeNames(JsonElement payload)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!payload.TryGetProperty("Types", out var types) || types.ValueKind != JsonValueKind.Array)
        {
            return map;
        }

        foreach (var type in types.EnumerateArray())
        {
            var code = OptionalString(type, "TypeCode");
            if (string.IsNullOrWhiteSpace(code))
            {
                continue;
            }

            if (!type.TryGetProperty("TypeName", out var typeName) || typeName.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var raw = LocalizedTextRaw(typeName);
            if (IsBlankLocalized(raw))
            {
                continue;
            }

            map[code] = raw;
        }

        return map;
    }

    /// <summary>LocalizedText raw 是否全空白（对象内没有任何 Trim 后非空的字符串值）；非对象串非空白即有效。</summary>
    private static bool IsBlankLocalized(string raw)
    {
        var s = raw.Trim();
        if (s.Length == 0)
        {
            return true;
        }

        if (s[0] != '{')
        {
            return false;
        }

        using var doc = JsonDocument.Parse(s);
        foreach (var property in doc.RootElement.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.Value.GetString()))
            {
                return false;
            }
        }

        return true;
    }

    private static string? ResolveLocalized(JsonElement localized, string mainLang)
    {
        if (localized.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (localized.TryGetProperty(mainLang, out var preferred) && preferred.ValueKind == JsonValueKind.String)
        {
            return preferred.GetString();
        }

        foreach (var property in localized.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }

    private static DateTimeOffset ParseTimestamp(string raw)
        => DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    /// <summary>
    /// 报表 L3 脏日挂点用当前营业日：<c>BusinessDateOf(now, storeConfig.BusinessDayStartHour)</c>（设计 §4.5）。
    /// 只读 1 次 <c>StoreConfig</c>，拿不到按既有口径兜底 6。
    /// </summary>
    private async Task<DateOnly> ResolveTodayBusinessDateAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var startHour = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .Select(config => (int?)config.BusinessDayStartHour)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? 6;
        return BusinessDateOf(now, startHour);
    }

    /// <summary>营业日：以 <c>BusinessDayStartHour</c> 为界（PRD 03 §2.13）。</summary>
    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    /// <summary>餐段快照：按 <c>OrderCreateTime</c> 落入 <c>StoreConfig.MealPeriods</c> 定义的营业日分区（PRD 03 §2.13.3）。</summary>
    /// <remarks>
    /// 区间左闭右开、以 <paramref name="businessDayStartHour"/> 为营业日零点折算到 <c>[0, 86400)</c>；
    /// 跨零点时段（如 21:30–06:00）终点不大于起点时视为环绕到次日。
    /// 配置缺失 / 非法 / 无命中返回 <see langword="null"/>（不凭空猜餐段）。
    /// </remarks>
    private static MealPeriod? ResolveMealPeriod(DateTimeOffset at, int businessDayStartHour, string? mealPeriodsJson)
    {
        if (string.IsNullOrWhiteSpace(mealPeriodsJson))
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(mealPeriodsJson);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var local = at.LocalDateTime;
            var timeOfDay = (int)local.TimeOfDay.TotalSeconds;
            var dayStart = businessDayStartHour * 3600;
            var offset = ((timeOfDay - dayStart) % 86400 + 86400) % 86400;

            foreach (var segment in document.RootElement.EnumerateArray())
            {
                if (segment.ValueKind != JsonValueKind.Object
                    || !segment.TryGetProperty("Code", out var codeElement) || codeElement.ValueKind != JsonValueKind.String
                    || !segment.TryGetProperty("Start", out var startElement) || startElement.ValueKind != JsonValueKind.String
                    || !segment.TryGetProperty("End", out var endElement) || endElement.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var code = codeElement.GetString();
                if (string.IsNullOrWhiteSpace(code)
                    || !Enum.TryParse<MealPeriod>(code, ignoreCase: true, out var mealPeriod)
                    || !Enum.IsDefined(mealPeriod))
                {
                    continue;
                }

                if (!TryParseClockSeconds(startElement.GetString(), out var startSeconds)
                    || !TryParseClockSeconds(endElement.GetString(), out var endSeconds))
                {
                    continue;
                }

                var start = ((startSeconds - dayStart) % 86400 + 86400) % 86400;
                var end = ((endSeconds - dayStart) % 86400 + 86400) % 86400;
                if (end <= start)
                {
                    end += 86400;
                }

                if (offset >= start && offset < end)
                {
                    return mealPeriod;
                }
            }
        }

        return null;
    }

    private static bool TryParseClockSeconds(string? value, out int seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var parts = value.Split(':');
        if (parts.Length is < 2 or > 3)
        {
            return false;
        }

        if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minutes))
        {
            return false;
        }

        var secs = 0;
        if (parts.Length == 3
            && !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out secs))
        {
            return false;
        }

        if (hours is < 0 or > 24 || minutes is < 0 or > 59 || secs is < 0 or > 59)
        {
            return false;
        }

        if (hours == 24 && (minutes != 0 || secs != 0))
        {
            return false;
        }

        seconds = (hours * 3600) + (minutes * 60) + secs;
        return true;
    }

    /// <summary>写库时间统一秒级精度（AGENTS.md 双引擎约定）。</summary>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private sealed record PosTable(Guid TableId, string TableCode, int? SortOrder, string? AreaName);

    private sealed record PosMove(int LineNo, Guid ToTableId);

    private sealed record PosLine(
        int LineNo,
        Guid? DishItemId,
        string? ItemCode,
        string DishName,
        string? Spec,
        string? Taste,
        string? Method,
        decimal Qty,
        string? Unit,
        decimal? QtyStep,
        bool IsGift,
        decimal? GiftQty,
        bool IsRush,
        decimal? UnitPrice,
        decimal? Amount,
        string? WaiterName,
        Guid? SourceTableId,
        bool IsComboItem,
        string? ComboNo,
        string? ComboName,
        int? ComboSeq,
        int? ComboItemTotal,
        List<string>? SpecialFlags);

    private sealed record PreparedLine(PosLine Line, decimal GiftQty);

    private sealed record ResolvedTable(Guid TableId, string TableCode, int? SortOrder, string? AreaName);

    private sealed record BuiltLine(OrderDetail Detail, DishItem? Dish, OrderTableRel? Relation);

    private sealed record PendingCancelledLine(OrderDetail Detail, DishItem? Dish, OrderTableRel? Relation);

    private sealed record PendingMarkedLine(OrderDetail Detail, DishItem? Dish, OrderTableRel? Relation);

    private sealed record SoldOutStep(
        DishItem Dish,
        string Status,
        string SoldOutType,
        decimal? LimitQty,
        decimal? SoldQty,
        DateTimeOffset? StartAt,
        DateTimeOffset? EndAt,
        string? EndReason);

    private sealed record PendingLineChange(
        OrderDetail Detail,
        DishItem? Dish,
        OrderTableRel? Relation,
        LineState? Before,
        bool IsNew);
}
