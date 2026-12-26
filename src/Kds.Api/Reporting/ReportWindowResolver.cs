namespace Kds.Api.Reporting;

using System.Globalization;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;

/// <summary>
/// 报表窗口与对比基准解析（设计 <c>docs/Design/reporting.md</c> §5.1 / §5.2 / §5.3）。
/// </summary>
/// <remarks>
/// <para>
/// <b>纯函数</b>：不读库、不读时钟、不产生随机数。当前营业日（<see cref="ReportWindowContext.Today"/>）、
/// 营业日序列来源（<c>DailyStoreStat</c> 有行的日期）、每日 L3 切片全部由调用方作为入参传入。
/// </para>
/// <para>
/// <b>两段式</b>：先 <see cref="ResolveWindow"/> 得到窗口 + 基线日期（只依赖营业日序列，不依赖切片），
/// 调用方据此一次性加载「窗口 ∪ 基线」所需的 L3 行；再 <see cref="ResolveComparison"/> 用切片算出
/// 分母（<c>CompareDivisor</c>）、可比性（<c>Comparable</c> / <c>NotComparableReason</c>）与 7 项对比指标。
/// </para>
/// <para>
/// <b>营业日序列（§5.2）</b> = <c>{ D : DailyStoreStat(StoreId, D) 存在 } ∪ { Today }</c>；
/// 闭店日（<c>D &lt; Today</c> 且无 L3 行）不在序列里，不参与「最近 N 日 / 前 7 个营业日」计数。
/// </para>
/// <para>
/// <b>同餐别基准同源（硬规则，§5.3）</b>：<see cref="ResolveComparison"/> 只吃<b>一份</b>按餐别选好的切片字典
/// （<c>mealPeriod</c> 为空 → <c>DailyStoreStat</c> 行；非空 → <c>DailyDimStat(Dimension='MealPeriod', DimKey=meal)</c> 行；
/// 今日 → <c>ReportStatBuilder</c> 产出的同维度切片）。Current 与 Baseline 都从这同一份切片求和 ——
/// 结构上不存在「当前取全店、基准取餐别」或按比例折算的路径。
/// </para>
/// </remarks>
public static class ReportWindowResolver
{
    // ── range token（§5.1；大小写不敏感，缺省 today）──────────────────────

    /// <summary>时间范围 token：今日（或 <c>date</c> 指定单日）。</summary>
    public const string RangeToday = "today";

    /// <summary>时间范围 token：上一营业日（相对锚点）。</summary>
    public const string RangePrev = "prev";

    /// <summary>时间范围 token：最近 5 个营业日。</summary>
    public const string Range5Days = "5d";

    /// <summary>时间范围 token：最近 7 个营业日。</summary>
    public const string Range7Days = "7d";

    /// <summary>时间范围 token：最近 30 个营业日。</summary>
    public const string Range30Days = "30d";

    /// <summary>时间范围 token：最近 3 个营业月（连续日历）。</summary>
    public const string Range3Months = "3m";

    /// <summary>时间范围 token：自定义 <c>from..to</c> 连续日历区间。</summary>
    public const string RangeCustom = "custom";

    // ── Mode（§5.1；由 FromDate == ToDate 派生）───────────────────────────

    /// <summary>窗口模式：单日（<c>FromDate == ToDate</c>）。</summary>
    public const string ModeSingleDay = "SingleDay";

    /// <summary>窗口模式：区间。</summary>
    public const string ModeRange = "Range";

    // ── 对比分母模式（§5.3）──────────────────────────────────────────────

    /// <summary>分母模式：前 7 个营业日中该切片实际有数据（<c>OrderCount &gt; 0 || DetailCount &gt; 0</c>）的天数（默认）。</summary>
    public const string DivisorEffectiveDays = "EffectiveDays";

    /// <summary>分母模式：固定 7。</summary>
    public const string DivisorFixedSeven = "FixedSeven";

    // ── 不可比原因（§5.3）────────────────────────────────────────────────

    /// <summary>不可比原因：新店开业不足 3 天。</summary>
    public const string NotComparableNewStore = "NewStore";

