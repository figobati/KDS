namespace Kds.Api.Services;

using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// 管理端出站触发服务（OBS-2）：报损 / 沽清 / 做不了 / 跨日清理 → 复用 <see cref="PosReceipts"/> 工厂入 Outbox。
/// </summary>
/// <remarks>
/// <para>
/// 四条管理端操作都遵守「先落业务表 + Outbox 回执，同一事务提交」（PRD 08 §10.4 可靠性要求①），
/// 事件 schema 与 payload 结构全部由 <see cref="PosReceipts"/> 单点产出，本服务只负责解析入参、
/// 业务校验与写库，不改契约字段。
/// </para>
/// <para>
/// 失败一律返回闭集 <see cref="ErrorCode"/>（<c>VALIDATION_FAILED</c> / <c>ORDER_NOT_FOUND</c> /
/// <c>DETAIL_NOT_FOUND</c> / <c>DETAIL_CLOSED</c> / <c>DETAIL_CANCELLED</c> /
/// <c>VOID_EXCEEDS_COMPLETED</c>），机器可读原因放 <c>Reason</c>。
/// </para>
/// </remarks>
public sealed class AdminOutboxService(
    KdsDbContext db,
    MasterSnapshot snapshot,
    RevisionJournal journal,
    IOptions<PosCapabilities> posCapabilities,
    ILogger<AdminOutboxService> logger)
{
    private const string OperatorFallback = "Admin";
    private const string ActionItemVoid = "ItemVoid";
    private const string ActionItemUnableToCook = "ItemUnableToCook";
    private const string ActionCrossDayClose = "CrossDayClose";
    private const string ResultSuccess = "Success";
    private const string SoldOutModePosConfirm = "PosConfirm";
    private const string SoldOutModeKdsDirect = "KdsDirect";
    private const string SoldOutModePosOnly = "PosOnly";
    private const string SoldOutRequestedFromAdmin = "Admin";
    private const string CrossDayCloseReason = "跨日未完成自动清理";
    private const string CrossDayCloseReasonCode = "CrossDayAutoClose";
    private const string WireCodeSoldOutPosOnly = "SOLD_OUT_POS_ONLY";
    private const string WireCodeSoldOutAlreadyActive = "SOLD_OUT_ALREADY_ACTIVE";
    private const string SoldOutAlreadyActiveText = "该菜品已在沽清中";
    private const int ReasonMaxLength = 200;
    private const int RemarkMaxLength = 200;
    private const int OperatorMaxLength = 64;

    /// <summary>管理端报损（<c>POST /api/Admin/voids</c> → 出站 <c>Item.Void</c>）。</summary>
    /// <param name="request">报损请求。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminOutboxResponse>> VoidAsync(
        AdminVoidRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var (header, detail, lookupError) = await FindDetailAsync(
            request.DetailId, request.PosOrderNo, request.LineNo, cancellationToken).ConfigureAwait(false);
        if (lookupError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(lookupError);
        }

        if (!QtyMath.IsPositive(request.VoidQty))
        {
            return Fail(ErrorCode.ValidationFailed, "VoidQtyNotPositive");
        }

        var remark = NormalizeOptional(request.VoidRemark, RemarkMaxLength, "VoidRemarkTooLong", out var remarkError);
        if (remarkError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(remarkError);
        }

        var voidedBy = NormalizeOptional(request.VoidedBy, OperatorMaxLength, "VoidedByTooLong", out var operatorError);
        if (operatorError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(operatorError);
        }

        var reasonCode = ResolveVoidReasonCode(request.VoidReasonCode);
        if (reasonCode is null)
        {
            return Fail(ErrorCode.ValidationFailed, "UnknownVoidReasonCode:" + request.VoidReasonCode);
        }

        var headerRow = header!;
        var detailRow = detail!;
        var stateError = ValidateLineState(detailRow);
        if (stateError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(stateError);
        }

        var voidQty = QtyMath.Normalize(request.VoidQty);
        var voidable = QtyMath.Normalize(detailRow.CompletedQty - detailRow.VoidQty);
        if (!QtyMath.IsPositive(voidable) || voidQty > voidable + QtyMath.Tolerance)
        {
            return Fail(
                ErrorCode.VoidExceedsCompleted,
                $"LineNo:{detailRow.LineNo}:VoidQty={voidQty}:Voidable={voidable}");
        }

        var writtenAt = TruncateToSeconds(now);
        var line = ToLineSnapshot(detailRow);
        var operationUid = Guid.NewGuid();
        var actor = voidedBy ?? OperatorFallback;

        detailRow.VoidQty = QtyMath.Normalize(detailRow.VoidQty + voidQty);
        detailRow.VoidReasonCode = (int)reasonCode.Value;
        if (remark is not null)
        {
            detailRow.VoidRemark = remark;
        }

        detailRow.VoidAt = writtenAt;
        detailRow.VoidBy = actor;

        var isFullVoid = QtyMath.IsZero(detailRow.Qty - detailRow.CancelledQty - detailRow.VoidQty);
        if (isFullVoid)
        {
            detailRow.WorkflowStage = WorkflowStage.Void;
            detailRow.StageStatus = StageStatus.Completed;
            detailRow.NotifyState = (int)NotifyState.Voided;
            detailRow.StatusUpdatedAt = writtenAt;
        }

        detailRow.Version += 1;
        detailRow.UpdatedAt = writtenAt;
        detailRow.UpdatedBy = actor;

        var receipt = PosReceipts.ItemVoid(
            storeId,
            line,
            headerRow.PosOrderNo,
            voidQty,
            reasonCode.Value,
            remark,
            voidedBy,
            operationUid,
            writtenAt,
            writtenAt);

        db.OperationLogs.Add(new OperationLog
        {
            Uid = operationUid,
            StoreId = storeId,
            TerminalId = null,
            OperatorName = actor,
            Action = ActionItemVoid,
            OrderId = headerRow.OrderId,
            DetailId = detailRow.DetailId,
            Qty = voidQty,
            VersionAt = detailRow.Version,
            IsUndoable = false,
            ClientEventId = null,
            AfterState = TruncateForLog($"Void:{detailRow.DetailId:N}:{voidQty}:{detailRow.VoidQty}"),
            Result = ResultSuccess,
            Remark = headerRow.PosOrderNo,
            BusinessDate = headerRow.BusinessDate,
            OccurredAt = writtenAt,
            CreatedAt = writtenAt,
        });
        db.OutboxMessages.Add(receipt);

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCode.InternalError, "WriteConflict");
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "管理端报损已入队：detailId={DetailId} lineNo={LineNo} voidQty={VoidQty} fullVoid={IsFullVoid} eventType={EventType}",
            detailRow.DetailId,
            detailRow.LineNo,
            voidQty,
            isFullVoid,
            receipt.EventType);

        return Ok(receipt, detailRow.DetailId);
    }

    /// <summary>管理端「做不了」申请（<c>POST /api/Admin/unable-to-cook</c> → 出站 <c>Item.UnableToCook</c>）。</summary>
    /// <param name="request">做不了请求。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>KDS **绝不自行改数量**（PRD 08 §10.4 / §4.7.2），只把事实推给 POS 由服务员决定是否退菜。</remarks>
    public async Task<ApiOutcome<AdminOutboxResponse>> UnableToCookAsync(
        AdminUnableToCookRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var (header, detail, lookupError) = await FindDetailAsync(
            request.DetailId, request.PosOrderNo, request.LineNo, cancellationToken).ConfigureAwait(false);
        if (lookupError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(lookupError);
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return Fail(ErrorCode.ValidationFailed, "ReasonRequired");
        }

        if (reason.Length > ReasonMaxLength)
        {
            return Fail(ErrorCode.ValidationFailed, "ReasonTooLong");
        }

        var requestedBy = NormalizeOptional(request.RequestedBy, OperatorMaxLength, "RequestedByTooLong", out var operatorError);
        if (operatorError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(operatorError);
        }

        var headerRow = header!;
        var detailRow = detail!;
        var stateError = ValidateLineState(detailRow);
        if (stateError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(stateError);
        }

        var writtenAt = TruncateToSeconds(now);
        var line = ToLineSnapshot(detailRow);
        var operationUid = Guid.NewGuid();
        var receipt = PosReceipts.ItemUnableToCook(
            storeId,
            line,
            headerRow.PosOrderNo,
            reason,
            requestedBy,
            operationUid,
            writtenAt,
            writtenAt);

        db.OperationLogs.Add(new OperationLog
        {
            Uid = operationUid,
            StoreId = storeId,
            TerminalId = null,
            OperatorName = requestedBy ?? OperatorFallback,
            Action = ActionItemUnableToCook,
            OrderId = headerRow.OrderId,
            DetailId = detailRow.DetailId,
            Qty = null,
            VersionAt = detailRow.Version,
            IsUndoable = false,
            ClientEventId = null,
            AfterState = TruncateForLog($"UnableToCook:{detailRow.DetailId:N}:{reason}"),
            Result = ResultSuccess,
            Remark = headerRow.PosOrderNo,
            BusinessDate = headerRow.BusinessDate,
            OccurredAt = writtenAt,
            CreatedAt = writtenAt,
        });
        db.OutboxMessages.Add(receipt);

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCode.InternalError, "WriteConflict");
        }

        logger.LogInformation(
            "管理端「做不了」已入队：detailId={DetailId} lineNo={LineNo} reason={Reason} eventType={EventType}",
            detailRow.DetailId,
            detailRow.LineNo,
            reason,
            receipt.EventType);

        return Ok(receipt, detailRow.DetailId);
    }

    /// <summary>管理端沽清申请 / 通知（<c>POST /api/Admin/soldouts</c> → 出站 <c>Item.SoldOutRequest</c>）。</summary>
    /// <param name="request">沽清请求。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// <para>
    /// 补齐校验 V5–V12（设计 <c>docs/Design/sold-out-void.md</c> §5.2；全部 <c>400 VALIDATION_FAILED</c> 短路，
    /// 任一失败整单不写库）：<c>UntilTime</c> 必带未来 <c>EndAt</c>；非 <c>UntilTime</c> 不得带 <c>EndAt</c>；
    /// <c>LimitedQty</c> 必带正 <c>LimitQty</c>；非 <c>LimitedQty</c> 不得带 <c>LimitQty</c>；
    /// 目标已有 <c>Status=Active</c> 记录 → <c>409 SOLD_OUT_ALREADY_ACTIVE</c>（整单原子拒绝）。
    /// </para>
    /// <para>
    /// 分流（<c>SoldOutMode</c> × 能力位 <c>SupportsSoldOut</c>）：
    /// <c>PosOnly</c> → 409；<c>PosConfirm</c>+true → <c>Requested</c> + 回执 <c>Mode=Request</c>；
    /// <c>KdsDirect</c>+true → <c>Active</c> + 回执 <c>Mode=Notify</c> + 翻 <c>IsSoldOut</c>（D3：限量未耗尽不翻）；
    /// <c>SupportsSoldOut=false</c> → 本地生效 <c>Active</c>、不入队任何 Outbox、<c>LocalOnly=true</c>。
    /// 建 <c>Active</c> 时同品项既有 <c>Requested</c> 行一并收口为 <c>Ended/Manual</c>（C10）。
    /// </para>
    /// </remarks>
    public async Task<ApiOutcome<AdminSoldOutResponse>> SoldOutAsync(
        AdminSoldOutRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var soldOutMode = string.IsNullOrWhiteSpace(storeConfig?.SoldOutMode)
            ? SoldOutModePosConfirm
            : storeConfig.SoldOutMode.Trim();

        if (string.Equals(soldOutMode, SoldOutModePosOnly, StringComparison.OrdinalIgnoreCase))
        {
            return ApiOutcome<AdminSoldOutResponse>.Fail(
                new ApiError(WireCodeSoldOutPosOnly, "该门店沽清只能由 POS 发起", null));
        }

        if (!string.Equals(soldOutMode, SoldOutModePosConfirm, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(soldOutMode, SoldOutModeKdsDirect, StringComparison.OrdinalIgnoreCase))
        {
            return FailSoldOut(ErrorCode.ValidationFailed, "UnknownSoldOutMode:" + soldOutMode);
        }

        if (request.Items is null || request.Items.Count == 0)
        {
            return FailSoldOut(ErrorCode.ValidationFailed, "ItemsRequired");
        }

        if (request.ReasonCode is { } reasonCode
            && reasonCode is not (0 or 10 or 20 or 30 or 40 or 50 or 99))
        {
            return FailSoldOut(ErrorCode.ValidationFailed, "UnknownSoldOutReasonCode:" + reasonCode);
        }

        var remark = NormalizeOptional(request.Remark, RemarkMaxLength, "RemarkTooLong", out var remarkError);
        if (remarkError is not null)
        {
            return ApiOutcome<AdminSoldOutResponse>.Fail(remarkError);
        }

        var requestedBy = NormalizeOptional(request.RequestedBy, OperatorMaxLength, "RequestedByTooLong", out var operatorError);
        if (operatorError is not null)
        {
            return ApiOutcome<AdminSoldOutResponse>.Fail(operatorError);
        }

        var writtenAt = TruncateToSeconds(now);
        var isKdsDirect = string.Equals(soldOutMode, SoldOutModeKdsDirect, StringComparison.OrdinalIgnoreCase);

        // 一次取全量（铁律 7：循环体内不发 SQL）
        var dishes = await db.DishItems
            .Where(item => !item.IsDeleted && item.StoreId == storeId)
            .OrderBy(item => item.Uid)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var dishTypes = await db.DishTypes
            .AsNoTracking()
            .Where(item => !item.IsDeleted && item.StoreId == storeId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var dishByCode = new Dictionary<string, DishItem>(StringComparer.Ordinal);
        var dishById = new Dictionary<Guid, DishItem>(dishes.Count);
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

        var planned = new List<PlannedSoldOut>();
        var seenDishIds = new HashSet<Guid>();
        foreach (var item in request.Items)
        {
            if (item is null)
            {
                return FailSoldOut(ErrorCode.ValidationFailed, "ItemNull");
            }

            // V4：SoldOutType 缺省 → UntilManual；非三值拒绝
            var soldOutType = string.IsNullOrWhiteSpace(item.SoldOutType)
                ? PosReceipts.SoldOutTypeUntilManual
                : item.SoldOutType.Trim();
            if (soldOutType is not (PosReceipts.SoldOutTypeUntilManual
                or PosReceipts.SoldOutTypeUntilTime
                or PosReceipts.SoldOutTypeLimitedQty))
            {
                return FailSoldOut(ErrorCode.ValidationFailed, "UnknownSoldOutType:" + soldOutType);
            }

            var isUntilTime = string.Equals(soldOutType, PosReceipts.SoldOutTypeUntilTime, StringComparison.Ordinal);
            var isLimitedQty = string.Equals(soldOutType, PosReceipts.SoldOutTypeLimitedQty, StringComparison.Ordinal);

            // V5–V7：EndAt 跨字段校验（仅 UntilTime 允许且必带，且必须晚于 now）
            if (isUntilTime)
            {
                if (item.EndAt is null)
                {
                    return FailSoldOut(ErrorCode.ValidationFailed, "EndAtRequired");
                }

                if (item.EndAt.Value <= now)
                {
                    return FailSoldOut(ErrorCode.ValidationFailed, "EndAtNotFuture");
                }
            }
            else if (item.EndAt is not null)
            {
                return FailSoldOut(ErrorCode.ValidationFailed, "EndAtNotAllowed");
            }

            // V8–V10：LimitQty 跨字段校验（仅 LimitedQty 允许且必带；任意类型必须为正；非 LimitedQty 不得带）
            if (isLimitedQty && item.LimitQty is null)
            {
                return FailSoldOut(ErrorCode.ValidationFailed, "LimitQtyRequired");
            }

            if (item.LimitQty is { } limitQty && !QtyMath.IsPositive(limitQty))
            {
                return FailSoldOut(ErrorCode.ValidationFailed, "LimitQtyNotPositive");
            }

            if (!isLimitedQty && item.LimitQty is not null)
            {
                return FailSoldOut(ErrorCode.ValidationFailed, "LimitQtyNotAllowed");
            }

            var resolved = ResolveSoldOutTargets(item, dishes, dishById, dishByCode, typeIdByCode);
            if (resolved.ErrorReason is not null)
            {
                return FailSoldOut(ErrorCode.ValidationFailed, resolved.ErrorReason);
            }

            foreach (var dish in resolved.Dishes)
            {
                if (!seenDishIds.Add(dish.Uid))
                {
                    continue;
                }

                planned.Add(new PlannedSoldOut(
                    dish,
                    new SoldOutRequestItem(
                        DishItemId: dish.Uid,
                        ItemCode: string.IsNullOrWhiteSpace(dish.ItemCode) ? null : dish.ItemCode,
                        SoldOutType: soldOutType,
                        LimitQty: item.LimitQty,
                        EndAt: item.EndAt)));
            }
        }

        if (planned.Count == 0)
        {
            return FailSoldOut(ErrorCode.ValidationFailed, "ItemsRequired");
        }

        // V12：目标已存在 Active 记录 → 409 SOLD_OUT_ALREADY_ACTIVE（整单原子拒绝，不写任何行）
        var plannedDishIds = planned.Select(entry => entry.Dish.Uid).ToList();
        var activeDishIds = await db.SoldOutLogs
            .AsNoTracking()
            .Where(log => !log.IsDeleted
                && log.StoreId == storeId
                && log.Status == SoldOutRules.StatusActive
                && plannedDishIds.Contains(log.DishItemId))
            .Select(log => log.DishItemId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (activeDishIds.Count > 0)
        {
            var conflictDishId = planned.First(entry => activeDishIds.Contains(entry.Dish.Uid)).Dish.Uid;
            return ApiOutcome<AdminSoldOutResponse>.Fail(
                new ApiError(WireCodeSoldOutAlreadyActive, SoldOutAlreadyActiveText, "DishItemId:" + conflictDishId));
        }

        // 分流（SoldOutMode × 能力位 SupportsSoldOut）：PosConfirm+true → Requested；KdsDirect+true → Active；
        // SupportsSoldOut=false → 本地生效 Active（不入队任何 Outbox，LocalOnly=true）
        var localOnly = !posCapabilities.Value.SupportsSoldOut;
        var createsActive = isKdsDirect || localOnly;

        // 建 Active 时同品项既有 Requested 行一并收口为 Ended/Manual（C10；一次取全量，铁律 7）
        List<SoldOutLog> staleRequested = [];
        if (createsActive)
        {
            staleRequested = await db.SoldOutLogs
                .Where(log => !log.IsDeleted
                    && log.StoreId == storeId
                    && log.Status == SoldOutRules.StatusRequested
                    && plannedDishIds.Contains(log.DishItemId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        OutboxMessage? receipt = null;
        if (!localOnly)
        {
            var operationUid = Guid.NewGuid();
            var receiptMode = isKdsDirect ? PosReceipts.SoldOutModeNotify : PosReceipts.SoldOutModeRequest;
            var receiptItems = planned.Select(entry => entry.ReceiptItem).ToList();
            receipt = PosReceipts.ItemSoldOutRequest(
                storeId,
                receiptMode,
                receiptItems,
                string.IsNullOrWhiteSpace(request.PosOrderNo) ? null : request.PosOrderNo.Trim(),
                request.ReasonCode,
                remark,
                requestedBy,
                writtenAt,
                operationUid,
                writtenAt);
            db.OutboxMessages.Add(receipt);
        }

        var businessDayStartHour = storeConfig?.BusinessDayStartHour ?? 6;
        var mainLang = storeConfig?.MainLang ?? snapshot.Store.MainLang;
        var businessDate = BusinessDateOf(writtenAt, businessDayStartHour);
        var actor = requestedBy ?? OperatorFallback;
        var results = new List<AdminSoldOutItemResult>(planned.Count);

        foreach (var entry in planned)
        {
            var dish = entry.Dish;
            var requestedItem = entry.ReceiptItem;
            var logUid = Guid.NewGuid();
            var soldOutType = requestedItem.SoldOutType ?? PosReceipts.SoldOutTypeUntilManual;
            var status = createsActive ? SoldOutRules.StatusActive : SoldOutRules.StatusRequested;
            var dishNameSnapshot = ResolveDishNameSnapshot(dish.ItemName, mainLang);

            db.SoldOutLogs.Add(new SoldOutLog
            {
                Uid = logUid,
                StoreId = storeId,
                DishItemId = dish.Uid,
                DishTypeId = dish.DishTypeId,
                DishNameSnapshot = dishNameSnapshot,
                SoldOutType = soldOutType,
                LimitQty = requestedItem.LimitQty,
                SoldQty = 0m,
                ReasonCode = request.ReasonCode ?? 0,
                Remark = remark,
                StartAt = writtenAt,
                EndAt = requestedItem.EndAt,
                EndReason = null,
                Status = status,
                RequestedBy = requestedBy,
                RequestedFrom = SoldOutRequestedFromAdmin,
                ApprovedBy = createsActive ? actor : null,
                ApprovedAt = createsActive ? writtenAt : null,
                BusinessDate = businessDate,
                CreatedAt = writtenAt,
                UpdatedAt = writtenAt,
                IsDeleted = false,
            });

            var isEffective = SoldOutRules.IsEffective(status, soldOutType, requestedItem.LimitQty, 0m);

            // D3：IsSoldOut 只在 Active 生效时为 true（LimitedQty 未耗尽不翻）
            if (createsActive && isEffective && !dish.IsSoldOut)
            {
                dish.IsSoldOut = true;
                dish.UpdatedAt = writtenAt;
                dish.UpdatedBy = "Admin:SoldOut";
            }

            results.Add(new AdminSoldOutItemResult(
                logUid,
                dish.Uid,
                requestedItem.ItemCode,
                string.IsNullOrEmpty(dishNameSnapshot) ? null : dishNameSnapshot,
                status,
                soldOutType,
                requestedItem.LimitQty,
                isEffective));
        }

        foreach (var stale in staleRequested)
        {
            stale.Status = SoldOutRules.StatusEnded;
            stale.EndReason = SoldOutRules.EndManual;
            stale.EndAt = writtenAt;
            stale.UpdatedAt = writtenAt;
        }

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailSoldOut(ErrorCode.InternalError, "WriteConflict");
        }

        if (createsActive)
        {
            await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);
        }

        logger.LogInformation(
            "管理端沽清已写入：mode={Mode} localOnly={LocalOnly} createsActive={CreatesActive} dishes={Dishes} staleRequestedClosed={Closed} eventType={EventType}",
            soldOutMode,
            localOnly,
            createsActive,
            planned.Count,
            staleRequested.Count,
            receipt?.EventType);

        return ApiOutcome<AdminSoldOutResponse>.Ok(new AdminSoldOutResponse(
            ErrorCode.Ok.ToWireName(),
            receipt?.EventType,
            receipt?.Uid,
            receipt?.IdempotencyKey,
            localOnly,
            results));
    }

    /// <summary>管理端跨日清理（<c>POST /api/Admin/crossday/close</c> → 出站 <c>Item.Cancelled</c>，<c>IsFullCancel=true</c>）。</summary>
    /// <param name="request">跨日清理请求（<c>DetailIds</c> 省略/为空 = 清理全部跨营业日未完成明细）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminCrossDayCloseResponse>> CrossDayCloseAsync(
        AdminCrossDayCloseRequest? request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var businessDayStartHour = storeConfig?.BusinessDayStartHour ?? 6;
        var writtenAt = TruncateToSeconds(now);
        var currentBusinessDate = BusinessDateOf(writtenAt, businessDayStartHour);
        var actor = NormalizeOptional(request?.ClosedBy, OperatorMaxLength, "ClosedByTooLong", out var operatorError);
        if (operatorError is not null)
        {
            return ApiOutcome<AdminCrossDayCloseResponse>.Fail(operatorError);
        }

        actor ??= OperatorFallback;

        List<OrderDetail> candidates;
        if (request?.DetailIds is { Count: > 0 } requestedIds)
        {
            var distinctIds = requestedIds.Distinct().ToList();
            candidates = await db.OrderDetails
                .Where(detail => !detail.IsDeleted && distinctIds.Contains(detail.DetailId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var missing = distinctIds.FirstOrDefault(id => candidates.All(detail => detail.DetailId != id));
            if (missing != Guid.Empty)
            {
                return ApiOutcome<AdminCrossDayCloseResponse>.Fail(
                    ApiError.From(ErrorCode.DetailNotFound, "DetailId:" + missing));
            }

            var terminal = candidates.FirstOrDefault(IsTerminalStage);
            if (terminal is not null)
            {
                return ApiOutcome<AdminCrossDayCloseResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "DetailNotActive:" + terminal.DetailId));
            }

            candidates = candidates.OrderBy(detail => detail.DetailId).ToList();
        }
        else
        {
            // 隐式批量：所有仍在制（Prep / Cook / Expo）且营业日早于当前营业日的明细
            candidates = await db.OrderDetails
                .Where(detail => !detail.IsDeleted
                    && (detail.WorkflowStage == WorkflowStage.Prep
                        || detail.WorkflowStage == WorkflowStage.Cook
                        || detail.WorkflowStage == WorkflowStage.Expo)
                    && detail.BusinessDate < currentBusinessDate)
                .OrderBy(detail => detail.DetailId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        var closedDetailIds = new List<Guid>();
        var outboxUids = new List<Guid>();
        if (candidates.Count > 0)
        {
            var orderIds = candidates.Select(detail => detail.OrderId).Distinct().ToList();
            var headers = await db.OrderHeaders
                .AsNoTracking()
                .Where(header => !header.IsDeleted && orderIds.Contains(header.OrderId))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var headerById = new Dictionary<Guid, OrderHeader>(headers.Count);
            foreach (var header in headers)
            {
                headerById[header.OrderId] = header;
            }

            foreach (var detail in candidates)
            {
                var remaining = QtyMath.Normalize(detail.Qty - detail.CancelledQty - detail.CompletedQty);
                if (!QtyMath.IsPositive(remaining))
                {
                    continue;
                }

                if (!headerById.TryGetValue(detail.OrderId, out var header))
                {
                    logger.LogWarning(
                        "跨日清理跳过无订单头的明细：detailId={DetailId} orderId={OrderId}",
                        detail.DetailId,
                        detail.OrderId);
                    continue;
                }

                var line = ToLineSnapshot(detail);
                var operationUid = Guid.NewGuid();
                var receipt = PosReceipts.ItemCancelled(
                    storeId,
                    line,
                    header.PosOrderNo,
                    remaining,
                    CrossDayCloseReason,
                    PosReceipts.CancelSourceCrossDayAutoClose,
                    operationUid,
                    writtenAt,
                    writtenAt);

                detail.CancelledQty = QtyMath.Normalize(detail.CancelledQty + remaining);
                detail.WorkflowStage = WorkflowStage.Closed;
                detail.StageStatus = StageStatus.Completed;
                detail.NotifyState = (int)NotifyState.Closed;
                detail.ClosedAt = writtenAt;
                detail.ClosedReason = CrossDayCloseReasonCode;
                detail.StatusUpdatedAt = writtenAt;
                detail.Version += 1;
                detail.UpdatedAt = writtenAt;
                detail.UpdatedBy = actor;

                db.OperationLogs.Add(new OperationLog
                {
                    Uid = operationUid,
                    StoreId = storeId,
                    TerminalId = null,
                    OperatorName = actor,
                    Action = ActionCrossDayClose,
                    OrderId = detail.OrderId,
                    DetailId = detail.DetailId,
                    Qty = remaining,
                    VersionAt = detail.Version,
                    IsUndoable = false,
                    ClientEventId = null,
                    AfterState = TruncateForLog($"CrossDayClose:{detail.DetailId:N}:{remaining}"),
                    Result = ResultSuccess,
                    Remark = CrossDayCloseReasonCode,
                    BusinessDate = header.BusinessDate,
                    OccurredAt = writtenAt,
                    CreatedAt = writtenAt,
                });
                db.OutboxMessages.Add(receipt);

                closedDetailIds.Add(detail.DetailId);
                outboxUids.Add(receipt.Uid);
            }
        }

        if (closedDetailIds.Count == 0)
        {
            return ApiOutcome<AdminCrossDayCloseResponse>.Ok(
                new AdminCrossDayCloseResponse(ErrorCode.Ok.ToWireName(), 0, [], []));
        }

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return ApiOutcome<AdminCrossDayCloseResponse>.Fail(ApiError.From(ErrorCode.InternalError, "WriteConflict"));
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "管理端跨日清理已入队：closed={Closed} eventType={EventType}",
            closedDetailIds.Count,
            PosReceipts.EventItemCancelled);

        return ApiOutcome<AdminCrossDayCloseResponse>.Ok(
            new AdminCrossDayCloseResponse(ErrorCode.Ok.ToWireName(), closedDetailIds.Count, closedDetailIds, outboxUids));
    }

    private async Task<string> ResolveStoreIdAsync(CancellationToken cancellationToken)
    {
        var storeId = snapshot.Store.StoreId;
        if (!string.IsNullOrEmpty(storeId))
        {
            return storeId;
        }

        return await db.StoreConfigs
            .OrderBy(config => config.Uid)
            .Select(config => config.StoreId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? string.Empty;
    }

    private async Task<(OrderHeader? Header, OrderDetail? Detail, ApiError? Error)> FindDetailAsync(
        Guid? detailId,
        string? posOrderNo,
        int? lineNo,
        CancellationToken cancellationToken)
    {
        if (detailId is { } id && id != Guid.Empty)
        {
            var detail = await db.OrderDetails
                .FirstOrDefaultAsync(row => row.DetailId == id && !row.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (detail is null)
            {
                return (null, null, ApiError.From(ErrorCode.DetailNotFound, "DetailId:" + id));
            }

            var header = await db.OrderHeaders
                .AsNoTracking()
                .FirstOrDefaultAsync(order => order.OrderId == detail.OrderId && !order.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            return header is null
                ? (null, null, ApiError.From(ErrorCode.OrderNotFound, "OrderId:" + detail.OrderId))
                : (header, detail, null);
        }

        if (string.IsNullOrWhiteSpace(posOrderNo) || lineNo is null)
        {
            return (null, null, ApiError.From(ErrorCode.ValidationFailed, "DetailIdOrPosOrderNoLineNoRequired"));
        }

        var normalizedPosOrderNo = posOrderNo.Trim();
        var headerRow = await db.OrderHeaders
            .AsNoTracking()
            .Where(order => !order.IsDeleted
                && order.PosOrderNo == normalizedPosOrderNo
                && order.OrderStatus != OrderStatus.Archived)
            .OrderBy(order => order.OrderId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (headerRow is null)
        {
            return (null, null, ApiError.From(ErrorCode.OrderNotFound, "PosOrderNo:" + normalizedPosOrderNo));
        }

        var lineNoValue = lineNo.Value;
        var detailRow = await db.OrderDetails
            .FirstOrDefaultAsync(
                row => row.OrderId == headerRow.OrderId && row.LineNo == lineNoValue && !row.IsDeleted,
                cancellationToken)
            .ConfigureAwait(false);
        return detailRow is null
            ? (null, null, ApiError.From(ErrorCode.DetailNotFound, $"PosOrderNo:{normalizedPosOrderNo}:LineNo:{lineNoValue}"))
            : (headerRow, detailRow, null);
    }

    private static ApiError? ValidateLineState(OrderDetail detail)
    {
        if (detail.WorkflowStage == WorkflowStage.Closed)
        {
            return ApiError.From(ErrorCode.DetailClosed, "LineNo:" + detail.LineNo);
        }

        if (detail.WorkflowStage == WorkflowStage.Cancelled)
        {
            return ApiError.From(ErrorCode.DetailCancelled, "LineNo:" + detail.LineNo);
        }

        return null;
    }

    private static bool IsTerminalStage(OrderDetail detail)
        => detail.WorkflowStage is WorkflowStage.Done
            or WorkflowStage.Cancelled
            or WorkflowStage.Void
            or WorkflowStage.Closed;

    private static VoidReasonCode? ResolveVoidReasonCode(int? value)
    {
        if (value is null)
        {
            return VoidReasonCode.Other;
        }

        return Enum.IsDefined(typeof(VoidReasonCode), value.Value)
            ? (VoidReasonCode)value.Value
            : null;
    }

    private static (IReadOnlyList<DishItem> Dishes, string? ErrorReason) ResolveSoldOutTargets(
        AdminSoldOutItem item,
        IReadOnlyList<DishItem> dishes,
        IReadOnlyDictionary<Guid, DishItem> dishById,
        IReadOnlyDictionary<string, DishItem> dishByCode,
        IReadOnlyDictionary<string, Guid> typeIdByCode)
    {
        if (item.DishItemId is { } dishItemId)
        {
            return dishById.TryGetValue(dishItemId, out var byId)
                ? ([byId], null)
                : ([], "TargetNotFound:DishItemId=" + dishItemId);
        }

        if (!string.IsNullOrWhiteSpace(item.ItemCode))
        {
            var itemCode = item.ItemCode.Trim();
            return dishByCode.TryGetValue(itemCode, out var byCode)
                ? ([byCode], null)
                : ([], "TargetNotFound:ItemCode=" + itemCode);
        }

        if (item.DishTypeId is { } dishTypeId)
        {
            var byTypeId = dishes.Where(dish => dish.DishTypeId == dishTypeId).ToList();
            return byTypeId.Count > 0
                ? (byTypeId, null)
                : ([], "TargetNotFound:DishTypeId=" + dishTypeId);
        }

        if (!string.IsNullOrWhiteSpace(item.TypeCode))
        {
            var typeCode = item.TypeCode.Trim();
            if (!typeIdByCode.TryGetValue(typeCode, out var typeId))
            {
                return ([], "TargetNotFound:TypeCode=" + typeCode);
            }

            var byTypeCode = dishes.Where(dish => dish.DishTypeId == typeId).ToList();
            return byTypeCode.Count > 0
                ? (byTypeCode, null)
                : ([], "TargetNotFound:TypeCode=" + typeCode);
        }

        return ([], "Target:empty");
    }

    private static string? NormalizeOptional(string? value, int maxLength, string tooLongReason, out ApiError? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            error = ApiError.From(ErrorCode.ValidationFailed, tooLongReason);
            return null;
        }

        return trimmed;
    }

    private static LineSnapshot ToLineSnapshot(OrderDetail detail) => new(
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

    private async Task ReloadProjectionAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var data = await SnapshotLoader.LoadAsync(db, now, cancellationToken).ConfigureAwait(false);
        snapshot.Load(data);
        journal.Reset(snapshot.Revision);
    }

    private async Task<bool> TrySaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateException exception)
        {
            logger.LogError(exception, "管理端出站触发写库失败（已回滚跟踪器）");
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private static ApiOutcome<AdminOutboxResponse> Fail(ErrorCode code, string? reason = null)
        => ApiOutcome<AdminOutboxResponse>.Fail(ApiError.From(code, reason));

    private static ApiOutcome<AdminSoldOutResponse> FailSoldOut(ErrorCode code, string? reason = null)
        => ApiOutcome<AdminSoldOutResponse>.Fail(ApiError.From(code, reason));

    private static ApiOutcome<AdminOutboxResponse> Ok(OutboxMessage receipt, Guid? detailId)
        => ApiOutcome<AdminOutboxResponse>.Ok(new AdminOutboxResponse(
            ErrorCode.Ok.ToWireName(),
            receipt.EventType,
            receipt.Uid,
            receipt.IdempotencyKey,
            detailId));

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
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var element = document.RootElement;
                if (element.TryGetProperty(mainLang, out var localized)
                    && localized.ValueKind == JsonValueKind.String
                    && localized.GetString() is { Length: > 0 } text)
                {
                    name = text;
                }
            }
        }
        catch (JsonException)
        {
            // 非 JSON（历史纯文本品名）：原样截断
        }

        return name.Length <= 200 ? name : name[..200];
    }

    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    private static string TruncateForLog(string value)
        => value.Length <= 200 ? value : value[..200];

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private sealed record PlannedSoldOut(DishItem Dish, SoldOutRequestItem ReceiptItem);
}

/// <summary><c>POST /api/Admin/voids</c> 请求：报损（管理端发起，KDS 填原因）。</summary>
/// <remarks>
/// 定位明细二选一：<see cref="DetailId"/>，或 <see cref="PosOrderNo"/> + <see cref="LineNo"/>。
/// </remarks>
public sealed class AdminVoidRequest
{
    /// <summary>明细 <c>Uid</c>（二选一之首选）。</summary>
    public Guid? DetailId { get; init; }

    /// <summary>POS 订单号（未给 DetailId 时与 LineNo 一起定位明细）。</summary>
    public string? PosOrderNo { get; init; }

    /// <summary>POS 行号（未给 DetailId 时使用）。</summary>
    public int? LineNo { get; init; }

    /// <summary>本次报损份数（必须为正，且 ≤ CompletedQty − 已报损份数）。</summary>
    public decimal VoidQty { get; init; }

    /// <summary>报损原因序号（KDS 号段 <c>VoidReasonCode</c>：10/20/30/40/50/60/70/99；缺省 = 99 其它）。</summary>
    public int? VoidReasonCode { get; init; }

    /// <summary>报损备注（可选，≤200）。</summary>
    public string? VoidRemark { get; init; }

    /// <summary>操作人（可选，≤64）。</summary>
    public string? VoidedBy { get; init; }
}

/// <summary><c>POST /api/Admin/unable-to-cook</c> 请求：做不了 / 沽清申请（不改数量，请 POS 决定是否退菜）。</summary>
public sealed class AdminUnableToCookRequest
{
    /// <summary>明细 <c>Uid</c>（二选一之首选）。</summary>
    public Guid? DetailId { get; init; }

    /// <summary>POS 订单号（未给 DetailId 时与 LineNo 一起定位明细）。</summary>
    public string? PosOrderNo { get; init; }

    /// <summary>POS 行号（未给 DetailId 时使用）。</summary>
    public int? LineNo { get; init; }

    /// <summary>原因自由文本（必填，≤200）。</summary>
    public string? Reason { get; init; }

    /// <summary>发起人（可选，≤64）。</summary>
    public string? RequestedBy { get; init; }
}

/// <summary><c>POST /api/Admin/soldouts</c> 请求：发起沽清申请 / 通知。</summary>
public sealed class AdminSoldOutRequest
{
    /// <summary>沽清目标（至少 1 项）。</summary>
    public IReadOnlyList<AdminSoldOutItem>? Items { get; init; }

    /// <summary>可选关联订单号（通常缺省）。</summary>
    public string? PosOrderNo { get; init; }

    /// <summary>沽清原因序号（0/10/20/30/40/50/99；可选）。</summary>
    public int? ReasonCode { get; init; }

    /// <summary>备注（可选，≤200）。</summary>
    public string? Remark { get; init; }

    /// <summary>发起人（可选，≤64）。</summary>
    public string? RequestedBy { get; init; }
}

/// <summary>沽清目标（品项 / 品类 + 时效）。</summary>
public sealed class AdminSoldOutItem
{
    /// <summary>品项 <c>Uid</c>。</summary>
    public Guid? DishItemId { get; init; }

    /// <summary>品项编码。</summary>
    public string? ItemCode { get; init; }

    /// <summary>品类 <c>Uid</c>。</summary>
    public Guid? DishTypeId { get; init; }

    /// <summary>品类编码。</summary>
    public string? TypeCode { get; init; }

    /// <summary>时效类型：<c>UntilManual</c>（默认）/ <c>UntilTime</c> / <c>LimitedQty</c>。</summary>
    public string? SoldOutType { get; init; }

    /// <summary>限量份数（仅 <c>LimitedQty</c>，必须为正数）。</summary>
    public decimal? LimitQty { get; init; }

    /// <summary>预定恢复时刻（仅 <c>UntilTime</c>）。</summary>
    public DateTimeOffset? EndAt { get; init; }
}

/// <summary><c>POST /api/Admin/crossday/close</c> 请求：跨日清理（省略 <c>DetailIds</c> = 清理全部跨营业日未完成明细）。</summary>
public sealed class AdminCrossDayCloseRequest
{
    /// <summary>要清理的明细 <c>Uid</c> 列表；空/省略 = 全部营业日早于当前营业日的在制明细。</summary>
    public IReadOnlyList<Guid>? DetailIds { get; init; }

    /// <summary>清理人（可选，≤64）。</summary>
    public string? ClosedBy { get; init; }
}

/// <summary>管理端出站触发响应（单条回执）：<c>ErrorCode=OK</c> + 入队回执标识。</summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="EventType">出站事件类型（<c>Item.Void</c> / <c>Item.UnableToCook</c> / <c>Item.SoldOutRequest</c>）。</param>
/// <param name="OutboxUid">Outbox 行 <c>Uid</c>。</param>
/// <param name="IdempotencyKey">Outbox 幂等键。</param>
/// <param name="DetailId">涉及的明细 <c>Uid</c>（菜单动作 / 沽清为 <see langword="null"/>）。</param>
public sealed record AdminOutboxResponse(
    string ErrorCode,
    string EventType,
    Guid OutboxUid,
    string IdempotencyKey,
    Guid? DetailId);

/// <summary>管理端跨日清理响应：清理条数 + 各条明细与 Outbox <c>Uid</c>。</summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="ClosedCount">本次清理的明细数。</param>
/// <param name="DetailIds">被清理的明细 <c>Uid</c> 列表。</param>
/// <param name="OutboxUids">入队的 <c>Item.Cancelled</c> 回执 <c>Uid</c> 列表（与 DetailIds 一一对应）。</param>
public sealed record AdminCrossDayCloseResponse(
    string ErrorCode,
    int ClosedCount,
    IReadOnlyList<Guid> DetailIds,
    IReadOnlyList<Guid> OutboxUids);
