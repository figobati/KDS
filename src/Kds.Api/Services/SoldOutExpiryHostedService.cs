namespace Kds.Api.Services;

using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Kds.Core.Domain;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 沽清定时恢复 / 跨营业日失效（设计 <c>docs/Design/sold-out-void.md</c> §8.3 / D5）。
/// </summary>
/// <remarks>
/// <para>
/// 每 <see cref="Interval"/> 一拍（<c>Kds:SoldOut:ExpiryScanSeconds</c>，缺省 60 秒），首拍在间隔之后触发：
/// ① <c>Status=Active AND SoldOutType=UntilTime AND EndAt IS NOT NULL</c> 且内存比较 <c>EndAt &lt;= now</c>
/// → 条件更新 <c>Status=Ended, EndReason=AutoTime</c>（<c>EndAt</c> 保持计划时刻）；
/// ② <c>Status IN (Requested,Active) AND BusinessDate &lt; 当前营业日</c> → 条件更新
/// <c>Status=Ended, EndReason=CrossDay, EndAt=now</c>（<c>Requested</c> 也收口）。
/// 同一行同时命中 ① 与 ② 时以 ①（<c>AutoTime</c>，更精确的到点时刻）为准。
/// </para>
/// <para>
/// 条件更新（<c>ExecuteUpdate</c> + <c>WHERE Uid=@u AND Status=…</c>）化解与人工 Release / 入站 Ended 的并发：
/// 影响 0 行即跳过、不重试、不双写 <c>OperationLog</c>；时间比较一律在内存做（SQLite <c>datetimeoffset</c> 是 TEXT）。
/// </para>
/// <para>
/// 收尾：受影响品项去重 → 一次取其余未结束记录 → <see cref="SoldOutRules.ShouldFlipIsSoldOut"/> 重算
/// <c>DishItem.IsSoldOut</c> → 有变化才重载内存投影；仅当有行被收口时写 1 行
/// <c>OperationLog(Action="ItemSoldOutExpire", AfterState="Auto:{n};CrossDay:{m}")</c>。
/// 单拍逻辑抽成 <see cref="EmitOnceAsync"/> 便于测试确定性直调；整拍异常只记 Warning 不抛。
/// </para>
/// </remarks>
public sealed class SoldOutExpiryHostedService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<SoldOutExpiryHostedService> logger) : BackgroundService
{
    /// <summary>扫描周期配置键。</summary>
    public const string IntervalConfigurationKey = "Kds:SoldOut:ExpiryScanSeconds";

    /// <summary>缺省扫描周期（秒）。</summary>
    public const int DefaultIntervalSeconds = 60;

    /// <summary>审计日志动作名（设计 §8.3 收尾）。</summary>
    public const string ActionItemSoldOutExpire = "ItemSoldOutExpire";

    /// <summary>定时器改写 <c>DishItem.IsSoldOut</c> 时的 <c>UpdatedBy</c>。</summary>
    public const string UpdatedByExpiry = "SoldOutExpiry";

    private const string ResultSuccess = "Success";

    /// <summary>实际扫描周期。</summary>
    public TimeSpan Interval { get; } = ResolveInterval(configuration);

    /// <summary>执行一拍（定时循环与测试共用）：到点恢复 + 跨营业日失效。</summary>
    /// <param name="now">Master 时钟当前时刻（测试可指定）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍收口计数；异常/取消时返回全 0。</returns>
    public async Task<SoldOutExpiryResult> EmitOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
            var snapshot = scope.ServiceProvider.GetRequiredService<MasterSnapshot>();
            var journal = scope.ServiceProvider.GetRequiredService<RevisionJournal>();

            var writtenAt = TruncateToSeconds(now);
            var storeConfig = await db.StoreConfigs
                .AsNoTracking()
                .OrderBy(config => config.Uid)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (storeConfig is null)
            {
                logger.LogWarning("沽清定时恢复跳过：库内没有门店配置");
                return SoldOutExpiryResult.Empty;
            }

