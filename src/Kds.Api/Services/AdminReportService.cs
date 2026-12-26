namespace Kds.Api.Services;

using System.Globalization;
using System.Text.Json;
using Dapper;
using Kds.Api.Contracts;
using Kds.Api.Reporting;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 聚合报表端点业务（设计 <c>docs/Design/reporting.md</c> §6 + §5.4 + §6.3）：Summary 部分。
/// </summary>
/// <remarks>
/// <para>
/// <b>分界与一致性（§4.6 / §5.4）</b>：<c>D == today</c> → <see cref="ReportStatBuilder"/> 现算（不写库、不读今日 L3 行）；
/// <c>D &lt; today</c> → 读 L3（<c>DailyStoreStat</c> / <c>DailyDimStat</c>）；缺行且当日有明细 → T2 同步补算后读；
/// 无明细 → 零切片。窗口合并纯加法；<c>AvgProducedSeconds = ΣSum / ΣCount</c>（不把日均再平均）；
/// <c>P50/P90</c>：<c>SingleDay</c> → 日值；<c>Range</c> 且全店 → §3.1 直方图重算；<c>Range</c> 且餐别筛选 → <c>null</c>。
/// </para>
/// <para>
/// <b>读路径</b>：L3 读走 Dapper 原文 SQL，命中 <c>UX_DailyStoreStat_Date</c> / <c>IX_DailyDimStat_Dim</c>；
/// 固定条数查询（门店配置 1 + 店日序列 1 + 店行 1 + 明细存在性 ≤1 + 维度行 1 + 今日实时 1 组固定查询），**禁 N+1**；
/// 排序只用内存比较（<c>DishItemId</c> ordinal），**不按 <c>DateTimeOffset</c> 列排序**。
/// </para>
/// <para>
/// <b>边界</b>：本服务只实现 Summary；<c>Details</c> / CSV / 快照（<c>ReportSnapshotStore</c>）属卡 7/8，
/// <c>DataUpdatedAt</c> 暂取 <c>TruncateToSeconds(now)</c>。
/// </para>
/// </remarks>
/// <param name="db">库上下文（门店配置读 + Dapper 连接 + T2 聚合同 scope）。</param>
/// <param name="aggregator">L3 聚合器（今日实时取数 <c>LoadInputAsync</c> + T2 读时补齐 <c>AggregateAsync</c>）。</param>
public sealed class AdminReportService(KdsDbContext db, ReportAggregator aggregator)
{
    /// <summary>失败原因：<c>from</c>/<c>to</c> 仅 <c>range=custom</c> 允许（§6.1）。</summary>
    public const string ReasonDateRangeNotAllowed = "DateRangeNotAllowed";

    /// <summary>失败原因：<c>mealPeriod</c> 不在白名单（§6.1）。</summary>
    public const string ReasonInvalidMealPeriod = "InvalidMealPeriod";

    /// <summary>维度名：餐段（<c>DailyDimStat.Dimension</c>）。</summary>
    private const string DimensionMealPeriod = "MealPeriod";

    /// <summary>维度名：品项。</summary>
    private const string DimensionItem = "Item";

    /// <summary>维度名：品项×餐段。</summary>
    private const string DimensionItemMealPeriod = "ItemMealPeriod";

    /// <summary>维度名：时段。</summary>
    private const string DimensionHour = "Hour";

    /// <summary>维度名：时段×餐段。</summary>
    private const string DimensionHourMealPeriod = "HourMealPeriod";

    /// <summary>餐段维度无归属桶（明细 <c>MealPeriod IS NULL</c>）。</summary>
    private const string UnspecifiedMealPeriod = "Unspecified";

    /// <summary>餐段输出顺序（§6.3 固定顺序）。</summary>
    private static readonly string[] MealPeriodOrder =
    [
        "Breakfast",
        "Lunch",
        "Dinner",
        "LateNight",
        "Closed",
        UnspecifiedMealPeriod,
    ];

    /// <summary>12 桶上界（左闭右开；第 12 桶无上界），§3.1 唯一真值。</summary>
    private static readonly int[] ElapsedUpperBounds = [120, 300, 480, 600, 900, 1200, 1500, 1800, 2700, 3600, 5400];

    /// <summary>第 12 桶无上界且无各日 max 时的兜底秒数（§3.1）。</summary>
    private const int ElapsedLastBucketFallbackSeconds = 5400;

    /// <summary>排行榜固定取前 10（§6.3）。</summary>
    private const int RankingTopCount = 10;

    /// <summary>小时数（0..23）。</summary>
    private const int HourCount = 24;

    /// <summary>门店未配置时的营业日开始小时兜底（与既有 <c>AdminOverviewService</c> 同口径）。</summary>
    private const int DefaultBusinessDayStartHour = 6;

    private const string StoreStatSelectSql = """
        SELECT StatDate, OrderCount, DetailCount, TotalQty, OutputQty, CancelledCount, CancelledQty,
               CancelledAmount, CancelledAmountCount, DoneCount, RemindCount, RemindQty, GiftCount, GiftQty,
               GuestCount, TableCount, SumElapsedSeconds, ElapsedCount, P50ElapsedSeconds, P90ElapsedSeconds,
               MaxElapsedSeconds, ElapsedBuckets, TimeoutCount, TimeoutQty, SkipDoneCount, VoidCount, VoidQty,
               VoidAmount, VoidAmountCount
        FROM DailyStoreStat
        WHERE StoreId = @StoreId AND StatDate >= @FromDate AND StatDate <= @ToDate
        """;

    private const string DimStatSelectSql = """
        SELECT StatDate, Dimension, DimKey, DimNameSnapshot, OrderCount, DetailCount, TotalQty, OutputQty,
               CancelledQty, CancelledCount, CancelledAmount, CancelledAmountCount, RemindCount, RemindQty,
               TimeoutQty, TimeoutCount, VoidQty, VoidAmount, VoidAmountCount, GiftCount, GiftQty,
               SumElapsedSeconds, ElapsedCount, P50ElapsedSeconds, P90ElapsedSeconds, DoneCount
        FROM DailyDimStat
        WHERE StoreId = @StoreId AND Dimension IN @Dimensions AND StatDate >= @FromDate AND StatDate <= @ToDate
        """;

    private const string StoreStatDatesSql = """
        SELECT StatDate FROM DailyStoreStat WHERE StoreId = @StoreId
        """;

    private const string DetailDatesSql = """
        SELECT DISTINCT BusinessDate FROM OrderDetail
        WHERE IsDeleted = 0 AND BusinessDate >= @FromDate AND BusinessDate <= @ToDate
        """;

