namespace Kds.Api.Services;

using System.Globalization;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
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

/// <summary>
/// POS 入站事件服务：schema 严格校验 → <c>EventId</c> 幂等 → 落库（<c>EventLog</c> + 订单三表 + <c>OperationLog</c>）→ 进内存投影。
/// </summary>
/// <remarks>
/// <para>
/// 本卡实现 <c>Order.Create</c>（PRD 08 §10.3）：一行 = 一个 POS <c>LineNo</c>（D13，不合并同品项多行）；
/// 新明细初始 <c>WorkflowStage = Prep</c>、<c>RemainingQty = Qty</c>（<c>CompletedQty</c> / <c>CancelledQty</c> 恒从 0 起）。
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
    ILogger<PosEventService> logger)
{
    private const string ActionOrderCreate = "OrderCreate";
    private const string ActionLineAdded = "LineCreated";
    private const string ProcessStatusProcessed = "Processed";
    private const string ProcessStatusFailed = "Failed";
    private const string ResultSuccess = "Success";
    private const string DefaultStagePath = "Prep,Cook,Expo";
    private const string DefaultUnit = "份";

    /// <summary>受理一条入站事件报文（原始 JSON 文本）。</summary>
    /// <param name="requestBody">请求体原文。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PosEventResponse>> HandleAsync(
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
            var violations = schemaValidator.ValidateOrderCreate(document.RootElement);
            if (violations.Count > 0)
            {
                return ApiOutcome<PosEventResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, InboundSchemaValidator.FormatReason(violations)));
            }

            return await ProcessAsync(document.RootElement, now, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<ApiOutcome<PosEventResponse>> ProcessAsync(
        JsonElement root,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var eventId = root.GetProperty("EventId").GetGuid();
        var eventType = root.GetProperty("EventType").GetString()!;
        var posSource = root.GetProperty("PosSource").GetString()!;
        var storeId = root.GetProperty("StoreId").GetGuid();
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
            var first = await ReadFirstResultAsync(eventId, cancellationToken).ConfigureAwait(false);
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

        // 同 PosOrderNo 未归档订单已存在 → 不新建（合并/更新归 Order.Update，本卡不猜着做合并）。
        var orderExists = await db.OrderHeaders
            .AsNoTracking()
            .AnyAsync(
                order => !order.IsDeleted
                    && order.PosOrderNo == posOrderNo
                    && order.OrderStatus != OrderStatus.Archived,
                cancellationToken)
            .ConfigureAwait(false);
        if (orderExists)
        {
            return ApiOutcome<PosEventResponse>.Fail(
                ApiError.From(ErrorCode.ValidationFailed, "PosOrderNoAlreadyExists:" + posOrderNo));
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
        var businessDate = BusinessDateOf(writtenAt, businessDayStartHour);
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
            var line = prepared.Line;

            DishItem? dish = null;
            if (!string.IsNullOrWhiteSpace(line.ItemCode))
            {
                dishByCode.TryGetValue(line.ItemCode, out dish);
            }

            if (dish is null && line.DishItemId is { } dishId)
            {
                dishById.TryGetValue(dishId, out dish);
            }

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

            var isGift = prepared.GiftQty > 0m;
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
                IsGift = isGift,
                GiftQty = prepared.GiftQty,
                IsCancel = false,
                IsRush = line.IsRush,
                IsRemind = false,
                IsAdded = false,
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
                StageBeginTime = orderCreateTime,
                StageCompleteTime = null,
                StatusUpdatedAt = writtenAt,
                NotifyState = (int)NotifyState.Placed,
                NotifyFlags = 0,
                FirstFireAt = orderCreateTime,
                LastFireAt = orderCreateTime,
                TotalWaitBeginTime = orderCreateTime,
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

            builtDetails.Add(new BuiltLine(detail, dish, relation));
        }

        var detailIds = builtDetails.Select(built => built.Detail.DetailId).ToList();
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
                var first = await ReadFirstResultAsync(eventId, cancellationToken).ConfigureAwait(false);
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

        // 提交后进内存投影：新明细对 ActiveItems / Poll 增量立即可见（红线 1：屏端 0 查库）。
        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        var storeState = snapshot.Store;
        foreach (var built in builtDetails)
        {
            var lineState = BuildLineState(built, orderType, orderCreateTime, storeState, stationRules, now);
            journal.Record(null, lineState, ActionLineAdded, writtenAt, snapshot.UpdateLine);
        }

        logger.LogInformation(
            "Order.Create 已受理：eventId={EventId} posOrderNo={PosOrderNo} orderId={OrderId} lines={Lines}",
            eventId,
            posOrderNo,
            orderId,
            detailIds.Count);

        return ApiOutcome<PosEventResponse>.Ok(response);
    }

    private async Task<PosEventResponse?> ReadFirstResultAsync(Guid eventId, CancellationToken cancellationToken)
    {
        var operation = await db.OperationLogs
            .AsNoTracking()
            .FirstOrDefaultAsync(
                log => log.ClientEventId == eventId && log.Action == ActionOrderCreate && log.Result == ResultSuccess,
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
        BuiltLine built,
        OrderType orderType,
        DateTimeOffset orderCreateTime,
        StoreState store,
        IReadOnlyList<StationRule> stationRules,
        DateTimeOffset now)
    {
        var detail = built.Detail;
        var dish = built.Dish;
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
            CurrentStationId: detail.CurrentStationId);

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
        var relation = built.Relation;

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
            StageCompleteTime: detail.StageCompleteTime);
    }

    private static List<PosTable> ParseTables(JsonElement tablesElement)
    {
        var tables = new List<PosTable>(tablesElement.GetArrayLength());
        foreach (var item in tablesElement.EnumerateArray())
        {
            tables.Add(new PosTable(
                item.GetProperty("TableId").GetGuid(),
                item.GetProperty("TableCode").GetString()!,
                item.TryGetProperty("SortOrder", out var sortOrder) ? sortOrder.GetInt32() : (int?)null,
                item.TryGetProperty("AreaName", out var areaName) ? areaName.GetString() : null));
        }

        return tables;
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

    /// <summary>营业日：以 <c>BusinessDayStartHour</c> 为界（PRD 03 §2.13）。</summary>
    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    /// <summary>写库时间统一秒级精度（AGENTS.md 双引擎约定）。</summary>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private sealed record PosTable(Guid TableId, string TableCode, int? SortOrder, string? AreaName);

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
}
