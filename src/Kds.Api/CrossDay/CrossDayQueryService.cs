namespace Kds.Api.CrossDay;

using Kds.Api.Contracts;
using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 跨日未完成清单查询（设计 <c>docs/Design/archive-businessday-logs.md</c> §9.4）：
/// <c>GET /api/Admin/CrossDay/List?mode=Open|Closed</c>（<c>RequireAdminSession</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 一次分页查询（JOIN <c>OrderHeader</c> 取 <c>PosOrderNo</c>）+ 两条 <c>COUNT(*)</c> + <c>Closed</c> 模式一次
/// <c>IN (ids)</c> 取最近 <c>CrossDayClose</c> 操作人，<b>禁 N+1</b>（红线 7）。
/// </para>
/// <para>
/// <c>Open</c> 行 <c>CrossDayDays</c> 用实时 <c>today − BusinessDate</c>（不读库列，保证 <c>MarkOnly</c> 长时间不切换时天数仍准确）；
/// <c>Closed</c> 行用库内冻结值。排序键：<c>Open</c> = <c>BusinessDate ASC, PosOrderNo ASC, LineNo ASC</c>（挂得最久优先；
/// 实时天数与 <c>BusinessDate</c> 单调一致）；<c>Closed</c> = <c>ClosedAt DESC, BusinessDate ASC, PosOrderNo ASC, LineNo ASC</c>。
/// </para>
/// </remarks>
public sealed class CrossDayQueryService(KdsDbContext db)
{
    private const string ModeOpen = "Open";
    private const string ModeClosed = "Closed";
    private const int DefaultPage = 1;
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;
    private const string CrossDayCloseAction = "CrossDayClose";

    /// <summary>查询跨日清单。</summary>
    /// <param name="mode"><c>Open</c>（缺省）/ <c>Closed</c>，大小写不敏感；其他 → 400 <c>InvalidMode</c>。</param>
    /// <param name="page">页码（缺省 1；&lt;1 → 400 <c>InvalidPage</c>）。</param>
    /// <param name="pageSize">每页条数（缺省 50；&gt;200 夹 200；&lt;1 → 400 <c>InvalidPageSize</c>）。</param>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminCrossDayListResponse>> GetListAsync(
        string? mode,
        int? page,
        int? pageSize,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var normalizedMode = ModeOpen;
        if (!string.IsNullOrWhiteSpace(mode))
        {
            if (string.Equals(mode.Trim(), ModeOpen, StringComparison.OrdinalIgnoreCase))
            {
                normalizedMode = ModeOpen;
            }
            else if (string.Equals(mode.Trim(), ModeClosed, StringComparison.OrdinalIgnoreCase))
            {
                normalizedMode = ModeClosed;
            }
            else
            {
                return ApiOutcome<AdminCrossDayListResponse>.Fail(
                    ApiError.From(ErrorCode.ValidationFailed, "InvalidMode"));
            }
        }

        var resolvedPage = page ?? DefaultPage;
        if (resolvedPage < 1)
        {
            return ApiOutcome<AdminCrossDayListResponse>.Fail(
                ApiError.From(ErrorCode.ValidationFailed, "InvalidPage"));
        }

        var resolvedPageSize = pageSize ?? DefaultPageSize;
        if (resolvedPageSize < 1)
        {
            return ApiOutcome<AdminCrossDayListResponse>.Fail(
                ApiError.From(ErrorCode.ValidationFailed, "InvalidPageSize"));
        }

        if (resolvedPageSize > MaxPageSize)
        {
            resolvedPageSize = MaxPageSize;
        }

        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var startHour = storeConfig?.BusinessDayStartHour ?? 6;
        var lastSwitch = await FindLastSwitchAsync(cancellationToken).ConfigureAwait(false);
        var today = BusinessDay.EffectiveToday(now, startHour, lastSwitch);

        var openQuery = db.OrderDetails
            .AsNoTracking()
            .Where(detail => !detail.IsDeleted
                && detail.BusinessDate < today
                && detail.WorkflowStage != WorkflowStage.Done
                && detail.WorkflowStage != WorkflowStage.Cancelled
                && detail.WorkflowStage != WorkflowStage.Void
                && detail.WorkflowStage != WorkflowStage.Closed);
        var closedQuery = db.OrderDetails
            .AsNoTracking()
            .Where(detail => !detail.IsDeleted && detail.WorkflowStage == WorkflowStage.Closed);