    /// <summary>
    /// <c>GET /api/Admin/Reports/Summary</c>：参数校验（<c>Reason</c> 集）→ 窗口解析 → L3 + 今日实时切片合并
    /// → 对比计算 → 榜单 / 时段 / 餐段组装 → T2 读时补齐。
    /// </summary>
    /// <param name="range">时间范围 token（<c>today|prev|5d|7d|30d|3m|custom</c>；空 = <c>today</c>；大小写不敏感）。</param>
    /// <param name="date">锚点营业日 <c>yyyy-MM-dd</c>（空 = 当前营业日；<c>range=custom</c> 时忽略）。</param>
    /// <param name="from">自定义区间起始日 <c>yyyy-MM-dd</c>（仅 <c>range=custom</c> 允许且必填）。</param>
    /// <param name="to">自定义区间结束日 <c>yyyy-MM-dd</c>（仅 <c>range=custom</c> 允许且必填）。</param>
    /// <param name="mealPeriod">餐别筛选（空 = 全部；<c>Breakfast|Lunch|Dinner|LateNight|Closed</c>，大小写不敏感）。</param>
    /// <param name="now">Master 时钟当前时刻（本地偏移）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功返回 <see cref="ReportSummaryDto"/>；非法参数返回 <c>VALIDATION_FAILED</c> + <c>Reason</c>。</returns>
    public async Task<ApiOutcome<ReportSummaryDto>> GetSummaryAsync(
        string? range,
        string? date,
        string? from,
        string? to,
        string? mealPeriod,
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        var token = NormalizeRangeToken(range);
        if (token is null)
        {
            return Fail(ReportWindowResolver.ReasonInvalidRange);
        }

        // from/to 仅 range=custom 允许（§6.1；resolver 对非 custom 忽略 from/to，端点层拦）
        if (!string.Equals(token, ReportWindowResolver.RangeCustom, StringComparison.Ordinal)
            && (!string.IsNullOrWhiteSpace(from) || !string.IsNullOrWhiteSpace(to)))
        {
            return Fail(ReasonDateRangeNotAllowed);
        }

        var config = await LoadConfigAsync(cancellationToken).ConfigureAwait(false);
        var storeId = config?.StoreId ?? string.Empty;
        var startHour = config?.BusinessDayStartHour ?? DefaultBusinessDayStartHour;
        var today = BusinessDateOf(now, startHour);

        var storeDates = await LoadStoreStatDatesAsync(storeId, cancellationToken).ConfigureAwait(false);
        var context = new ReportWindowContext(today, storeDates, config?.FirstBusinessDate, config?.CompareDivisorMode);
        var windowOutcome = ReportWindowResolver.ResolveWindow(
            new ReportWindowRequest(range, date, from, to),
            context);
        if (!windowOutcome.IsSuccess)
        {
            return ApiOutcome<ReportSummaryDto>.Fail(windowOutcome.Error!);
        }

        var window = windowOutcome.Value!;
        if (!TryParseMealPeriod(mealPeriod, out var mealName))
        {
            return Fail(ReasonInvalidMealPeriod);
        }

        var windowSet = new HashSet<DateOnly>(window.Dates);
        var baselineSet = new HashSet<DateOnly>(window.BaselineDates);

        // 需要读 L3 的日期（窗口 ∪ 基线中 < today 的日子；today 永远实时现算）
        var neededHistDates = new SortedSet<DateOnly>();
        foreach (var day in window.Dates)
        {
            if (day < today)
            {
                neededHistDates.Add(day);
            }
        }

        foreach (var day in window.BaselineDates)
        {
            if (day < today)
            {
                neededHistDates.Add(day);
            }
        }

        var storeRows = await LoadStoreStatRowsAsync(storeId, neededHistDates, cancellationToken).ConfigureAwait(false);

        // ── T2 读时补齐（§4.3 / B24）：窗口内 < today 缺 L3 行且当日有明细 → 同步聚合后读 ──
        var missingDates = new List<DateOnly>();
        foreach (var day in window.Dates)
        {
            if (day < today && !storeRows.ContainsKey(day))
            {
                missingDates.Add(day);
            }
        }

        if (missingDates.Count > 0)
        {
            var detailDates = await LoadDetailDatesAsync(missingDates, cancellationToken).ConfigureAwait(false);
            foreach (var day in missingDates)
            {
                if (!detailDates.Contains(day))
                {
                    continue;   // 无明细 → 零切片，不写行
                }

                var built = await aggregator.AggregateAsync(day, cancellationToken).ConfigureAwait(false);
                storeRows[day] = StoreStatRow.FromEntity(built.StoreStat);
            }
        }

        var dimRows = await LoadDimRowsAsync(storeId, neededHistDates, mealName, cancellationToken).ConfigureAwait(false);
        var dimIndex = new Dictionary<(DateOnly Date, string Dimension, string DimKey), DimRow>(dimRows.Count);
        foreach (var row in dimRows)
        {
            dimIndex[(row.StatDate, row.Dimension, row.DimKey)] = row;
        }

        // ── 今日实时（D == today → Builder 现算，不写库、不读今日 L3 行）──────────
        LiveDay? live = null;
        if (windowSet.Contains(today))
        {
            var input = await aggregator.LoadInputAsync(today, cancellationToken).ConfigureAwait(false);
            live = new LiveDay(ReportStatBuilder.Build(input));
        }

        SliceData? SliceFor(DateOnly day)
        {
            if (day == today)
            {
                if (live is null)
                {
                    return null;
                }

                return mealName is null ? live.StoreSlice : live.MealSlice(mealName);
            }

            if (!storeRows.TryGetValue(day, out var store))
            {
                return null;
            }

            if (mealName is null)
            {
                return store.ToSlice();
            }

            return dimIndex.TryGetValue((day, DimensionMealPeriod, mealName), out var dim) ? dim.ToSlice() : null;
        }

        // ── 切片字典（窗口 ∪ 基线；按餐别选好的同一份 → 同餐别基准同源）──────────
        var allSliceDates = new SortedSet<DateOnly>(window.Dates);
        foreach (var day in window.BaselineDates)
        {
            allSliceDates.Add(day);
        }

        var slices = new Dictionary<DateOnly, ReportDaySlice>();
        foreach (var day in allSliceDates)
        {
            var slice = SliceFor(day);
            if (slice is null)
            {
                continue;
            }

            slices[day] = new ReportDaySlice(
                slice.OrderCount,
                slice.DetailCount,
                slice.OutputQty,
                slice.CancelledQty,
                slice.RemindQty,
                slice.TimeoutQty,
                slice.VoidQty,
                slice.CancelledAmount,
                slice.CancelledAmountCount,
                slice.SumElapsedSeconds,
                slice.ElapsedCount);
        }

        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);
        var hasData = comparison.HasData;

        // ── 窗口合并（纯加法；均值加权、分位数单独按口径）────────────────────────
        var aggregate = new SliceAccumulator();
        var storeSlices = new List<SliceData>();
        foreach (var day in window.Dates)
        {
            var slice = SliceFor(day);
            if (slice is null)
            {
                continue;
            }

            aggregate.Add(slice);
            if (mealName is null)
            {
                storeSlices.Add(slice);
            }
        }