    /// <summary>不可比原因：没有基线（单日分母 <c>k == 0</c> / 区间基准营业日不足 N 个）。</summary>
    public const string NotComparableNoBaseline = "NoBaseline";

    // ── 7 项对比指标名（§5.3；顺序固定）──────────────────────────────────

    /// <summary>对比指标：出品数（<c>Σ OutputQty</c>）。</summary>
    public const string MetricOutputQty = "OutputQty";

    /// <summary>对比指标：退单数（<c>Σ CancelledQty</c>）。</summary>
    public const string MetricCancelledQty = "CancelledQty";

    /// <summary>对比指标：催单数（<c>Σ RemindQty</c>）。</summary>
    public const string MetricRemindQty = "RemindQty";

    /// <summary>对比指标：超时数（<c>Σ TimeoutQty</c>）。</summary>
    public const string MetricTimeoutQty = "TimeoutQty";

    /// <summary>对比指标：报损数（<c>Σ VoidQty</c>）。</summary>
    public const string MetricVoidQty = "VoidQty";

    /// <summary>对比指标：退菜金额（<c>CancelledAmountCount &gt; 0 ? Σ CancelledAmount : null</c>）。</summary>
    public const string MetricCancelledAmount = "CancelledAmount";

    /// <summary>对比指标：平均出品秒数（<c>ElapsedCount &gt; 0 ? round(ΣSum / ΣCount) : null</c>，加权平均，不除天数）。</summary>
    public const string MetricAvgProducedSeconds = "AvgProducedSeconds";

    // ── 失败 Reason（§5.1 / §6.1；一律 400 VALIDATION_FAILED）────────────

    /// <summary>失败原因：<c>range</c> 不在白名单。</summary>
    public const string ReasonInvalidRange = "InvalidRange";

    /// <summary>失败原因：<c>date</c> 不是合法的 <c>yyyy-MM-dd</c>。</summary>
    public const string ReasonInvalidDate = "InvalidDate";

    /// <summary>失败原因：日期晚于当前营业日。</summary>
    public const string ReasonDateInFuture = "DateInFuture";

    /// <summary>失败原因：<c>from</c> 缺失或不是合法的 <c>yyyy-MM-dd</c>。</summary>
    public const string ReasonInvalidFrom = "InvalidFrom";

    /// <summary>失败原因：<c>to</c> 缺失或不是合法的 <c>yyyy-MM-dd</c>。</summary>
    public const string ReasonInvalidTo = "InvalidTo";

    /// <summary>失败原因：<c>from &gt; to</c>。</summary>
    public const string ReasonInvalidDateRange = "InvalidDateRange";

    /// <summary>失败原因：<c>from</c> 与 <c>to</c> 不在同一「年-月」。</summary>
    public const string ReasonCrossMonthNotAllowed = "CrossMonthNotAllowed";

    /// <summary>失败原因：跨度超过上限（自定义 &gt; 31 天 / 任意窗口 &gt; 92 天）。</summary>
    public const string ReasonDateRangeTooLarge = "DateRangeTooLarge";

    /// <summary>单日对比取前 N 个营业日（§5.3）。</summary>
    public const int SingleDayBaselineDays = 7;

    /// <summary>自定义区间最大跨度（含首尾，§5.1）。</summary>
    public const int CustomMaxSpanDays = 31;

    /// <summary>任意窗口最大跨度（含首尾，§5.1）。</summary>
    public const int MaxWindowDays = 92;

    /// <summary>「最近 3 月」覆盖的营业月数（当前营业月 + 前 2 个营业月）。</summary>
    public const int MonthSpan = 3;

    private const string DateFormat = "yyyy-MM-dd";

    private static readonly IReadOnlyDictionary<DateOnly, ReportDaySlice> EmptySlices =
        new Dictionary<DateOnly, ReportDaySlice>();