        var openCount = await openQuery.CountAsync(cancellationToken).ConfigureAwait(false);
        var closedCount = await closedQuery.CountAsync(cancellationToken).ConfigureAwait(false);

        var skip = (resolvedPage - 1) * resolvedPageSize;
        var items = new List<AdminCrossDayListItemDto>();
        if (normalizedMode == ModeOpen)
        {
            var rows = await (from detail in openQuery
                              join header in db.OrderHeaders.AsNoTracking() on detail.OrderId equals header.OrderId
                              orderby detail.BusinessDate ascending, header.PosOrderNo ascending, detail.LineNo ascending
                              select new { Detail = detail, header.PosOrderNo })
                .Skip(skip)
                .Take(resolvedPageSize)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var row in rows)
            {
                items.Add(ToItem(row.Detail, row.PosOrderNo, realtimeDays: BusinessDay.CrossDayDays(today, row.Detail.BusinessDate), closedBy: null));
            }
        }
        else
        {
            // 注：SQLite 的 EF provider 不支持 DateTimeOffset 的 ORDER BY（NotSupportedException）——
            // 故 SQL 只按可翻译键取闭集，内存按 ClosedAt DESC（再 BusinessDate/PosOrderNo/LineNo）排序后分页。
            // Closed 行是跨日清理的终态集合（量小且 90 天后迁卷），单次查询 + 内存排序可接受。
            var rows = await (from detail in closedQuery
                              join header in db.OrderHeaders.AsNoTracking() on detail.OrderId equals header.OrderId
                              orderby detail.BusinessDate ascending, header.PosOrderNo ascending, detail.LineNo ascending
                              select new { Detail = detail, header.PosOrderNo })
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var closedPage = rows
                .OrderByDescending(row => row.Detail.ClosedAt)
                .ThenBy(row => row.Detail.BusinessDate)
                .ThenBy(row => row.PosOrderNo, StringComparer.Ordinal)
                .ThenBy(row => row.Detail.LineNo)
                .Skip(skip)
                .Take(resolvedPageSize)
                .ToList();

            var closedByById = await ResolveClosedByAsync(
                closedPage.Select(row => row.Detail.DetailId).ToList(), cancellationToken).ConfigureAwait(false);
            foreach (var row in closedPage)
            {
                closedByById.TryGetValue(row.Detail.DetailId, out var closedBy);
                items.Add(ToItem(row.Detail, row.PosOrderNo, realtimeDays: row.Detail.CrossDayDays, closedBy));
            }
        }

        var showPrompt = storeConfig is not null
            && storeConfig.CrossDayPromptOnSwitch
            && lastSwitch is not null
            && lastSwitch.Value == today
            && openCount > 0;
        var prompt = new AdminCrossDaySwitchPromptDto(today, openCount, showPrompt);
        var total = normalizedMode == ModeOpen ? openCount : closedCount;

        return ApiOutcome<AdminCrossDayListResponse>.Ok(new AdminCrossDayListResponse(
            ErrorCode.Ok.ToWireName(),
            today,
            normalizedMode,
            total,
            resolvedPage,
            resolvedPageSize,
            openCount,
            closedCount,
            prompt,
            items));
    }

    private async Task<DateOnly?> FindLastSwitchAsync(CancellationToken cancellationToken)
        => await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.Action == "BusinessDaySwitch" && log.BusinessDate != null)
            .OrderByDescending(log => log.BusinessDate)
            .Select(log => log.BusinessDate)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    private async Task<Dictionary<Guid, string?>> ResolveClosedByAsync(
        List<Guid> detailIds,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, string?>();
        if (detailIds.Count == 0)
        {
            return result;
        }

        var logs = await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.Action == CrossDayCloseAction && log.DetailId != null && detailIds.Contains(log.DetailId.Value))
            .Select(log => new { DetailId = log.DetailId!.Value, log.OperatorName, log.CreatedAt, log.OccurredAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var group in logs.GroupBy(log => log.DetailId))
        {
            var latest = group
                .OrderByDescending(log => log.CreatedAt)
                .ThenByDescending(log => log.OccurredAt)
                .First();
            result[group.Key] = latest.OperatorName;
        }

        return result;
    }

    private static AdminCrossDayListItemDto ToItem(
        OrderDetail detail,
        string posOrderNo,
        int realtimeDays,
        string? closedBy)
        => new(
            detail.DetailId,
            detail.OrderId,
            posOrderNo,
            detail.TableNo,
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
            realtimeDays,
            detail.ClosedAt,
            detail.ClosedReason,
            closedBy,
            detail.Version);
}
