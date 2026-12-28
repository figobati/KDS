namespace Kds.Api.CrossDay;

using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Reporting;
using Kds.Api.Snapshot;
using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 跨日清理恢复（设计 <c>docs/Design/archive-businessday-logs.md</c> §9.6）：
/// <c>POST /api/Admin/CrossDay/Resume</c>（<c>RequireAdminPermission(VoidSoldOutRecover)</c> + CSRF）。
/// </summary>
/// <remarks>
/// <para>
/// <c>Closed</c> 行整批原子还原：从最近一条 <c>OperationLog(Action='CrossDayClose', Result='Success')</c> 取
/// <c>FromStage/Qty</c> → 还原 <c>WorkflowStage/StageStatus=Waiting</c>、回扣 <c>CancelledQty</c>、清
/// <c>IsCrossDay/CrossDayDays/ClosedAt/ClosedReason</c>、<c>NotifyState=Fired|Placed</c>、<c>Version+1</c>，
/// 写 <c>OperationLog(Action='CrossDayResume')</c>，<b>不发 POS 回执</b>（D16）。
/// </para>
/// <para>
/// 任一明细不存在 → <c>404 DETAIL_NOT_FOUND</c>；任一明细非 <c>Closed</c> → 整批不处理
/// <c>400 VALIDATION_FAILED Reason=DetailNotClosed:{id}</c>；旧数据无 <c>FromStage</c> 用 <c>StagePathSnapshot</c>
/// 首阶段兜底；<c>StagePathSnapshot</c> 为空 → <c>CannotResolveStage:{id}</c>。
/// </para>
/// </remarks>
public sealed class CrossDayResumeService(
    KdsDbContext db,
    MasterSnapshot snapshot,
    RevisionJournal journal,
    ReportDirtyTracker dirtyTracker,
    ILogger<CrossDayResumeService> logger)
{
    private const string ActionCrossDayClose = "CrossDayClose";
    private const string ActionCrossDayResume = "CrossDayResume";
    private const string ResultSuccess = "Success";
    private const string OperatorFallback = "Admin";
    private const int OperatorMaxLength = 64;
    private const int MaxDetailIds = 500;

    /// <summary>恢复被跨日清理的明细。</summary>
    /// <param name="request">恢复请求（<c>DetailIds</c> 必填非空；<c>ResumedBy</c> 可选）。</param>
    /// <param name="sessionOperator">会话账号名（<c>ResumedBy</c> 为空时的兜底）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminCrossDayResumeResponse>> ResumeAsync(
        AdminCrossDayResumeRequest? request,
        string? sessionOperator,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (request?.DetailIds is null || request.DetailIds.Count == 0)
        {
            return ApiOutcome<AdminCrossDayResumeResponse>.Fail(
                ApiError.From(ErrorCode.ValidationFailed, "DetailIdsRequired"));
        }

        var detailIds = request.DetailIds.Distinct().ToList();
        if (detailIds.Count > MaxDetailIds)
        {
            return ApiOutcome<AdminCrossDayResumeResponse>.Fail(
                ApiError.From(ErrorCode.ValidationFailed, "DetailIdsTooMany"));
        }

        var resumingByRaw = !string.IsNullOrWhiteSpace(request.ResumedBy) ? request.ResumedBy : sessionOperator;
        var resumingBy = resumingByRaw?.Trim();
        if (string.IsNullOrEmpty(resumingBy))
        {
            resumingBy = OperatorFallback;
        }

        if (resumingBy.Length > OperatorMaxLength)
        {
            return ApiOutcome<AdminCrossDayResumeResponse>.Fail(
                ApiError.From(ErrorCode.ValidationFailed, "ResumedByTooLong"));
        }

        var details = await db.OrderDetails
            .Where(detail => !detail.IsDeleted && detailIds.Contains(detail.DetailId))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var detailById = new Dictionary<Guid, OrderDetail>(details.Count);
        foreach (var detail in details)
        {
            detailById[detail.DetailId] = detail;
        }

        var ordered = new List<OrderDetail>(detailIds.Count);
        foreach (var id in detailIds)
        {
            if (!detailById.TryGetValue(id, out var detail))
            {
                return ApiOutcome<AdminCrossDayResumeResponse>.Fail(
                    ApiError.From(ErrorCode.DetailNotFound, "DetailId:" + id));
            }

            if (detail.WorkflowStage != WorkflowStage.Closed)
            {
                return ApiOutcome<AdminCrossDayResumeResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "DetailNotClosed:" + id));
            }

            ordered.Add(detail);
        }

        // 最近一条 CrossDayClose 日志（一次 IN 查询全量取回 → 内存分组，禁 N+1）
        var closeLogs = await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.Action == ActionCrossDayClose
                && log.Result == ResultSuccess
                && log.DetailId != null
                && detailIds.Contains(log.DetailId.Value))
            .Select(log => new { DetailId = log.DetailId!.Value, log.Stage, log.FromStage, log.Qty, log.CreatedAt, log.OccurredAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var latestLogByDetail = new Dictionary<Guid, CloseLogSnapshot>();
        foreach (var group in closeLogs.GroupBy(log => log.DetailId))
        {
            var latest = group
                .OrderByDescending(log => log.CreatedAt)
                .ThenByDescending(log => log.OccurredAt)
                .First();
            latestLogByDetail[group.Key] = new CloseLogSnapshot(latest.FromStage, latest.Stage, latest.Qty);
        }

        // 先整体解析还原阶段（任一失败 → 整批不处理）
        var restoreStages = new Dictionary<Guid, WorkflowStage>(ordered.Count);
        foreach (var detail in ordered)
        {
            latestLogByDetail.TryGetValue(detail.DetailId, out var log);
            var resolved = ResolveRestoreStage(log?.FromStage ?? log?.Stage, detail.StagePathSnapshot);
            if (resolved is null)
            {
                return ApiOutcome<AdminCrossDayResumeResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "CannotResolveStage:" + detail.DetailId));
            }

            restoreStages[detail.DetailId] = resolved.Value;
        }

        var orderIds = ordered.Select(detail => detail.OrderId).Distinct().ToList();
        var headers = await db.OrderHeaders
            .AsNoTracking()
            .Where(header => orderIds.Contains(header.OrderId))
            .Select(header => new { header.OrderId, header.PosOrderNo })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var posOrderNoByOrderId = headers.ToDictionary(header => header.OrderId, header => header.PosOrderNo);

        var storeId = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .Select(config => config.StoreId)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? snapshot.Store.StoreId;

        var writtenAt = TruncateToSeconds(now);
        var resumedDetailIds = new List<Guid>(ordered.Count);
        var responseItems = new List<AdminCrossDayResumeItemDto>(ordered.Count);
        var affectedBusinessDates = new HashSet<DateOnly>();
        foreach (var detail in ordered)
        {
            latestLogByDetail.TryGetValue(detail.DetailId, out var log);
            var restoreStage = restoreStages[detail.DetailId];
            var closedQty = QtyMath.Normalize(log?.Qty ?? detail.CancelledQty);
            if (!QtyMath.IsPositive(closedQty))
            {
                closedQty = 0m;
            }

            detail.WorkflowStage = restoreStage;
            detail.StageStatus = StageStatus.Waiting;
            detail.IsCrossDay = false;
            detail.CrossDayDays = 0;
            detail.ClosedAt = null;
            detail.ClosedReason = null;
            detail.CancelledQty = Math.Max(0m, QtyMath.Normalize(detail.CancelledQty - closedQty));
            detail.NotifyState = detail.LastFireAt is not null ? (int)NotifyState.Fired : (int)NotifyState.Placed;
            detail.StageBeginTime = null;
            detail.StageCompleteTime = null;
            detail.StageElapsedSeconds = null;
            detail.StatusUpdatedAt = writtenAt;
            detail.Version += 1;
            detail.UpdatedAt = writtenAt;
            detail.UpdatedBy = resumingBy;

            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                TerminalId = null,
                OperatorName = resumingBy,
                Action = ActionCrossDayResume,
                OrderId = detail.OrderId,
                DetailId = detail.DetailId,
                Stage = WorkflowStage.Closed,
                FromStage = WorkflowStage.Closed,
                ToStage = restoreStage,
                Qty = closedQty,
                VersionAt = detail.Version,
                IsUndoable = false,
                ClientEventId = null,
                AfterState = TruncateForLog($"CrossDayResume:{detail.DetailId:N}:{FormatQty(closedQty)}:Closed->{restoreStage}"),
                Result = ResultSuccess,
                Remark = null,
                BusinessDate = detail.BusinessDate,
                OccurredAt = writtenAt,
                CreatedAt = writtenAt,
            });

            resumedDetailIds.Add(detail.DetailId);
            affectedBusinessDates.Add(detail.BusinessDate);
            posOrderNoByOrderId.TryGetValue(detail.OrderId, out var posOrderNo);
            responseItems.Add(new AdminCrossDayResumeItemDto(
                detail.DetailId,
                detail.OrderId,
                posOrderNo ?? string.Empty,
                detail.LineNo,
                detail.DishName,
                detail.Qty,
                detail.CompletedQty,
                detail.CancelledQty,
                QtyMath.Remaining(detail.Qty, detail.CancelledQty, detail.CompletedQty),
                detail.WorkflowStage.ToString(),
                detail.StageStatus.ToString(),
                detail.BusinessDate,
                detail.IsCrossDay,
                detail.CrossDayDays,
                detail.Version));
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException exception)
        {
            logger.LogError(exception, "跨日恢复写库失败（已回滚跟踪器）");
            db.ChangeTracker.Clear();
            return ApiOutcome<AdminCrossDayResumeResponse>.Fail(
                ApiError.From(ErrorCode.InternalError, "WriteConflict"));
        }

        // 报表 L3 脏日挂点（设计 §4.5）：恢复改的是历史营业日明细 → 逐营业日登记脏日（当日忽略）。
        var today = await ResolveTodayBusinessDateAsync(writtenAt, cancellationToken).ConfigureAwait(false);
        foreach (var businessDate in affectedBusinessDates)
        {
            dirtyTracker.Mark(businessDate, today);
        }

        await ReloadProjectionAsync(now, cancellationToken).ConfigureAwait(false);

        logger.LogInformation(
            "跨日恢复完成：resumed={Resumed} operator={Operator}",
            resumedDetailIds.Count,
            resumingBy);

        return ApiOutcome<AdminCrossDayResumeResponse>.Ok(
            new AdminCrossDayResumeResponse(ErrorCode.Ok.ToWireName(), resumedDetailIds.Count, resumedDetailIds, responseItems));
    }

    private static WorkflowStage? ResolveRestoreStage(WorkflowStage? loggedStage, string? stagePathSnapshot)
    {
        if (loggedStage is WorkflowStage.Prep or WorkflowStage.Cook or WorkflowStage.Expo)
        {
            return loggedStage;
        }

        if (string.IsNullOrWhiteSpace(stagePathSnapshot))
        {
            return null;
        }

        var first = StagePathParser.Normalize(stagePathSnapshot).First;
        return first switch
        {
            Stage.Prep => WorkflowStage.Prep,
            Stage.Cook => WorkflowStage.Cook,
            Stage.Expo => WorkflowStage.Expo,
            _ => null,
        };
    }

    private async Task<DateOnly> ResolveTodayBusinessDateAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var startHour = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .Select(config => (int?)config.BusinessDayStartHour)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? 6;
        var lastSwitch = await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.Action == "BusinessDaySwitch" && log.BusinessDate != null)
            .OrderByDescending(log => log.BusinessDate)
            .Select(log => log.BusinessDate)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return BusinessDay.EffectiveToday(now, startHour, lastSwitch);
    }

    private async Task ReloadProjectionAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var data = await SnapshotLoader.LoadAsync(db, now, cancellationToken).ConfigureAwait(false);
        snapshot.Load(data);
        journal.Reset(snapshot.Revision);
    }

    private static string TruncateForLog(string value)
        => value.Length <= 200 ? value : value[..200];

    private static string FormatQty(decimal value)
        => value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private sealed record CloseLogSnapshot(WorkflowStage? FromStage, WorkflowStage? Stage, decimal? Qty);
}
