namespace Kds.Api.Reporting;

using System.Globalization;
using Dapper;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 报表 L3 聚合调度（设计 <c>docs/Design/reporting.md</c> §4.3 / §4.4，BackgroundService，每 60s 一拍）。
/// </summary>
/// <remarks>
/// <para>
/// 每 <see cref="Interval"/>（<c>Kds:Reports:ScanSeconds</c>，缺省 60s）一拍，首拍在间隔之后触发；
/// 每拍按序执行：
/// <list type="number">
/// <item><b>T0 今日滚动</b>：距上次 T0 ≥ <see cref="RollingInterval"/>（<c>Kds:Reports:RollingSeconds</c>，缺省 300s）且今日 <c>EXISTS R</c> → 聚合今日；无明细不写行。</item>
/// <item><b>T1 T+1 收口</b>：<c>now − TodayStart ≥ 30min</c> 且 <c>D = today − 1</c> 在保留期内、<c>D</c> 有明细、且（无 L3 行 或 <c>CalcVersion &lt; Current</c>）→ 聚合 <c>D</c>。</item>
/// <item><b>T3 脏日重算</b>：<see cref="ReportDirtyTracker.Drain"/> 取出的每个 <c>D &lt; today</c> 且有明细 → 聚合 <c>D</c>。</item>
/// <item><b>T4 每日对账</b>：每自然日一次（T1 窗口打开后）：<c>MAX(OrderDetail.UpdatedAt) &gt; DailyStoreStat.CreatedAt</c> 或有明细缺行的日期 → 逐日聚合（<c>min = today − OrderRetentionDays</c>）。</item>
/// <item><b>T5 回填</b>：每拍（与 T1/T4 同窗口）取 <c>[min, today − 1]</c> 内有明细的营业日，减去已有 <c>CalcVersion == Current</c> 行的日期，升序取前 <see cref="BackfillDaysPerTick"/> 个重算。</item>
/// </list>
/// T2 读时补齐在 <c>AdminReportService</c>（卡 6）落地；本服务只负责定时侧。
/// </para>
/// <para>
/// 单拍逻辑抽成 <see cref="EmitOnceAsync"/> 便于测试确定性直调；整拍异常只 <c>LogWarning</c> 不抛（沿用
/// <c>SoldOutExpiryHostedService</c> 口径）；每个日期聚合使用独立 scope / <c>KdsDbContext</c>。
/// </para>
/// </remarks>
/// <param name="scopes">作用域工厂（每个聚合日期一个 scope）。</param>
/// <param name="configuration">配置（<c>Kds:Reports:*</c>）。</param>
/// <param name="clock">Master 时钟。</param>
/// <param name="dirtyTracker">脏营业日登记器（singleton）。</param>
/// <param name="logger">日志。</param>
public sealed class ReportAggregationHostedService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    TimeProvider clock,
    ReportDirtyTracker dirtyTracker,
    ILogger<ReportAggregationHostedService> logger) : BackgroundService
{
    /// <summary>拍周期配置键（秒）。</summary>
    public const string ScanSecondsConfigurationKey = "Kds:Reports:ScanSeconds";

    /// <summary>T0 今日滚动最小间隔配置键（秒）。</summary>
    public const string RollingSecondsConfigurationKey = "Kds:Reports:RollingSeconds";

    /// <summary>T5 每拍最多回填天数配置键。</summary>
    public const string BackfillDaysPerTickConfigurationKey = "Kds:Reports:BackfillDaysPerTick";

    /// <summary>缺省拍周期（秒）。</summary>
    public const int DefaultScanSeconds = 60;

    /// <summary>缺省 T0 今日滚动最小间隔（秒）。</summary>
    public const int DefaultRollingSeconds = 300;

    /// <summary>缺省 T5 每拍最多回填天数。</summary>
    public const int DefaultBackfillDaysPerTick = 5;

    /// <summary>缺省订单保留天数（<c>StoreConfig.OrderRetentionDays</c> 未配置时的兜底）。</summary>
    public const int DefaultRetentionDays = 90;

    /// <summary>T1 收口窗口：营业日开始后 30 分钟（B26）。</summary>
    public static readonly TimeSpan CloseGateDelay = TimeSpan.FromMinutes(30);

    /// <summary>
    /// T4 对账取数 SQL（设计 §4.3 T4 原句）：按营业日分组取 <c>MAX(UpdatedAt)</c>。
    /// <para>
    /// 走 Dapper 只读查询（共用 <see cref="KdsDbContext"/> 连接）：EF Core 的 SQLite provider 不能翻译
    /// <c>DateTimeOffset</c> 的 <c>Max</c> 聚合（<c>NotSupportedException</c>）；该 SQL 走 <c>IX_OrderDetail_Biz</c>，
    /// 双引擎通用（SQLite 下时间列同为统一文本格式，同偏移文本序与时间序一致；SQL Server 原生 <c>datetimeoffset</c>）。
    /// </para>
    /// </summary>
    private const string DetailMaxUpdatedSql = """
        SELECT BusinessDate AS BusinessDate, MAX(UpdatedAt) AS MaxUpdatedAt
        FROM OrderDetail
        WHERE IsDeleted = 0 AND BusinessDate >= @MinDate AND BusinessDate < @Today
        GROUP BY BusinessDate
        """;

    /// <summary>实际拍周期。</summary>
    public TimeSpan Interval { get; } = TimeSpan.FromSeconds(
        ResolvePositiveInt(configuration, ScanSecondsConfigurationKey, DefaultScanSeconds));

    /// <summary>T0 今日滚动最小间隔。</summary>
    public TimeSpan RollingInterval { get; } = TimeSpan.FromSeconds(
        ResolvePositiveInt(configuration, RollingSecondsConfigurationKey, DefaultRollingSeconds));

    /// <summary>T5 每拍最多回填天数。</summary>
    public int BackfillDaysPerTick { get; } =
        ResolvePositiveInt(configuration, BackfillDaysPerTickConfigurationKey, DefaultBackfillDaysPerTick);

    private DateTimeOffset? _lastRollingAt;
    private DateOnly? _lastReconcileNaturalDate;

    /// <summary>执行一拍（定时循环与测试共用）。</summary>
    /// <param name="now">Master 时钟当前时刻（测试可指定）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍聚合结果；异常 / 取消时返回空结果。</returns>
    public async Task<ReportAggregationResult> EmitOnceAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();

            var storeConfig = await db.StoreConfigs
                .AsNoTracking()
                .OrderBy(config => config.Uid)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (storeConfig is null)
            {
                logger.LogWarning("报表聚合跳过：库内没有门店配置");
                return ReportAggregationResult.Empty;
            }

            var storeId = storeConfig.StoreId;
            var startHour = storeConfig.BusinessDayStartHour;
            var today = BusinessDateOf(now, startHour);
            var todayStart = BusinessDayStart(today, startHour, now.Offset);
            var retentionDays = storeConfig.OrderRetentionDays > 0
                ? storeConfig.OrderRetentionDays
                : DefaultRetentionDays;
            var minDate = today.AddDays(-retentionDays);
            var closeGateOpen = now - todayStart >= CloseGateDelay;

            // ── T0 今日滚动（每 RollingInterval；仅当今日有明细）──────────────────
            var rolledToday = false;
            if (_lastRollingAt is null || now - _lastRollingAt.Value >= RollingInterval)
            {
                if (await HasDetailsAsync(db, today, cancellationToken).ConfigureAwait(false))
                {
                    await AggregateAsync(today, now, cancellationToken).ConfigureAwait(false);
                    rolledToday = true;
                    logger.LogInformation("报表聚合 T0 今日滚动：date={Date}", today);
                }

                _lastRollingAt = now;
            }

            // ── T1 T+1 收口（营业日开始 + 30min；D = today − 1）────────────────────
            var closedDays = new List<DateOnly>();
            var yesterday = today.AddDays(-1);
            if (closeGateOpen && yesterday >= minDate
                && await HasDetailsAsync(db, yesterday, cancellationToken).ConfigureAwait(false))
            {
                var calcVersion = await db.DailyStoreStats
                    .AsNoTracking()
                    .Where(row => row.StoreId == storeId && row.StatDate == yesterday)
                    .Select(row => (int?)row.CalcVersion)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (calcVersion is null || calcVersion < ReportCalcVersion.Current)
                {
                    await AggregateAsync(yesterday, now, cancellationToken).ConfigureAwait(false);
                    closedDays.Add(yesterday);
                    logger.LogInformation("报表聚合 T1 T+1 收口：date={Date}", yesterday);
                }
            }

            // ── T3 脏日重算（Drain 原子取出；D < today 且有明细）───────────────────
            var dirtyDays = new List<DateOnly>();
            foreach (var date in dirtyTracker.Drain())
            {
                if (date >= today)
                {
                    continue;
                }

                if (!await HasDetailsAsync(db, date, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                await AggregateAsync(date, now, cancellationToken).ConfigureAwait(false);
                dirtyDays.Add(date);
                logger.LogInformation("报表聚合 T3 脏日重算：date={Date}", date);
            }

            // ── T4 每日对账（每自然日一次；T1 窗口打开后）──────────────────────────
            var reconciledDays = new List<DateOnly>();
            var naturalDate = DateOnly.FromDateTime(now.LocalDateTime);
            if (closeGateOpen && _lastReconcileNaturalDate != naturalDate)
            {
                reconciledDays = await ReconcileAsync(db, storeId, minDate, today, now, cancellationToken)
                    .ConfigureAwait(false);
                _lastReconcileNaturalDate = naturalDate;
            }

            // ── T5 回填（每拍；与 T1/T4 同窗口：营业日开始 30 分钟内不碰历史日）────────
            // 门禁沿用 T1 窗口：06:29 时 yesterday 仍必须无行（B26），回填不能抢在 T1 收口之前。
            var backfilledDays = closeGateOpen
                ? await BackfillAsync(db, storeId, minDate, today, now, cancellationToken).ConfigureAwait(false)
                : [];

            if (rolledToday || closedDays.Count > 0 || dirtyDays.Count > 0
                || reconciledDays.Count > 0 || backfilledDays.Count > 0)
            {
                logger.LogInformation(
                    "报表聚合完成：today={Rolled} t1={T1} t3={T3} t4={T4} t5={T5}",
                    rolledToday ? 1 : 0,
                    closedDays.Count,
                    dirtyDays.Count,
                    reconciledDays.Count,
                    backfilledDays.Count);
            }

            return new ReportAggregationResult(
                rolledToday,
                closedDays,
                dirtyDays,
                reconciledDays,
                backfilledDays);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ReportAggregationResult.Empty;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "报表聚合失败（下一拍继续）");
            return ReportAggregationResult.Empty;
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation(
            "报表聚合后台任务启动：interval={IntervalSeconds}s rolling={RollingSeconds}s backfill={BackfillDays}",
            Interval.TotalSeconds,
            RollingInterval.TotalSeconds,
            BackfillDaysPerTick);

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

    /// <summary>T4 对账：<c>MAX(UpdatedAt) &gt; CreatedAt</c> 或有明细缺行的日期 → 逐日聚合。</summary>
    private async Task<List<DateOnly>> ReconcileAsync(
        KdsDbContext db,
        string storeId,
        DateOnly minDate,
        DateOnly today,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        // ① 每营业日明细最后改动时刻（Dapper 只读 SQL；全按字符串读，SQLite 下时间/日期均 TEXT）
        // 日期参数按 yyyy-MM-dd 文本传入（与 CompletedQueryService 同口径：Dapper 不直接绑 DateOnly）
        var connection = db.Database.GetDbConnection();
        var parameters = new DynamicParameters();
        parameters.Add("@MinDate", minDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        parameters.Add("@Today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        var detailMaxRows = await connection.QueryAsync<DetailMaxRow>(new CommandDefinition(
            DetailMaxUpdatedSql,
            parameters,
            cancellationToken: cancellationToken)).ConfigureAwait(false);

        var detailMaxByDate = new Dictionary<DateOnly, DateTimeOffset>();
        foreach (var row in detailMaxRows)
        {
            if (!DateTime.TryParse(row.BusinessDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var businessDate)
                || !DateTimeOffset.TryParse(row.MaxUpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var maxUpdatedAt))
            {
                continue;
            }

            detailMaxByDate[DateOnly.FromDateTime(businessDate)] = maxUpdatedAt;
        }

        // ② L3 已有行（走 UX_DailyStoreStat_Date）
        var statRows = await db.DailyStoreStats
            .AsNoTracking()
            .Where(row => row.StoreId == storeId && row.StatDate >= minDate && row.StatDate < today)
            .Select(row => new { row.StatDate, row.CreatedAt })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var createdAtByDate = new Dictionary<DateOnly, DateTimeOffset>(statRows.Count);
        foreach (var row in statRows)
        {
            createdAtByDate[row.StatDate] = row.CreatedAt;
        }

        var reconciled = new List<DateOnly>();
        foreach (var pair in detailMaxByDate.OrderBy(pair => pair.Key))
        {
            var stale = !createdAtByDate.TryGetValue(pair.Key, out var createdAt)
                || pair.Value > createdAt;
            if (!stale)
            {
                continue;
            }

            await AggregateAsync(pair.Key, now, cancellationToken).ConfigureAwait(false);
            reconciled.Add(pair.Key);
        }

        if (reconciled.Count > 0)
        {
            logger.LogInformation("报表聚合 T4 每日对账：recalculated={Count}", reconciled.Count);
        }

        return reconciled;
    }

    /// <summary>T4 对账行（全按字符串读：SQLite 把 DateOnly / DateTimeOffset 存 TEXT，SQL Server 由 Dapper 转字符串）。</summary>
    private sealed class DetailMaxRow
    {
        public string BusinessDate { get; set; } = null!;

        public string MaxUpdatedAt { get; set; } = null!;
    }

    /// <summary>T5 回填：有明细且缺行 / 旧版本，升序取前 <see cref="BackfillDaysPerTick"/> 天。</summary>
    private async Task<List<DateOnly>> BackfillAsync(
        KdsDbContext db,
        string storeId,
        DateOnly minDate,
        DateOnly today,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var detailDates = await db.OrderDetails
            .AsNoTracking()
            .Where(detail => !detail.IsDeleted
                && detail.BusinessDate >= minDate
                && detail.BusinessDate < today)
            .Select(detail => detail.BusinessDate)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (detailDates.Count == 0)
        {
            return [];
        }

        var currentDates = await db.DailyStoreStats
            .AsNoTracking()
            .Where(row => row.StoreId == storeId
                && row.StatDate >= minDate
                && row.StatDate < today
                && row.CalcVersion >= ReportCalcVersion.Current)
            .Select(row => row.StatDate)
            .Distinct()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var currentSet = currentDates.ToHashSet();

        var candidates = detailDates
            .Where(date => !currentSet.Contains(date))
            .OrderBy(date => date)
            .Take(BackfillDaysPerTick)
            .ToList();

        foreach (var date in candidates)
        {
            await AggregateAsync(date, now, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("报表聚合 T5 回填：date={Date}", date);
        }

        return candidates;
    }

    /// <summary>该营业日是否存在未删除明细（<c>EXISTS R</c>，走 <c>IX_OrderDetail_Biz</c>）。</summary>
    private static Task<bool> HasDetailsAsync(KdsDbContext db, DateOnly date, CancellationToken cancellationToken)
        => db.OrderDetails
            .AsNoTracking()
            .AnyAsync(detail => !detail.IsDeleted && detail.BusinessDate == date, cancellationToken);

    /// <summary>以独立 scope 解析 <see cref="ReportAggregator"/> 并聚合指定营业日。</summary>
    private async Task AggregateAsync(DateOnly date, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var aggregator = scope.ServiceProvider.GetRequiredService<ReportAggregator>();
        await aggregator.AggregateAsync(date, now, cancellationToken).ConfigureAwait(false);
    }

    private static int ResolvePositiveInt(IConfiguration configuration, string key, int defaultValue)
    {
        var configured = configuration[key];
        return int.TryParse(configured, out var value) && value > 0 ? value : defaultValue;
    }

    /// <summary>营业日：以 <c>BusinessDayStartHour</c> 为界（PRD 03 §2.13，与 <c>PosEventService</c> 同口径）。</summary>
    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    /// <summary>当前营业日的开始时刻（<c>today</c> 当日 <c>startHour:00:00</c>，沿用 <paramref name="offset"/>）。</summary>
    private static DateTimeOffset BusinessDayStart(DateOnly businessDate, int startHour, TimeSpan offset)
        => new(businessDate.Year, businessDate.Month, businessDate.Day, startHour, 0, 0, offset);
}

/// <summary>报表聚合单拍结果（测试 / 日志用）。</summary>
/// <param name="TodayRolled">本拍是否写了今日滚动行（T0）。</param>
/// <param name="ClosedDays">本拍 T1 收口的营业日。</param>
/// <param name="DirtyDays">本拍 T3 重算的脏营业日。</param>
/// <param name="ReconciledDays">本拍 T4 对账重算的营业日。</param>
/// <param name="BackfilledDays">本拍 T5 回填的营业日。</param>
public sealed record ReportAggregationResult(
    bool TodayRolled,
    IReadOnlyList<DateOnly> ClosedDays,
    IReadOnlyList<DateOnly> DirtyDays,
    IReadOnlyList<DateOnly> ReconciledDays,
    IReadOnlyList<DateOnly> BackfilledDays)
{
    /// <summary>空结果（无动作 / 异常 / 取消）。</summary>
    public static ReportAggregationResult Empty { get; } = new(false, [], [], [], []);
}
