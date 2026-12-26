namespace Kds.Api.Tests;

using Kds.Api.Contracts;
using Kds.Api.Reporting;
using Xunit;

/// <summary>
/// 报表窗口与对比解析（设计 <c>docs/Design/reporting.md</c> §5.1 / §5.2 / §5.3；§13 B3–B8、B31、B58–B60）。
/// </summary>
/// <remarks>
/// 纯单测：不起宿主、不碰数据库 —— 当前营业日 / 营业日序列（有 <c>DailyStoreStat</c> 行的日期）/ 每日切片全部作为入参直接传入。
/// 边界用例 B9（排行榜占比分母 = 全店总份数）属 Summary 排行榜组装（§6.3），不在 pure resolver 的职责内（由 Summary 卡覆盖）。
/// </remarks>
public sealed class ReportWindowResolverTests
{
    private static readonly DateOnly Today = new(2026, 10, 21);

    private static readonly string[] MetricOrder =
    [
        ReportWindowResolver.MetricOutputQty,
        ReportWindowResolver.MetricCancelledQty,
        ReportWindowResolver.MetricRemindQty,
        ReportWindowResolver.MetricTimeoutQty,
        ReportWindowResolver.MetricVoidQty,
        ReportWindowResolver.MetricCancelledAmount,
        ReportWindowResolver.MetricAvgProducedSeconds,
    ];

    // ── B3 / B4 / B5 / B6 / B7：对比口径（§5.3）────────────────────────────

    [Fact]
    public void B3_NewStore_LessThanThreeDays_NotComparable_NewStore()
    {
        var context = Context(firstBusinessDate: Today);
        var slices = Slices(
            (0, new ReportDaySlice(
                OrderCount: 30, DetailCount: 60, OutputQty: 80m, CancelledQty: 2m, SumElapsedSeconds: 3000, ElapsedCount: 4)));

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "today"), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.Equal("today", window.Range);
        Assert.Equal("SingleDay", window.Mode);
        Assert.Equal(Today, window.FromDate);
        Assert.Equal(Today, window.ToDate);
        Assert.True(comparison.HasData);
        Assert.False(comparison.Comparable);
        Assert.Equal("NewStore", comparison.NotComparableReason);
        Assert.Equal("EffectiveDays", comparison.DivisorMode);
        Assert.Equal(0, comparison.CompareDivisor);
        Assert.Empty(comparison.BaselineDates);
        Assert.Null(comparison.BaselineFrom);
        Assert.Null(comparison.BaselineTo);