            var storeId = storeConfig.StoreId;
            var businessDate = BusinessDateOf(now, storeConfig.BusinessDayStartHour);

            // 取数 ①：UntilTime 且未结束、EndAt 非空（走 IX_SoldOutLog_Status_End）。
            var untilTimeLogs = await db.SoldOutLogs
                .AsNoTracking()
                .Where(log => !log.IsDeleted
                    && log.StoreId == storeId
                    && log.Status == SoldOutRules.StatusActive
                    && log.SoldOutType == SoldOutRules.TypeUntilTime
                    && log.EndAt != null)
                .OrderBy(log => log.Uid)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            // 取数 ②：跨营业日的任意未结束态（Requested / Active；走 IX_SoldOutLog_Biz）。
            var staleLogs = await db.SoldOutLogs
                .AsNoTracking()
                .Where(log => !log.IsDeleted
                    && log.StoreId == storeId
                    && (log.Status == SoldOutRules.StatusRequested || log.Status == SoldOutRules.StatusActive)
                    && log.BusinessDate < businessDate)
                .OrderBy(log => log.Uid)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            // 时间比较在内存做（SQLite datetimeoffset 是 TEXT）。
            var autoCandidates = untilTimeLogs
                .Where(log => log.EndAt is { } endAt && endAt <= writtenAt)
                .ToList();
            var autoUids = autoCandidates.Select(log => log.Uid).ToHashSet();
            // 同一行同时命中 ① 与 ② 时以到点恢复（AutoTime）为准。
            var crossDayCandidates = staleLogs.Where(log => !autoUids.Contains(log.Uid)).ToList();

            var affectedDishIds = new HashSet<Guid>();
            var autoCount = 0;
            var crossDayCount = 0;

            // 到点恢复：条件更新（WHERE Uid=@u AND Status='Active'）；EndAt 保持计划时刻不改写。
            foreach (var candidate in autoCandidates)
            {
                var affected = await db.SoldOutLogs
                    .Where(row => row.Uid == candidate.Uid && row.Status == SoldOutRules.StatusActive)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(row => row.Status, SoldOutRules.StatusEnded)
                            .SetProperty(row => row.EndReason, SoldOutRules.EndAutoTime)
                            .SetProperty(row => row.UpdatedAt, writtenAt),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (affected == 0)
                {
                    // 被人工 Release / 入站 Ended 抢先（或已收口）：影响 0 行即跳过，不重试。
                    continue;
                }

                autoCount++;
                affectedDishIds.Add(candidate.DishItemId);
            }

            // 跨营业日失效：条件更新（WHERE Uid=@u AND Status IN ('Requested','Active')）；EndAt=now。
            foreach (var candidate in crossDayCandidates)
            {
                var affected = await db.SoldOutLogs
                    .Where(row => row.Uid == candidate.Uid
                        && (row.Status == SoldOutRules.StatusRequested || row.Status == SoldOutRules.StatusActive))
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(row => row.Status, SoldOutRules.StatusEnded)
                            .SetProperty(row => row.EndReason, SoldOutRules.EndCrossDay)
                            .SetProperty(row => row.EndAt, (DateTimeOffset?)writtenAt)
                            .SetProperty(row => row.UpdatedAt, writtenAt),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (affected == 0)
                {
                    continue;
                }

                crossDayCount++;
                affectedDishIds.Add(candidate.DishItemId);
            }

            if (autoCount == 0 && crossDayCount == 0)
            {
                return SoldOutExpiryResult.Empty;
            }

