namespace Kds.Api.Services;

using System.Globalization;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Kds.Api.Routing;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Routing;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 概览看板 B-03 聚合查询（<c>GET /api/Admin/overview</c>）：走 L3 汇总表（<c>DailyStoreStat</c> / <c>DailyDimStat</c>），
/// **不扫 <c>OrderDetail</c> 明细全表**（PRD 10 §13.6.7 / §13.6.3）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么聚合在内存而不是 SQL SUM</b>：EF Core 的 SQLite provider 把 <c>decimal</c> 映射为 TEXT（与 DDL 的 REAL 无关），
/// SQL 端 <c>SUM(decimal)</c> 无法翻译；L3 日统计表按日期范围只有 ≤ 92 行/次，取回后内存累加是毫秒级的，
/// 同时保持 SQLite / SQL Server 两引擎结果一致（双引擎约定）。查询仍全部走索引
/// （<c>UX_DailyStoreStat_Date</c> / <c>UX_DailyDimStat</c> / <c>IX_OrderDetail_Biz</c> / <c>IX_Outbox_DeadLetter</c>）。
/// </para>
/// <para>
/// <b>KPI 口径</b>：超时数 / 退单数 / 报损数均为**份数**（<c>TimeoutQty</c> / <c>CancelledQty</c> / <c>VoidQty</c>）；
/// 平均出品 = <c>ΣSumElapsedSeconds / ΣElapsedCount</c>（起菜→制作完成的加权平均，不是日平均再平均）。
/// 单日对比取前 7 个营业日，分母按 <c>StoreConfig.CompareDivisorMode</c>（默认 <c>EffectiveDays</c>）；
/// 区间对比取上一等长营业日区间的合计（PRD 10 §13.6.8 ②）。
/// </para>
/// </remarks>
public sealed class AdminOverviewService(KdsDbContext db, MasterSnapshot snapshot, RoutingCache routingCache)
{
    /// <summary>时间范围 token：今天（当前营业日）。</summary>
    public const string RangeToday = "today";

    /// <summary>时间范围 token：最近 5 个营业日。</summary>
    public const string Range5Days = "5d";

    /// <summary>时间范围 token：最近 7 个营业日。</summary>
    public const string Range7Days = "7d";

    /// <summary>时间范围 token：最近 30 个营业日。</summary>
    public const string Range30Days = "30d";

    /// <summary>时间范围 token：最近 3 个营业月（当前营业月 + 前 2 个营业月）。</summary>
    public const string Range3Months = "3m";

    /// <summary>默认分母模式（<c>StoreConfig.CompareDivisorMode</c> 缺省值，PRD 10 §13.6.8 ②）。</summary>
    public const string DivisorEffectiveDays = "EffectiveDays";

    /// <summary>固定 7 天分母模式。</summary>
    public const string DivisorFixedSeven = "FixedSeven";

    /// <summary>异常提醒类型：跨日未完成。</summary>
    public const string AlertCrossDayOpen = "CrossDayOpen";

    /// <summary>异常提醒类型：沽清待确认。</summary>
    public const string AlertSoldOutPending = "SoldOutPending";

    /// <summary>异常提醒类型：打印积压。</summary>
    public const string AlertPrintBacklog = "PrintBacklog";

    /// <summary>异常提醒类型：归档失败。</summary>
    public const string AlertArchiveFailed = "ArchiveFailed";

    /// <summary>异常提醒类型：Outbox 死信。</summary>
    public const string AlertOutboxDeadLetter = "OutboxDeadLetter";

    /// <summary>异常提醒类型：路由自检错误（第 6 型；设计 stage-no-station-degradation.md §4.7）。</summary>
    public const string AlertRoutingSelfCheckErrors = "RoutingSelfCheckErrors";

    /// <summary>档口维度取值（<c>DailyDimStat.Dimension</c>，PRD 07 §9.23）。</summary>
    private const string StationDimension = "Station";

