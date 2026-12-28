namespace Kds.Api.Services;

using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Api.Realtime;
using Kds.Api.Reporting;
using Kds.Api.Snapshot;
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
    ILogger<AdminOutboxService> logger,
    ReportDirtyTracker dirtyTracker)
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
    private const string SoldOutRequestedFromKds = "Kds";
    private const string ReasonTerminalNotFound = "TerminalNotFound";
    private const string ReasonDeviceKeyMismatch = "DeviceKeyMismatch";
    private const string ReasonEnableOperateDisabled = "EnableOperateDisabled";
    private const string ReasonSupportsUnableToCook = "SupportsUnableToCook";
    /// <summary>跨日清理原因闭集（设计 §9.2 / §9.3）：管理端手工关闭。</summary>
    public const string ClosedReasonManual = "CrossDayManual";

    /// <summary>跨日清理原因闭集（设计 §9.2 / §9.3）：自动策略关闭。</summary>
    public const string ClosedReasonAutoClose = "CrossDayAutoClose";

    /// <summary>跨日自动策略操作人（维护宿主 P0 钩子触发）。</summary>
    public const string CrossDaySystemActor = "System";

    private const string CrossDayCloseReason = "跨日未完成自动清理";
    private const string WireCodeSoldOutPosOnly = "SOLD_OUT_POS_ONLY";
    private const string WireCodeSoldOutAlreadyActive = "SOLD_OUT_ALREADY_ACTIVE";
    private const string SoldOutAlreadyActiveText = "该菜品已在沽清中";
    private const int ReasonMaxLength = 200;
    private const int RemarkMaxLength = 200;
    private const int OperatorMaxLength = 64;
    private const string ActionItemVoidReason = "ItemVoidReason";
    private const string FilterAll = "all";
    private const int KeywordMaxLength = 64;
    private const int DefaultPageSize = 100;
    private const int MaxPageSize = 200;
    private const string ReasonMutuallyExclusiveFilters = "MutuallyExclusiveFilters";
    private const string ReasonInvalidBusinessDate = "InvalidBusinessDate";
    private const string ReasonKeywordTooLong = "KeywordTooLong";
    private const string ReasonInvalidPage = "InvalidPage";
    private const string ReasonInvalidPageSize = "InvalidPageSize";
    private const string ReasonVoidReasonCodeRequired = "VoidReasonCodeRequired";
    private const string ReasonVoidRemarkRequired = "VoidRemarkRequired";
    private const string ReasonVoidRemarkTooLong = "VoidRemarkTooLong";

    private const string VoidFromClause = "FROM OrderDetail d INNER JOIN OrderHeader h ON h.OrderId = d.OrderId ";

    private const string VoidSelectColumns =
        "d.DetailId AS DetailId, d.OrderId AS OrderId, h.PosOrderNo AS PosOrderNo, d.TableNo AS TableNo,"
        + " d.LineNo AS LineNo, d.DishItemId AS DishItemId, d.DishName AS DishName, d.Qty AS Qty,"
        + " d.CompletedQty AS CompletedQty, d.CancelledQty AS CancelledQty, d.VoidQty AS VoidQty,"
        + " d.VoidReasonCode AS VoidReasonCode, d.VoidRemark AS VoidRemark, d.VoidAt AS VoidAt,"
        + " d.VoidBy AS VoidBy, d.WorkflowStage AS WorkflowStage, d.BusinessDate AS BusinessDate";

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

        // 设计 §5.5.3 规则 2：最终原因 = 99（其它）必须带备注（空/空白等同未给）
        if (reasonCode.Value == VoidReasonCode.Other && remark is null)
        {
            return Fail(ErrorCode.ValidationFailed, ReasonVoidRemarkRequired);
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

            // 清零挂点（设计 §9.1）：报损进入终态 Void → 跨日标记清零
            detailRow.IsCrossDay = false;
            detailRow.CrossDayDays = 0;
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

        // 报表 L3 脏日挂点（设计 §4.5，只登记不改业务）：管理端报损改的是 detailRow.BusinessDate 营业日 → 登记脏日（当日忽略）。
        dirtyTracker.Mark(
            detailRow.BusinessDate,
            await ResolveTodayBusinessDateAsync(now, cancellationToken).ConfigureAwait(false));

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

        if (!posCapabilities.Value.SupportsUnableToCook)
        {
            return Fail(ErrorCode.PosCapabilityUnsupported, ReasonSupportsUnableToCook);
        }

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var (header, detail, lookupError) = await FindDetailAsync(
            request.DetailId, request.PosOrderNo, request.LineNo, cancellationToken).ConfigureAwait(false);
        if (lookupError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(lookupError);
        }

        return await UnableToCookCoreAsync(
            header!,
            detail!,
            request.Reason,
            request.RequestedBy,
            terminalId: null,
            clientEventId: null,
            now,
            storeId,
            OperatorFallback,
            defaultRequestedByToFallback: false,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 屏端「做不了」（<c>POST /api/Terminal/{terminalId}/UnableToCook</c> 与离线别名 <c>Action=ItemUnableToCook</c>；设计 §9.1）。
    /// </summary>
    /// <param name="terminalId">发起屏 <c>Uid</c>（REST 路径里的 <c>terminalId</c>）。</param>
    /// <param name="deviceKeyHeader"><c>X-Kds-DeviceKey</c> 头原值（终端未配置 DeviceKey 时放行）。</param>
    /// <param name="request">做不了请求（<c>DetailId</c> 或 <c>PosOrderNo</c>+<c>LineNo</c>；<c>Reason</c> 必填；<c>RequestedBy</c> 缺省 = 屏 <c>TerminalCode</c>）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// 鉴权 D11（终端存在 → 启用 → DeviceKey → EnableOperate，口径对齐 <c>PUT /api/Terminal/{id}/CardRows</c>）→
    /// 能力位 <c>SupportsUnableToCook=false</c> → <c>409 POS_CAPABILITY_UNSUPPORTED</c> → 与
    /// <see cref="UnableToCookAsync"/> 共用 <see cref="UnableToCookCoreAsync"/>（**不复制业务逻辑**，**不改任何数量**）。
    /// </remarks>
    public async Task<ApiOutcome<AdminOutboxResponse>> UnableToCookFromTerminalAsync(
        Guid terminalId,
        string? deviceKeyHeader,
        TerminalUnableToCookRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var (terminal, authError) = AuthorizeTerminalOperate(terminalId, deviceKeyHeader);
        if (authError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(authError);
        }

        if (!posCapabilities.Value.SupportsUnableToCook)
        {
            return Fail(ErrorCode.PosCapabilityUnsupported, ReasonSupportsUnableToCook);
        }

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var (header, detail, lookupError) = await FindDetailAsync(
            request.DetailId, request.PosOrderNo, request.LineNo, cancellationToken).ConfigureAwait(false);
        if (lookupError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(lookupError);
        }

        return await UnableToCookCoreAsync(
            header!,
            detail!,
            request.Reason,
            request.RequestedBy,
            terminalId,
            request.ClientEventId,
            now,
            storeId,
            terminal!.TerminalCode,
            defaultRequestedByToFallback: true,
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 「做不了」业务体（管理端 / 屏端 / 离线别名唯一一份；设计 §9.1）：校验原因与发起人 → 行状态 → 写
    /// <c>OperationLog(Action="ItemUnableToCook")</c> + 入队 <c>Item.UnableToCook</c>（同事务）；**不改任何数量**（PRD §4.7.2）。
    /// </summary>
    private async Task<ApiOutcome<AdminOutboxResponse>> UnableToCookCoreAsync(
        OrderHeader header,
        OrderDetail detail,
        string? reasonRaw,
        string? requestedByRaw,
        Guid? terminalId,
        Guid? clientEventId,
        DateTimeOffset now,
        string storeId,
        string fallbackOperator,
        bool defaultRequestedByToFallback,
        CancellationToken cancellationToken)
    {
        var reason = reasonRaw?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            return Fail(ErrorCode.ValidationFailed, "ReasonRequired");
        }

        if (reason.Length > ReasonMaxLength)
        {
            return Fail(ErrorCode.ValidationFailed, "ReasonTooLong");
        }

        var requestedBy = NormalizeOptional(requestedByRaw, OperatorMaxLength, "RequestedByTooLong", out var operatorError);
        if (operatorError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(operatorError);
        }

        if (requestedBy is null && defaultRequestedByToFallback)
        {
            // 屏端缺省发起人 = 屏 TerminalCode（设计 §9.1 定稿：屏级操作无登录态）
            requestedBy = ClampOperator(fallbackOperator);
        }

        var stateError = ValidateLineState(detail);
        if (stateError is not null)
        {
            return ApiOutcome<AdminOutboxResponse>.Fail(stateError);
        }

        var writtenAt = TruncateToSeconds(now);
        var line = ToLineSnapshot(detail);
        var operationUid = Guid.NewGuid();
        var receipt = PosReceipts.ItemUnableToCook(
            storeId,
            line,
            header.PosOrderNo,
            reason,
            requestedBy,
            operationUid,
            writtenAt,
            writtenAt);

        db.OperationLogs.Add(new OperationLog
        {
            Uid = operationUid,
            StoreId = storeId,
            TerminalId = terminalId,
            OperatorName = requestedBy ?? fallbackOperator,
            Action = ActionItemUnableToCook,
            OrderId = header.OrderId,
            DetailId = detail.DetailId,
            Qty = null,
            VersionAt = detail.Version,
            IsUndoable = false,
            ClientEventId = clientEventId,
            AfterState = TruncateForLog($"UnableToCook:{detail.DetailId:N}:{reason}"),
            Result = ResultSuccess,
            Remark = header.PosOrderNo,
            BusinessDate = header.BusinessDate,
            OccurredAt = writtenAt,
            CreatedAt = writtenAt,
        });
        db.OutboxMessages.Add(receipt);

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return Fail(ErrorCode.InternalError, "WriteConflict");
        }

        logger.LogInformation(
            "「做不了」已入队：detailId={DetailId} lineNo={LineNo} terminalId={TerminalId} reason={Reason} eventType={EventType}",
            detail.DetailId,
            detail.LineNo,
            terminalId,
            reason,
            receipt.EventType);

        return Ok(receipt, detail.DetailId);
    }

    /// <summary>
    /// 屏端写端点鉴权（D11）：终端不存在 → <c>401 UNAUTHORIZED</c>（<c>TerminalNotFound</c>）；停用 →
    /// <c>403 TERMINAL_DISABLED</c>；<c>DeviceKey</c> 已配置须 <c>Ordinal</c> 等值（<c>401 UNAUTHORIZED</c> <c>DeviceKeyMismatch</c>）→
    /// <c>EnableOperate=false</c> → <c>403 TERMINAL_NOT_ALLOWED</c>（<c>EnableOperateDisabled</c>）。
    /// </summary>
    private (TerminalState? Terminal, ApiError? Error) AuthorizeTerminalOperate(Guid terminalId, string? deviceKeyHeader)
    {
        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            logger.LogWarning("屏端写端点拒绝：terminalId={TerminalId} 不存在", terminalId);
            return (null, ApiError.From(ErrorCode.Unauthorized, ReasonTerminalNotFound));
        }

        if (!terminal.IsEnabled)
        {
            logger.LogWarning("屏端写端点拒绝：terminalId={TerminalId} 已停用", terminalId);
            return (null, ApiError.From(ErrorCode.TerminalDisabled));
        }

        if (!string.IsNullOrWhiteSpace(terminal.DeviceKey)
            && (string.IsNullOrWhiteSpace(deviceKeyHeader)
                || !string.Equals(terminal.DeviceKey, deviceKeyHeader, StringComparison.Ordinal)))
        {
            logger.LogWarning("屏端写端点拒绝：terminalId={TerminalId} 的 deviceKey 不匹配", terminalId);
            return (null, ApiError.From(ErrorCode.Unauthorized, ReasonDeviceKeyMismatch));
        }

        if (!terminal.EnableOperate)
        {
            logger.LogWarning("屏端写端点拒绝：terminalId={TerminalId} 无操作权限（EnableOperate=false）", terminalId);
            return (null, ApiError.From(ErrorCode.TerminalNotAllowed, ReasonEnableOperateDisabled));
        }

        return (terminal, null);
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

        return await SoldOutCoreAsync(request, now, SoldOutRequestedFromAdmin, OperatorFallback, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>屏端沽清（<c>POST /api/Terminal/{terminalId}/SoldOut</c>；设计 §9.2）：鉴权 D11 → 复用 <see cref="SoldOutCoreAsync"/>，仅 <c>RequestedFrom="Kds"</c>。</summary>
    /// <param name="terminalId">发起屏 <c>Uid</c>（REST 路径里的 <c>terminalId</c>）。</param>
    /// <param name="deviceKeyHeader"><c>X-Kds-DeviceKey</c> 头原值（终端未配置 DeviceKey 时放行）。</param>
    /// <param name="request">沽清请求（同 <see cref="AdminSoldOutRequest"/> 形状；<c>PosOrderNo</c> 恒省略；<c>RequestedBy</c> 缺省 = 屏 <c>TerminalCode</c>）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// 分流与校验完全复用核心：<c>PosOnly</c> → <c>409 SOLD_OUT_POS_ONLY</c>；<c>SupportsSoldOut=false</c> → 本地生效
    /// <c>LocalOnly=true</c>（无 Outbox）；<c>KdsDirect</c> → Active + <c>Mode=Notify</c>；<c>PosConfirm</c> → Requested。
    /// </remarks>
    public async Task<ApiOutcome<AdminSoldOutResponse>> SoldOutFromTerminalAsync(
        Guid terminalId,
        string? deviceKeyHeader,
        AdminSoldOutRequest request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var (terminal, authError) = AuthorizeTerminalOperate(terminalId, deviceKeyHeader);
        if (authError is not null)
        {
            return ApiOutcome<AdminSoldOutResponse>.Fail(authError);
        }

        // 屏端发起人缺省 = 屏 TerminalCode（设计 §9.2）；PosOrderNo 屏端恒省略，不透传
        var terminalRequest = new AdminSoldOutRequest
        {
            Items = request.Items,
            PosOrderNo = null,
            ReasonCode = request.ReasonCode,
            Remark = request.Remark,
            RequestedBy = string.IsNullOrWhiteSpace(request.RequestedBy)
                ? ClampOperator(terminal!.TerminalCode)
                : request.RequestedBy,
        };

        return await SoldOutCoreAsync(terminalRequest, now, SoldOutRequestedFromKds, terminal!.TerminalCode, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>沽清业务核（管理端 / 屏端唯一一份；设计 §5.2）：V4–V12 校验 → Active 冲突 → 分流 → 收口旧 Requested → 写库/入队。</summary>
    private async Task<ApiOutcome<AdminSoldOutResponse>> SoldOutCoreAsync(
        AdminSoldOutRequest request,
        DateTimeOffset now,
        string requestedFrom,
        string fallbackActor,
        CancellationToken cancellationToken)
    {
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
        var actor = requestedBy ?? fallbackActor;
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
                RequestedFrom = requestedFrom,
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
            "沽清已写入：mode={Mode} from={RequestedFrom} localOnly={LocalOnly} createsActive={CreatesActive} dishes={Dishes} staleRequestedClosed={Closed} eventType={EventType}",
            soldOutMode,
            requestedFrom,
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

    /// <summary>
    /// 屏端沽清候选（<c>GET /api/Terminal/{terminalId}/SoldOutCandidates</c>；设计 §9.2）：**快照 0 查库**。
    /// </summary>
    /// <param name="terminalId">终端 <c>Uid</c>（REST 路径里的 <c>terminalId</c>）。</param>
    /// <remarks>
    /// 集合 = 快照 <c>Dishes</c> 中 <c>IsEnabled &amp;&amp; !IsSoldOut</c> 且命中本屏档口反选（<c>StationMatcher</c>，与作业屏
    /// <c>RowVisibility</c> 同一口径：档口屏未绑档口 = 空集，综合屏未绑档口 = 不约束）；<c>SoldOutPending</c> /
    /// <c>LimitedRemaining</c> 取快照 <c>SoldOutByDish</c>（Active 限量记录 <c>max(0, LimitQty−SoldQty)</c>，无则 <see langword="null"/>）。
    /// 终端不存在 → <c>401 UNAUTHORIZED</c>（<c>TerminalNotFound</c>）；停用 → <c>403 TERMINAL_DISABLED</c>。
    /// </remarks>
    public ApiOutcome<SoldOutCandidatesResponse> GetSoldOutCandidates(Guid terminalId)
    {
        if (!snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            return ApiOutcome<SoldOutCandidatesResponse>.Fail(ErrorCode.Unauthorized, ReasonTerminalNotFound);
        }

        if (!terminal.IsEnabled)
        {
            return ApiOutcome<SoldOutCandidatesResponse>.Fail(ErrorCode.TerminalDisabled);
        }

        var stationRules = snapshot.Stations.Select(station => station.Rule).ToList();
        var items = new List<SoldOutCandidateItem>();
        foreach (var dish in snapshot.Dishes)
        {
            if (!dish.IsEnabled || dish.IsSoldOut)
            {
                continue;
            }

            if (!MatchesTerminalStations(terminal, stationRules, dish))
            {
                continue;
            }

            snapshot.TryGetSoldOut(dish.Uid, out var soldOutState);
            items.Add(new SoldOutCandidateItem(
                dish.Uid,
                dish.ItemCode,
                dish.Name,
                dish.DishTypeId,
                dish.IsSoldOut,
                soldOutState?.Pending ?? false,
                soldOutState?.LimitedRemaining));
        }

        items.Sort((left, right) =>
        {
            var byCode = string.Compare(left.ItemCode, right.ItemCode, StringComparison.Ordinal);
            return byCode != 0 ? byCode : left.DishItemId.CompareTo(right.DishItemId);
        });

        return ApiOutcome<SoldOutCandidatesResponse>.Ok(
            new SoldOutCandidatesResponse(ErrorCode.Ok.ToWireName(), items));
    }

    /// <summary>品项是否命中本屏档口反选（与 <c>RowVisibility.CheckStations</c> 同口径）。</summary>
    private static bool MatchesTerminalStations(
        TerminalState terminal,
        IReadOnlyList<StationRule> stationRules,
        DishState dish)
    {
        if (terminal.StationIds.Count == 0)
        {
            // 综合屏档口维度不约束；档口屏未绑档口 = 永远无数据
            return terminal.Type == TerminalType.Composite;
        }

        foreach (var rule in StationMatcher.Match(stationRules, dish.Identity))
        {
            if (terminal.StationIds.Contains(rule.StationId))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>管理端跨日清理（<c>POST /api/Admin/crossday/close</c> → 出站 <c>Item.Cancelled</c>，<c>IsFullCancel=true</c>）。</summary>
    /// <param name="request">跨日清理请求（<c>DetailIds</c> 省略/为空 = 清理全部跨营业日未完成明细）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// 设计 <c>docs/Design/archive-businessday-logs.md</c> §9.5（C7/C8）：管理端手工清理恒 <c>ClosedReason=CrossDayManual</c>
    /// （<see cref="AdminCrossDayCloseRequest.Reason"/> 仅供内部/自动策略使用，HTTP 忽略）；隐式批量候选 =
    /// <c>WorkflowStage NOT IN (Done, Cancelled, Void, Closed)</c>（含 <c>Pending</c>，C9）。
    /// </remarks>
    public async Task<ApiOutcome<AdminCrossDayCloseResponse>> CrossDayCloseAsync(
        AdminCrossDayCloseRequest? request,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var (_, today) = await ResolveBusinessDayAsync(now, cancellationToken).ConfigureAwait(false);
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
            // 隐式批量（C9）：所有营业日早于当前营业日且非终态的明细（含 Pending，不再只限 Prep/Cook/Expo）
            candidates = await db.OrderDetails
                .Where(detail => !detail.IsDeleted
                    && detail.BusinessDate < today
                    && detail.WorkflowStage != WorkflowStage.Done
                    && detail.WorkflowStage != WorkflowStage.Cancelled
                    && detail.WorkflowStage != WorkflowStage.Void
                    && detail.WorkflowStage != WorkflowStage.Closed)
                .OrderBy(detail => detail.DetailId)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return await CloseCrossDayCandidatesAsync(
            candidates, actor, ClosedReasonManual, today, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 跨日自动关闭（设计 §9.2 <c>AutoClose</c> 策略）：复用 <see cref="CrossDayCloseAsync"/> 同一核心
    /// （<c>ClosedReason=CrossDayAutoClose</c>、<c>OperatorName=System</c>）。
    /// </summary>
    /// <param name="thresholdDays">阈值 <c>CrossDayAutoCloseDays</c>（≤0 = 不自动关）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminCrossDayCloseResponse>> CrossDayAutoCloseAsync(
        int thresholdDays,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (thresholdDays <= 0)
        {
            return ApiOutcome<AdminCrossDayCloseResponse>.Ok(
                new AdminCrossDayCloseResponse(ErrorCode.Ok.ToWireName(), 0, [], []));
        }

        var (_, today) = await ResolveBusinessDayAsync(now, cancellationToken).ConfigureAwait(false);
        var candidates = await db.OrderDetails
            .Where(detail => !detail.IsDeleted
                && detail.IsCrossDay
                && detail.CrossDayDays >= thresholdDays
                && detail.WorkflowStage != WorkflowStage.Done
                && detail.WorkflowStage != WorkflowStage.Cancelled
                && detail.WorkflowStage != WorkflowStage.Void
                && detail.WorkflowStage != WorkflowStage.Closed)
            .OrderBy(detail => detail.DetailId)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return await CloseCrossDayCandidatesAsync(
            candidates, CrossDaySystemActor, ClosedReasonAutoClose, today, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>跨日关闭核心（手工 / 自动共用；设计 §9.5）。</summary>
    private async Task<ApiOutcome<AdminCrossDayCloseResponse>> CloseCrossDayCandidatesAsync(
        List<OrderDetail> candidates,
        string actor,
        string closedReason,
        DateOnly today,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (closedReason is not (ClosedReasonManual or ClosedReasonAutoClose))
        {
            return ApiOutcome<AdminCrossDayCloseResponse>.Fail(
                ApiError.From(ErrorCode.ValidationFailed, "UnknownClosedReason:" + closedReason));
        }

        var writtenAt = TruncateToSeconds(now);
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        var closedDetailIds = new List<Guid>();
        var outboxUids = new List<Guid>();
        var closedBusinessDates = new HashSet<DateOnly>();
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

                var fromStage = detail.WorkflowStage;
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
                detail.ClosedReason = closedReason;
                detail.IsCrossDay = true;
                detail.CrossDayDays = BusinessDay.CrossDayDays(today, detail.BusinessDate);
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
                    Stage = fromStage,
                    FromStage = fromStage,
                    ToStage = WorkflowStage.Closed,
                    Qty = remaining,
                    VersionAt = detail.Version,
                    IsUndoable = false,
                    ClientEventId = null,
                    AfterState = TruncateForLog($"CrossDayClose:{detail.DetailId:N}:{FormatQty(remaining)}:{closedReason}"),
                    Result = ResultSuccess,
                    Remark = closedReason,
                    BusinessDate = detail.BusinessDate,
                    OccurredAt = writtenAt,
                    CreatedAt = writtenAt,
                });
                db.OutboxMessages.Add(receipt);

                closedDetailIds.Add(detail.DetailId);
                outboxUids.Add(receipt.Uid);
                closedBusinessDates.Add(detail.BusinessDate);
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

        // 报表 L3 脏日挂点（设计 §4.5，只登记不改业务）：跨日关闭改的是历史营业日明细 → 逐营业日登记脏日（当日忽略）。
        foreach (var businessDate in closedBusinessDates)
        {
            dirtyTracker.Mark(businessDate, today);
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "跨日清理已入队：closed={Closed} reason={Reason} eventType={EventType}",
            closedDetailIds.Count,
            closedReason,
            PosReceipts.EventItemCancelled);

        return ApiOutcome<AdminCrossDayCloseResponse>.Ok(
            new AdminCrossDayCloseResponse(ErrorCode.Ok.ToWireName(), closedDetailIds.Count, closedDetailIds, outboxUids));
    }

    /// <summary>解析有效营业日（<c>max(BusinessDateOf(now), lastSwitch)</c>；设计 §8.1 / C20）。</summary>
    private async Task<(StoreConfig? StoreConfig, DateOnly Today)> ResolveBusinessDayAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var startHour = storeConfig?.BusinessDayStartHour ?? 6;
        var lastSwitch = await FindLastBusinessDaySwitchAsync(cancellationToken).ConfigureAwait(false);
        return (storeConfig, BusinessDay.EffectiveToday(now, startHour, lastSwitch));
    }

    /// <summary>最近一次营业日切换标记（<c>OperationLog(Action='BusinessDaySwitch')</c> 的最大 <c>BusinessDate</c>）。</summary>
    private async Task<DateOnly?> FindLastBusinessDaySwitchAsync(CancellationToken cancellationToken)
        => await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.Action == "BusinessDaySwitch" && log.BusinessDate != null)
            .OrderByDescending(log => log.BusinessDate)
            .Select(log => log.BusinessDate)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>
    /// <c>GET /api/Admin/Voids</c>：报损候选 / 报损记录 / 待归因（三用一表；设计 §5.5.1）。
    /// </summary>
    /// <param name="businessDate"><c>yyyy-MM-dd</c> 或 <c>all</c>；缺省 = 当前营业日（<c>BusinessDayStartHour</c> 口径）。</param>
    /// <param name="keyword">关键字（trim，≤64；对 <c>DishName</c> / <c>PosOrderNo</c> / <c>TableNo</c> 包含）。</param>
    /// <param name="voidableOnly"><see langword="true"/> = 报损表单候选行（<c>CompletedQty−VoidQty&gt;0</c> 且非终态）。</param>
    /// <param name="reasonPending"><see langword="true"/> = POS 发起报损待归因（<c>VoidQty&gt;0</c> 且 <c>VoidReasonCode IS NULL</c>）。</param>
    /// <param name="page">页码（≥1；缺省 1；&lt;1 → 400 <c>InvalidPage</c>）。</param>
    /// <param name="pageSize">每页条数（1..200；缺省 100；&gt;200 夹到 200；&lt;1 → 400 <c>InvalidPageSize</c>）。</param>
    /// <param name="now">Master 时钟当前时刻（缺省营业日基准）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// <para>
    /// 过滤语义：<c>voidableOnly</c> 与 <c>reasonPending</c> 互斥（都给 → 400 <c>MutuallyExclusiveFilters</c>）；
    /// 两个都不给 = 报损记录（<c>VoidQty &gt; 0</c>）。
    /// </para>
    /// <para>
    /// 排序 <c>BusinessDate DESC, PosOrderNo ASC, LineNo ASC</c>（**不按 <c>DateTimeOffset</c> 列排序**——SQLite 下文本序与时间序不一致）。
    /// 读路径 Dapper 原文 SQL；分页子句按 provider 选（SQLite <c>LIMIT/OFFSET</c> / SQL Server <c>OFFSET…FETCH</c>）。
    /// 数量比较先 <c>CAST(… AS REAL)</c>：SQLite 把 <c>decimal</c> 存 TEXT，直接 <c>&gt; 0</c> 会按文本序比较。
    /// </para>
    /// </remarks>
    public async Task<ApiOutcome<AdminListResponse<AdminVoidLineDto>>> GetVoidsAsync(
        string? businessDate,
        string? keyword,
        bool? voidableOnly,
        bool? reasonPending,
        int? page,
        int? pageSize,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var onlyVoidable = voidableOnly == true;
        var onlyPending = reasonPending == true;
        if (onlyVoidable && onlyPending)
        {
            return FailVoidList(ErrorCode.ValidationFailed, ReasonMutuallyExclusiveFilters);
        }

        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);

        string? dateFilter;
        if (string.IsNullOrWhiteSpace(businessDate))
        {
            dateFilter = BusinessDateOf(now, storeConfig?.BusinessDayStartHour ?? 6)
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        else if (string.Equals(businessDate.Trim(), FilterAll, StringComparison.OrdinalIgnoreCase))
        {
            dateFilter = null;
        }
        else if (DateOnly.TryParseExact(
                     businessDate.Trim(),
                     "yyyy-MM-dd",
                     CultureInfo.InvariantCulture,
                     DateTimeStyles.None,
                     out var parsedDate))
        {
            dateFilter = parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        else
        {
            return FailVoidList(ErrorCode.ValidationFailed, ReasonInvalidBusinessDate);
        }

        var trimmedKeyword = keyword?.Trim();
        if (!string.IsNullOrEmpty(trimmedKeyword) && trimmedKeyword.Length > KeywordMaxLength)
        {
            return FailVoidList(ErrorCode.ValidationFailed, ReasonKeywordTooLong);
        }

        var pageNumber = 1;
        if (page is { } requestedPage)
        {
            if (requestedPage < 1)
            {
                return FailVoidList(ErrorCode.ValidationFailed, ReasonInvalidPage);
            }

            pageNumber = requestedPage;
        }

        var size = DefaultPageSize;
        if (pageSize is { } requestedSize)
        {
            if (requestedSize < 1)
            {
                return FailVoidList(ErrorCode.ValidationFailed, ReasonInvalidPageSize);
            }

            size = Math.Min(requestedSize, MaxPageSize);
        }

        var parameters = new DynamicParameters();
        parameters.Add("@StoreId", storeId);
        var where = new StringBuilder("WHERE d.IsDeleted = 0 AND h.IsDeleted = 0 AND h.StoreId = @StoreId");
        if (dateFilter is not null)
        {
            where.Append(" AND d.BusinessDate = @BusinessDate");
            parameters.Add("@BusinessDate", dateFilter);
        }

        if (onlyVoidable)
        {
            // 报损表单候选行：CompletedQty − VoidQty > 0 且非终态
            where.Append(" AND CAST(d.CompletedQty AS REAL) - CAST(d.VoidQty AS REAL) > 0");
            where.Append(" AND d.WorkflowStage NOT IN ('Void', 'Cancelled', 'Closed')");
        }
        else if (onlyPending)
        {
            // POS 发起报损未带原因：待归因
            where.Append(" AND CAST(d.VoidQty AS REAL) > 0 AND d.VoidReasonCode IS NULL");
        }
        else
        {
            where.Append(" AND CAST(d.VoidQty AS REAL) > 0");
        }

        if (!string.IsNullOrEmpty(trimmedKeyword))
        {
            where.Append(
                " AND (d.DishName LIKE @Keyword ESCAPE '\\'"
                + " OR h.PosOrderNo LIKE @Keyword ESCAPE '\\'"
                + " OR d.TableNo LIKE @Keyword ESCAPE '\\')");
            parameters.Add("@Keyword", "%" + EscapeLike(trimmedKeyword) + "%");
        }

        var whereSql = where.ToString();
        var connection = db.Database.GetDbConnection();
        var total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) {VoidFromClause}{whereSql}",
                parameters,
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var items = new List<AdminVoidLineDto>();
        var skip = (pageNumber - 1) * size;
        if (total > 0 && skip < total)
        {
            var paging = db.Database.IsSqlite()
                ? " LIMIT @PageSize OFFSET @Skip"
                : " OFFSET @Skip ROWS FETCH NEXT @PageSize ROWS ONLY";
            parameters.Add("@PageSize", size);
            parameters.Add("@Skip", skip);

            var rows = await connection.QueryAsync<VoidLineRow>(new CommandDefinition(
                    $"SELECT {VoidSelectColumns} {VoidFromClause}{whereSql}"
                    + $" ORDER BY d.BusinessDate DESC, h.PosOrderNo ASC, d.LineNo ASC, d.DetailId ASC{paging}",
                    parameters,
                    cancellationToken: cancellationToken))
                .ConfigureAwait(false);
            foreach (var row in rows)
            {
                items.Add(ToVoidDto(row));
            }
        }

        return ApiOutcome<AdminListResponse<AdminVoidLineDto>>.Ok(
            new AdminListResponse<AdminVoidLineDto>(ErrorCode.Ok.ToWireName(), total, items));
    }

    /// <summary>
    /// <c>POST /api/Admin/voids/{detailId:guid}/Reason</c>：补填 / 纠正报损原因（设计 §5.5.2）。
    /// </summary>
    /// <param name="detailId">明细 <c>Uid</c>。</param>
    /// <param name="request">原因 + 备注（备注空 = 不改现值）。</param>
    /// <param name="actor">操作人（管理端会话账号；空 → <c>Admin</c>）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <remarks>
    /// <list type="bullet">
    /// <item>校验：缺省 → <c>VoidReasonCodeRequired</c>；不在枚举 → <c>UnknownVoidReasonCode:{n}</c>；
    /// <c>99</c> 且备注空 → <c>VoidRemarkRequired</c>；备注 &gt;200 → <c>VoidRemarkTooLong</c>。</item>
    /// <item>状态：明细不存在 / 软删 → 404 <c>DETAIL_NOT_FOUND</c>；<c>VoidQty &lt;= 0</c> → 409 <c>VOID_NOT_FOUND</c>。</item>
    /// <item>写入：<c>VoidReasonCode</c> +（非空才写）<c>VoidRemark</c> + <c>UpdatedAt</c> + <c>Version += 1</c>；
    /// **不动 <c>VoidBy</c> / <c>VoidAt</c> / <c>VoidQty</c>**；记 1 行 <c>OperationLog(ItemVoidReason)</c>。</item>
    /// <item>幂等：新 code + 备注与现值相同 → 200 不写库 / 不记日志；**不入队 Outbox**（原因由 KDS 填，POS 不收）。</item>
    /// </list>
    /// </remarks>
    public async Task<ApiOutcome<AdminWriteResponse<AdminVoidLineDto>>> SetVoidReasonAsync(
        Guid detailId,
        AdminVoidReasonRequest request,
        string? actor,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.VoidReasonCode is null)
        {
            return FailVoidWrite(ErrorCode.ValidationFailed, ReasonVoidReasonCodeRequired);
        }

        var rawCode = request.VoidReasonCode.Value;
        if (!Enum.IsDefined(typeof(VoidReasonCode), rawCode))
        {
            return FailVoidWrite(ErrorCode.ValidationFailed, "UnknownVoidReasonCode:" + rawCode);
        }

        var remark = NormalizeOptional(request.VoidRemark, RemarkMaxLength, ReasonVoidRemarkTooLong, out var remarkError);
        if (remarkError is not null)
        {
            return ApiOutcome<AdminWriteResponse<AdminVoidLineDto>>.Fail(remarkError);
        }

        if ((VoidReasonCode)rawCode == VoidReasonCode.Other && remark is null)
        {
            return FailVoidWrite(ErrorCode.ValidationFailed, ReasonVoidRemarkRequired);
        }

        var storeId = await ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);

        var detail = await db.OrderDetails
            .FirstOrDefaultAsync(row => row.DetailId == detailId && !row.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (detail is null)
        {
            return FailVoidWrite(ErrorCode.DetailNotFound, "DetailId:" + detailId);
        }

        var header = await db.OrderHeaders
            .AsNoTracking()
            .FirstOrDefaultAsync(order => order.OrderId == detail.OrderId && !order.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (header is null)
        {
            return FailVoidWrite(ErrorCode.OrderNotFound, "OrderId:" + detail.OrderId);
        }

        // 该行没有报损可归因（设计 §5.5.2：409 VOID_NOT_FOUND，不是 404）
        if (!QtyMath.IsPositive(detail.VoidQty))
        {
            return FailVoidWrite(ErrorCode.VoidNotFound, "DetailId:" + detailId);
        }

        // 幂等：新 code + 备注与现值相同 → 200 不写库 / 不记日志（备注缺省 = 不改现值）
        var oldCode = detail.VoidReasonCode;
        var sameCode = oldCode == rawCode;
        var sameRemark = remark is null || string.Equals(remark, detail.VoidRemark, StringComparison.Ordinal);
        if (sameCode && sameRemark)
        {
            return OkVoidWrite(header, detail);
        }

        var writtenAt = TruncateToSeconds(now);
        var actorName = NormalizeActor(actor);

        detail.VoidReasonCode = rawCode;
        if (remark is not null)
        {
            detail.VoidRemark = remark;
        }

        // 不动 VoidBy / VoidAt / VoidQty（设计 §5.5.2 写入清单）
        detail.Version += 1;
        detail.UpdatedAt = writtenAt;

        db.OperationLogs.Add(new OperationLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TerminalId = null,
            OperatorName = actorName,
            Action = ActionItemVoidReason,
            OrderId = detail.OrderId,
            DetailId = detail.DetailId,
            Qty = null,
            VersionAt = detail.Version,
            IsUndoable = false,
            ClientEventId = null,
            AfterState = TruncateForLog($"VoidReason:{detail.DetailId:N}:{oldCode}->{rawCode}"),
            Result = ResultSuccess,
            Remark = remark,
            BusinessDate = detail.BusinessDate,
            OccurredAt = writtenAt,
            CreatedAt = writtenAt,
        });

        if (!await TrySaveAsync(cancellationToken).ConfigureAwait(false))
        {
            return FailVoidWrite(ErrorCode.InternalError, "WriteConflict");
        }

        logger.LogInformation(
            "报损原因已补填：detailId={DetailId} reasonCode={Old}->{New} version={Version}",
            detail.DetailId,
            oldCode,
            rawCode,
            detail.Version);

        return OkVoidWrite(header, detail);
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
        // 设计 §5.5.3 规则 3：整行已报损（终态）→ 显式 409 DETAIL_VOIDED（不再落到 VOID_EXCEEDS_COMPLETED）
        if (detail.WorkflowStage == WorkflowStage.Void)
        {
            return ApiError.From(ErrorCode.DetailVoided, "LineNo:" + detail.LineNo);
        }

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
            // 设计 §5.5.3 规则 1（C5）：缺省原因 = 0 Unspecified（原 99）
            return VoidReasonCode.Unspecified;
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

    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    private static string TruncateForLog(string value)
        => value.Length <= 200 ? value : value[..200];

    /// <summary>数量日志文本（定点 3 位小数去尾零，<c>2.000 → "2"</c>；与既有 OperationLog 数量文本一致）。</summary>
    private static string FormatQty(decimal value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private static ApiOutcome<AdminListResponse<AdminVoidLineDto>> FailVoidList(ErrorCode code, string? reason = null)
        => ApiOutcome<AdminListResponse<AdminVoidLineDto>>.Fail(ApiError.From(code, reason));

    private static ApiOutcome<AdminWriteResponse<AdminVoidLineDto>> FailVoidWrite(ErrorCode code, string? reason = null)
        => ApiOutcome<AdminWriteResponse<AdminVoidLineDto>>.Fail(ApiError.From(code, reason));

    private static ApiOutcome<AdminWriteResponse<AdminVoidLineDto>> OkVoidWrite(OrderHeader header, OrderDetail detail)
        => ApiOutcome<AdminWriteResponse<AdminVoidLineDto>>.Ok(
            new AdminWriteResponse<AdminVoidLineDto>(ErrorCode.Ok.ToWireName(), ToVoidDto(header, detail)));

    private static string NormalizeActor(string? actor)
    {
        if (string.IsNullOrWhiteSpace(actor))
        {
            return OperatorFallback;
        }

        var trimmed = actor.Trim();
        return trimmed.Length <= OperatorMaxLength ? trimmed : trimmed[..OperatorMaxLength];
    }

    /// <summary>发起人兜底截断（屏 <c>TerminalCode</c> 超长时截到 64 字，不因配置超长拒掉屏端操作）。</summary>
    private static string ClampOperator(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length <= OperatorMaxLength ? trimmed : trimmed[..OperatorMaxLength];
    }

    /// <summary>LIKE 通配符转义（配合 <c>ESCAPE '\'</c>）。</summary>
    private static string EscapeLike(string value) => value
        .Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    /// <summary>Dapper 行 → 报损行 DTO（全字符串读：SQLite 把 decimal / Guid / DateTimeOffset 存 TEXT）。</summary>
    private static AdminVoidLineDto ToVoidDto(VoidLineRow row)
    {
        var qty = ParseDecimal(row.Qty);
        var completedQty = ParseDecimal(row.CompletedQty);
        var cancelledQty = ParseDecimal(row.CancelledQty);
        var voidQty = ParseDecimal(row.VoidQty);
        var workflowStage = row.WorkflowStage ?? string.Empty;
        var isTerminal = workflowStage is nameof(WorkflowStage.Void)
            or nameof(WorkflowStage.Cancelled)
            or nameof(WorkflowStage.Closed);
        var voidableQty = isTerminal ? 0m : Math.Max(0m, QtyMath.Normalize(completedQty - voidQty));

        return new AdminVoidLineDto(
            Guid.Parse(row.DetailId!),
            Guid.Parse(row.OrderId!),
            row.PosOrderNo ?? string.Empty,
            string.IsNullOrWhiteSpace(row.TableNo) ? null : row.TableNo,
            int.Parse(row.LineNo!, CultureInfo.InvariantCulture),
            ParseNullableGuid(row.DishItemId),
            row.DishName ?? string.Empty,
            qty,
            completedQty,
            cancelledQty,
            voidQty,
            voidableQty,
            ParseNullableInt(row.VoidReasonCode),
            row.VoidRemark,
            ParseNullableTimestamp(row.VoidAt),
            row.VoidBy,
            workflowStage,
            NormalizeBusinessDate(row.BusinessDate));
    }

    /// <summary>实体 → 报损行 DTO（<see cref="SetVoidReasonAsync"/> 的 200 响应）。</summary>
    private static AdminVoidLineDto ToVoidDto(OrderHeader header, OrderDetail detail)
    {
        var completedQty = QtyMath.Normalize(detail.CompletedQty);
        var voidQty = QtyMath.Normalize(detail.VoidQty);
        var isTerminal = detail.WorkflowStage is WorkflowStage.Void
            or WorkflowStage.Cancelled
            or WorkflowStage.Closed;
        var voidableQty = isTerminal ? 0m : Math.Max(0m, QtyMath.Normalize(completedQty - voidQty));

        return new AdminVoidLineDto(
            detail.DetailId,
            detail.OrderId,
            header.PosOrderNo,
            string.IsNullOrWhiteSpace(detail.TableNo) ? null : detail.TableNo,
            detail.LineNo,
            detail.DishItemId,
            detail.DishName,
            QtyMath.Normalize(detail.Qty),
            completedQty,
            QtyMath.Normalize(detail.CancelledQty),
            voidQty,
            voidableQty,
            detail.VoidReasonCode,
            detail.VoidRemark,
            detail.VoidAt,
            detail.VoidBy,
            detail.WorkflowStage.ToString(),
            detail.BusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private static decimal ParseDecimal(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? 0m : decimal.Parse(raw, NumberStyles.Number, CultureInfo.InvariantCulture);

    private static int? ParseNullableInt(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : int.Parse(raw, CultureInfo.InvariantCulture);

    private static Guid? ParseNullableGuid(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : Guid.Parse(raw);

    private static DateTimeOffset? ParseNullableTimestamp(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? null
            : DateTimeOffset.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string NormalizeBusinessDate(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return DateOnly.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : raw;
    }

    /// <summary>Dapper 行（<c>GET /api/Admin/Voids</c>；全按字符串读）。</summary>
    private sealed class VoidLineRow
    {
        public string? DetailId { get; set; }

        public string? OrderId { get; set; }

        public string? PosOrderNo { get; set; }

        public string? TableNo { get; set; }

        public string? LineNo { get; set; }

        public string? DishItemId { get; set; }

        public string? DishName { get; set; }

        public string? Qty { get; set; }

        public string? CompletedQty { get; set; }

        public string? CancelledQty { get; set; }

        public string? VoidQty { get; set; }

        public string? VoidReasonCode { get; set; }

        public string? VoidRemark { get; set; }

        public string? VoidAt { get; set; }

        public string? VoidBy { get; set; }

        public string? WorkflowStage { get; set; }

        public string? BusinessDate { get; set; }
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

    /// <summary>报损原因序号（KDS 号段 <c>VoidReasonCode</c>：0/10/20/30/40/50/60/70/99；缺省 = 0 未指定，C5）。</summary>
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

    /// <summary>关闭原因（仅内部/自动策略用；管理端 HTTP 忽略，恒 <c>CrossDayManual</c>）。闭集 <c>CrossDayAutoClose</c> / <c>CrossDayManual</c>。</summary>
    public string? Reason { get; init; }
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

/// <summary><c>POST /api/Terminal/{terminalId}/UnableToCook</c> 与离线别名 <c>Action=ItemUnableToCook</c> 请求（设计 §9.1）。</summary>
/// <remarks>
/// 定位明细二选一：<see cref="DetailId"/>（首选），或 <see cref="PosOrderNo"/> + <see cref="LineNo"/>。
/// <see cref="ClientEventId"/> / <see cref="OccurredAt"/> 仅日志用途（不参与幂等：幂等键带本次 <c>operationUid</c>；服务端时刻用 Master <c>now</c>）。
/// </remarks>
public sealed class TerminalUnableToCookRequest
{
    /// <summary>明细 <c>Uid</c>（二选一之首选）。</summary>
    public Guid? DetailId { get; init; }

    /// <summary>POS 订单号（未给 DetailId 时与 LineNo 一起定位明细）。</summary>
    public string? PosOrderNo { get; init; }

    /// <summary>POS 行号（未给 DetailId 时使用）。</summary>
    public int? LineNo { get; init; }

    /// <summary>做不了原因（必填，trim 后非空且 ≤200）。</summary>
    public string? Reason { get; init; }

    /// <summary>发起人（可选，≤64；缺省 = 屏 <c>TerminalCode</c>）。</summary>
    public string? RequestedBy { get; init; }

    /// <summary>客户端幂等 ID（仅透传入 <c>OperationLog.ClientEventId</c>，不参与幂等）。</summary>
    public Guid? ClientEventId { get; init; }

    /// <summary>客户端发生时刻（仅日志：业务时刻一律用 Master <c>now</c>）。</summary>
    public DateTimeOffset? OccurredAt { get; init; }
}

/// <summary>屏端沽清候选单行（<c>GET /api/Terminal/{terminalId}/SoldOutCandidates</c>；设计 §9.2）。</summary>
/// <param name="DishItemId">品项 <c>Uid</c>。</param>
/// <param name="ItemCode">品项编码。</param>
/// <param name="Name">品项名（已按主语言解析）。</param>
/// <param name="DishTypeId">品类 <c>Uid</c>（可空）。</param>
/// <param name="IsSoldOut">是否已沽清（候选集合已过滤为未沽清，恒 <see langword="false"/>，字段保留供形状完整）。</param>
/// <param name="SoldOutPending">是否存在 <c>Status=Requested</c> 的沽清申请（屏上「沽清申请中」）。</param>
/// <param name="LimitedRemaining">该品项 Active 限量记录 <c>max(0, LimitQty−SoldQty)</c>（多条取最小；无则 <see langword="null"/>）。</param>
public sealed record SoldOutCandidateItem(
    Guid DishItemId,
    string ItemCode,
    string Name,
    Guid? DishTypeId,
    bool IsSoldOut,
    bool SoldOutPending,
    decimal? LimitedRemaining);

/// <summary>屏端沽清候选响应（<c>GET /api/Terminal/{terminalId}/SoldOutCandidates</c>；设计 §9.2）。</summary>
/// <param name="ErrorCode">线上错误码（成功为 <c>OK</c>）。</param>
/// <param name="Items">候选品项（按 <c>ItemCode</c> 升序、<c>DishItemId</c> 稳定排序）。</param>
public sealed record SoldOutCandidatesResponse(
    string ErrorCode,
    IReadOnlyList<SoldOutCandidateItem> Items);