            // 收尾：受影响品项去重 → 一次取这些品项其余未结束记录 → 重算 IsSoldOut（禁止 N+1）。
            var dishIds = affectedDishIds.ToList();
            var openLogs = await db.SoldOutLogs
                .AsNoTracking()
                .Where(log => !log.IsDeleted
                    && log.StoreId == storeId
                    && dishIds.Contains(log.DishItemId)
                    && (log.Status == SoldOutRules.StatusRequested || log.Status == SoldOutRules.StatusActive))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var openByDish = new Dictionary<Guid, List<(string Status, string SoldOutType, decimal? LimitQty, decimal SoldQty)>>();
            foreach (var log in openLogs)
            {
                if (!openByDish.TryGetValue(log.DishItemId, out var list))
                {
                    list = [];
                    openByDish[log.DishItemId] = list;
                }

                list.Add((log.Status, log.SoldOutType, log.LimitQty, log.SoldQty));
            }

            var dishes = await db.DishItems
                .Where(dish => !dish.IsDeleted && dishIds.Contains(dish.Uid))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var changedCount = 0;
            foreach (var dish in dishes)
            {
                var remaining = openByDish.TryGetValue(dish.Uid, out var logs)
                    ? logs
                    : [];
                var shouldBeSoldOut = SoldOutRules.ShouldFlipIsSoldOut(remaining);
                if (dish.IsSoldOut == shouldBeSoldOut)
                {
                    continue;
                }

                dish.IsSoldOut = shouldBeSoldOut;
                dish.UpdatedAt = writtenAt;
                dish.UpdatedBy = UpdatedByExpiry;
                changedCount++;
            }

            // 写 1 行审计（仅当有行被收口）。
            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                TerminalId = null,
                OperatorName = null,
                Action = ActionItemSoldOutExpire,
                OrderId = null,
                DetailId = null,
                IsUndoable = false,
                ClientEventId = null,
                AfterState = $"Auto:{autoCount};CrossDay:{crossDayCount}",
                Result = ResultSuccess,
                Remark = null,
                BusinessDate = businessDate,
                OccurredAt = writtenAt,
                CreatedAt = writtenAt,
            });
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            if (changedCount > 0)
            {
                var data = await SnapshotLoader.LoadAsync(db, now, cancellationToken).ConfigureAwait(false);
                snapshot.Load(data);
                journal.Reset(snapshot.Revision);
            }

            logger.LogInformation(
                "沽清定时恢复完成：auto={Auto} crossDay={CrossDay} dishesChanged={Changed}",
                autoCount,
                crossDayCount,
                changedCount);

            return new SoldOutExpiryResult(autoCount, crossDayCount, changedCount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return SoldOutExpiryResult.Empty;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "沽清定时恢复失败（下一拍继续）");
            return SoldOutExpiryResult.Empty;
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("沽清定时恢复后台任务启动：interval={IntervalSeconds}s", Interval.TotalSeconds);

        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await EmitOnceAsync(clock.GetLocalNow(), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 宿主停机：正常退出
        }
    }

    private static TimeSpan ResolveInterval(IConfiguration configuration)
    {
        var configured = configuration[IntervalConfigurationKey];
        return int.TryParse(configured, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(DefaultIntervalSeconds);
    }

    /// <summary>营业日：以 <c>BusinessDayStartHour</c> 为界（PRD 03 §2.13，与 <c>PosEventService</c> 同口径）。</summary>
    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }
}

/// <summary>沽清定时恢复单拍结果。</summary>
/// <param name="AutoTimeCount">到点恢复（<c>Ended/AutoTime</c>）成功收口行数。</param>
/// <param name="CrossDayCount">跨营业日失效（<c>Ended/CrossDay</c>）成功收口行数。</param>
/// <param name="IsSoldOutChangedCount"><c>DishItem.IsSoldOut</c> 被翻转的品项数。</param>
public sealed record SoldOutExpiryResult(int AutoTimeCount, int CrossDayCount, int IsSoldOutChangedCount)
{
    /// <summary>空结果（无收口 / 异常 / 取消）。</summary>
    public static SoldOutExpiryResult Empty { get; } = new(0, 0, 0);
}