    /// <summary>
    /// 解析窗口（§5.1 / §5.2）：token 归一化、锚点校验、营业日序列选日、<c>PrevBusinessDate</c> 与基线日期。
    /// </summary>
    /// <param name="request">请求入参（<c>range</c> / <c>date</c> / <c>from</c> / <c>to</c>，均可空）。</param>
    /// <param name="context">外部事实（当前营业日、有 L3 行的日期集合等）。</param>
    /// <returns>成功返回 <see cref="ReportWindow"/>；非法参数返回 <c>VALIDATION_FAILED</c> + <c>Reason</c>。</returns>
    public static ApiOutcome<ReportWindow> ResolveWindow(ReportWindowRequest request, ReportWindowContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        var token = NormalizeRange(request.Range);
        if (token is null)
        {
            return Fail(ReasonInvalidRange);
        }

        return token == RangeCustom
            ? ResolveCustomWindow(request, context)
            : ResolveTokenWindow(token, request.Date, context);
    }

    /// <summary>
    /// 解析对比（§5.3）：基线分母、可比性、7 项指标（<c>Current</c> / <c>Baseline</c> / <c>Delta</c> / <c>DeltaPercent</c>）
    /// 与窗口 <c>HasData</c>（§5.4）。
    /// </summary>
    /// <param name="window"><see cref="ResolveWindow"/> 的解析结果。</param>
    /// <param name="context">外部事实（<c>FirstBusinessDate</c>、<c>CompareDivisorMode</c> 等）。</param>
    /// <param name="slices">
    /// 每日切片（已按餐别选好：<c>mealPeriod</c> 空 → <c>DailyStoreStat</c>；非空 → <c>DailyDimStat(MealPeriod, meal)</c>；
    /// 今日 → Builder 同维度切片）。缺项视为零切片；<see langword="null"/> 等同空字典。
    /// </param>
    /// <returns>对比结果（不可比时 <c>Metrics[].Baseline/Delta/DeltaPercent</c> 全为 <see langword="null"/>，<c>Current</c> 保留）。</returns>
    public static ReportComparison ResolveComparison(
        ReportWindow window,
        ReportWindowContext context,
        IReadOnlyDictionary<DateOnly, ReportDaySlice>? slices = null)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(context);
        var daySlices = slices ?? EmptySlices;

        var divisorMode = NormalizeDivisorMode(context.CompareDivisorMode);
        var isSingleDay = string.Equals(window.Mode, ModeSingleDay, StringComparison.Ordinal);
        var isNewStore = context.FirstBusinessDate is { } firstBusinessDate
            && window.ToDate.DayNumber - firstBusinessDate.DayNumber < 2;

        var baselineDates = window.BaselineDates;
        var effectiveDays = 0;
        foreach (var date in baselineDates)
        {
            if (daySlices.TryGetValue(date, out var slice) && (slice.OrderCount > 0 || slice.DetailCount > 0))
            {
                effectiveDays++;
            }
        }

        int compareDivisor;
        bool hasBaseline;
        if (isSingleDay)
        {
            compareDivisor = string.Equals(divisorMode, DivisorFixedSeven, StringComparison.Ordinal)
                ? SingleDayBaselineDays
                : effectiveDays;
            hasBaseline = effectiveDays > 0;
        }
        else
        {
            compareDivisor = 1;
            hasBaseline = baselineDates.Count == window.Dates.Count;
        }

        var comparable = !isNewStore && hasBaseline;
        var notComparableReason = isNewStore
            ? NotComparableNewStore
            : hasBaseline ? (string?)null : NotComparableNoBaseline;

        var current = SumSlices(daySlices, window.Dates);
        var baseline = SumSlices(daySlices, baselineDates);

        decimal? BaselineTotal(decimal total) => !comparable
            ? null
            : isSingleDay ? Round4(total / compareDivisor) : total;

        var currentCancelledAmount = current.CancelledAmountCount > 0
            ? current.CancelledAmount
            : (decimal?)null;
        var baselineCancelledAmount = baseline.CancelledAmountCount > 0
            ? BaselineTotal(baseline.CancelledAmount)
            : null;
        var currentAvg = current.ElapsedCount > 0
            ? RoundSeconds(current.SumElapsedSeconds, current.ElapsedCount)
            : (decimal?)null;
        var baselineAvg = baseline.ElapsedCount > 0
            ? RoundSeconds(baseline.SumElapsedSeconds, baseline.ElapsedCount)
            : (decimal?)null;
        if (!comparable)
        {
            baselineAvg = null;
        }