    /// <summary>趋势固定展示近 7 个营业日（PRD UI 清单 §4.2）。</summary>
    private const int TrendDays = 7;

    /// <summary>单日对比取前 7 个营业日（PRD 10 §13.6.8 ②）。</summary>
    private const int CompareLookbackDays = 7;

    /// <summary>对比指标键：平均出品。</summary>
    private const string MetricAvgProducedSeconds = "AvgProducedSeconds";

    /// <summary>对比指标键：超时数。</summary>
    private const string MetricTimeoutCount = "TimeoutCount";

    /// <summary>对比指标键：退单数。</summary>
    private const string MetricCancelledCount = "CancelledCount";

    /// <summary>对比指标键：报损数。</summary>
    private const string MetricVoidCount = "VoidCount";

    /// <summary>「最近 3 月」覆盖的营业月数（当前月 + 前 2 月）。</summary>
    private const int MonthSpan = 3;

    /// <summary>
    /// 读取概览看板数据。
    /// </summary>
    /// <param name="range">时间范围 token（<c>today|5d|7d|30d|3m</c>）；空 = <c>today</c>。</param>
    /// <param name="date">锚点日期 <c>yyyy-MM-dd</c>（「选择日期」用）；空 = 当前营业日。</param>
    /// <param name="now">Master 时钟当前时刻（本地偏移）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功返回 <see cref="OverviewDto"/>；非法范围 / 日期返回 <c>VALIDATION_FAILED</c> 信封。</returns>
    public async Task<ApiOutcome<OverviewDto>> GetOverviewAsync(
        string? range,
        string? date,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        if (!TryNormalizeRange(range, out var normalizedRange))
        {
            return ApiOutcome<OverviewDto>.Fail(ErrorCode.ValidationFailed, "InvalidRange");
        }

        DateOnly? explicitDate = null;
        if (!string.IsNullOrWhiteSpace(date))
        {
            if (!DateOnly.TryParseExact(date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            {
                return ApiOutcome<OverviewDto>.Fail(ErrorCode.ValidationFailed, "InvalidDate");
            }

            explicitDate = parsed;
        }

        var config = await LoadConfigAsync(cancellationToken).ConfigureAwait(false);
        var startHour = config?.BusinessDayStartHour ?? 6;
        var todayBusinessDate = BusinessDateOf(now, startHour);

        var anchor = explicitDate ?? todayBusinessDate;
        var (from, to) = ResolveWindow(normalizedRange, anchor);

        var spanDays = to.DayNumber - from.DayNumber + 1;
        var isSingleDay = spanDays == 1;

        // 当前窗口 + 对比窗口（单日：前 7 日；区间：上一等长区间）连续，另把趋势起点（to-6）也纳入同一次查询
        DateOnly prevFrom;
        DateOnly prevTo;
        if (isSingleDay)
        {
            prevFrom = from.AddDays(-CompareLookbackDays);
            prevTo = from.AddDays(-1);
        }
        else
        {
            prevFrom = from.AddDays(-spanDays);
            prevTo = from.AddDays(-1);
        }

        var trendFrom = to.AddDays(-(TrendDays - 1));
        var queryFrom = prevFrom < trendFrom ? prevFrom : trendFrom;

        var storeId = snapshot.Store.StoreId;
        if (string.IsNullOrEmpty(storeId))
        {
            storeId = config?.StoreId ?? string.Empty;
        }

        // ① L3 门店日统计：一次查询覆盖当前窗口 + 对比窗口 + 趋势窗口（走 UX_DailyStoreStat_Date）
        var statRows = await db.DailyStoreStats
            .AsNoTracking()
            .Where(row => row.StoreId == storeId && row.StatDate >= queryFrom && row.StatDate <= to)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var currentRows = statRows.Where(row => row.StatDate >= from && row.StatDate <= to).ToList();
        var prevRows = statRows.Where(row => row.StatDate >= prevFrom && row.StatDate <= prevTo).ToList();
        var current = WindowTotals.From(currentRows);
        var previous = WindowTotals.From(prevRows);
        var hasData = currentRows.Count > 0;

        // ② KPI（口径：份数；平均出品 = ΣSum/ΣCount 加权）
        var avgProducedSeconds = current.AvgProducedSeconds();
        var timeoutRate = current.OutputQty > 0m ? Round4(current.TimeoutQty / current.OutputQty) : 0m;
        var cancelledRate = current.TotalQty > 0m ? Round4(current.CancelledQty / current.TotalQty) : 0m;
        var voidRate = current.OutputQty > 0m ? Round4(current.VoidQty / current.OutputQty) : 0m;

        // ③ 待制作：内存投影实时值（只读在制行，不查明细）
        var pendingCount = 0m;
        foreach (var line in snapshot.QueryLines())
        {
            if (line.Line.IsTerminal)
            {
                continue;
            }

            var remaining = line.Line.RemainingQty;
            if (remaining > 0m)
            {
                pendingCount += remaining;
            }
        }

        // ④ 出品趋势（近 7 个营业日；无数据日补 0）
        var trend = BuildTrend(statRows, trendFrom, to);

        // ⑤ 档口负荷（所选日期，Dimension = Station）
        var stationLoad = await LoadStationLoadAsync(storeId, to, cancellationToken).ConfigureAwait(false);

        // ⑥ 异常提醒（6 项：5 项窄索引计数 + 第 6 型路由自检错误读 RoutingCache 单例）
        var alerts = await LoadAlertsAsync(storeId, todayBusinessDate, cancellationToken).ConfigureAwait(false);

        // ⑦ 对比（单日比前 7 日均值，分母取 CompareDivisorMode；区间比上一等长区间合计）
        var divisorMode = NormalizeDivisorMode(config?.CompareDivisorMode);
        var isNewStore = config?.FirstBusinessDate is { } firstBusinessDate
            && to.DayNumber - firstBusinessDate.DayNumber < 2;
        var comparison = BuildComparison(
            isSingleDay, divisorMode, spanDays, prevRows, current, previous, hasData, isNewStore);

        var dto = new OverviewDto(
            ErrorCode.Ok.ToWireName(),
            normalizedRange,
            from,
            to,
            hasData,
            pendingCount,
            avgProducedSeconds,
            current.TimeoutQty,
            timeoutRate,
            current.CancelledQty,
            cancelledRate,
            current.VoidQty,
            voidRate,
            current.VoidAmount,
            trend,
            stationLoad,
            alerts,
            comparison,
            TruncateToSeconds(now));

        return ApiOutcome<OverviewDto>.Ok(dto);
    }

    private async Task<StoreConfigSnapshot?> LoadConfigAsync(CancellationToken cancellationToken)
        => await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .Select(config => new StoreConfigSnapshot(
                config.StoreId,
                config.BusinessDayStartHour,
                config.CompareDivisorMode,
                config.FirstBusinessDate))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    private async Task<IReadOnlyList<StationLoadDto>> LoadStationLoadAsync(
        string storeId,
        DateOnly statDate,
        CancellationToken cancellationToken)
    {
        var rows = await db.DailyDimStats
            .AsNoTracking()
            .Where(row => row.StoreId == storeId && row.StatDate == statDate && row.Dimension == StationDimension)
            .Select(row => new { row.DimKey, row.DimNameSnapshot, row.OutputQty })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return [];
        }

        var total = 0m;
        foreach (var row in rows)
        {
            if (row.OutputQty > 0m)
            {
                total += row.OutputQty;
            }
        }

        var result = new List<StationLoadDto>(rows.Count);
        foreach (var row in rows)
        {
            var percent = total > 0m ? Math.Round(row.OutputQty / total * 100m, 1, MidpointRounding.AwayFromZero) : 0m;
            result.Add(new StationLoadDto(
                row.DimKey,
                string.IsNullOrWhiteSpace(row.DimNameSnapshot) ? row.DimKey : row.DimNameSnapshot!,
                row.OutputQty,
                percent));
        }

        result.Sort((left, right) =>
        {
            var byPercent = right.LoadPercent.CompareTo(left.LoadPercent);
            return byPercent != 0 ? byPercent : StringComparer.Ordinal.Compare(left.StationName, right.StationName);
        });

        return result;
    }

    private async Task<IReadOnlyList<OverviewAlertDto>> LoadAlertsAsync(
        string storeId,
        DateOnly todayBusinessDate,
        CancellationToken cancellationToken)
    {
        // 跨日未完成 = 仍停在非终态工序且营业日早于当前营业日（PRD 03 §2.14；走 IX_OrderDetail_Biz）
        var crossDay = await db.OrderDetails
            .AsNoTracking()
            .CountAsync(
                row => !row.IsDeleted
                    && row.BusinessDate < todayBusinessDate
                    && (row.WorkflowStage == WorkflowStage.Pending
                        || row.WorkflowStage == WorkflowStage.Prep
                        || row.WorkflowStage == WorkflowStage.Cook
                        || row.WorkflowStage == WorkflowStage.Expo),
                cancellationToken)
            .ConfigureAwait(false);

        // 沽清待确认 = SoldOutLog.Status = Requested（PRD 07 §9.15b）
        var soldOutPending = await db.SoldOutLogs
            .AsNoTracking()
            .CountAsync(
                row => row.StoreId == storeId && !row.IsDeleted && row.Status == "Requested",
                cancellationToken)
            .ConfigureAwait(false);

        // 打印积压 = 排队中 / 打印中（PRD 07 §9.20 的队列态）
        var printBacklog = await db.PrintJobs
            .AsNoTracking()
            .CountAsync(
                row => row.StoreId == storeId && (row.Status == "Pending" || row.Status == "Printing"),
                cancellationToken)
            .ConfigureAwait(false);

        // 归档失败 = 归档卷损坏（Corrupted，PRD 10 §14.1.5；兼容 Failed 取值）
        var archiveFailed = await db.ArchiveVolumes
            .AsNoTracking()
            .CountAsync(
                row => row.StoreId == storeId && (row.Status == "Corrupted" || row.Status == "Failed"),
                cancellationToken)
            .ConfigureAwait(false);

        // Outbox 死信 = Status = DeadLetter（PRD 07 §9.14.1）
        var outboxDeadLetter = await db.OutboxMessages
            .AsNoTracking()
            .CountAsync(
                row => row.StoreId == storeId && row.Status == OutboxStatuses.DeadLetter,
                cancellationToken)
            .ConfigureAwait(false);

        // 路由自检错误（第 6 型）= 最近一次路由快照 Findings 中 Level == Error 的条数；
        // 只读 RoutingCache 单例的 Current（未建过期快照时 0，绝不在此请求里现场触发全量重建——概览是 L3 汇总接口）
        var routingSelfCheckErrors = 0;
        var routingSnapshot = routingCache.Current;
        if (routingSnapshot is not null)
        {
            foreach (var finding in routingSnapshot.Findings)
            {
                if (string.Equals(finding.Level, RoutingLevels.Error, StringComparison.Ordinal))
                {
                    routingSelfCheckErrors++;
                }
            }
        }

        return
        [
            new OverviewAlertDto(AlertCrossDayOpen, crossDay),
            new OverviewAlertDto(AlertSoldOutPending, soldOutPending),
            new OverviewAlertDto(AlertPrintBacklog, printBacklog),
            new OverviewAlertDto(AlertArchiveFailed, archiveFailed),
            new OverviewAlertDto(AlertOutboxDeadLetter, outboxDeadLetter),
            new OverviewAlertDto(AlertRoutingSelfCheckErrors, routingSelfCheckErrors),
        ];
    }

    private static IReadOnlyList<ProducedTrendPointDto> BuildTrend(
        IReadOnlyList<DailyStoreStat> statRows,
        DateOnly trendFrom,
        DateOnly trendTo)
    {
        var byDate = new Dictionary<DateOnly, List<DailyStoreStat>>();
        foreach (var row in statRows)
        {
            if (row.StatDate < trendFrom || row.StatDate > trendTo)
            {
                continue;
            }

            if (!byDate.TryGetValue(row.StatDate, out var dayRows))
            {
                dayRows = [];
                byDate[row.StatDate] = dayRows;
            }

            dayRows.Add(row);
        }

        var trend = new List<ProducedTrendPointDto>(TrendDays);
        for (var date = trendFrom; date <= trendTo; date = date.AddDays(1))
        {
            if (byDate.TryGetValue(date, out var dayRows))
            {
                var producedQty = 0m;
                foreach (var row in dayRows)
                {
                    producedQty += row.OutputQty;
                }

                trend.Add(new ProducedTrendPointDto(date, producedQty, WindowTotals.From(dayRows).AvgProducedSeconds()));
            }
            else
            {
                trend.Add(new ProducedTrendPointDto(date, 0m, null));
            }
        }

        return trend;
    }

    private static OverviewComparisonDto BuildComparison(
        bool isSingleDay,
        string divisorMode,
        int spanDays,
        IReadOnlyList<DailyStoreStat> prevRows,
        WindowTotals current,
        WindowTotals previous,
        bool hasCurrentData,
        bool isNewStore)
    {
        var mode = isSingleDay ? "SingleDay" : "Range";
        var prevAvg = previous.AvgProducedSeconds();
        decimal? timeoutBaseline = null;
        decimal? cancelledBaseline = null;
        decimal? voidBaseline = null;
        decimal? avgBaseline = null;
        var divisor = 0;

        if (!isNewStore)
        {
            if (isSingleDay)
            {
                // 分母：EffectiveDays = 前 7 日中实际有数据的天数；FixedSeven = 固定 7（PRD 10 §13.6.8 ②）
                var effectiveDays = prevRows.Select(row => row.StatDate).Distinct().Count();
                divisor = string.Equals(divisorMode, DivisorFixedSeven, StringComparison.Ordinal)
                    ? CompareLookbackDays
                    : effectiveDays;

                if (divisor > 0)
                {
                    timeoutBaseline = Math.Round(previous.TimeoutQty / divisor, 4, MidpointRounding.AwayFromZero);
                    cancelledBaseline = Math.Round(previous.CancelledQty / divisor, 4, MidpointRounding.AwayFromZero);
                    voidBaseline = Math.Round(previous.VoidQty / divisor, 4, MidpointRounding.AwayFromZero);
                }

                avgBaseline = prevAvg;
            }
            else
            {
                // 上一等长营业日区间：比合计（不除），Divisor 记录上一区间天数 N
                divisor = spanDays;
                if (prevRows.Count > 0)
                {
                    timeoutBaseline = previous.TimeoutQty;
                    cancelledBaseline = previous.CancelledQty;
                    voidBaseline = previous.VoidQty;
                }

                avgBaseline = prevAvg;
            }
        }

        decimal? currentAvg = hasCurrentData ? current.AvgProducedSeconds() : null;
        var metrics = new List<MetricComparisonDto>
        {
            BuildMetric(
                MetricAvgProducedSeconds,
                currentAvg,
                avgBaseline),
            BuildMetric(
                MetricTimeoutCount,
                hasCurrentData ? current.TimeoutQty : null,
                timeoutBaseline),
            BuildMetric(
                MetricCancelledCount,
                hasCurrentData ? current.CancelledQty : null,
                cancelledBaseline),
            BuildMetric(
                MetricVoidCount,
                hasCurrentData ? current.VoidQty : null,
                voidBaseline),
        };

        return new OverviewComparisonDto(mode, divisorMode, divisor, metrics);
    }

    private static MetricComparisonDto BuildMetric(string metric, decimal? current, decimal? baseline)
    {
        decimal? deltaRate = null;
        if (current is { } cur && baseline is { } bas && bas > 0m)
        {
            deltaRate = Round4((cur - bas) / bas);
        }

        return new MetricComparisonDto(metric, current, baseline, deltaRate);
    }

    /// <summary>时间范围 token 归一化（大小写不敏感）；不在白名单返回 false。</summary>
    private static bool TryNormalizeRange(string? raw, out string normalized)
    {
        var token = string.IsNullOrWhiteSpace(raw) ? RangeToday : raw.Trim().ToLowerInvariant();
        switch (token)
        {
            case RangeToday:
            case Range5Days:
            case Range7Days:
            case Range30Days:
            case Range3Months:
                normalized = token;
                return true;
            default:
                normalized = string.Empty;
                return false;
        }
    }

    /// <summary>UI 时间控件 → 后台营业日区间（PRD 10 §13.6.8 ① 映射表）。</summary>
    private static (DateOnly From, DateOnly To) ResolveWindow(string range, DateOnly anchor) => range switch
    {
        Range5Days => (anchor.AddDays(-4), anchor),
        Range7Days => (anchor.AddDays(-6), anchor),
        Range30Days => (anchor.AddDays(-29), anchor),
        Range3Months => (new DateOnly(anchor.Year, anchor.Month, 1).AddMonths(-(MonthSpan - 1)), anchor),
        _ => (anchor, anchor),
    };

    private static string NormalizeDivisorMode(string? raw)
        => string.Equals(raw?.Trim(), DivisorFixedSeven, StringComparison.OrdinalIgnoreCase)
            ? DivisorFixedSeven
            : DivisorEffectiveDays;

    /// <summary>营业日：以 <c>BusinessDayStartHour</c> 为界（PRD 03 §2.13）。</summary>
    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    /// <summary>写库 / 响应时间统一秒级精度（AGENTS.md 双引擎约定）。</summary>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private static decimal Round4(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    /// <summary>门店配置里本服务用到的字段投影。</summary>
    private sealed record StoreConfigSnapshot(
        string StoreId,
        int BusinessDayStartHour,
        string CompareDivisorMode,
        DateOnly? FirstBusinessDate);

    /// <summary>一个营业日窗口内的 L3 汇总（内存累加，避免 SQLite decimal SUM 不可翻译）。</summary>
    private readonly record struct WindowTotals(
        decimal TotalQty,
        decimal OutputQty,
        long SumElapsedSeconds,
        int ElapsedCount,
        decimal TimeoutQty,
        decimal CancelledQty,
        decimal VoidQty,
        decimal VoidAmount)
    {
        /// <summary>汇总一组日统计行。</summary>
        public static WindowTotals From(IReadOnlyList<DailyStoreStat> rows)
        {
            var totalQty = 0m;
            var outputQty = 0m;
            long sumElapsed = 0;
            var elapsedCount = 0;
            var timeoutQty = 0m;
            var cancelledQty = 0m;
            var voidQty = 0m;
            var voidAmount = 0m;

            foreach (var row in rows)
            {
                totalQty += row.TotalQty;
                outputQty += row.OutputQty;
                sumElapsed += row.SumElapsedSeconds;
                elapsedCount += row.ElapsedCount;
                timeoutQty += row.TimeoutQty;
                cancelledQty += row.CancelledQty;
                voidQty += row.VoidQty;
                voidAmount += row.VoidAmount;
            }

            return new WindowTotals(
                totalQty, outputQty, sumElapsed, elapsedCount, timeoutQty, cancelledQty, voidQty, voidAmount);
        }

        /// <summary>加权平均总出品时长（秒）= ΣSumElapsedSeconds / ΣElapsedCount；无样本返回 null。</summary>
        public int? AvgProducedSeconds()
        {
            if (ElapsedCount <= 0)
            {
                return null;
            }

            return (int)Math.Round((decimal)SumElapsedSeconds / ElapsedCount, MidpointRounding.AwayFromZero);
        }
    }
}