        // Current 保留，Baseline / Delta / DeltaPercent 全 null（前端「数据不足，暂无对比」）
        Assert.Equal(80m, Metric(comparison, "OutputQty").Current);
        Assert.All(comparison.Metrics, metric =>
        {
            Assert.Null(metric.Baseline);
            Assert.Null(metric.Delta);
            Assert.Null(metric.DeltaPercent);
        });
    }

    [Fact]
    public void B4_NewStoreDay3_Comparable_EffectiveDays_DividesByTwoBaselineDays()
    {
        var context = Context(storeStatDates: new[] { Day(-2), Day(-1) }, firstBusinessDate: Day(-2));
        var slices = NewStoreDay3Slices();

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "today"), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.Equal("SingleDay", comparison.Mode);
        Assert.True(comparison.Comparable);
        Assert.Null(comparison.NotComparableReason);
        Assert.Equal("EffectiveDays", comparison.DivisorMode);
        Assert.Equal(2, comparison.CompareDivisor);
        Assert.Equal(new[] { Day(-2), Day(-1) }, comparison.BaselineDates);
        Assert.Equal(Day(-2), comparison.BaselineFrom);
        Assert.Equal(Day(-1), comparison.BaselineTo);
        Assert.Equal(MetricOrder, comparison.Metrics.Select(m => m.Metric).ToArray());

        var output = Metric(comparison, "OutputQty");
        Assert.Equal(80m, output.Current);
        Assert.Equal(15m, output.Baseline);          // (10 + 20) / 2
        Assert.Equal(65m, output.Delta);
        Assert.Equal(4.3333m, output.DeltaPercent);  // 65 / 15

        var cancelled = Metric(comparison, "CancelledQty");
        Assert.Equal(2m, cancelled.Current);
        Assert.Equal(1m, cancelled.Baseline);        // (1 + 1) / 2
        Assert.Equal(1m, cancelled.Delta);
        Assert.Equal(1m, cancelled.DeltaPercent);

        var remind = Metric(comparison, "RemindQty");
        Assert.Equal(1m, remind.Current);
        Assert.Equal(0m, remind.Baseline);
        Assert.Equal(1m, remind.Delta);              // Baseline == 0 → Delta = Current − 0
        Assert.Null(remind.DeltaPercent);            // Baseline == 0 → DeltaPercent null

        var timeout = Metric(comparison, "TimeoutQty");
        Assert.Equal(3m, timeout.Current);
        Assert.Equal(0.5m, timeout.Baseline);        // (1 + 0) / 2
        Assert.Equal(2.5m, timeout.Delta);
        Assert.Equal(5m, timeout.DeltaPercent);

        var voidQty = Metric(comparison, "VoidQty");
        Assert.Equal(1m, voidQty.Current);
        Assert.Equal(0m, voidQty.Baseline);
        Assert.Equal(1m, voidQty.Delta);
        Assert.Null(voidQty.DeltaPercent);

        var amount = Metric(comparison, "CancelledAmount");
        Assert.Equal(50m, amount.Current);
        Assert.Equal(5m, amount.Baseline);           // (10 + 0) / 2（CancelledAmountCount 合计 > 0）
        Assert.Equal(45m, amount.Delta);
        Assert.Equal(9m, amount.DeltaPercent);

        var avg = Metric(comparison, "AvgProducedSeconds");
        Assert.Equal(750m, avg.Current);             // 3000 / 4
        Assert.Equal(525m, avg.Baseline);            // (900 + 1200) / (2 + 2)，不除天数
        Assert.Equal(225m, avg.Delta);
        Assert.Equal(0.4286m, avg.DeltaPercent);     // 225 / 525
    }

    [Fact]
    public void B4_NewStoreDay3_FixedSeven_DividesBySeven()
    {
        var context = Context(
            storeStatDates: new[] { Day(-2), Day(-1) }, firstBusinessDate: Day(-2), divisorMode: "FixedSeven");
        var slices = NewStoreDay3Slices();

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "today"), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.True(comparison.Comparable);
        Assert.Equal("FixedSeven", comparison.DivisorMode);
        Assert.Equal(7, comparison.CompareDivisor);

        var output = Metric(comparison, "OutputQty");
        Assert.Equal(4.2857m, output.Baseline);       // 30 / 7
        Assert.Equal(75.7143m, output.Delta);
        Assert.Equal(17.6667m, output.DeltaPercent);

        var cancelled = Metric(comparison, "CancelledQty");
        Assert.Equal(0.2857m, cancelled.Baseline);    // 2 / 7
        Assert.Equal(1.7143m, cancelled.Delta);
        Assert.Equal(6.0004m, cancelled.DeltaPercent);

        var timeout = Metric(comparison, "TimeoutQty");
        Assert.Equal(0.1429m, timeout.Baseline);      // 1 / 7
        Assert.Equal(2.8571m, timeout.Delta);
        Assert.Equal(19.9937m, timeout.DeltaPercent);

        var amount = Metric(comparison, "CancelledAmount");
        Assert.Equal(1.4286m, amount.Baseline);       // 10 / 7
        Assert.Equal(48.5714m, amount.Delta);
        Assert.Equal(33.9993m, amount.DeltaPercent);

        // 平均出品是加权平均，不除 CompareDivisor
        Assert.Equal(525m, Metric(comparison, "AvgProducedSeconds").Baseline);
    }

    [Fact]
    public void B5_EffectiveDays_vs_FixedSeven_OnlyThreeOfSevenBaselineDaysHaveData()
    {
        var storeStatDates = Range(-7, -1); // 7 个营业日都有 L3 行，但只有 3 天有该切片数据
        var effectiveContext = Context(storeStatDates: storeStatDates);
        var fixedSevenContext = Context(storeStatDates: storeStatDates, divisorMode: "fixedseven");
        var slices = Slices(
            (0, new ReportDaySlice(OrderCount: 1, DetailCount: 2, OutputQty: 20m, CancelledQty: 1m, RemindQty: 1m)),
            (-1, new ReportDaySlice(OrderCount: 2, DetailCount: 2, OutputQty: 10m, CancelledQty: 1m)),
            (-3, new ReportDaySlice(OrderCount: 2, DetailCount: 2, OutputQty: 10m, CancelledQty: 1m)),
            (-5, new ReportDaySlice(OrderCount: 2, DetailCount: 2, OutputQty: 10m, CancelledQty: 1m)));

        var window = ResolveWindowOk(new ReportWindowRequest(), effectiveContext);
        Assert.Equal(7, window.BaselineDates.Count);

        var effective = ReportWindowResolver.ResolveComparison(window, effectiveContext, slices);
        var fixedSeven = ReportWindowResolver.ResolveComparison(window, fixedSevenContext, slices);

        // EffectiveDays：k = 3（有 OrderCount>0 的天数）→ Baseline = Σ / 3
        Assert.Equal("EffectiveDays", effective.DivisorMode);
        Assert.Equal(3, effective.CompareDivisor);
        var effectiveOutput = Metric(effective, "OutputQty");
        Assert.Equal(20m, effectiveOutput.Current);
        Assert.Equal(10m, effectiveOutput.Baseline);
        Assert.Equal(10m, effectiveOutput.Delta);
        Assert.Equal(1m, effectiveOutput.DeltaPercent);
        Assert.Equal(1m, Metric(effective, "CancelledQty").Baseline); // 3 / 3
        Assert.Equal(0m, Metric(effective, "CancelledQty").Delta);
        Assert.Equal(0m, Metric(effective, "CancelledQty").DeltaPercent);
        Assert.Equal(1m, Metric(effective, "RemindQty").Delta);       // Baseline 0
        Assert.Null(Metric(effective, "RemindQty").DeltaPercent);

        // FixedSeven：分母固定 7 → Baseline = Σ / 7（DeltaPercent 按各自基线算）
        Assert.Equal("FixedSeven", fixedSeven.DivisorMode);
        Assert.Equal(7, fixedSeven.CompareDivisor);
        var fixedOutput = Metric(fixedSeven, "OutputQty");
        Assert.Equal(4.2857m, fixedOutput.Baseline);
        Assert.Equal(15.7143m, fixedOutput.Delta);
        Assert.Equal(3.6667m, fixedOutput.DeltaPercent);
        var fixedCancelled = Metric(fixedSeven, "CancelledQty");
        Assert.Equal(0.4286m, fixedCancelled.Baseline);
        Assert.Equal(0.5714m, fixedCancelled.Delta);
        Assert.Equal(1.3332m, fixedCancelled.DeltaPercent);
        Assert.Equal(0m, Metric(fixedSeven, "RemindQty").Baseline);
        Assert.Null(Metric(fixedSeven, "RemindQty").DeltaPercent);
    }

    [Fact]
    public void B6_SingleDay_Vs_Range_UseDifferentBaselineFormulas()
    {
        var context = Context(storeStatDates: Range(-13, -1));
        var slices = new Dictionary<DateOnly, ReportDaySlice>();
        for (var offset = -13; offset <= 0; offset++)
        {
            slices[Day(offset)] = new ReportDaySlice(
                OrderCount: 1, DetailCount: 2, OutputQty: offset == 0 ? 100m : 10m);
        }

        // 单日：前 7 个营业日「日均」（Σ / CompareDivisor）
        var singleWindow = ResolveWindowOk(new ReportWindowRequest(Range: "today"), context);
        var single = ReportWindowResolver.ResolveComparison(singleWindow, context, slices);
        Assert.Equal("SingleDay", singleWindow.Mode);
        Assert.Equal("SingleDay", single.Mode);
        Assert.Equal(7, single.CompareDivisor);
        Assert.Equal(Range(-7, -1), single.BaselineDates);
        var singleOutput = Metric(single, "OutputQty");
        Assert.Equal(100m, singleOutput.Current);
        Assert.Equal(10m, singleOutput.Baseline);      // 70 / 7
        Assert.Equal(90m, singleOutput.Delta);
        Assert.Equal(9m, singleOutput.DeltaPercent);

        // 区间：上一等长营业日区间「合计」（CompareDivisor = 1，不除）
        var rangeWindow = ResolveWindowOk(new ReportWindowRequest(Range: "7d"), context);
        var range = ReportWindowResolver.ResolveComparison(rangeWindow, context, slices);
        Assert.Equal("Range", rangeWindow.Mode);
        Assert.Equal("Range", range.Mode);
        Assert.Equal(1, range.CompareDivisor);
        Assert.Equal(new[] { Day(-6), Today }, new[] { rangeWindow.FromDate, rangeWindow.ToDate });
        Assert.Equal(Range(-13, -7), range.BaselineDates);
        Assert.Equal(Day(-13), range.BaselineFrom);
        Assert.Equal(Day(-7), range.BaselineTo);
        var rangeOutput = Metric(range, "OutputQty");
        Assert.Equal(160m, rangeOutput.Current);       // 6 × 10 + 100
        Assert.Equal(70m, rangeOutput.Baseline);       // 7 × 10（不除）
        Assert.Equal(90m, rangeOutput.Delta);
        Assert.Equal(1.2857m, rangeOutput.DeltaPercent); // 90 / 70
    }

    [Fact]
    public void B7_Range_BaselineInsufficient_NotComparable_NoBaseline()
    {
        // 新店第 4 天：窗口 4 个营业日，range=7d 需要 7 个基准营业日 → 不足
        var context = Context(
            storeStatDates: new[] { Day(-3), Day(-2), Day(-1) }, firstBusinessDate: Day(-3));
        var slices = Slices(
            (0, new ReportDaySlice(OrderCount: 1, DetailCount: 3, OutputQty: 12m)),
            (-1, new ReportDaySlice(OrderCount: 1, DetailCount: 3, OutputQty: 10m)),
            (-2, new ReportDaySlice(OrderCount: 1, DetailCount: 3, OutputQty: 10m)),
            (-3, new ReportDaySlice(OrderCount: 1, DetailCount: 3, OutputQty: 10m)));

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "7d"), context);
        Assert.Equal("Range", window.Mode);
        Assert.Equal(4, window.Dates.Count);
        Assert.Equal(new[] { Day(-3), Today }, new[] { window.FromDate, window.ToDate });
        Assert.Empty(window.BaselineDates);

        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);
        Assert.False(comparison.Comparable);
        Assert.Equal("NoBaseline", comparison.NotComparableReason);
        Assert.Equal(1, comparison.CompareDivisor);
        Assert.Null(comparison.BaselineFrom);
        Assert.Null(comparison.BaselineTo);
        Assert.Equal(42m, Metric(comparison, "OutputQty").Current);
        Assert.All(comparison.Metrics, metric =>
        {
            Assert.Null(metric.Baseline);
            Assert.Null(metric.Delta);
            Assert.Null(metric.DeltaPercent);
        });
    }

    [Fact]
    public void Range_Comparable_WhenBaselineHasNDates_EvenIfBaselineSlicesAreZero()
    {
        // 区间可比性看「基准营业日数 == N」，不要求基准日有数据（§5.3）
        var context = Context(storeStatDates: Range(-14, -1));
        var slices = Slices((0, new ReportDaySlice(OrderCount: 1, DetailCount: 1, OutputQty: 20m)));

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "7d"), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.Equal(7, window.Dates.Count);
        Assert.Equal(7, comparison.BaselineDates.Count);
        Assert.Equal(Day(-13), comparison.BaselineFrom);
        Assert.Equal(Day(-7), comparison.BaselineTo);
        Assert.True(comparison.Comparable);
        Assert.Null(comparison.NotComparableReason);
        Assert.Equal(1, comparison.CompareDivisor);

        var output = Metric(comparison, "OutputQty");
        Assert.Equal(20m, output.Current);
        Assert.Equal(0m, output.Baseline);
        Assert.Equal(20m, output.Delta);
        Assert.Null(output.DeltaPercent);
    }

    [Fact]
    public void NewStore_TakesPriorityOverNoBaseline_ForRange()
    {
        // 新店第 2 天（to − FirstBusinessDate = 1 < 2）+ 7d 基准不足 → 原因必须是 NewStore
        var context = Context(storeStatDates: new[] { Day(-1) }, firstBusinessDate: Day(-1));
        var slices = Slices(
            (0, new ReportDaySlice(OrderCount: 1, DetailCount: 1, OutputQty: 5m)),
            (-1, new ReportDaySlice(OrderCount: 1, DetailCount: 1, OutputQty: 5m)));

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "7d"), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.Equal("Range", window.Mode);
        Assert.Empty(window.BaselineDates);
        Assert.False(comparison.Comparable);
        Assert.Equal("NewStore", comparison.NotComparableReason);
    }

    // ── B8：闭店日不计入营业日序列（§5.2）───────────────────────────────────

    [Fact]
    public void B8_ClosedDay_IsExcludedFromBusinessDaySequence()
    {
        // 序列：D−9、D−8、[D−7 闭店无行]、D−6..D−1
        var context = Context(storeStatDates: new[]
        {
            Day(-9), Day(-8), Day(-6), Day(-5), Day(-4), Day(-3), Day(-2), Day(-1),
        });

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "7d"), context);

        Assert.Equal("Range", window.Mode);
        Assert.Equal(7, window.Dates.Count); // 7 个营业日，D−7 闭店不计
        Assert.Equal(new[] { Day(-6), Day(-5), Day(-4), Day(-3), Day(-2), Day(-1), Today }, window.Dates);
        Assert.Equal(Day(-6), window.FromDate);
        Assert.Equal(Today, window.ToDate);
        Assert.DoesNotContain(Day(-7), window.Dates);
        Assert.Equal(Day(-8), window.PrevBusinessDate);
        Assert.Equal(new[] { Day(-9), Day(-8) }, window.BaselineDates); // 基准营业日不足 7 个 → 有多少给多少
    }

    // ── B58 / B60：prev 语义（§5.1）────────────────────────────────────────

    [Fact]
    public void B58_Prev_ResolvesLatestBusinessDay_AndPrevBusinessDateIsItsPredecessor()
    {
        // 今天 10-21；序列最近为 10-18（10-19、10-20 闭店）
        var context = Context(storeStatDates: new[] { new DateOnly(2026, 10, 17), new DateOnly(2026, 10, 18) });

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "prev"), context);

        Assert.Equal("prev", window.Range);
        Assert.Equal("SingleDay", window.Mode);
        Assert.Equal(new DateOnly(2026, 10, 18), window.FromDate);
        Assert.Equal(new DateOnly(2026, 10, 18), window.ToDate);
        Assert.Equal(new[] { new DateOnly(2026, 10, 18) }, window.Dates);
        Assert.Equal(new DateOnly(2026, 10, 21), window.Today);
        Assert.Equal(new DateOnly(2026, 10, 17), window.PrevBusinessDate);
        Assert.Equal(new[] { new DateOnly(2026, 10, 17) }, window.BaselineDates);
    }

    [Fact]
    public void Prev_WithClosedAnchorDate_ResolvesBusinessDayBeforeAnchor()
    {
        // 锚点 10-19 是闭店日（无 L3 行）→ 上一营业日 = 10-18
        var context = Context(storeStatDates: new[] { new DateOnly(2026, 10, 17), new DateOnly(2026, 10, 18) });

        var window = ResolveWindowOk(
            new ReportWindowRequest(Range: "prev", Date: "2026-10-19"), context);

        Assert.Equal(new DateOnly(2026, 10, 18), window.FromDate);
        Assert.Equal(new DateOnly(2026, 10, 18), window.ToDate);
        Assert.Equal(new DateOnly(2026, 10, 17), window.PrevBusinessDate);
    }

    [Fact]
    public void B60_NewStoreFirstDay_Prev_FallsBackToYesterday_NoData()
    {
        // 新店首日：序列无更早的 L3 行 → anchor−1，HasData=false，PrevBusinessDate=null
        var context = Context(firstBusinessDate: Today);
        var slices = Slices((0, new ReportDaySlice(OrderCount: 2, DetailCount: 4, OutputQty: 10m)));

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "prev"), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.Equal("prev", window.Range);
        Assert.Equal("SingleDay", window.Mode);
        Assert.Equal(Day(-1), window.FromDate);
        Assert.Equal(Day(-1), window.ToDate);
        Assert.Equal(new[] { Day(-1) }, window.Dates);
        Assert.Null(window.PrevBusinessDate);
        Assert.Empty(window.BaselineDates);
        Assert.False(comparison.HasData);
        Assert.False(comparison.Comparable);
        Assert.Equal("NewStore", comparison.NotComparableReason);
        Assert.Equal(0, comparison.CompareDivisor);
        Assert.Equal(0m, Metric(comparison, "OutputQty").Current);
        Assert.All(comparison.Metrics, metric =>
        {
            Assert.Null(metric.Baseline);
            Assert.Null(metric.Delta);
            Assert.Null(metric.DeltaPercent);
        });
    }

    // ── B31：同餐别基准同源（硬规则）──────────────────────────────────────

    [Fact]
    public void B31_MealSlice_FeedsBothCurrentAndBaseline_NoProportionalScaling()
    {
        // 切片已由调用方按餐别（Lunch）选好：今日午餐退菜 8 份；前 7 日午餐退菜各 3 份（Σ=21）
        // 晚餐 100 份不在切片字典里 → Current / Baseline 都不可能取到它
        var context = Context(storeStatDates: Range(-7, -1));
        var slices = Slices((0, new ReportDaySlice(OrderCount: 3, DetailCount: 10, CancelledQty: 8m, OutputQty: 40m)));
        for (var offset = -7; offset <= -1; offset++)
        {
            slices[Day(offset)] = new ReportDaySlice(
                OrderCount: 1, DetailCount: 2, CancelledQty: 3m, OutputQty: 20m);
        }

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "today"), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.True(comparison.Comparable);
        Assert.Equal(7, comparison.CompareDivisor);
        Assert.Equal(7, comparison.BaselineDates.Count);
        var cancelled = Metric(comparison, "CancelledQty");
        Assert.Equal(8m, cancelled.Current);
        Assert.Equal(3m, cancelled.Baseline);           // 21 / 7（只含午餐）
        Assert.Equal(5m, cancelled.Delta);
        Assert.Equal(1.6667m, cancelled.DeltaPercent);  // 5 / 3
    }

    // ── B59：3m 边界（§5.1）────────────────────────────────────────────────

    [Fact]
    public void B59_ThreeMonths_CalendarBoundary_AnchorOnMidMonth()
    {
        var anchorContext = new ReportWindowContext(new DateOnly(2026, 1, 15));

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "3m"), anchorContext);

        Assert.Equal("3m", window.Range);
        Assert.Equal("Range", window.Mode);
        Assert.Equal(new DateOnly(2025, 11, 1), window.FromDate);
        Assert.Equal(new DateOnly(2026, 1, 15), window.ToDate);
        Assert.Equal(new DateOnly(2025, 11, 1), window.Dates[0]);
        Assert.Equal(new DateOnly(2026, 1, 15), window.Dates[^1]);
        Assert.Equal(76, window.Dates.Count); // 连续日历：11 月 30 + 12 月 31 + 1 月 15
        Assert.Equal(new DateOnly(2025, 11, 2), window.Dates[1]);
        Assert.Equal(new DateOnly(2026, 1, 14), window.Dates[^2]);
        Assert.Contains(new DateOnly(2025, 12, 1), window.Dates);
    }

    [Fact]
    public void ThreeMonths_MaxSpan_IsAtMost92Days()
    {
        var anchorContext = new ReportWindowContext(new DateOnly(2026, 5, 31));

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "3m"), anchorContext);

        Assert.Equal(new DateOnly(2026, 3, 1), window.FromDate);
        Assert.Equal(new DateOnly(2026, 5, 31), window.ToDate);
        Assert.Equal(92, window.Dates.Count); // 31 + 30 + 31
        Assert.True(window.Dates.Count <= ReportWindowResolver.MaxWindowDays);
    }

    [Fact]
    public void ThreeMonths_WithEnoughSequence_Comparable_UsesPreviousEqualLengthRange()
    {
        var anchorContext = new ReportWindowContext(new DateOnly(2026, 1, 15));
        var sequence = new List<DateOnly>();
        for (var date = new DateOnly(2025, 8, 13); date <= new DateOnly(2025, 10, 31); date = date.AddDays(1))
        {
            sequence.Add(date);
        }

        var context = anchorContext with { StoreStatDates = sequence };
        var window = ResolveWindowOk(new ReportWindowRequest(Range: "3m"), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context);

        Assert.Equal(76, window.Dates.Count);
        Assert.Equal(76, comparison.BaselineDates.Count);
        Assert.Equal(new DateOnly(2025, 8, 17), comparison.BaselineFrom);
        Assert.Equal(new DateOnly(2025, 10, 31), comparison.BaselineTo);
        Assert.Equal(1, comparison.CompareDivisor);
        Assert.True(comparison.Comparable);
        Assert.Null(comparison.NotComparableReason);
        Assert.False(comparison.HasData); // 无切片 → 零切片
    }

    // ── 5d / 7d / 30d：营业日不足取全部 ────────────────────────────────────

    [Fact]
    public void FiveDays_And_ThirtyDays_TakeAllAvailableBusinessDays_WhenInsufficient()
    {
        var context = Context(storeStatDates: new[] { Day(-2), Day(-1) });

        var five = ResolveWindowOk(new ReportWindowRequest(Range: "5d"), context);
        Assert.Equal("Range", five.Mode);
        Assert.Equal(new[] { Day(-2), Day(-1), Today }, five.Dates);
        Assert.Equal(Day(-2), five.FromDate);

        var thirty = ResolveWindowOk(new ReportWindowRequest(Range: "30d"), context);
        Assert.Equal("Range", thirty.Mode);
        Assert.Equal(new[] { Day(-2), Day(-1), Today }, thirty.Dates);
        Assert.Equal(Day(-2), thirty.FromDate);
    }

    [Fact]
    public void FiveDays_WithNoPriorBusinessDay_CollapsesToSingleDay()
    {
        var context = Context();

        var window = ResolveWindowOk(new ReportWindowRequest(Range: "5d"), context);

        Assert.Equal("5d", window.Range);
        Assert.Equal(new[] { Today }, window.Dates);
        Assert.Equal("SingleDay", window.Mode); // 最终只有 1 日 → SingleDay
        Assert.Equal(Today, window.FromDate);
        Assert.Equal(Today, window.ToDate);
        Assert.Empty(window.BaselineDates);
    }

    // ── today 缺省 / token 归一化 ───────────────────────────────────────────

    [Fact]
    public void Today_NoParams_ResolvesAnchorSingleDay_WithPrevBusinessDateAndSevenDayBaseline()
    {
        var context = Context(storeStatDates: new[] { Day(-3), Day(-2), Day(-1) });

        var window = ResolveWindowOk(new ReportWindowRequest(), context);

        Assert.Equal("today", window.Range); // range 缺省 → today
        Assert.Equal("SingleDay", window.Mode);
        Assert.Equal(Today, window.Today);
        Assert.Equal(Today, window.FromDate);
        Assert.Equal(Today, window.ToDate);
        Assert.Equal(new[] { Today }, window.Dates);
        Assert.Equal(Day(-1), window.PrevBusinessDate);
        Assert.Equal(new[] { Day(-3), Day(-2), Day(-1) }, window.BaselineDates);
        Assert.Equal(Day(-3), window.BaselineFrom);
        Assert.Equal(Day(-1), window.BaselineTo);
    }

    [Fact]
    public void RangeToken_IsTrimmed_AndCaseInsensitive()
    {
        var context = Context(storeStatDates: Range(-13, -1));

        var upper = ResolveWindowOk(new ReportWindowRequest(Range: " 7D "), context);
        Assert.Equal("7d", upper.Range);
        Assert.Equal("Range", upper.Mode);
        Assert.Equal(new[] { Day(-6), Today }, new[] { upper.FromDate, upper.ToDate });
        Assert.Equal(7, upper.Dates.Count);

        var today = ResolveWindowOk(new ReportWindowRequest(Range: " TODAY "), context);
        Assert.Equal("today", today.Range);
        Assert.Equal(new[] { Today }, today.Dates);

        var prev = ResolveWindowOk(new ReportWindowRequest(Range: "Prev"), context);
        Assert.Equal("prev", prev.Range);
        Assert.Equal(new[] { Day(-1) }, prev.Dates);
    }

    [Fact]
    public void HasData_ComesFromWindowSlices_NotFromL3Rows()
    {
        // 今天还没有 L3 行（今日走实时切片），但切片有明细 → HasData=true
        var context = Context();
        var slices = Slices((0, new ReportDaySlice(OrderCount: 2, DetailCount: 5, OutputQty: 10m)));

        var window = ResolveWindowOk(new ReportWindowRequest(), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.Null(window.PrevBusinessDate);
        Assert.Empty(window.BaselineDates);
        Assert.True(comparison.HasData);
        Assert.False(comparison.Comparable);
        Assert.Equal("NoBaseline", comparison.NotComparableReason);
        Assert.Equal(10m, Metric(comparison, "OutputQty").Current);
    }

    [Fact]
    public void DateAnchor_HistoricalDay_BaselineIsRelativeToAnchor_NotToday()
    {
        var context = Context(storeStatDates: Range(-20, -1));

        // 2026-10-11 = Day(-10)；以它为锚点，基线取 10-04..10-10（不是相对今天的 D−7..D−1）
        var window = ResolveWindowOk(
            new ReportWindowRequest(Range: "today", Date: "2026-10-11"), context);

        Assert.Equal(new DateOnly(2026, 10, 11), window.FromDate);
        Assert.Equal(new DateOnly(2026, 10, 11), window.ToDate);
        Assert.Equal(new DateOnly(2026, 10, 10), window.PrevBusinessDate);
        Assert.Equal(
            new[]
            {
                new DateOnly(2026, 10, 4), new DateOnly(2026, 10, 5), new DateOnly(2026, 10, 6),
                new DateOnly(2026, 10, 7), new DateOnly(2026, 10, 8), new DateOnly(2026, 10, 9),
                new DateOnly(2026, 10, 10),
            },
            window.BaselineDates);
        Assert.Equal(Today, window.Today);
    }

    [Fact]
    public void PrevBusinessDate_ExcludesClosedDays_AndIsNullWhenNone()
    {
        // 序列：D−5、D−3（D−4、D−2、D−1 闭店）
        var context = Context(storeStatDates: new[] { Day(-5), Day(-3) });

        var today = ResolveWindowOk(new ReportWindowRequest(Range: "today"), context);
        Assert.Equal(Day(-3), today.PrevBusinessDate);
        Assert.Equal(new[] { Day(-5), Day(-3) }, today.BaselineDates);

        var fiveDays = ResolveWindowOk(new ReportWindowRequest(Range: "5d"), context);
        Assert.Equal(new[] { Day(-5), Day(-3), Today }, fiveDays.Dates);
        Assert.Equal(Day(-5), fiveDays.FromDate);
        Assert.Null(fiveDays.PrevBusinessDate); // D−5 之前没有营业日

        var thirtyDays = ResolveWindowOk(new ReportWindowRequest(Range: "30d"), context);
        Assert.Equal(new[] { Day(-5), Day(-3), Today }, thirtyDays.Dates);
        Assert.Null(thirtyDays.PrevBusinessDate);
    }

    [Fact]
    public void FutureDatesInStoreStatDates_AreIgnored()
    {
        var context = Context(storeStatDates: new[] { Day(-1), Day(3) });

        var today = ResolveWindowOk(new ReportWindowRequest(Range: "today"), context);
        Assert.Equal(Day(-1), today.PrevBusinessDate);
        Assert.Equal(new[] { Day(-1) }, today.BaselineDates);

        var sevenDays = ResolveWindowOk(new ReportWindowRequest(Range: "7d"), context);
        Assert.Equal(new[] { Day(-1), Today }, sevenDays.Dates);
        Assert.DoesNotContain(Day(3), sevenDays.Dates);
    }

    // ── custom：连续日历 + 校验（§5.1）─────────────────────────────────────

    [Fact]
    public void Custom_SingleDay_IsSingleDayMode_AndIgnoresDate()
    {
        var context = Context();

        // range=custom 时 date 忽略（即使 date 非法也不报错）
        var window = ResolveWindowOk(
            new ReportWindowRequest(Range: "custom", Date: "not-a-date", From: "2026-10-15", To: "2026-10-15"),
            context);

        Assert.Equal("custom", window.Range);
        Assert.Equal("SingleDay", window.Mode);
        Assert.Equal(new DateOnly(2026, 10, 15), window.FromDate);
        Assert.Equal(new DateOnly(2026, 10, 15), window.ToDate);
        Assert.Equal(new[] { new DateOnly(2026, 10, 15) }, window.Dates);
        Assert.Equal(Today, window.Today);
        Assert.Null(window.PrevBusinessDate);
    }

    [Fact]
    public void Custom_ThirtyOneDayRange_IsContinuousCalendar_RangeMode()
    {
        var context = new ReportWindowContext(
            new DateOnly(2026, 11, 5), new[] { new DateOnly(2026, 9, 30) });

        var window = ResolveWindowOk(
            new ReportWindowRequest(Range: "custom", From: " 2026-10-01 ", To: "2026-10-31"), context);

        Assert.Equal("custom", window.Range);
        Assert.Equal("Range", window.Mode);
        Assert.Equal(new DateOnly(2026, 10, 1), window.FromDate);
        Assert.Equal(new DateOnly(2026, 10, 31), window.ToDate);
        Assert.Equal(31, window.Dates.Count);
        Assert.Equal(new DateOnly(2026, 10, 2), window.Dates[1]);
        Assert.Equal(new DateOnly(2026, 9, 30), window.PrevBusinessDate);
        Assert.Equal(new[] { new DateOnly(2026, 9, 30) }, window.BaselineDates);
    }

    [Theory]
    [InlineData(null, "2026-11-01", "InvalidFrom")]
    [InlineData("", "2026-11-01", "InvalidFrom")]
    [InlineData("2026/11/01", "2026-11-01", "InvalidFrom")]
    [InlineData("2026-02-30", "2026-03-01", "InvalidFrom")]
    [InlineData("2026-11-01", null, "InvalidTo")]
    [InlineData("2026-11-01", "   ", "InvalidTo")]
    [InlineData("2026-11-01", "2026-13-01", "InvalidTo")]
    [InlineData("2026-11-01", "not-a-date", "InvalidTo")]
    [InlineData("2026-11-05", "2026-11-01", "InvalidDateRange")]
    [InlineData("2026-11-01", "2026-11-06", "DateInFuture")]
    [InlineData("2026-10-05", "2026-11-05", "DateRangeTooLarge")]
    [InlineData("2026-07-20", "2026-08-15", "CrossMonthNotAllowed")]
    public void Custom_InvalidInput_ReturnsExactReason(string? from, string? to, string expectedReason)
    {
        var context = new ReportWindowContext(new DateOnly(2026, 11, 5));

        var outcome = ReportWindowResolver.ResolveWindow(
            new ReportWindowRequest(Range: "custom", From: from, To: to), context);

        Assert.False(outcome.IsSuccess);
        Assert.Equal("VALIDATION_FAILED", outcome.Error!.ErrorCode);
        Assert.Equal("载荷校验失败", outcome.Error.ErrorMessage);
        Assert.Equal(expectedReason, outcome.Error.Reason);
        Assert.Null(outcome.Value);
    }

    [Theory]
    [InlineData("6d", null, "InvalidRange")]
    [InlineData("week", null, "InvalidRange")]
    [InlineData("", null, null)]
    [InlineData("today", "2026/10/15", "InvalidDate")]
    [InlineData("today", "2026-02-30", "InvalidDate")]
    [InlineData("today", "abc", "InvalidDate")]
    [InlineData("today", "2026-10-22", "DateInFuture")]
    [InlineData("7d", "2026-10-22", "DateInFuture")]
    [InlineData("prev", "2026-10-22", "DateInFuture")]
    [InlineData("3m", "2026-10-22", "DateInFuture")]
    public void InvalidRangeOrDate_ReturnsExactReason(string range, string? date, string? expectedReason)
    {
        var context = Context();

        var outcome = ReportWindowResolver.ResolveWindow(
            new ReportWindowRequest(Range: range, Date: date), context);

        if (expectedReason is null)
        {
            Assert.True(outcome.IsSuccess); // 空 range = today
            Assert.Equal("today", outcome.Value!.Range);
            return;
        }

        Assert.False(outcome.IsSuccess);
        Assert.Equal("VALIDATION_FAILED", outcome.Error!.ErrorCode);
        Assert.Equal(expectedReason, outcome.Error.Reason);
    }

    // ── 指标口径细节（§5.3）────────────────────────────────────────────────

    [Fact]
    public void Metrics_AreAlwaysSevenInFixedOrder()
    {
        var context = Context();
        var slices = Slices((0, new ReportDaySlice(OrderCount: 1, DetailCount: 1)));

        var window = ResolveWindowOk(new ReportWindowRequest(), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.Equal(7, comparison.Metrics.Count);
        Assert.Equal(MetricOrder, comparison.Metrics.Select(m => m.Metric).ToArray());
    }

    [Fact]
    public void BaselineZero_DeltaEqualsCurrent_ButDeltaPercentIsNull()
    {
        // 基准日「有数据」（OrderCount>0）但出品为 0 → 可比较；Baseline=0 → Delta=Current，DeltaPercent=null
        var context = Context(storeStatDates: new[] { Day(-1) });
        var slices = Slices(
            (0, new ReportDaySlice(OrderCount: 1, DetailCount: 1, OutputQty: 5m)),
            (-1, new ReportDaySlice(OrderCount: 1, DetailCount: 1)));

        var window = ResolveWindowOk(new ReportWindowRequest(), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.True(comparison.Comparable);
        Assert.Equal(1, comparison.CompareDivisor); // k = 1
        var output = Metric(comparison, "OutputQty");
        Assert.Equal(5m, output.Current);
        Assert.Equal(0m, output.Baseline);
        Assert.Equal(5m, output.Delta);
        Assert.Null(output.DeltaPercent);

        var remind = Metric(comparison, "RemindQty");
        Assert.Equal(0m, remind.Current);
        Assert.Equal(0m, remind.Baseline);
        Assert.Equal(0m, remind.Delta);
        Assert.Null(remind.DeltaPercent);
    }

    [Fact]
    public void CancelledAmount_MissingSamples_AreNull_AndBlockDelta()
    {
        // 场景 A：当前窗口没有金额样本（CancelledAmountCount == 0）→ Current=null，Delta/DeltaPercent=null
        var context = Context(storeStatDates: new[] { Day(-1) });
        var missingCurrent = Slices(
            (0, new ReportDaySlice(OrderCount: 1, DetailCount: 1)),
            (-1, new ReportDaySlice(OrderCount: 1, DetailCount: 1, CancelledAmount: 30m, CancelledAmountCount: 1)));

        var window = ResolveWindowOk(new ReportWindowRequest(), context);
        var comparisonA = ReportWindowResolver.ResolveComparison(window, context, missingCurrent);
        var amountA = Metric(comparisonA, "CancelledAmount");
        Assert.True(comparisonA.Comparable);
        Assert.Null(amountA.Current);
        Assert.Equal(30m, amountA.Baseline);
        Assert.Null(amountA.Delta);
        Assert.Null(amountA.DeltaPercent);

        // 场景 B：基线没有金额样本 → Baseline=null，Delta/DeltaPercent=null（Current 保留）
        var missingBaseline = Slices(
            (0, new ReportDaySlice(OrderCount: 1, DetailCount: 1, CancelledAmount: 50m, CancelledAmountCount: 2)),
            (-1, new ReportDaySlice(OrderCount: 1, DetailCount: 1)));

        var comparisonB = ReportWindowResolver.ResolveComparison(window, context, missingBaseline);
        var amountB = Metric(comparisonB, "CancelledAmount");
        Assert.Equal(50m, amountB.Current);
        Assert.Null(amountB.Baseline);
        Assert.Null(amountB.Delta);
        Assert.Null(amountB.DeltaPercent);
    }

    [Fact]
    public void AvgProducedSeconds_IsWeightedAcrossBaseline_AndRoundsHalfAwayFromZero()
    {
        // 加权平均（不是日均的日均）：D−1 avg = 600/2 = 300，D−2 avg = 100/1 = 100 → 加权 = 700/3 = 233.33 → 233
        // （若按日平均再平均会得 200）
        var context = Context(storeStatDates: new[] { Day(-2), Day(-1) });
        var slices = Slices(
            (0, new ReportDaySlice(OrderCount: 1, DetailCount: 1, SumElapsedSeconds: 5, ElapsedCount: 2)),
            (-1, new ReportDaySlice(OrderCount: 1, DetailCount: 2, SumElapsedSeconds: 600, ElapsedCount: 2)),
            (-2, new ReportDaySlice(OrderCount: 1, DetailCount: 2, SumElapsedSeconds: 100, ElapsedCount: 1)));

        var window = ResolveWindowOk(new ReportWindowRequest(), context);
        var comparison = ReportWindowResolver.ResolveComparison(window, context, slices);

        Assert.True(comparison.Comparable);
        Assert.Equal(2, comparison.CompareDivisor);
        var avg = Metric(comparison, "AvgProducedSeconds");
        Assert.Equal(3m, avg.Current);                // 5 / 2 = 2.5 → 3（AwayFromZero）
        Assert.Equal(233m, avg.Baseline);             // 700 / 3 = 233.33 → 233（不除天数）
        Assert.Equal(-230m, avg.Delta);
        Assert.Equal(-0.9871m, avg.DeltaPercent);     // -230 / 233

        // 基线无耗时样本 → Baseline=null，Delta/DeltaPercent=null
        var noBaselineContext = Context(storeStatDates: new[] { Day(-1) });
        var noBaselineSamples = Slices(
            (0, new ReportDaySlice(OrderCount: 1, DetailCount: 1, SumElapsedSeconds: 5, ElapsedCount: 2)),
            (-1, new ReportDaySlice(OrderCount: 1, DetailCount: 1, SumElapsedSeconds: 0, ElapsedCount: 0)));
        var noBaselineWindow = ResolveWindowOk(new ReportWindowRequest(), noBaselineContext);
        var comparisonB = ReportWindowResolver.ResolveComparison(
            noBaselineWindow, noBaselineContext, noBaselineSamples);
        var avgB = Metric(comparisonB, "AvgProducedSeconds");
        Assert.Equal(3m, avgB.Current);
        Assert.Null(avgB.Baseline);
        Assert.Null(avgB.Delta);
        Assert.Null(avgB.DeltaPercent);
    }

    // ── 工具 ────────────────────────────────────────────────────────────────

    private static DateOnly Day(int offset) => Today.AddDays(offset);

    private static ReportWindowContext Context(
        IEnumerable<DateOnly>? storeStatDates = null,
        DateOnly? firstBusinessDate = null,
        string? divisorMode = null)
        => new(Today, storeStatDates?.ToList(), firstBusinessDate, divisorMode);

    private static IReadOnlyList<DateOnly> Range(int fromOffset, int toOffset)
        => Enumerable.Range(fromOffset, toOffset - fromOffset + 1).Select(Day).ToList();

    private static Dictionary<DateOnly, ReportDaySlice> Slices(params (int Offset, ReportDaySlice Slice)[] items)
    {
        var slices = new Dictionary<DateOnly, ReportDaySlice>();
        foreach (var (offset, slice) in items)
        {
            slices[Day(offset)] = slice;
        }

        return slices;
    }

    /// <summary>B4 夹具：今日 80 份；前 2 个营业日分别为 10 / 20 份（输出 / 金额 / 耗时样本各不相同）。</summary>
    private static Dictionary<DateOnly, ReportDaySlice> NewStoreDay3Slices() => Slices(
        (0, new ReportDaySlice(
            OrderCount: 30, DetailCount: 60, OutputQty: 80m, CancelledQty: 2m, RemindQty: 1m,
            TimeoutQty: 3m, VoidQty: 1m, CancelledAmount: 50m, CancelledAmountCount: 2,
            SumElapsedSeconds: 3000, ElapsedCount: 4)),
        (-1, new ReportDaySlice(
            OrderCount: 5, DetailCount: 5, OutputQty: 10m, CancelledQty: 1m, TimeoutQty: 1m,
            CancelledAmount: 10m, CancelledAmountCount: 1, SumElapsedSeconds: 900, ElapsedCount: 2)),
        (-2, new ReportDaySlice(
            OrderCount: 5, DetailCount: 5, OutputQty: 20m, CancelledQty: 1m,
            SumElapsedSeconds: 1200, ElapsedCount: 2)));

    private static ReportWindow ResolveWindowOk(ReportWindowRequest request, ReportWindowContext context)
    {
        var outcome = ReportWindowResolver.ResolveWindow(request, context);
        Assert.True(outcome.IsSuccess, $"expected success, got {outcome.Error?.ErrorCode}/{outcome.Error?.Reason}");
        return outcome.Value!;
    }

    private static ReportMetricDelta Metric(ReportComparison comparison, string metric)
    {
        var matches = comparison.Metrics.Where(m => m.Metric == metric).ToList();
        Assert.Single(matches);
        return matches[0];
    }
}