        var isSingleDay = string.Equals(window.Mode, ReportWindowResolver.ModeSingleDay, StringComparison.Ordinal);
        var singleDaySlice = isSingleDay ? SliceFor(window.FromDate) : null;

        int? p50;
        int? p90;
        int? maxElapsed;
        if (isSingleDay)
        {
            p50 = singleDaySlice?.P50ElapsedSeconds;
            p90 = singleDaySlice?.P90ElapsedSeconds;
            maxElapsed = mealName is null ? singleDaySlice?.MaxElapsedSeconds : null;
        }
        else if (mealName is null)
        {
            (p50, p90) = RecomputePercentiles(storeSlices);
            maxElapsed = MaxElapsedOf(storeSlices);
        }
        else
        {
            // Range 且 meal != null：维度表无直方图，不造假（§5.4 / D14）
            p50 = null;
            p90 = null;
            maxElapsed = null;
        }

        var kpis = BuildKpis(aggregate, hasData, p50, p90, maxElapsed);
        var loss = BuildLoss(kpis, aggregate);

        // ── 维度入口（窗口 = 历史窗口行 + 今日实时行；基线 = 历史基线行）─────────
        var windowDimEntries = new List<DimRow>(dimRows.Count + 16);
        var baselineDimEntries = new List<DimRow>();
        foreach (var row in dimRows)
        {
            if (windowSet.Contains(row.StatDate))
            {
                windowDimEntries.Add(row);
            }

            if (baselineSet.Contains(row.StatDate))
            {
                baselineDimEntries.Add(row);
            }
        }

        if (live is not null)
        {
            foreach (var dim in live.DimStats)
            {
                windowDimEntries.Add(ToDimRow(dim));
            }
        }

        windowDimEntries.Sort(CompareDimRows);
        baselineDimEntries.Sort(CompareDimRows);

        // ── 四榜（分母 = 全店总份数，不是 TOP10 之和；餐别筛选读 ItemMealPeriod）───
        var rankingDimension = mealName is null ? DimensionItem : DimensionItemMealPeriod;
        var rankingBuckets = AggregateDim(windowDimEntries, rankingDimension, mealName);
        var rankings = new ReportRankingsDto(
            BuildRanking(rankingBuckets, mealName, kpis.CancelledQty, bucket => bucket.CancelledQty),
            BuildRanking(rankingBuckets, mealName, kpis.RemindQty, bucket => bucket.RemindQty),
            BuildRanking(rankingBuckets, mealName, kpis.TimeoutQty, bucket => bucket.TimeoutQty),
            BuildRanking(rankingBuckets, mealName, kpis.OutputQty, bucket => bucket.OutputQty));

        // ── 时段分布（24 条铺满；餐别筛选读 HourMealPeriod）──────────────────────
        var hourDimension = mealName is null ? DimensionHour : DimensionHourMealPeriod;
        var hourBuckets = AggregateDim(windowDimEntries, hourDimension, mealName);
        var hours = new ReportHourPointDto[HourCount];
        for (var hour = 0; hour < HourCount; hour++)
        {
            var hourKey = hour.ToString("00", CultureInfo.InvariantCulture);
            var key = mealName is null ? hourKey : hourKey + "#" + mealName;
            hours[hour] = hourBuckets.TryGetValue(key, out var bucket)
                ? new ReportHourPointDto(
                    hour,
                    bucket.OrderCount,
                    bucket.DetailCount,
                    bucket.TotalQty,
                    bucket.OutputQty,
                    bucket.CancelledQty,
                    bucket.RemindQty,
                    bucket.TimeoutQty,
                    bucket.VoidQty)
                : new ReportHourPointDto(hour, 0, 0, 0m, 0m, 0m, 0m, 0m, 0m);
        }

        // ── 餐段对比（不受 mealPeriod 筛选影响；全部 MealPeriod 桶，固定顺序）─────
        var mealPeriodComparison = BuildMealPeriodComparison(
            windowDimEntries,
            baselineDimEntries,
            comparison,
            isSingleDay);

        var summary = new ReportSummaryDto(
            ErrorCode.Ok.ToWireName(),
            window.Range,
            window.Mode,
            window.FromDate,
            window.ToDate,
            mealName,
            hasData,
            window.Today,
            window.PrevBusinessDate,
            ReportCalcVersion.Current,
            TruncateToSeconds(now),
            kpis,
            new ReportComparisonDto(
                comparison.Mode,
                comparison.DivisorMode,
                comparison.CompareDivisor,
                comparison.BaselineFrom,
                comparison.BaselineTo,
                comparison.Comparable,
                comparison.NotComparableReason,
                comparison.Metrics
                    .Select(metric => new ReportMetricDeltaDto(
                        metric.Metric,
                        metric.Current,
                        metric.Baseline,
                        metric.Delta,
                        metric.DeltaPercent))
                    .ToList()),
            loss,
            rankings,
            hours,
            mealPeriodComparison);