        var metrics = new List<ReportMetricDelta>(7)
        {
            BuildMetric(MetricOutputQty, current.OutputQty, BaselineTotal(baseline.OutputQty)),
            BuildMetric(MetricCancelledQty, current.CancelledQty, BaselineTotal(baseline.CancelledQty)),
            BuildMetric(MetricRemindQty, current.RemindQty, BaselineTotal(baseline.RemindQty)),
            BuildMetric(MetricTimeoutQty, current.TimeoutQty, BaselineTotal(baseline.TimeoutQty)),
            BuildMetric(MetricVoidQty, current.VoidQty, BaselineTotal(baseline.VoidQty)),
            BuildMetric(MetricCancelledAmount, currentCancelledAmount, baselineCancelledAmount),
            BuildMetric(MetricAvgProducedSeconds, currentAvg, baselineAvg),
        };

        return new ReportComparison(
            window.Mode,
            divisorMode,
            compareDivisor,
            window.BaselineFrom,
            window.BaselineTo,
            baselineDates,
            comparable,
            notComparableReason,
            current.DetailCount > 0,
            metrics);
    }

    /// <summary>时间范围 token 归一化（trim + 小写，缺省 <c>today</c>）；不在白名单返回 <see langword="null"/>。</summary>
    private static string? NormalizeRange(string? raw)
    {
        var token = string.IsNullOrWhiteSpace(raw) ? RangeToday : raw.Trim().ToLowerInvariant();
        return token switch
        {
            RangeToday or RangePrev or Range5Days or Range7Days or Range30Days or Range3Months or RangeCustom => token,
            _ => null,
        };
    }

    /// <summary>分母模式归一化：只认 <c>FixedSeven</c>（大小写不敏感），其余一律 <c>EffectiveDays</c>。</summary>
    private static string NormalizeDivisorMode(string? raw)
        => string.Equals(raw?.Trim(), DivisorFixedSeven, StringComparison.OrdinalIgnoreCase)
            ? DivisorFixedSeven
            : DivisorEffectiveDays;

    private static ApiOutcome<ReportWindow> ResolveTokenWindow(string token, string? rawDate, ReportWindowContext context)
    {
        var today = context.Today;
        var anchor = today;
        if (!string.IsNullOrWhiteSpace(rawDate))
        {
            if (!TryParseDate(rawDate, out var parsed))
            {
                return Fail(ReasonInvalidDate);
            }

            if (parsed > today)
            {
                return Fail(ReasonDateInFuture);
            }

            anchor = parsed;
        }

        var sequence = BuildSequence(context);
        var dates = new List<DateOnly>();

        switch (token)
        {
            case RangePrev:
                // 上一营业日 = 序列中 < anchor 最近的有 L3 行日；无更早的营业日 → anchor−1（无数据）
                dates.Add(PreviousBusinessDate(sequence, anchor) ?? anchor.AddDays(-1));
                break;

            case Range5Days:
            case Range7Days:
            case Range30Days:
            {
                var days = token == Range5Days ? 5 : token == Range7Days ? 7 : 30;
                AppendRecentBusinessDays(dates, sequence, anchor, days - 1);
                dates.Add(anchor);
                break;
            }

            case Range3Months:
            {
                // 连续日历 [MonthStart(anchor).AddMonths(−2) .. anchor]（≤ 92 日）
                var monthStart = new DateOnly(anchor.Year, anchor.Month, 1);
                var fromDate = monthStart.AddMonths(-(MonthSpan - 1));
                if (anchor.DayNumber - fromDate.DayNumber + 1 > MaxWindowDays)
                {
                    return Fail(ReasonDateRangeTooLarge);
                }

                AppendCalendarDays(dates, fromDate, anchor);
                break;
            }

            default:
                dates.Add(anchor);
                break;
        }

        return BuildWindow(token, context, sequence, dates);
    }

    private static ApiOutcome<ReportWindow> ResolveCustomWindow(ReportWindowRequest request, ReportWindowContext context)
    {
        // range=custom 时 date 忽略（§6.1）
        if (!TryParseDate(request.From, out var from))
        {
            return Fail(ReasonInvalidFrom);
        }

        if (!TryParseDate(request.To, out var to))
        {
            return Fail(ReasonInvalidTo);
        }

        if (from > to)
        {
            return Fail(ReasonInvalidDateRange);
        }

        if (to > context.Today)
        {
            return Fail(ReasonDateInFuture);
        }

        // 跨度校验先于「同一 年-月」：32 天的自然月内不可能同月，B40（from=today−31..today）要求 DateRangeTooLarge；
        // B39（跨月但仅 27 天）先过跨度、再被「年-月」拦下 → CrossMonthNotAllowed（§5.1 / §13 B39、B40）。
        var span = to.DayNumber - from.DayNumber + 1;
        if (span > CustomMaxSpanDays)
        {
            return Fail(ReasonDateRangeTooLarge);
        }

        if (from.Year != to.Year || from.Month != to.Month)
        {
            return Fail(ReasonCrossMonthNotAllowed);
        }

        // custom 已被 31 天拦死；保留 92 天兜底以对齐 §5.1「任意窗口 ≤ 92」
        if (span > MaxWindowDays)
        {
            return Fail(ReasonDateRangeTooLarge);
        }

        var sequence = BuildSequence(context);
        var dates = new List<DateOnly>(span);
        AppendCalendarDays(dates, from, to);
        return BuildWindow(RangeCustom, context, sequence, dates);
    }

    private static ApiOutcome<ReportWindow> BuildWindow(
        string token,
        ReportWindowContext context,
        List<DateOnly> sequence,
        List<DateOnly> dates)
    {
        var fromDate = dates[0];
        var toDate = dates[^1];
        var mode = fromDate == toDate ? ModeSingleDay : ModeRange;
        return ApiOutcome<ReportWindow>.Ok(new ReportWindow(
            token,
            mode,
            context.Today,
            fromDate,
            toDate,
            dates,
            PreviousBusinessDate(sequence, fromDate),
            BuildBaselineDates(sequence, fromDate, dates.Count, mode == ModeSingleDay)));
    }

    /// <summary>营业日序列（升序）= <c>{ D : DailyStoreStat 有行 } ∪ { Today }</c>；未来日期不计（§5.2）。</summary>
    private static List<DateOnly> BuildSequence(ReportWindowContext context)
    {
        var set = new SortedSet<DateOnly> { context.Today };
        if (context.StoreStatDates is not null)
        {
            foreach (var date in context.StoreStatDates)
            {
                if (date <= context.Today)
                {
                    set.Add(date);
                }
            }
        }

        return [.. set];
    }

    private static DateOnly? PreviousBusinessDate(List<DateOnly> sequence, DateOnly anchor)
    {
        for (var i = sequence.Count - 1; i >= 0; i--)
        {
            if (sequence[i] < anchor)
            {
                return sequence[i];
            }
        }

        return null;
    }

    /// <summary>基线日期（升序）：单日 → 序列中 &lt; FromDate 的最近 7 个；区间 → 最近 N 个（N = 窗口营业日数）。§5.2 / §5.3。</summary>
    private static List<DateOnly> BuildBaselineDates(List<DateOnly> sequence, DateOnly fromDate, int windowCount, bool singleDay)
    {
        var take = singleDay ? SingleDayBaselineDays : windowCount;
        var baseline = new List<DateOnly>(take);
        for (var i = sequence.Count - 1; i >= 0 && baseline.Count < take; i--)
        {
            if (sequence[i] < fromDate)
            {
                baseline.Add(sequence[i]);
            }
        }

        baseline.Reverse();
        return baseline;
    }

    /// <summary>把序列中 &lt; anchor 的最近 <paramref name="count"/> 个营业日按升序追加到窗口（不足取全部）。</summary>
    private static void AppendRecentBusinessDays(List<DateOnly> target, List<DateOnly> sequence, DateOnly anchor, int count)
    {
        if (count <= 0)
        {
            return;
        }

        var taken = new List<DateOnly>(count);
        for (var i = sequence.Count - 1; i >= 0 && taken.Count < count; i--)
        {
            if (sequence[i] < anchor)
            {
                taken.Add(sequence[i]);
            }
        }

        taken.Reverse();
        target.AddRange(taken);
    }

    private static void AppendCalendarDays(List<DateOnly> target, DateOnly from, DateOnly to)
    {
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            target.Add(date);
        }
    }

    private static bool TryParseDate(string? raw, out DateOnly value)
    {
        value = default;
        return !string.IsNullOrWhiteSpace(raw)
            && DateOnly.TryParseExact(raw.Trim(), DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    private static SliceTotals SumSlices(
        IReadOnlyDictionary<DateOnly, ReportDaySlice> slices,
        IReadOnlyList<DateOnly> dates)
    {
        var totals = new SliceTotals();
        foreach (var date in dates)
        {
            if (slices.TryGetValue(date, out var slice))
            {
                totals.Add(slice);
            }
        }

        return totals;
    }

    private static ReportMetricDelta BuildMetric(string metric, decimal? current, decimal? baseline)
    {
        if (baseline is not { } baselineValue)
        {
            return new ReportMetricDelta(metric, current, null, null, null);
        }

        var delta = current is { } currentValue ? currentValue - baselineValue : (decimal?)null;
        var deltaPercent = current is not null && baselineValue > 0m
            ? Round4(delta!.Value / baselineValue)
            : (decimal?)null;
        return new ReportMetricDelta(metric, current, baselineValue, delta, deltaPercent);
    }

    private static decimal Round4(decimal value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    private static decimal RoundSeconds(long sumSeconds, int count)
        => Math.Round((decimal)sumSeconds / count, 0, MidpointRounding.AwayFromZero);

    private static ApiOutcome<ReportWindow> Fail(string reason)
        => ApiOutcome<ReportWindow>.Fail(ErrorCode.ValidationFailed, reason);

    /// <summary>窗口内切片求和（可加字段直接相加；分位数/均值由调用方按 §5.4 单独处理）。</summary>
    private struct SliceTotals
    {
        public int DetailCount;
        public decimal OutputQty;
        public decimal CancelledQty;
        public decimal RemindQty;
        public decimal TimeoutQty;
        public decimal VoidQty;
        public decimal CancelledAmount;
        public int CancelledAmountCount;
        public long SumElapsedSeconds;
        public int ElapsedCount;

        public void Add(ReportDaySlice slice)
        {
            DetailCount += slice.DetailCount;
            OutputQty += slice.OutputQty;
            CancelledQty += slice.CancelledQty;
            RemindQty += slice.RemindQty;
            TimeoutQty += slice.TimeoutQty;
            VoidQty += slice.VoidQty;
            CancelledAmount += slice.CancelledAmount;
            CancelledAmountCount += slice.CancelledAmountCount;
            SumElapsedSeconds += slice.SumElapsedSeconds;
            ElapsedCount += slice.ElapsedCount;
        }
    }
}

/// <summary>窗口解析入参（对应 query string 的 <c>range</c> / <c>date</c> / <c>from</c> / <c>to</c>，均可空）。</summary>
/// <param name="Range">时间范围 token（<c>today</c> 缺省；大小写不敏感）。</param>
/// <param name="Date">锚点日期 <c>yyyy-MM-dd</c>（缺省 = <c>Today</c>；<c>range=custom</c> 时忽略）。</param>
/// <param name="From">自定义区间起始日 <c>yyyy-MM-dd</c>（仅 <c>range=custom</c> 使用）。</param>
/// <param name="To">自定义区间结束日 <c>yyyy-MM-dd</c>（仅 <c>range=custom</c> 使用）。</param>
public sealed record ReportWindowRequest(
    string? Range = null,
    string? Date = null,
    string? From = null,
    string? To = null);

/// <summary>窗口 / 对比解析所需的外部事实（不读库，全部由调用方传入）。</summary>
/// <param name="Today">当前营业日（<c>BusinessDateOf(now, BusinessDayStartHour)</c>）。</param>
/// <param name="StoreStatDates">
/// 有 <c>DailyStoreStat</c> 行的营业日集合（营业日序列的来源；<see cref="Today"/> 会自动并入序列）。
/// 应为「全部历史日」或至少覆盖窗口 + 基线所需范围；未来日期会被忽略。
/// </param>
/// <param name="FirstBusinessDate">门店首个营业日（<c>StoreConfig.FirstBusinessDate</c>；<see langword="null"/> 不判新店）。</param>
/// <param name="CompareDivisorMode">分母模式（<c>StoreConfig.CompareDivisorMode</c>；空/未知 = <c>EffectiveDays</c>）。</param>
public sealed record ReportWindowContext(
    DateOnly Today,
    IReadOnlyCollection<DateOnly>? StoreStatDates = null,
    DateOnly? FirstBusinessDate = null,
    string? CompareDivisorMode = null);

/// <summary>
/// 解析后的营业日窗口（§5.1 / §5.2）。
/// </summary>
/// <param name="Range">归一化后的 token（<c>today|prev|5d|7d|30d|3m|custom</c>）。</param>
/// <param name="Mode"><see cref="ReportWindowResolver.ModeSingleDay"/> / <see cref="ReportWindowResolver.ModeRange"/>（由 <c>FromDate == ToDate</c> 派生）。</param>
/// <param name="Today">当前营业日。</param>
/// <param name="FromDate">窗口首日（= <c>Dates[0]</c>）。</param>
/// <param name="ToDate">窗口尾日（= <c>Dates[^1]</c>）。</param>
/// <param name="Dates">窗口内的日期集合（升序）：<c>today</c>/<c>prev</c> 为单日；<c>5d/7d/30d</c> 为营业日集合；<c>3m</c>/<c>custom</c> 为连续日历。</param>
/// <param name="PrevBusinessDate"><c>Dates[0]</c> 之前最近的营业日（无 → <see langword="null"/>）。</param>
/// <param name="BaselineDates">
/// 基线候选日期（升序，只依赖营业日序列）：<c>SingleDay</c> → <c>FromDate</c> 之前最近 7 个营业日；
/// <c>Range</c> → <c>FromDate</c> 之前最近 N 个营业日（N = <c>Dates.Count</c>；不足 N 个时给出已有的全部）。
/// </param>
public sealed record ReportWindow(
    string Range,
    string Mode,
    DateOnly Today,
    DateOnly FromDate,
    DateOnly ToDate,
    IReadOnlyList<DateOnly> Dates,
    DateOnly? PrevBusinessDate,
    IReadOnlyList<DateOnly> BaselineDates)
{
    /// <summary>基线首日（<see cref="BaselineDates"/> 为空 → <see langword="null"/>）。</summary>
    public DateOnly? BaselineFrom => BaselineDates.Count > 0 ? BaselineDates[0] : null;

    /// <summary>基线尾日（<see cref="BaselineDates"/> 为空 → <see langword="null"/>）。</summary>
    public DateOnly? BaselineTo => BaselineDates.Count > 0 ? BaselineDates[^1] : null;
}

/// <summary>
/// 一个营业日的报表切片（§5.4）——按餐别选好的那一天。
/// <para>
/// <c>mealPeriod</c> 为空 → <c>DailyStoreStat</c> 行；非空 → <c>DailyDimStat(Dimension='MealPeriod', DimKey=meal)</c> 行；
/// 今日 → <c>ReportStatBuilder</c> 产出的同维度切片。缺项 = 零切片（全 0）。
/// </para>
/// </summary>
/// <param name="OrderCount">订单数（<c>EffectiveDays</c> 分母判定用）。</param>
/// <param name="DetailCount">明细条数（<c>EffectiveDays</c> 分母判定 + <c>HasData</c> 判定用）。</param>
/// <param name="OutputQty">出品份数。</param>
/// <param name="CancelledQty">退单份数。</param>
/// <param name="RemindQty">催单份数。</param>
/// <param name="TimeoutQty">超时份数。</param>
/// <param name="VoidQty">报损份数。</param>
/// <param name="CancelledAmount">退菜金额合计。</param>
/// <param name="CancelledAmountCount">退菜金额样本行数（0 → 金额按缺失出 <see langword="null"/>）。</param>
/// <param name="SumElapsedSeconds">出品耗时秒数合计。</param>
/// <param name="ElapsedCount">出品耗时样本行数。</param>
public sealed record ReportDaySlice(
    int OrderCount = 0,
    int DetailCount = 0,
    decimal OutputQty = 0m,
    decimal CancelledQty = 0m,
    decimal RemindQty = 0m,
    decimal TimeoutQty = 0m,
    decimal VoidQty = 0m,
    decimal CancelledAmount = 0m,
    int CancelledAmountCount = 0,
    long SumElapsedSeconds = 0,
    int ElapsedCount = 0)
{
    /// <summary>零切片（无数据日 / 无该餐别桶）。</summary>
    public static ReportDaySlice Zero { get; } = new();
}

/// <summary>一项对比指标（§5.3；<c>Metrics[]</c> 固定 7 项、顺序固定）。</summary>
/// <param name="Metric">指标名：<c>OutputQty|CancelledQty|RemindQty|TimeoutQty|VoidQty|CancelledAmount|AvgProducedSeconds</c>。</param>
/// <param name="Current">当前窗口值（不可比时也给出；缺失样本为 <see langword="null"/>）。</param>
/// <param name="Baseline">基线值（不可比 / 无基线为 <see langword="null"/>）。</param>
/// <param name="Delta"><c>Current − Baseline</c>（二者皆非空才有；不取整）。</param>
/// <param name="DeltaPercent"><c>(Current != null &amp;&amp; Baseline &gt; 0) ? Round4(Delta / Baseline) : null</c>。</param>
public sealed record ReportMetricDelta(
    string Metric,
    decimal? Current,
    decimal? Baseline,
    decimal? Delta,
    decimal? DeltaPercent);

/// <summary>对比结果（§5.3）：分母、可比性、7 项指标与窗口 <c>HasData</c>。</summary>
/// <param name="Mode"><see cref="ReportWindowResolver.ModeSingleDay"/> 或 <see cref="ReportWindowResolver.ModeRange"/>。</param>
/// <param name="DivisorMode">归一化后的分母模式（<c>EffectiveDays</c> / <c>FixedSeven</c>）。</param>
/// <param name="CompareDivisor">
/// 实际分母：<c>SingleDay</c> → <c>EffectiveDays</c> 取 <c>k</c>（前 7 个营业日中该切片有数据的天数）、<c>FixedSeven</c> 取 7；
/// <c>Range</c> → 恒 1（比合计）。
/// </param>
/// <param name="BaselineFrom">基线首日（无基线 → <see langword="null"/>）。</param>
/// <param name="BaselineTo">基线尾日（无基线 → <see langword="null"/>）。</param>
/// <param name="BaselineDates">基线日期（升序）。</param>
/// <param name="Comparable">是否可比（<c>!isNewStore &amp;&amp; 有基线</c>）。</param>
/// <param name="NotComparableReason"><c>NewStore</c> / <c>NoBaseline</c> / <see langword="null"/>（可比时）。</param>
/// <param name="HasData">窗口 <c>Σ DetailCount &gt; 0</c>（§5.4）。</param>
/// <param name="Metrics">固定 7 项，顺序：<c>OutputQty / CancelledQty / RemindQty / TimeoutQty / VoidQty / CancelledAmount / AvgProducedSeconds</c>。</param>
public sealed record ReportComparison(
    string Mode,
    string DivisorMode,
    int CompareDivisor,
    DateOnly? BaselineFrom,
    DateOnly? BaselineTo,
    IReadOnlyList<DateOnly> BaselineDates,
    bool Comparable,
    string? NotComparableReason,
    bool HasData,
    IReadOnlyList<ReportMetricDelta> Metrics);
