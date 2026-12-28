namespace Kds.Api.CrossDay;

using Kds.Api.Contracts;
using Kds.Api.Maintenance;
using Kds.Api.Services;
using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// 跨营业日未完成扫描 + 三策略（设计 <c>docs/Design/archive-businessday-logs.md</c> §9.1 / §9.2）：
/// 承接维护宿主 P0 钩子（<see cref="IBusinessDaySwitchHook"/>），也可由测试/运维以固定时钟直调
/// <see cref="ScanAsync"/>。
/// </summary>
/// <remarks>
/// <para>
/// <b>标记</b>：<c>BusinessDate &lt; effectiveToday AND WorkflowStage NOT IN ('Done','Cancelled','Void','Closed')</c>
/// （含 <c>Pending</c>）→ <c>IsCrossDay=true, CrossDayDays=effectiveToday − BusinessDate</c>（内存算，不写方言日期差 SQL；
/// 每不同营业日 1 条 <c>ExecuteUpdate</c>，禁 N+1）。
/// </para>
/// <para>
/// <b>三策略</b>（值闭集 <c>MarkOnly | AutoClose | Prompt</c>；未知值按 <c>MarkOnly</c> 处理 + 日志
/// <c>CrossDayModeInvalid</c> + selfcheck <c>CrossDayModeInvalid</c>）：
/// <c>MarkOnly</c>/<c>Prompt</c> 只标记；<c>AutoClose</c> 且 <c>CrossDayAutoCloseDays &gt; 0</c> → 对
/// <c>IsCrossDay=1 AND CrossDayDays ≥ 阈值 AND NOT 终态</c> 调用 <see cref="AdminOutboxService.CrossDayAutoCloseAsync"/>
/// （与手工关闭同一核心）。
/// </para>
/// </remarks>
public sealed class CrossDayScanService(
    KdsDbContext db,
    AdminOutboxService outboxService,
    ILogger<CrossDayScanService> logger) : IBusinessDaySwitchHook
{
    /// <summary>策略闭集：只标记（默认）。</summary>
    public const string ModeMarkOnly = "MarkOnly";

    /// <summary>策略闭集：标记 + 达到阈值自动关。</summary>
    public const string ModeAutoClose = "AutoClose";

    /// <summary>策略闭集：只标记（清单即待办）。</summary>
    public const string ModePrompt = "Prompt";

    /// <summary>自检类别名（设计 §10.6）。</summary>
    public const string HealthCategory = "CrossDay";

    /// <summary>维护宿主 P0 钩子：营业日切换标记写入后执行扫描标记 + 三策略。</summary>
    /// <param name="effectiveToday">切换到的有效营业日。</param>
    /// <param name="now">当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task OnBusinessDaySwitchedAsync(DateOnly effectiveToday, DateTimeOffset now, CancellationToken cancellationToken)
        => await ScanAsync(effectiveToday, now, cancellationToken).ConfigureAwait(false);

    /// <summary>扫描标记 + 三策略（设计 §9.1 / §9.2）。</summary>
    /// <param name="effectiveToday">有效营业日（<c>max(BusinessDateOf(now), lastSwitch)</c>）。</param>
    /// <param name="now">当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍结果（标记条数 / 自动关闭条数 / 生效模式）。</returns>
    public async Task<CrossDayScanResult> ScanAsync(
        DateOnly effectiveToday,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var writtenAt = TruncateToSeconds(now);
        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var configuredMode = storeConfig?.CrossDayHandleMode;
        var modeApplied = ModeMarkOnly;
        if (configuredMode is ModeMarkOnly or ModeAutoClose or ModePrompt)
        {
            modeApplied = configuredMode;
        }
        else
        {
            logger.LogWarning(
                "CrossDayModeInvalid：CrossDayHandleMode={Mode} 不在闭集 MarkOnly|AutoClose|Prompt，按 MarkOnly 处理",
                configuredMode);
        }

        // ① 标记（§9.1）：一次取候选（仅投影 3 列），按 BusinessDate 内存分组 → 每不同营业日 1 条 ExecuteUpdate
        var candidates = await db.OrderDetails
            .AsNoTracking()
            .Where(detail => !detail.IsDeleted
                && detail.BusinessDate < effectiveToday
                && detail.WorkflowStage != WorkflowStage.Done
                && detail.WorkflowStage != WorkflowStage.Cancelled
                && detail.WorkflowStage != WorkflowStage.Void
                && detail.WorkflowStage != WorkflowStage.Closed)
            .Select(detail => new { detail.BusinessDate, detail.IsCrossDay, detail.CrossDayDays })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var markedCount = 0;
        foreach (var group in candidates.GroupBy(row => row.BusinessDate))
        {
            var days = BusinessDay.CrossDayDays(effectiveToday, group.Key);
            if (days <= 0)
            {
                continue;
            }

            if (!group.Any(row => !row.IsCrossDay || row.CrossDayDays != days))
            {
                continue;
            }

            var businessDate = group.Key;
            var affected = await db.OrderDetails
                .Where(detail => !detail.IsDeleted
                    && detail.BusinessDate == businessDate
                    && detail.WorkflowStage != WorkflowStage.Done
                    && detail.WorkflowStage != WorkflowStage.Cancelled
                    && detail.WorkflowStage != WorkflowStage.Void
                    && detail.WorkflowStage != WorkflowStage.Closed
                    && (!detail.IsCrossDay || detail.CrossDayDays != days))
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(detail => detail.IsCrossDay, _ => true)
                        .SetProperty(detail => detail.CrossDayDays, _ => days)
                        .SetProperty(detail => detail.UpdatedAt, _ => writtenAt),
                    cancellationToken)
                .ConfigureAwait(false);
            markedCount += affected;
        }

        // ② 三策略（§9.2）
        var autoClosedCount = 0;
        if (modeApplied == ModeAutoClose && storeConfig is not null && storeConfig.CrossDayAutoCloseDays > 0)
        {
            var outcome = await outboxService
                .CrossDayAutoCloseAsync(storeConfig.CrossDayAutoCloseDays, now, cancellationToken)
                .ConfigureAwait(false);
            if (outcome.IsSuccess)
            {
                autoClosedCount = outcome.Value!.ClosedCount;
            }
            else
            {
                logger.LogWarning(
                    "跨日自动关闭失败：error={Error} reason={Reason}",
                    outcome.Error!.ErrorCode,
                    outcome.Error!.Reason);
            }
        }

        if (markedCount > 0 || autoClosedCount > 0 || configuredMode is not (ModeMarkOnly or ModeAutoClose or ModePrompt))
        {
            logger.LogInformation(
                "跨日扫描完成：businessDate={BusinessDate} mode={Mode} marked={Marked} autoClosed={AutoClosed}",
                effectiveToday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                modeApplied,
                markedCount,
                autoClosedCount);
        }

        return new CrossDayScanResult(markedCount, autoClosedCount, modeApplied);
    }

    /// <summary>
    /// selfcheck <c>CrossDay</c> 类（设计 §10.6）：<c>CrossDayModeInvalid</c> Warn（模式非三值）/
    /// <c>CrossDayOpenItems:{n}</c> Info（当前挂着的跨日条数）/ <c>CrossDayAutoCloseDaysZero</c> Info
    /// （AutoClose 模式但阈值为 0）。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>自检条目（无异常时可为空集合）。</returns>
    public async Task<IReadOnlyList<HealthSelfCheckItemDto>> CheckSelfCheckAsync(CancellationToken cancellationToken = default)
    {
        var items = new List<HealthSelfCheckItemDto>();
        var storeConfig = await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (storeConfig is null)
        {
            return items;
        }

        var mode = storeConfig.CrossDayHandleMode;
        if (mode is not (ModeMarkOnly or ModeAutoClose or ModePrompt))
        {
            items.Add(new HealthSelfCheckItemDto(
                "CrossDayModeInvalid",
                MaintenanceSelfCheckLevels.Warn,
                HealthCategory,
                $"StoreConfig.CrossDayHandleMode={mode} 不在闭集 MarkOnly|AutoClose|Prompt，按 MarkOnly 处理"));
        }

        var openCount = await db.OrderDetails
            .AsNoTracking()
            .CountAsync(
                detail => !detail.IsDeleted
                    && detail.IsCrossDay
                    && detail.WorkflowStage != WorkflowStage.Done
                    && detail.WorkflowStage != WorkflowStage.Cancelled
                    && detail.WorkflowStage != WorkflowStage.Void
                    && detail.WorkflowStage != WorkflowStage.Closed,
                cancellationToken)
            .ConfigureAwait(false);
        items.Add(new HealthSelfCheckItemDto(
            $"CrossDayOpenItems:{openCount}",
            MaintenanceSelfCheckLevels.Info,
            HealthCategory,
            $"当前挂着的跨日明细 {openCount} 条"));

        if (mode == ModeAutoClose && storeConfig.CrossDayAutoCloseDays <= 0)
        {
            items.Add(new HealthSelfCheckItemDto(
                "CrossDayAutoCloseDaysZero",
                MaintenanceSelfCheckLevels.Info,
                HealthCategory,
                "CrossDayHandleMode=AutoClose 但 CrossDayAutoCloseDays=0，等价 MarkOnly（不自动关）"));
        }

        return items;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }
}

/// <summary>跨日扫描结果（<see cref="CrossDayScanService.ScanAsync"/>）。</summary>
/// <param name="MarkedCount">本次标记（含天数刷新）的明细条数。</param>
/// <param name="AutoClosedCount">本次自动关闭的明细条数（仅 <c>AutoClose</c> 策略）。</param>
/// <param name="ModeApplied">实际生效的策略（未知值回落 <c>MarkOnly</c>）。</param>
public sealed record CrossDayScanResult(int MarkedCount, int AutoClosedCount, string ModeApplied);