        return ApiOutcome<ReportSummaryDto>.Ok(summary);
    }

    // ── 响应组装 ───────────────────────────────────────────────────────────────

    private static ReportKpisDto BuildKpis(
        SliceAccumulator aggregate,
        bool hasData,
        int? p50ElapsedSeconds,
        int? p90ElapsedSeconds,
        int? maxElapsedSeconds)
    {
        if (!hasData)
        {
            // §6.3：HasData=false 时各数值为 0、金额与均值 null
            return new ReportKpisDto(
                0, 0, 0m, 0m, 0m, 0, 0m, 0, 0m, 0, 0m, 0, 0m, 0, 0, 0,
                null, null, null, null, null, null,
                0m, 0m, 0m, 0, 0, null);
        }

        var avgProducedSeconds = aggregate.ElapsedCount > 0
            ? RoundSeconds(aggregate.SumElapsedSeconds, aggregate.ElapsedCount)
            : (int?)null;
        var cancelledAmount = aggregate.CancelledAmountCount > 0 ? aggregate.CancelledAmount : (decimal?)null;
        var voidAmount = aggregate.VoidAmountCount > 0 ? aggregate.VoidAmount : (decimal?)null;
        var timeoutRate = aggregate.OutputQty > 0m ? Round4(aggregate.TimeoutQty / aggregate.OutputQty) : 0m;
        var cancelledRate = aggregate.TotalQty > 0m ? Round4(aggregate.CancelledQty / aggregate.TotalQty) : 0m;
        var voidRate = aggregate.OutputQty > 0m ? Round4(aggregate.VoidQty / aggregate.OutputQty) : 0m;
        var skipDoneRate = aggregate.DoneCount > 0
            ? Round4((decimal)aggregate.SkipDoneCount / aggregate.DoneCount)
            : (decimal?)null;

        return new ReportKpisDto(
            aggregate.OrderCount,
            aggregate.DetailCount,
            aggregate.TotalQty,
            aggregate.OutputQty,
            aggregate.CancelledQty,
            aggregate.CancelledCount,
            aggregate.RemindQty,
            aggregate.RemindCount,
            aggregate.TimeoutQty,
            aggregate.TimeoutCount,
            aggregate.VoidQty,
            aggregate.VoidCount,
            aggregate.GiftQty,
            aggregate.GiftCount,
            aggregate.GuestCount,
            aggregate.TableCount,
            cancelledAmount,
            voidAmount,
            avgProducedSeconds,
            p50ElapsedSeconds,
            p90ElapsedSeconds,
            maxElapsedSeconds,
            timeoutRate,
            cancelledRate,
            voidRate,
            aggregate.SkipDoneCount,
            aggregate.DoneCount,
            skipDoneRate);
    }

    private static ReportLossDto BuildLoss(ReportKpisDto kpis, SliceAccumulator aggregate)
    {
        var cancelledQty = kpis.CancelledQty;
        var voidQty = kpis.VoidQty;
        var cancelledAmount = aggregate.CancelledAmountCount > 0 ? aggregate.CancelledAmount : (decimal?)null;
        var voidAmount = aggregate.VoidAmountCount > 0 ? aggregate.VoidAmount : (decimal?)null;
        var amountMissing = (cancelledQty > 0m && aggregate.CancelledAmountCount == 0)
            || (voidQty > 0m && aggregate.VoidAmountCount == 0);
        decimal? totalAmount;
        if (amountMissing)
        {
            totalAmount = null;
        }
        else if (cancelledAmount is not null || voidAmount is not null)
        {
            totalAmount = (cancelledAmount ?? 0m) + (voidAmount ?? 0m);
        }
        else
        {
            totalAmount = null;
        }

        return new ReportLossDto(
            cancelledQty,
            kpis.CancelledCount,
            cancelledAmount,
            voidQty,
            kpis.VoidCount,
            voidAmount,
            cancelledQty + voidQty,
            kpis.CancelledCount + kpis.VoidCount,
            totalAmount,
            amountMissing);
    }

    private static ReportRankingDto BuildRanking(
        IReadOnlyDictionary<string, DimBucket> buckets,
        string? mealName,
        decimal total,
        Func<DimBucket, decimal> metric)
    {
        var rows = new List<(string DishItemId, string? DishName, decimal Qty)>();
        foreach (var (key, bucket) in buckets)
        {
            var qty = metric(bucket);
            if (qty <= 0m)
            {
                continue;
            }

            var dishItemId = key;
            if (mealName is not null)
            {
                // ItemMealPeriod: DimKey = "{DishItemId:D}#{MealPeriod}"
                var hashIndex = key.IndexOf('#');
                if (hashIndex <= 0 || !string.Equals(key[(hashIndex + 1)..], mealName, StringComparison.Ordinal))
                {
                    continue;
                }

                dishItemId = key[..hashIndex];
            }

            var name = string.IsNullOrWhiteSpace(bucket.Name) ? null : bucket.Name;
            rows.Add((dishItemId, name, qty));
        }

        rows.Sort((left, right) =>
        {
            var byQty = right.Qty.CompareTo(left.Qty);
            return byQty != 0 ? byQty : StringComparer.Ordinal.Compare(left.DishItemId, right.DishItemId);
        });

        var take = Math.Min(RankingTopCount, rows.Count);
        var items = new List<ReportRankingItemDto>(take);
        for (var index = 0; index < take; index++)
        {
            var row = rows[index];
            items.Add(new ReportRankingItemDto(
                index + 1,
                row.DishItemId,
                row.DishName,
                row.Qty,
                total > 0m ? Round4(row.Qty / total) : (decimal?)null));
        }

        return new ReportRankingDto(total, items);
    }

    private static IReadOnlyList<ReportMealPeriodPointDto> BuildMealPeriodComparison(
        IReadOnlyList<DimRow> windowDimEntries,
        IReadOnlyList<DimRow> baselineDimEntries,
        ReportComparison comparison,
        bool isSingleDay)
    {
        var windowBuckets = AggregateDim(windowDimEntries, DimensionMealPeriod, mealSuffix: null);
        var totalOutput = 0m;
        foreach (var bucket in windowBuckets.Values)
        {
            totalOutput += bucket.OutputQty;
        }

        var baselineBuckets = comparison.Comparable
            ? AggregateDim(baselineDimEntries, DimensionMealPeriod, mealSuffix: null)
            : null;

        var points = new List<ReportMealPeriodPointDto>();
        foreach (var period in MealPeriodOrder)
        {
            if (!windowBuckets.TryGetValue(period, out var bucket))
            {
                continue;
            }

            var outputShare = totalOutput > 0m ? Round4(bucket.OutputQty / totalOutput) : (decimal?)null;

            decimal? baselineOutput = null;
            if (comparison.Comparable && baselineBuckets is not null && comparison.CompareDivisor > 0)
            {
                var baselineSum = baselineBuckets.TryGetValue(period, out var baselineBucket)
                    ? baselineBucket.OutputQty
                    : 0m;
                baselineOutput = isSingleDay
                    ? Round4(baselineSum / comparison.CompareDivisor)
                    : baselineSum;
            }

            var outputDeltaPercent = baselineOutput is { } baseline && baseline > 0m
                ? Round4((bucket.OutputQty - baseline) / baseline)
                : (decimal?)null;

            points.Add(new ReportMealPeriodPointDto(
                period,
                bucket.OrderCount,
                bucket.DetailCount,
                bucket.TotalQty,
                bucket.OutputQty,
                bucket.CancelledQty,
                bucket.RemindQty,
                bucket.TimeoutQty,
                bucket.VoidQty,
                outputShare,
                baselineOutput,
                outputDeltaPercent));
        }

        return points;
    }

    // ── 分位数 / 最大值 ────────────────────────────────────────────────────────

    /// <summary>
    /// 区间 P50/P90 直方图重算（§3.1 / D14）：累加 12 桶，取 <c>ceil(p·N)</c> 命中的桶上界秒数；
    /// 第 12 桶（无上界）取各日 <c>MaxElapsedSeconds</c> 的最大值（无则 5400）。
    /// </summary>
    private static (int? P50, int? P90) RecomputePercentiles(IReadOnlyList<SliceData> storeSlices)
    {
        var sampleCount = 0;
        var buckets = new int[ElapsedUpperBounds.Length + 1];
        int? maxElapsed = null;

        foreach (var slice in storeSlices)
        {
            sampleCount += slice.ElapsedCount;
            if (slice.MaxElapsedSeconds is { } dayMax && (maxElapsed is null || dayMax > maxElapsed.Value))
            {
                maxElapsed = dayMax;
            }

            if (string.IsNullOrWhiteSpace(slice.ElapsedBuckets))
            {
                continue;
            }

            int[]? counts;
            try
            {
                counts = JsonSerializer.Deserialize<int[]>(slice.ElapsedBuckets);
            }
            catch (JsonException)
            {
                continue;
            }

            if (counts is null)
            {
                continue;
            }

            var length = Math.Min(counts.Length, buckets.Length);
            for (var index = 0; index < length; index++)
            {
                if (counts[index] > 0)
                {
                    buckets[index] += counts[index];
                }
            }
        }

        if (sampleCount <= 0)
        {
            return (null, null);
        }

        var histogramTotal = 0;
        foreach (var count in buckets)
        {
            histogramTotal += count;
        }

        if (histogramTotal <= 0)
        {
            return (null, null);
        }

        var rank50 = (sampleCount + 1) / 2;          // ceil(0.50 · N)
        var rank90 = (9 * sampleCount + 9) / 10;     // ceil(0.90 · N)
        return (
            NearestBucketUpperBound(buckets, rank50, maxElapsed),
            NearestBucketUpperBound(buckets, rank90, maxElapsed));
    }

    private static int NearestBucketUpperBound(int[] buckets, int rank, int? maxElapsed)
    {
        var cumulative = 0;
        for (var index = 0; index < buckets.Length; index++)
        {
            cumulative += buckets[index];
            if (cumulative < rank)
            {
                continue;
            }

            return index < ElapsedUpperBounds.Length
                ? ElapsedUpperBounds[index]
                : maxElapsed ?? ElapsedLastBucketFallbackSeconds;
        }

        return maxElapsed ?? ElapsedLastBucketFallbackSeconds;
    }

    private static int? MaxElapsedOf(IReadOnlyList<SliceData> storeSlices)
    {
        int? maxElapsed = null;
        foreach (var slice in storeSlices)
        {
            if (slice.MaxElapsedSeconds is { } dayMax && (maxElapsed is null || dayMax > maxElapsed.Value))
            {
                maxElapsed = dayMax;
            }
        }

        return maxElapsed;
    }

    // ── 维度聚合 ───────────────────────────────────────────────────────────────

    private static Dictionary<string, DimBucket> AggregateDim(
        IReadOnlyList<DimRow> entries,
        string dimension,
        string? mealSuffix)
    {
        var buckets = new Dictionary<string, DimBucket>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (!string.Equals(entry.Dimension, dimension, StringComparison.Ordinal))
            {
                continue;
            }

            if (mealSuffix is not null
                && !entry.DimKey.EndsWith("#" + mealSuffix, StringComparison.Ordinal))
            {
                continue;
            }

            if (!buckets.TryGetValue(entry.DimKey, out var bucket))
            {
                bucket = new DimBucket();
                buckets.Add(entry.DimKey, bucket);
            }

            bucket.Add(entry);
        }

        return buckets;
    }

    private static int CompareDimRows(DimRow left, DimRow right)
    {
        var byDate = left.StatDate.CompareTo(right.StatDate);
        if (byDate != 0)
        {
            return byDate;
        }

        var byDimension = StringComparer.Ordinal.Compare(left.Dimension, right.Dimension);
        return byDimension != 0 ? byDimension : StringComparer.Ordinal.Compare(left.DimKey, right.DimKey);
    }

    // ── 取数（固定条数查询，禁 N+1）───────────────────────────────────────────

    private async Task<StoreConfigSnapshot?> LoadConfigAsync(CancellationToken cancellationToken)
        => await db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .Select(config => new StoreConfigSnapshot(
                config.StoreId,
                config.BusinessDayStartHour,
                config.FirstBusinessDate,
                config.CompareDivisorMode))
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

    /// <summary>营业日序列来源：有 <c>DailyStoreStat</c> 行的日期（§5.2；命中 <c>UX_DailyStoreStat_Date</c>）。</summary>
    private async Task<HashSet<DateOnly>> LoadStoreStatDatesAsync(string storeId, CancellationToken cancellationToken)
    {
        var connection = db.Database.GetDbConnection();
        var rows = await connection.QueryAsync<DateRow>(new CommandDefinition(
                StoreStatDatesSql,
                new { StoreId = storeId },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        var dates = new HashSet<DateOnly>();
        foreach (var row in rows)
        {
            if (TryParseDate(row.StatDate, out var date))
            {
                dates.Add(date);
            }
        }

        return dates;
    }

    /// <summary>窗口 ∪ 基线内 <c>&lt; today</c> 的 L3 店行（一次查询，命中 <c>UX_DailyStoreStat_Date</c>）。</summary>
    private async Task<Dictionary<DateOnly, StoreStatRow>> LoadStoreStatRowsAsync(
        string storeId,
        SortedSet<DateOnly> dates,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<DateOnly, StoreStatRow>();
        if (dates.Count == 0)
        {
            return result;
        }

        var connection = db.Database.GetDbConnection();
        var rows = await connection.QueryAsync<StoreStatRow>(new CommandDefinition(
                StoreStatSelectSql,
                new
                {
                    StoreId = storeId,
                    FromDate = FormatDate(dates.Min),
                    ToDate = FormatDate(dates.Max),
                },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        foreach (var row in rows)
        {
            if (TryParseDate(row.StatDate, out var date) && dates.Contains(date))
            {
                result[date] = row;
            }
        }

        return result;
    }

    /// <summary>给定候选日期中当日有未删明细的日期（T2 判据；一次查询，命中 <c>IX_OrderDetail_Biz</c>）。</summary>
    private async Task<HashSet<DateOnly>> LoadDetailDatesAsync(
        IReadOnlyList<DateOnly> candidateDates,
        CancellationToken cancellationToken)
    {
        var result = new HashSet<DateOnly>();
        if (candidateDates.Count == 0)
        {
            return result;
        }

        var min = candidateDates[0];
        var max = candidateDates[0];
        foreach (var date in candidateDates)
        {
            if (date < min)
            {
                min = date;
            }

            if (date > max)
            {
                max = date;
            }
        }

        var connection = db.Database.GetDbConnection();
        var rows = await connection.QueryAsync<DateRow>(new CommandDefinition(
                DetailDatesSql,
                new { FromDate = FormatDate(min), ToDate = FormatDate(max) },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        foreach (var row in rows)
        {
            if (TryParseDate(row.BusinessDate, out var date))
            {
                result.Add(date);
            }
        }

        return result;
    }

    /// <summary>
    /// 窗口 ∪ 基线内 <c>&lt; today</c> 的维度行（一次查询；<c>MealPeriod</c> 恒取 + 榜单/时段所需维度；
    /// 命中 <c>IX_DailyDimStat_Dim</c>）。
    /// </summary>
    private async Task<List<DimRow>> LoadDimRowsAsync(
        string storeId,
        SortedSet<DateOnly> dates,
        string? mealName,
        CancellationToken cancellationToken)
    {
        var result = new List<DimRow>();
        if (dates.Count == 0)
        {
            return result;
        }

        var dimensions = mealName is null
            ? new[] { DimensionMealPeriod, DimensionItem, DimensionHour }
            : new[] { DimensionMealPeriod, DimensionItemMealPeriod, DimensionHourMealPeriod };

        var connection = db.Database.GetDbConnection();
        var rows = await connection.QueryAsync<DimStatRow>(new CommandDefinition(
                DimStatSelectSql,
                new
                {
                    StoreId = storeId,
                    Dimensions = dimensions,
                    FromDate = FormatDate(dates.Min),
                    ToDate = FormatDate(dates.Max),
                },
                cancellationToken: cancellationToken))
            .ConfigureAwait(false);

        foreach (var row in rows)
        {
            if (!TryParseDate(row.StatDate, out var statDate) || !dates.Contains(statDate))
            {
                continue;
            }

            result.Add(ToDimRow(row, statDate));
        }

        return result;
    }

    // ── 行解析 ─────────────────────────────────────────────────────────────────

    private static DimRow ToDimRow(DimStatRow row, DateOnly statDate) =>
        new(
            statDate,
            row.Dimension ?? string.Empty,
            row.DimKey ?? string.Empty,
            row.DimNameSnapshot,
            row.OrderCount,
            row.DetailCount,
            ParseDecimal(row.TotalQty),
            ParseDecimal(row.OutputQty),
            ParseDecimal(row.CancelledQty),
            row.CancelledCount,
            ParseDecimal(row.CancelledAmount),
            row.CancelledAmountCount,
            row.RemindCount,
            ParseDecimal(row.RemindQty),
            ParseDecimal(row.TimeoutQty),
            row.TimeoutCount,
            ParseDecimal(row.VoidQty),
            ParseDecimal(row.VoidAmount),
            row.VoidAmountCount,
            row.GiftCount,
            ParseDecimal(row.GiftQty),
            row.SumElapsedSeconds,
            row.ElapsedCount,
            row.P50ElapsedSeconds,
            row.P90ElapsedSeconds,
            row.DoneCount);

    private static DimRow ToDimRow(DailyDimStat row) =>
        new(
            row.StatDate,
            row.Dimension,
            row.DimKey,
            row.DimNameSnapshot,
            row.OrderCount,
            row.DetailCount,
            row.TotalQty,
            row.OutputQty,
            row.CancelledQty,
            row.CancelledCount,
            row.CancelledAmount,
            row.CancelledAmountCount,
            row.RemindCount,
            row.RemindQty,
            row.TimeoutQty,
            row.TimeoutCount,
            row.VoidQty,
            row.VoidAmount,
            row.VoidAmountCount,
            row.GiftCount,
            row.GiftQty,
            row.SumElapsedSeconds,
            row.ElapsedCount,
            row.P50ElapsedSeconds,
            row.P90ElapsedSeconds,
            row.DoneCount);

    private static bool TryParseDate(string? raw, out DateOnly value)
    {
        value = default;
        return !string.IsNullOrWhiteSpace(raw)
            && DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    private static string FormatDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static decimal ParseDecimal(string? raw)
        => string.IsNullOrWhiteSpace(raw)
            ? 0m
            : decimal.Parse(raw.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture);

    // ── 参数解析 ───────────────────────────────────────────────────────────────

    /// <summary>时间范围 token 归一化（trim + 小写，缺省 <c>today</c>）；不在白名单返回 <see langword="null"/>。</summary>
    private static string? NormalizeRangeToken(string? raw)
    {
        var token = string.IsNullOrWhiteSpace(raw) ? ReportWindowResolver.RangeToday : raw.Trim().ToLowerInvariant();
        return token switch
        {
            ReportWindowResolver.RangeToday or ReportWindowResolver.RangePrev or ReportWindowResolver.Range5Days
                or ReportWindowResolver.Range7Days or ReportWindowResolver.Range30Days
                or ReportWindowResolver.Range3Months or ReportWindowResolver.RangeCustom => token,
            _ => null,
        };
    }

    /// <summary>
    /// 餐别筛选解析（§6.1）：空 = 全部；否则 <c>Breakfast|Lunch|Dinner|LateNight|Closed</c>（大小写不敏感）。
    /// <c>Unspecified</c> 与数值串不接受（§13 B32）。
    /// </summary>
    private static bool TryParseMealPeriod(string? raw, out string? normalized)
    {
        normalized = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var token = raw.Trim();
        if (string.Equals(token, nameof(MealPeriod.Breakfast), StringComparison.OrdinalIgnoreCase))
        {
            normalized = nameof(MealPeriod.Breakfast);
            return true;
        }

        if (string.Equals(token, nameof(MealPeriod.Lunch), StringComparison.OrdinalIgnoreCase))
        {
            normalized = nameof(MealPeriod.Lunch);
            return true;
        }

        if (string.Equals(token, nameof(MealPeriod.Dinner), StringComparison.OrdinalIgnoreCase))
        {
            normalized = nameof(MealPeriod.Dinner);
            return true;
        }

        if (string.Equals(token, nameof(MealPeriod.LateNight), StringComparison.OrdinalIgnoreCase))
        {
            normalized = nameof(MealPeriod.LateNight);
            return true;
        }

        if (string.Equals(token, nameof(MealPeriod.Closed), StringComparison.OrdinalIgnoreCase))
        {
            normalized = nameof(MealPeriod.Closed);
            return true;
        }

        return false;
    }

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

    private static int RoundSeconds(long sumSeconds, int count)
        => (int)Math.Round((decimal)sumSeconds / count, 0, MidpointRounding.AwayFromZero);

    private static ApiOutcome<ReportSummaryDto> Fail(string reason)
        => ApiOutcome<ReportSummaryDto>.Fail(ErrorCode.ValidationFailed, reason);

    // ── 内部类型 ───────────────────────────────────────────────────────────────

    /// <summary>门店配置里本服务用到的字段投影。</summary>
    private sealed record StoreConfigSnapshot(
        string StoreId,
        int BusinessDayStartHour,
        DateOnly? FirstBusinessDate,
        string CompareDivisorMode);

    /// <summary>切片（按餐别选好的一个营业日；全店来自 <c>DailyStoreStat</c>，餐别来自 <c>MealPeriod</c> 维度行）。</summary>
    private sealed record SliceData(
        int OrderCount,
        int DetailCount,
        decimal TotalQty,
        decimal OutputQty,
        int CancelledCount,
        decimal CancelledQty,
        decimal CancelledAmount,
        int CancelledAmountCount,
        int RemindCount,
        decimal RemindQty,
        int TimeoutCount,
        decimal TimeoutQty,
        int VoidCount,
        decimal VoidQty,
        decimal VoidAmount,
        int VoidAmountCount,
        int GiftCount,
        decimal GiftQty,
        int GuestCount,
        int TableCount,
        long SumElapsedSeconds,
        int ElapsedCount,
        int? P50ElapsedSeconds,
        int? P90ElapsedSeconds,
        int? MaxElapsedSeconds,
        string? ElapsedBuckets,
        int DoneCount,
        int SkipDoneCount);

    /// <summary>可加字段的窗口累加器（§5.4；均值 / 分位数 / 最大值不走这里）。</summary>
    private sealed class SliceAccumulator
    {
        public int OrderCount { get; private set; }

        public int DetailCount { get; private set; }

        public decimal TotalQty { get; private set; }

        public decimal OutputQty { get; private set; }

        public int CancelledCount { get; private set; }

        public decimal CancelledQty { get; private set; }

        public decimal CancelledAmount { get; private set; }

        public int CancelledAmountCount { get; private set; }

        public int RemindCount { get; private set; }

        public decimal RemindQty { get; private set; }

        public int TimeoutCount { get; private set; }

        public decimal TimeoutQty { get; private set; }

        public int VoidCount { get; private set; }

        public decimal VoidQty { get; private set; }

        public decimal VoidAmount { get; private set; }

        public int VoidAmountCount { get; private set; }

        public int GiftCount { get; private set; }

        public decimal GiftQty { get; private set; }

        public int GuestCount { get; private set; }

        public int TableCount { get; private set; }

        public long SumElapsedSeconds { get; private set; }

        public int ElapsedCount { get; private set; }

        public int DoneCount { get; private set; }

        public int SkipDoneCount { get; private set; }

        public void Add(SliceData slice)
        {
            OrderCount += slice.OrderCount;
            DetailCount += slice.DetailCount;
            TotalQty += slice.TotalQty;
            OutputQty += slice.OutputQty;
            CancelledCount += slice.CancelledCount;
            CancelledQty += slice.CancelledQty;
            CancelledAmount += slice.CancelledAmount;
            CancelledAmountCount += slice.CancelledAmountCount;
            RemindCount += slice.RemindCount;
            RemindQty += slice.RemindQty;
            TimeoutCount += slice.TimeoutCount;
            TimeoutQty += slice.TimeoutQty;
            VoidCount += slice.VoidCount;
            VoidQty += slice.VoidQty;
            VoidAmount += slice.VoidAmount;
            VoidAmountCount += slice.VoidAmountCount;
            GiftCount += slice.GiftCount;
            GiftQty += slice.GiftQty;
            GuestCount += slice.GuestCount;
            TableCount += slice.TableCount;
            SumElapsedSeconds += slice.SumElapsedSeconds;
            ElapsedCount += slice.ElapsedCount;
            DoneCount += slice.DoneCount;
            SkipDoneCount += slice.SkipDoneCount;
        }
    }

    /// <summary>今日实时切片（Builder 现算结果：全店 + <c>MealPeriod</c> 维度）。</summary>
    private sealed class LiveDay(ReportDayStat stat)
    {
        public SliceData StoreSlice { get; } = FromStoreEntity(stat.StoreStat);

        public IReadOnlyList<DailyDimStat> DimStats => stat.DimStats;

        public SliceData? MealSlice(string mealName)
        {
            foreach (var dim in stat.DimStats)
            {
                if (string.Equals(dim.Dimension, DimensionMealPeriod, StringComparison.Ordinal)
                    && string.Equals(dim.DimKey, mealName, StringComparison.Ordinal))
                {
                    return FromDimEntity(dim);
                }
            }

            return null;
        }

        private static SliceData FromStoreEntity(DailyStoreStat row) =>
            new(
                row.OrderCount,
                row.DetailCount,
                row.TotalQty,
                row.OutputQty,
                row.CancelledCount,
                row.CancelledQty,
                row.CancelledAmount,
                row.CancelledAmountCount,
                row.RemindCount,
                row.RemindQty,
                row.TimeoutCount,
                row.TimeoutQty,
                row.VoidCount,
                row.VoidQty,
                row.VoidAmount,
                row.VoidAmountCount,
                row.GiftCount,
                row.GiftQty,
                row.GuestCount,
                row.TableCount,
                row.SumElapsedSeconds,
                row.ElapsedCount,
                row.P50ElapsedSeconds,
                row.P90ElapsedSeconds,
                row.MaxElapsedSeconds,
                row.ElapsedBuckets,
                row.DoneCount,
                row.SkipDoneCount);

        private static SliceData FromDimEntity(DailyDimStat row) =>
            new(
                row.OrderCount,
                row.DetailCount,
                row.TotalQty,
                row.OutputQty,
                row.CancelledCount,
                row.CancelledQty,
                row.CancelledAmount,
                row.CancelledAmountCount,
                row.RemindCount,
                row.RemindQty,
                row.TimeoutCount,
                row.TimeoutQty,
                0,
                row.VoidQty,
                row.VoidAmount,
                row.VoidAmountCount,
                row.GiftCount,
                row.GiftQty,
                0,
                0,
                row.SumElapsedSeconds,
                row.ElapsedCount,
                row.P50ElapsedSeconds,
                row.P90ElapsedSeconds,
                null,
                null,
                row.DoneCount,
                0);
    }

    /// <summary>解析后的 <c>DailyDimStat</c> 行（历史读 + 今日实时同构）。</summary>
    private sealed record DimRow(
        DateOnly StatDate,
        string Dimension,
        string DimKey,
        string? Name,
        int OrderCount,
        int DetailCount,
        decimal TotalQty,
        decimal OutputQty,
        decimal CancelledQty,
        int CancelledCount,
        decimal CancelledAmount,
        int CancelledAmountCount,
        int RemindCount,
        decimal RemindQty,
        decimal TimeoutQty,
        int TimeoutCount,
        decimal VoidQty,
        decimal VoidAmount,
        int VoidAmountCount,
        int GiftCount,
        decimal GiftQty,
        long SumElapsedSeconds,
        int ElapsedCount,
        int? P50ElapsedSeconds,
        int? P90ElapsedSeconds,
        int DoneCount)
    {
        public SliceData ToSlice() =>
            new(
                OrderCount,
                DetailCount,
                TotalQty,
                OutputQty,
                CancelledCount,
                CancelledQty,
                CancelledAmount,
                CancelledAmountCount,
                RemindCount,
                RemindQty,
                TimeoutCount,
                TimeoutQty,
                0,
                VoidQty,
                VoidAmount,
                VoidAmountCount,
                GiftCount,
                GiftQty,
                0,
                0,
                SumElapsedSeconds,
                ElapsedCount,
                P50ElapsedSeconds,
                P90ElapsedSeconds,
                null,
                null,
                DoneCount,
                0);
    }

    /// <summary>维度分桶累加器（榜单 / 时段 / 餐段共用）。</summary>
    private sealed class DimBucket
    {
        public string? Name { get; private set; }

        public int OrderCount { get; private set; }

        public int DetailCount { get; private set; }

        public decimal TotalQty { get; private set; }

        public decimal OutputQty { get; private set; }

        public decimal CancelledQty { get; private set; }

        public decimal RemindQty { get; private set; }

        public decimal TimeoutQty { get; private set; }

        public decimal VoidQty { get; private set; }

        public void Add(DimRow row)
        {
            if (!string.IsNullOrWhiteSpace(row.Name))
            {
                Name = row.Name;
            }

            OrderCount += row.OrderCount;
            DetailCount += row.DetailCount;
            TotalQty += row.TotalQty;
            OutputQty += row.OutputQty;
            CancelledQty += row.CancelledQty;
            RemindQty += row.RemindQty;
            TimeoutQty += row.TimeoutQty;
            VoidQty += row.VoidQty;
        }
    }

    /// <summary>Dapper 行：<c>DailyStoreStat</c>（decimal / 日期按字符串读，兼容 SQLite TEXT 与 SQL Server 转换）。</summary>
    private sealed class StoreStatRow
    {
        public string? StatDate { get; set; }

        public int OrderCount { get; set; }

        public int DetailCount { get; set; }

        public string? TotalQty { get; set; }

        public string? OutputQty { get; set; }

        public int CancelledCount { get; set; }

        public string? CancelledQty { get; set; }

        public string? CancelledAmount { get; set; }

        public int CancelledAmountCount { get; set; }

        public int DoneCount { get; set; }

        public int RemindCount { get; set; }

        public string? RemindQty { get; set; }

        public int GiftCount { get; set; }

        public string? GiftQty { get; set; }

        public int GuestCount { get; set; }

        public int TableCount { get; set; }

        public long SumElapsedSeconds { get; set; }

        public int ElapsedCount { get; set; }

        public int? P50ElapsedSeconds { get; set; }

        public int? P90ElapsedSeconds { get; set; }

        public int? MaxElapsedSeconds { get; set; }

        public string? ElapsedBuckets { get; set; }

        public int TimeoutCount { get; set; }

        public string? TimeoutQty { get; set; }

        public int SkipDoneCount { get; set; }

        public int VoidCount { get; set; }

        public string? VoidQty { get; set; }

        public string? VoidAmount { get; set; }

        public int VoidAmountCount { get; set; }

        public SliceData ToSlice() =>
            new(
                OrderCount,
                DetailCount,
                ParseDecimal(TotalQty),
                ParseDecimal(OutputQty),
                CancelledCount,
                ParseDecimal(CancelledQty),
                ParseDecimal(CancelledAmount),
                CancelledAmountCount,
                RemindCount,
                ParseDecimal(RemindQty),
                TimeoutCount,
                ParseDecimal(TimeoutQty),
                VoidCount,
                ParseDecimal(VoidQty),
                ParseDecimal(VoidAmount),
                VoidAmountCount,
                GiftCount,
                ParseDecimal(GiftQty),
                GuestCount,
                TableCount,
                SumElapsedSeconds,
                ElapsedCount,
                P50ElapsedSeconds,
                P90ElapsedSeconds,
                MaxElapsedSeconds,
                ElapsedBuckets,
                DoneCount,
                SkipDoneCount);

        public static StoreStatRow FromEntity(DailyStoreStat row) =>
            new()
            {
                StatDate = FormatDate(row.StatDate),
                OrderCount = row.OrderCount,
                DetailCount = row.DetailCount,
                TotalQty = row.TotalQty.ToString(CultureInfo.InvariantCulture),
                OutputQty = row.OutputQty.ToString(CultureInfo.InvariantCulture),
                CancelledCount = row.CancelledCount,
                CancelledQty = row.CancelledQty.ToString(CultureInfo.InvariantCulture),
                CancelledAmount = row.CancelledAmount.ToString(CultureInfo.InvariantCulture),
                CancelledAmountCount = row.CancelledAmountCount,
                DoneCount = row.DoneCount,
                RemindCount = row.RemindCount,
                RemindQty = row.RemindQty.ToString(CultureInfo.InvariantCulture),
                GiftCount = row.GiftCount,
                GiftQty = row.GiftQty.ToString(CultureInfo.InvariantCulture),
                GuestCount = row.GuestCount,
                TableCount = row.TableCount,
                SumElapsedSeconds = row.SumElapsedSeconds,
                ElapsedCount = row.ElapsedCount,
                P50ElapsedSeconds = row.P50ElapsedSeconds,
                P90ElapsedSeconds = row.P90ElapsedSeconds,
                MaxElapsedSeconds = row.MaxElapsedSeconds,
                ElapsedBuckets = row.ElapsedBuckets,
                TimeoutCount = row.TimeoutCount,
                TimeoutQty = row.TimeoutQty.ToString(CultureInfo.InvariantCulture),
                SkipDoneCount = row.SkipDoneCount,
                VoidCount = row.VoidCount,
                VoidQty = row.VoidQty.ToString(CultureInfo.InvariantCulture),
                VoidAmount = row.VoidAmount.ToString(CultureInfo.InvariantCulture),
                VoidAmountCount = row.VoidAmountCount,
            };
    }

    /// <summary>Dapper 行：<c>DailyDimStat</c>（decimal / 日期按字符串读）。</summary>
    private sealed class DimStatRow
    {
        public string? StatDate { get; set; }

        public string? Dimension { get; set; }

        public string? DimKey { get; set; }

        public string? DimNameSnapshot { get; set; }

        public int OrderCount { get; set; }

        public int DetailCount { get; set; }

        public string? TotalQty { get; set; }

        public string? OutputQty { get; set; }

        public string? CancelledQty { get; set; }

        public int CancelledCount { get; set; }

        public string? CancelledAmount { get; set; }

        public int CancelledAmountCount { get; set; }

        public int RemindCount { get; set; }

        public string? RemindQty { get; set; }

        public string? TimeoutQty { get; set; }

        public int TimeoutCount { get; set; }

        public string? VoidQty { get; set; }

        public string? VoidAmount { get; set; }

        public int VoidAmountCount { get; set; }

        public int GiftCount { get; set; }

        public string? GiftQty { get; set; }

        public long SumElapsedSeconds { get; set; }

        public int ElapsedCount { get; set; }

        public int? P50ElapsedSeconds { get; set; }

        public int? P90ElapsedSeconds { get; set; }

        public int DoneCount { get; set; }
    }

    /// <summary>Dapper 行：单日期列（<c>StatDate</c> / <c>BusinessDate</c>）。</summary>
    private sealed class DateRow
    {
        public string? StatDate { get; set; }

        public string? BusinessDate { get; set; }
    }
}
