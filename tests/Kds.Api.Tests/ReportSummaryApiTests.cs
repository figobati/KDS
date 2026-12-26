namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Reporting;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 报表-卡6：聚合报表端点 <c>GET /api/Admin/Reports/Summary</c> 契约测试
/// （设计 <c>docs/Design/reporting.md</c> §6 + §5.4 + §6.3；边界 B1、B2–B12、B13–B21、B24、B29–B34、B56–B60、B6–B8）。
/// </summary>
/// <remarks>
/// <para>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），用**固定时钟** <see cref="Now"/>（2026-12-15 12:03:20 +本地偏移 → 当前营业日 2026-12-15）：
/// 演示订单种子按真实时钟落在别的营业日，与测试窗口互不干扰。L3 行用 EF 直插隔离库；
/// 明细类用例造 <c>OrderHeader</c> / <c>OrderDetail</c> / <c>OrderDetailStageLog</c> 走 T2 读时补齐或今日实时路径。
/// </para>
/// <para>
/// 覆盖：今日实时 == 聚合结果（B1）、参数校验全套 Reason、四榜分母与 Share（B9/B20/B21）、部分退菜不折算（B10）、
/// 金额缺失 vs 真 0（B11/B12）、三阶段/部分划单/超时/催单/报损/赠菜（B13–B19）、T2 读时补齐（B24）、
/// 窗口合并与直方图分位数（B29/B30）、餐段基准同源（B31）、Unspecified（B32）、餐别筛选下榜单与时段（B33）、
/// 小时桶本地小时（B34）、今日滚动行与 overview 一致（B56）、越级完成（B57）、prev/3m/新店首日（B58–B60）、
/// 闭店日跳过（B8）、单日 vs 区间公式（B6）、基准不足（B7）、鉴权 401/403/200。
/// </para>
/// </remarks>
public sealed class ReportSummaryApiTests
{
    private const string SummaryPath = "/api/Admin/Reports/Summary";
    private const string Password = "Passw0rd!2026";
    private const string KungPao = "d_kungpao";
    private const string WaterFish = "d_waterfish";
    private const string Rice = "d_rice";
    private const string HotLineCode = "ST-HTC01";

    /// <summary>固定时钟：本地 2026-12-15 12:03:20.789（营业日开始 06:00 → 当前营业日 2026-12-15）。</summary>
    private static readonly DateTimeOffset Now = LocalTime(2026, 12, 15, 12, 3, 20, 789);

    private static readonly DateOnly Today = new(2026, 12, 15);
    private static readonly DateOnly Yesterday = new(2026, 12, 14);

    // ── B1 ★ 今日实时 vs T+1 一致 ───────────────────────────────────────────────

    [Fact]
    public async Task B1_Today_live_matches_builder_and_l3_after_aggregation()
    {
        await using var host = await StartHostAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(Today, 11, 30);
        var orderId = await SeedOrderAsync(host, Today, "R-B1-001", created, tableId);

        // 3 行：已出品 2 份 / 部分退 1 份（整行已出品）/ 超时 1 份
        await SeedDetailAsync(host, orderId, tableId, Today, 1, dishId, "宫保鸡丁", 2m, created,
            produced: true, producedSeconds: 300, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch, amount: 76m);
        await SeedDetailAsync(host, orderId, tableId, Today, 2, dishId, "宫保鸡丁", 1m, created,
            cancelledQty: 1m, amount: 38m, produced: true, producedSeconds: 200, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);
        await SeedDetailAsync(host, orderId, tableId, Today, 3, dishId, "宫保鸡丁", 1m, created,
            produced: true, producedSeconds: 600, isTimeout: true, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        // 今日实时算：不写库（请求前后 DailyStoreStat 均无今日行）
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.DailyStoreStats.CountAsync());
        }

        var dto = await GetSummaryAsync(host, "?range=today");

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.DailyStoreStats.CountAsync());
        }

        Assert.Equal("OK", dto.ErrorCode);
        Assert.Equal("today", dto.Range);
        Assert.Equal("SingleDay", dto.Mode);
        Assert.Equal(Today, dto.FromDate);
        Assert.Equal(Today, dto.ToDate);
        Assert.Equal(Today, dto.Today);
        Assert.True(dto.HasData);
        Assert.Equal(ReportCalcVersion.Current, dto.CalcVersion);
        Assert.Equal(TruncateToSeconds(Now), dto.DataUpdatedAt);

        // 聚合今日（T+1 / T0 同一 Builder）→ 与 Summary 逐字段相等
        var built = await AggregateAsync(host, Today);
        var stat = built.StoreStat;
        Assert.Equal(stat.OrderCount, dto.Kpis.OrderCount);
        Assert.Equal(stat.DetailCount, dto.Kpis.DetailCount);
        Assert.Equal(stat.TotalQty, dto.Kpis.TotalQty);
        Assert.Equal(stat.OutputQty, dto.Kpis.OutputQty);
        Assert.Equal(stat.CancelledQty, dto.Kpis.CancelledQty);
        Assert.Equal(stat.CancelledCount, dto.Kpis.CancelledCount);
        Assert.Equal(stat.CancelledAmount, dto.Kpis.CancelledAmount);
        Assert.Equal(stat.RemindQty, dto.Kpis.RemindQty);
        Assert.Equal(stat.RemindCount, dto.Kpis.RemindCount);
        Assert.Equal(stat.TimeoutQty, dto.Kpis.TimeoutQty);
        Assert.Equal(stat.TimeoutCount, dto.Kpis.TimeoutCount);
        Assert.Equal(stat.VoidQty, dto.Kpis.VoidQty);
        Assert.Equal(stat.VoidCount, dto.Kpis.VoidCount);
        Assert.Equal(stat.GiftQty, dto.Kpis.GiftQty);
        Assert.Equal(stat.GiftCount, dto.Kpis.GiftCount);
        Assert.Equal(stat.GuestCount, dto.Kpis.GuestCount);
        Assert.Equal(stat.TableCount, dto.Kpis.TableCount);
        Assert.Equal(stat.AvgElapsedSeconds, dto.Kpis.AvgProducedSeconds);
        Assert.Equal(stat.P50ElapsedSeconds, dto.Kpis.P50ElapsedSeconds);
        Assert.Equal(stat.P90ElapsedSeconds, dto.Kpis.P90ElapsedSeconds);
        Assert.Equal(stat.MaxElapsedSeconds, dto.Kpis.MaxElapsedSeconds);
        Assert.Equal(stat.TimeoutRate, dto.Kpis.TimeoutRate);
        Assert.Equal(stat.SkipDoneCount, dto.Kpis.SkipDoneCount);
        Assert.Equal(stat.DoneCount, dto.Kpis.DoneCount);

        // 具体数值：OrderCount=1 / DetailCount=3 / TotalQty=4 / OutputQty=3 / CancelledQty=1 / CancelledAmount=38
        Assert.Equal(1, dto.Kpis.OrderCount);
        Assert.Equal(3, dto.Kpis.DetailCount);
        Assert.Equal(4m, dto.Kpis.TotalQty);
        Assert.Equal(3m, dto.Kpis.OutputQty);
        Assert.Equal(1m, dto.Kpis.CancelledQty);
        Assert.Equal(38m, dto.Kpis.CancelledAmount);
        Assert.Equal(1m, dto.Kpis.TimeoutQty);
        Assert.Equal(367, dto.Kpis.AvgProducedSeconds);            // (300+200+600)/3 = 366.67 → 367
        Assert.Equal(300, dto.Kpis.P50ElapsedSeconds);             // ceil(0.5*3)=2 → [200,300,600]
        Assert.Equal(600, dto.Kpis.P90ElapsedSeconds);             // ceil(0.9*3)=3
        Assert.Equal(600, dto.Kpis.MaxElapsedSeconds);
        Assert.Equal(0.3333m, dto.Kpis.TimeoutRate);               // 1 / 3
        Assert.Equal(3, dto.Kpis.DoneCount);
    }

    // ── B2 当日无数据 ───────────────────────────────────────────────────────────

    [Fact]
    public async Task B2_Today_without_data_returns_zero_payload_and_no_baseline()
    {
        await using var host = await StartHostAsync();

        var dto = await GetSummaryAsync(host, "?range=today");

        Assert.Equal("OK", dto.ErrorCode);
        Assert.Equal("SingleDay", dto.Mode);
        Assert.False(dto.HasData);
        Assert.Null(dto.PrevBusinessDate);
        Assert.Equal(Today, dto.Today);
        AssertKpisZero(dto.Kpis);

        // 损耗：无数据 → 全 0 / 金额 null / AmountMissing=false
        Assert.Equal(0m, dto.Loss.TotalQty);
        Assert.Equal(0, dto.Loss.TotalCount);
        Assert.Null(dto.Loss.TotalAmount);
        Assert.False(dto.Loss.AmountMissing);

        // 四榜空、时段 24 条零、餐段空
        Assert.Equal(0m, dto.Rankings.Cancelled.Total);
        Assert.Empty(dto.Rankings.Cancelled.Items);
        Assert.Empty(dto.Rankings.Remind.Items);
        Assert.Empty(dto.Rankings.Timeout.Items);
        Assert.Empty(dto.Rankings.Hot.Items);
        Assert.Equal(24, dto.HourDistribution.Count);
        Assert.Equal(Enumerable.Range(0, 24).ToArray(), dto.HourDistribution.Select(point => point.Hour).ToArray());
        Assert.All(dto.HourDistribution, point =>
        {
            Assert.Equal(0, point.OrderCount);
            Assert.Equal(0, point.DetailCount);
            Assert.Equal(0m, point.OutputQty);
        });
        Assert.Empty(dto.MealPeriodComparison);

        // 对比：非新店、无基线 → NoBaseline；Metrics 恒 7 项
        Assert.Equal(7, dto.Comparison.Metrics.Count);
        Assert.Equal(
            ["OutputQty", "CancelledQty", "RemindQty", "TimeoutQty", "VoidQty", "CancelledAmount", "AvgProducedSeconds"],
            dto.Comparison.Metrics.Select(metric => metric.Metric).ToArray());
        Assert.False(dto.Comparison.Comparable);
        Assert.Equal("NoBaseline", dto.Comparison.NotComparableReason);
        Assert.All(dto.Comparison.Metrics, metric =>
        {
            Assert.Null(metric.Baseline);
            Assert.Null(metric.Delta);
            Assert.Null(metric.DeltaPercent);
        });
    }

    // ── B3 新店 < 3 天 ──────────────────────────────────────────────────────────

    [Fact]
    public async Task B3_New_store_first_day_is_not_comparable()
    {
        await using var host = await StartHostAsync();
        await UpdateStoreConfigAsync(host, config => config.FirstBusinessDate = Today);
        await SeedSingleProducedDetailAsync(host, Today, qty: 2m);

        var dto = await GetSummaryAsync(host, "?range=today");

        Assert.True(dto.HasData);
        Assert.False(dto.Comparison.Comparable);
        Assert.Equal("NewStore", dto.Comparison.NotComparableReason);
        Assert.Null(dto.Comparison.BaselineFrom);
        Assert.Null(dto.Comparison.BaselineTo);
        Assert.All(dto.Comparison.Metrics, metric =>
        {
            Assert.Null(metric.Baseline);
            Assert.Null(metric.Delta);
            Assert.Null(metric.DeltaPercent);
        });

        // 不可比时 Current 仍给出
        var output = Metric(dto, "OutputQty");
        Assert.Equal(2m, output.Current);
    }

    // ── B4 新店第 3 天起可比（EffectiveDays vs FixedSeven）──────────────────────

    [Fact]
    public async Task B4_Third_day_is_comparable_with_effective_days_and_fixed_seven()
    {
        await using var host = await StartHostAsync();
        await UpdateStoreConfigAsync(host, config => config.FirstBusinessDate = Today.AddDays(-2));
        await SeedStoreStatAsync(host, Today.AddDays(-2), row =>
        {
            row.OrderCount = 1;
            row.DetailCount = 1;
            row.OutputQty = 10m;
            row.TotalQty = 10m;
        });
        await SeedStoreStatAsync(host, Yesterday, row =>
        {
            row.OrderCount = 1;
            row.DetailCount = 1;
            row.OutputQty = 10m;
            row.TotalQty = 10m;
        });
        await SeedSingleProducedDetailAsync(host, Today, qty: 20m);

        var effective = await GetSummaryAsync(host, "?range=today");
        Assert.True(effective.Comparison.Comparable);
        Assert.Null(effective.Comparison.NotComparableReason);
        Assert.Equal("EffectiveDays", effective.Comparison.DivisorMode);
        Assert.Equal(2, effective.Comparison.CompareDivisor);
        Assert.Equal(Today.AddDays(-2), effective.Comparison.BaselineFrom);
        Assert.Equal(Yesterday, effective.Comparison.BaselineTo);
        var output = Metric(effective, "OutputQty");
        Assert.Equal(20m, output.Current);
        Assert.Equal(10m, output.Baseline);           // (10+10)/2
        Assert.Equal(10m, output.Delta);
        Assert.Equal(1.0m, output.DeltaPercent);

        await UpdateStoreConfigAsync(host, config => config.CompareDivisorMode = "FixedSeven");
        InvalidateSnapshot(host);   // §8.1：配置变更最迟 5 分钟后生效；本用例只测对比口径，立即失效快照
        var fixedSeven = await GetSummaryAsync(host, "?range=today");
        Assert.Equal("FixedSeven", fixedSeven.Comparison.DivisorMode);
        Assert.Equal(7, fixedSeven.Comparison.CompareDivisor);
        var fixedOutput = Metric(fixedSeven, "OutputQty");
        Assert.Equal(2.8571m, fixedOutput.Baseline);  // Round4(20/7)
        Assert.Equal(17.1429m, fixedOutput.Delta);
        Assert.Equal(6.0001m, fixedOutput.DeltaPercent);   // Round4(17.1429 / 2.8571)
    }

    // ── B5 ★ EffectiveDays vs FixedSeven（前 7 日中仅 3 天有数据）───────────────

    [Fact]
    public async Task B5_Effective_days_vs_fixed_seven_with_sparse_baseline()
    {
        await using var host = await StartHostAsync();
        foreach (var date in new[] { new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 11), new DateOnly(2026, 12, 13) })
        {
            await SeedStoreStatAsync(host, date, row =>
            {
                row.OrderCount = 1;
                row.DetailCount = 1;
                row.TotalQty = 10m;
                row.OutputQty = 10m;
            });
        }

        await SeedSingleProducedDetailAsync(host, Today, qty: 30m);

        var effective = await GetSummaryAsync(host, "?range=today");
        Assert.Equal(3, effective.Comparison.CompareDivisor);
        var output = Metric(effective, "OutputQty");
        Assert.Equal(10m, output.Baseline);            // 30/3
        Assert.Equal(20m, output.Delta);
        Assert.Equal(2.0m, output.DeltaPercent);

        await UpdateStoreConfigAsync(host, config => config.CompareDivisorMode = "FixedSeven");
        InvalidateSnapshot(host);   // §8.1：配置变更最迟 5 分钟后生效；本用例只测对比口径，立即失效快照
        var fixedSeven = await GetSummaryAsync(host, "?range=today");
        Assert.Equal(7, fixedSeven.Comparison.CompareDivisor);
        var fixedOutput = Metric(fixedSeven, "OutputQty");
        Assert.Equal(4.2857m, fixedOutput.Baseline);   // Round4(30/7)
        Assert.Equal(25.7143m, fixedOutput.Delta);
        Assert.Equal(6.0m, fixedOutput.DeltaPercent);
    }

    // ── B6 ★ 单日 vs 区间公式不混 ───────────────────────────────────────────────

    [Fact]
    public async Task B6_Single_day_divides_baseline_while_range_compares_to_sum()
    {
        await using var host = await StartHostAsync();
        for (var day = 1; day <= 14; day++)
        {
            await SeedStoreStatAsync(host, new DateOnly(2026, 12, day), row =>
            {
                row.OrderCount = 1;
                row.DetailCount = 1;
                row.TotalQty = 1m;
                row.OutputQty = 1m;
            });
        }

        await SeedSingleProducedDetailAsync(host, Today, qty: 7m);

        // 单日：比前 7 个营业日日均（分母 7）
        var single = await GetSummaryAsync(host, "?range=today");
        Assert.Equal("SingleDay", single.Mode);
        Assert.Equal("SingleDay", single.Comparison.Mode);
        Assert.Equal(7, single.Comparison.CompareDivisor);
        var singleOutput = Metric(single, "OutputQty");
        Assert.Equal(7m, singleOutput.Current);
        Assert.Equal(1m, singleOutput.Baseline);       // (7×1)/7
        Assert.Equal(6m, singleOutput.Delta);

        // 区间：比上一等长营业日区间合计（不除）
        var range = await GetSummaryAsync(host, "?range=7d");
        Assert.Equal("Range", range.Mode);
        Assert.Equal("Range", range.Comparison.Mode);
        Assert.Equal(1, range.Comparison.CompareDivisor);
        Assert.Equal(new DateOnly(2026, 12, 9), range.FromDate);
        Assert.Equal(Today, range.ToDate);
        Assert.Equal(new DateOnly(2026, 12, 2), range.Comparison.BaselineFrom);
        Assert.Equal(new DateOnly(2026, 12, 8), range.Comparison.BaselineTo);
        var rangeOutput = Metric(range, "OutputQty");
        Assert.Equal(13m, rangeOutput.Current);        // 6 天 L3 + 今日 7
        Assert.Equal(7m, rangeOutput.Baseline);
        Assert.Equal(6m, rangeOutput.Delta);
        Assert.Equal(0.8571m, rangeOutput.DeltaPercent);   // 6/7
    }

    // ── B7 区间基准不足 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task B7_Range_without_enough_baseline_days_is_not_comparable()
    {
        await using var host = await StartHostAsync();
        await UpdateStoreConfigAsync(host, config => config.FirstBusinessDate = Today.AddDays(-3));
        foreach (var date in new[] { new DateOnly(2026, 12, 12), new DateOnly(2026, 12, 13), Yesterday })
        {
            await SeedStoreStatAsync(host, date, row =>
            {
                row.OrderCount = 1;
                row.DetailCount = 1;
                row.OutputQty = 1m;
            });
        }

        await SeedSingleProducedDetailAsync(host, Today, qty: 5m);

        var dto = await GetSummaryAsync(host, "?range=7d");

        Assert.Equal(new DateOnly(2026, 12, 12), dto.FromDate);
        Assert.Equal("Range", dto.Mode);
        Assert.False(dto.Comparison.Comparable);
        Assert.Equal("NoBaseline", dto.Comparison.NotComparableReason);
        Assert.Equal(1, dto.Comparison.CompareDivisor);
        Assert.Null(dto.Comparison.BaselineFrom);
        Assert.All(dto.Comparison.Metrics, metric => Assert.Null(metric.Baseline));
    }

    // ── B8 闭店日不计入序列 ─────────────────────────────────────────────────────

    [Fact]
    public async Task B8_Closed_day_is_skipped_by_business_day_sequence()
    {
        await using var host = await StartHostAsync();
        // 序列：D−9(11-21), D−8(11-22), D−7(11-23) 无行, D−6..D−1(11-24..11-29) 有行；锚点 D=11-30
        var dates = new[]
        {
            new DateOnly(2026, 11, 21), new DateOnly(2026, 11, 22),
            new DateOnly(2026, 11, 24), new DateOnly(2026, 11, 25), new DateOnly(2026, 11, 26),
            new DateOnly(2026, 11, 27), new DateOnly(2026, 11, 28), new DateOnly(2026, 11, 29),
        };
        foreach (var date in dates)
        {
            await SeedStoreStatAsync(host, date, row =>
            {
                row.OrderCount = 1;
                row.DetailCount = 1;
                row.TotalQty = 1m;
                row.OutputQty = 1m;
            });
        }

        var dto = await GetSummaryAsync(host, "?range=7d&date=2026-11-30");

        // 窗口 = [11-24..11-30]（7 个营业日；11-23 闭店不计）→ FromDate = D−6
        Assert.Equal(new DateOnly(2026, 11, 24), dto.FromDate);
        Assert.Equal(new DateOnly(2026, 11, 30), dto.ToDate);
        Assert.Equal("Range", dto.Mode);
        Assert.Equal(new DateOnly(2026, 11, 22), dto.PrevBusinessDate);
        Assert.True(dto.HasData);
        Assert.Equal(6m, dto.Kpis.OutputQty);          // 6 个有行日各 1；11-30 无明细 → 零切片
        Assert.Equal(6, dto.Kpis.DetailCount);
    }

    // ── B9 ★ 占比分母 = 全店非 TOP10 之和 ───────────────────────────────────────

    [Fact]
    public async Task B9_Ranking_share_denominator_is_store_total_not_top10_sum()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 10);
        await SeedStoreStatAsync(host, date, row =>
        {
            row.OrderCount = 1;
            row.DetailCount = 12;
            row.TotalQty = 12m;
            row.OutputQty = 12m;
            row.CancelledCount = 12;
            row.CancelledQty = 12m;
            row.CancelledAmount = 120m;
            row.CancelledAmountCount = 12;
            row.DoneCount = 12;
        });

        for (var index = 1; index <= 12; index++)
        {
            var dishKey = $"00000000-0000-0000-0000-{index:D12}";
            var name = $"菜品{index:D2}";
            await SeedDimStatAsync(host, date, "Item", dishKey, row =>
            {
                row.DimNameSnapshot = name;
                row.OrderCount = 1;
                row.DetailCount = 1;
                row.TotalQty = 1m;
                row.OutputQty = 1m;
                row.CancelledCount = 1;
                row.CancelledQty = 1m;
                row.CancelledAmount = 10m;
                row.CancelledAmountCount = 1;
                row.DoneCount = 1;
            });
        }

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-10");

        Assert.True(dto.HasData);
        var cancelled = dto.Rankings.Cancelled;
        Assert.Equal(12m, cancelled.Total);
        Assert.Equal(10, cancelled.Items.Count);
        Assert.Equal(Enumerable.Range(1, 10).ToArray(), cancelled.Items.Select(item => item.Rank).ToArray());
        Assert.All(cancelled.Items, item => Assert.Equal(0.0833m, item.Share));   // 1/12，不是 1/10
        Assert.True(cancelled.Items.Sum(item => item.Share!.Value) < 1m);           // ΣShare = 10/12
        Assert.Equal("00000000-0000-0000-0000-000000000001", cancelled.Items[0].DishItemId);
        Assert.Equal("菜品01", cancelled.Items[0].DishName);
        Assert.Equal("00000000-0000-0000-0000-000000000010", cancelled.Items[9].DishItemId);

        // 其余三榜无数据
        Assert.Equal(0m, dto.Rankings.Remind.Total);
        Assert.Empty(dto.Rankings.Remind.Items);
        Assert.Equal(0m, dto.Rankings.Timeout.Total);
        Assert.Empty(dto.Rankings.Timeout.Items);
    }

    // ── B10 ★ 部分退菜金额不折算（C12）─────────────────────────────────────────

    [Fact]
    public async Task B10_Partial_cancel_uses_whole_line_amount_without_proration()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 11);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B10-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 3m, created,
            cancelledQty: 1m, amount: 90m, produced: true, producedSeconds: 100, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-11");

        Assert.True(dto.HasData);
        Assert.Equal(1m, dto.Kpis.CancelledQty);
        Assert.Equal(90m, dto.Kpis.CancelledAmount);     // 整行 Amount，不按 1/3 折算
        Assert.Equal(1, dto.Kpis.CancelledCount);
        Assert.Equal(2m, dto.Kpis.OutputQty);            // Qty 3 − CancelledQty 1
    }

    // ── B11 ★ 金额缺失 → null 而非 0 ────────────────────────────────────────────

    [Fact]
    public async Task B11_Missing_amount_is_null_not_zero()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 12);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B11-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 1m, created,
            cancelledQty: 1m, amount: null, produced: true, producedSeconds: 60, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-12");

        Assert.Equal(1m, dto.Kpis.CancelledQty);
        Assert.Null(dto.Kpis.CancelledAmount);
        Assert.Null(dto.Loss.CancelledAmount);
        Assert.True(dto.Loss.AmountMissing);
        Assert.Null(dto.Loss.TotalAmount);
        Assert.Equal(1m, dto.Loss.TotalQty);
        Assert.Equal(1, dto.Loss.TotalCount);
    }

    // ── B12 金额为真 0 ──────────────────────────────────────────────────────────

    [Fact]
    public async Task B12_Real_zero_amount_is_not_treated_as_missing()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 13);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B12-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 1m, created,
            cancelledQty: 1m, amount: 0m, produced: true, producedSeconds: 60, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-13");

        Assert.NotNull(dto.Kpis.CancelledAmount);
        Assert.Equal(0m, dto.Kpis.CancelledAmount!.Value);
        Assert.NotNull(dto.Loss.CancelledAmount);
        Assert.Equal(0m, dto.Loss.CancelledAmount!.Value);
        Assert.False(dto.Loss.AmountMissing);
        Assert.NotNull(dto.Loss.TotalAmount);
        Assert.Equal(0m, dto.Loss.TotalAmount!.Value);
    }

    // ── B13 ★ 三阶段菜不重复计出品 ──────────────────────────────────────────────

    [Fact]
    public async Task B13_Three_stage_dish_output_counts_once()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 14);
        var dishId = await DishIdAsync(host, KungPao);
        var stationId = await StationIdAsync(host, HotLineCode);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B13-001", created, tableId);
        var detailId = await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 1m, created,
            produced: true, producedSeconds: 120, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);
        await SeedStageLogAsync(host, detailId, orderId, date, Stage.Prep, stationId, created);
        await SeedStageLogAsync(host, detailId, orderId, date, Stage.Cook, stationId, created.AddSeconds(30));
        await SeedStageLogAsync(host, detailId, orderId, date, Stage.Expo, stationId, created.AddSeconds(60));

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-14");

        Assert.Equal(1m, dto.Kpis.OutputQty);           // 三阶段各划一次仍只算 1 份
        Assert.Equal(1m, dto.Kpis.TotalQty);
        Assert.Equal(1, dto.Kpis.DoneCount);
    }

    // ── B14 部分划单不产出 ──────────────────────────────────────────────────────

    [Fact]
    public async Task B14_Partial_bump_without_full_portion_produces_nothing()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 15);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B14-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 3m, created,
            produced: false, producedSeconds: null, workflowStage: WorkflowStage.Cook, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-15");

        Assert.True(dto.HasData);
        Assert.Equal(0m, dto.Kpis.OutputQty);
        Assert.Equal(3m, dto.Kpis.TotalQty);
        Assert.Equal(0, dto.Kpis.DoneCount);
        Assert.Null(dto.Kpis.AvgProducedSeconds);
    }

    // ── B15 部分退菜后出品 ──────────────────────────────────────────────────────

    [Fact]
    public async Task B15_Partial_cancel_then_full_bump_outputs_net_qty()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 16);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B15-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 3m, created,
            cancelledQty: 1m, produced: true, producedSeconds: 200, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-16");

        Assert.Equal(2m, dto.Kpis.OutputQty);
        Assert.Equal(1m, dto.Kpis.CancelledQty);
        Assert.Equal(1, dto.Kpis.DoneCount);
    }

    // ── B16 ★ 超时按份数 ────────────────────────────────────────────────────────

    [Fact]
    public async Task B16_Timeout_counts_portions_and_rate()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 17);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B16-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 2m, created,
            produced: true, producedSeconds: 1200, isTimeout: true, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);
        await SeedDetailAsync(host, orderId, tableId, date, 2, dishId, "宫保鸡丁", 2m, created,
            produced: true, producedSeconds: 360, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-17");

        Assert.Equal(4m, dto.Kpis.OutputQty);
        Assert.Equal(2m, dto.Kpis.TimeoutQty);           // 按份数（2 份），不是条数
        Assert.Equal(1, dto.Kpis.TimeoutCount);
        Assert.Equal(0.5m, dto.Kpis.TimeoutRate);        // 2/4
        Assert.Equal(780, dto.Kpis.AvgProducedSeconds);  // (1200+360)/2
    }

    // ── B17 催单份数 vs 次数 ────────────────────────────────────────────────────

    [Fact]
    public async Task B17_Remind_qty_counts_portions_once_while_count_sums_times()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 18);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B17-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 3m, created,
            remindCount: 4, produced: true, producedSeconds: 100, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-18");

        Assert.Equal(3m, dto.Kpis.RemindQty);            // 每行只计一次（Qty）
        Assert.Equal(4, dto.Kpis.RemindCount);           // 次数累计
    }

    // ── B18 报损与退菜分开 ──────────────────────────────────────────────────────

    [Fact]
    public async Task B18_Void_and_cancel_are_kept_separate()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 19);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B18-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 1m, created,
            voidQty: 1m, amount: 30m, produced: true, producedSeconds: 100, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);
        await SeedDetailAsync(host, orderId, tableId, date, 2, dishId, "宫保鸡丁", 1m, created,
            cancelledQty: 1m, amount: 20m, produced: true, producedSeconds: 100, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-19");

        Assert.Equal(1m, dto.Kpis.VoidQty);
        Assert.Equal(1, dto.Kpis.VoidCount);
        Assert.Equal(30m, dto.Kpis.VoidAmount);
        Assert.Equal(1m, dto.Kpis.CancelledQty);
        Assert.Equal(1, dto.Kpis.CancelledCount);
        Assert.Equal(20m, dto.Kpis.CancelledAmount);
        Assert.Equal(2m, dto.Loss.TotalQty);
        Assert.Equal(2, dto.Loss.TotalCount);
        Assert.Equal(50m, dto.Loss.TotalAmount);
        Assert.False(dto.Loss.AmountMissing);
    }

    // ── B19 赠菜 ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B19_Gift_count_is_lines_not_portions()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 20);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B19-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 2m, created,
            produced: true, producedSeconds: 60, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch,
            giftQty: 2m, isGift: true);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-20");

        Assert.Equal(1, dto.Kpis.GiftCount);             // 行数
        Assert.Equal(2m, dto.Kpis.GiftQty);              // 份数
        Assert.Equal(2m, dto.Kpis.TotalQty);             // 含赠菜
        Assert.Equal(2m, dto.Kpis.OutputQty);            // 已出品时含赠菜
    }

    // ── B20 ★ 排行榜不足 10 条 ──────────────────────────────────────────────────

    [Fact]
    public async Task B20_Ranking_returns_fewer_than_ten_without_padding()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 21);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B20-001", created, tableId);
        var dishes = new[]
        {
            (await DishIdAsync(host, KungPao), "宫保鸡丁"),
            (await DishIdAsync(host, WaterFish), "水煮鱼"),
            (await DishIdAsync(host, Rice), "米饭"),
        };
        for (var index = 0; index < dishes.Length; index++)
        {
            await SeedDetailAsync(host, orderId, tableId, date, index + 1, dishes[index].Item1, dishes[index].Item2, 1m, created,
                cancelledQty: 1m, amount: 10m, produced: true, producedSeconds: 100, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);
        }

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-21");

        var cancelled = dto.Rankings.Cancelled;
        Assert.Equal(3m, cancelled.Total);
        Assert.Equal(3, cancelled.Items.Count);
        Assert.Equal([1, 2, 3], cancelled.Items.Select(item => item.Rank).ToArray());
        Assert.All(cancelled.Items, item =>
        {
            Assert.False(string.IsNullOrWhiteSpace(item.DishItemId));
            Assert.False(string.IsNullOrWhiteSpace(item.DishName));
            Assert.Equal(1m, item.Qty);
            Assert.Equal(0.3333m, item.Share);           // 1/3
        });
    }

    // ── B21 排行榜无数据 ────────────────────────────────────────────────────────

    [Fact]
    public async Task B21_Ranking_with_zero_cancelled_is_empty_with_zero_total()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 22);
        await SeedSingleProducedDetailAsync(host, date, qty: 1m, posOrderNo: "R-B21-001");

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-22");

        Assert.Equal(0m, dto.Rankings.Cancelled.Total);
        Assert.Empty(dto.Rankings.Cancelled.Items);
        Assert.Equal(0m, dto.Rankings.Remind.Total);
        Assert.Empty(dto.Rankings.Remind.Items);
        Assert.Equal(1m, dto.Rankings.Hot.Total);
        Assert.Single(dto.Rankings.Hot.Items);
    }

    // ── B24 ★ T2 读时补齐 ───────────────────────────────────────────────────────

    [Fact]
    public async Task B24_Summary_backfills_missing_l3_row_on_read_and_does_not_recompute_again()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 23);
        await SeedSingleProducedDetailAsync(host, date, qty: 1m, posOrderNo: "R-B24-001");

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.DailyStoreStats.CountAsync());
            Assert.Equal(0, await db.DailyDimStats.CountAsync());
        }

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-23");

        Assert.True(dto.HasData);
        Assert.Equal(date, dto.FromDate);
        Assert.Equal(1m, dto.Kpis.OutputQty);

        DateTimeOffset createdAt;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == date);
            Assert.Equal(1, await db.DailyStoreStats.CountAsync());
            Assert.True(await db.DailyDimStats.CountAsync(row => row.StatDate == date) > 0);
            Assert.Equal(ReportCalcVersion.Current, store.CalcVersion);
            createdAt = store.CreatedAt;
        }

        // 再查：L3 已在 → 不再重算（CreatedAt 不变、无重复行）
        var again = await GetSummaryAsync(host, "?range=today&date=2026-11-23");
        Assert.Equal(dto.Kpis.OutputQty, again.Kpis.OutputQty);
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.DailyStoreStats.CountAsync());
            var store = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == date);
            Assert.Equal(createdAt, store.CreatedAt);
        }
    }

    [Fact]
    public async Task B24b_Range_prev_backfills_previous_business_day_when_missing()
    {
        await using var host = await StartHostAsync();
        await SeedSingleProducedDetailAsync(host, Yesterday, qty: 2m, posOrderNo: "R-B24B-001");

        var dto = await GetSummaryAsync(host, "?range=prev");

        Assert.Equal(Yesterday, dto.FromDate);
        Assert.Equal(Yesterday, dto.ToDate);
        Assert.True(dto.HasData);
        Assert.Equal(2m, dto.Kpis.OutputQty);
        await using var db = host.CreateDbContext();
        Assert.Equal(1, await db.DailyStoreStats.CountAsync(row => row.StatDate == Yesterday));
    }

    // ── B29 ★ 跨日窗口合并 + B30 区间直方图分位数 ──────────────────────────────

    [Fact]
    public async Task B29_Window_merge_sums_slices_and_recomputes_percentiles_from_histogram()
    {
        await using var host = await StartHostAsync();
        var day1 = new DateOnly(2026, 12, 3);
        var day2 = new DateOnly(2026, 12, 4);

        await SeedStoreStatAsync(host, day1, row =>
        {
            row.OrderCount = 10;
            row.DetailCount = 20;
            row.TotalQty = 50m;
            row.OutputQty = 40m;
            row.CancelledCount = 1;
            row.CancelledQty = 2m;
            row.CancelledAmount = 100m;
            row.CancelledAmountCount = 1;
            row.RemindCount = 4;
            row.RemindQty = 3m;
            row.TimeoutCount = 1;
            row.TimeoutQty = 1m;
            row.VoidCount = 1;
            row.VoidQty = 1m;
            row.VoidAmount = 50m;
            row.VoidAmountCount = 1;
            row.GiftCount = 1;
            row.GiftQty = 2m;
            row.GuestCount = 30;
            row.TableCount = 8;
            row.SumElapsedSeconds = 4000;
            row.ElapsedCount = 4;
            row.AvgElapsedSeconds = 1000;
            row.P50ElapsedSeconds = 900;
            row.P90ElapsedSeconds = 1500;
            row.MaxElapsedSeconds = 1600;
            row.ElapsedBuckets = "[0,1,1,0,0,1,1,0,0,0,0,0]";
            row.DoneCount = 35;
        });
        await SeedStoreStatAsync(host, day2, row =>
        {
            row.OrderCount = 5;
            row.DetailCount = 10;
            row.TotalQty = 20m;
            row.OutputQty = 15m;
            row.GuestCount = 10;
            row.TableCount = 4;
            row.SumElapsedSeconds = 2000;
            row.ElapsedCount = 1;
            row.AvgElapsedSeconds = 2000;
            row.P50ElapsedSeconds = 1800;
            row.P90ElapsedSeconds = 2000;
            row.MaxElapsedSeconds = 2000;
            row.ElapsedBuckets = "[0,0,0,0,0,0,0,1,0,0,0,0]";
            row.DoneCount = 14;
        });

        // 餐别维度（B30 第二段：Range + mealPeriod → P50/P90 null）
        await SeedDimStatAsync(host, day1, "MealPeriod", "Lunch", row =>
        {
            row.OrderCount = 2;
            row.DetailCount = 2;
            row.TotalQty = 12m;
            row.OutputQty = 10m;
            row.CancelledQty = 1m;
            row.CancelledCount = 1;
            row.CancelledAmount = 100m;
            row.CancelledAmountCount = 1;
            row.SumElapsedSeconds = 100;
            row.ElapsedCount = 2;
            row.P50ElapsedSeconds = 50;
            row.P90ElapsedSeconds = 60;
            row.DoneCount = 2;
        });
        await SeedDimStatAsync(host, day2, "MealPeriod", "Lunch", row =>
        {
            row.OrderCount = 1;
            row.DetailCount = 1;
            row.TotalQty = 6m;
            row.OutputQty = 5m;
            row.SumElapsedSeconds = 50;
            row.ElapsedCount = 1;
            row.P50ElapsedSeconds = 50;
            row.P90ElapsedSeconds = 50;
            row.DoneCount = 1;
        });

        // 区间合并（纯加法；Avg = ΣSum/ΣCount；P50/P90 直方图重算）
        var range = await GetSummaryAsync(host, "?range=custom&from=2026-12-03&to=2026-12-04");

        Assert.Equal("custom", range.Range);
        Assert.Equal("Range", range.Mode);
        Assert.Equal(day1, range.FromDate);
        Assert.Equal(day2, range.ToDate);
        Assert.True(range.HasData);
        Assert.Equal(15, range.Kpis.OrderCount);
        Assert.Equal(30, range.Kpis.DetailCount);
        Assert.Equal(70m, range.Kpis.TotalQty);
        Assert.Equal(55m, range.Kpis.OutputQty);
        Assert.Equal(2m, range.Kpis.CancelledQty);
        Assert.Equal(1, range.Kpis.CancelledCount);
        Assert.Equal(3m, range.Kpis.RemindQty);
        Assert.Equal(4, range.Kpis.RemindCount);
        Assert.Equal(1m, range.Kpis.TimeoutQty);
        Assert.Equal(1, range.Kpis.TimeoutCount);
        Assert.Equal(1m, range.Kpis.VoidQty);
        Assert.Equal(1, range.Kpis.VoidCount);
        Assert.Equal(2m, range.Kpis.GiftQty);
        Assert.Equal(1, range.Kpis.GiftCount);
        Assert.Equal(40, range.Kpis.GuestCount);
        Assert.Equal(12, range.Kpis.TableCount);
        Assert.Equal(100m, range.Kpis.CancelledAmount);
        Assert.Equal(50m, range.Kpis.VoidAmount);
        Assert.Equal(1200, range.Kpis.AvgProducedSeconds);   // 6000/5，不是 (1000+2000)/2
        Assert.Equal(2000, range.Kpis.MaxElapsedSeconds);

        // 直方图：idx1/2/5/6 + idx7 → N=5；rank50=3 → idx5 上界 1200；rank90=5 → idx7 上界 1800
        Assert.Equal(1200, range.Kpis.P50ElapsedSeconds);
        Assert.Equal(1800, range.Kpis.P90ElapsedSeconds);
        Assert.Equal(0.0182m, range.Kpis.TimeoutRate);       // 1/55
        Assert.Equal(0.0286m, range.Kpis.CancelledRate);     // 2/70
        Assert.Equal(0.0182m, range.Kpis.VoidRate);          // 1/55
        Assert.Equal(49, range.Kpis.DoneCount);
        Assert.Equal(0, range.Kpis.SkipDoneCount);
        Assert.Equal(0m, range.Kpis.SkipDoneRate);

        Assert.Equal(2m, range.Loss.CancelledQty);
        Assert.Equal(1, range.Loss.CancelledCount);
        Assert.Equal(100m, range.Loss.CancelledAmount);
        Assert.Equal(1m, range.Loss.VoidQty);
        Assert.Equal(1, range.Loss.VoidCount);
        Assert.Equal(50m, range.Loss.VoidAmount);
        Assert.Equal(3m, range.Loss.TotalQty);
        Assert.Equal(2, range.Loss.TotalCount);
        Assert.Equal(150m, range.Loss.TotalAmount);
        Assert.False(range.Loss.AmountMissing);

        // 单日：取日值（P50=900 / P90=1500）
        var single = await GetSummaryAsync(host, "?range=today&date=2026-12-03");
        Assert.Equal("SingleDay", single.Mode);
        Assert.Equal(1000, single.Kpis.AvgProducedSeconds);
        Assert.Equal(900, single.Kpis.P50ElapsedSeconds);
        Assert.Equal(1500, single.Kpis.P90ElapsedSeconds);
        Assert.Equal(1600, single.Kpis.MaxElapsedSeconds);

        // 区间 + 餐别筛选：维度表无直方图 → P50/P90 null；Avg 仍加权
        var mealRange = await GetSummaryAsync(host, "?range=custom&from=2026-12-03&to=2026-12-04&mealPeriod=Lunch");
        Assert.Equal(15m, mealRange.Kpis.OutputQty);
        Assert.Null(mealRange.Kpis.P50ElapsedSeconds);
        Assert.Null(mealRange.Kpis.P90ElapsedSeconds);
        Assert.Null(mealRange.Kpis.MaxElapsedSeconds);
        Assert.Equal(50, mealRange.Kpis.AvgProducedSeconds);   // (100+50)/3
    }

    // ── B31 餐段基准同源 ────────────────────────────────────────────────────────

    [Fact]
    public async Task B31_Meal_filtered_baseline_uses_same_meal_period_only()
    {
        await using var host = await StartHostAsync();
        var anchor = new DateOnly(2026, 10, 20);
        for (var offset = 7; offset >= 1; offset--)
        {
            var day = anchor.AddDays(-offset);
            await SeedStoreStatAsync(host, day, row =>
            {
                row.OrderCount = 2;
                row.DetailCount = 2;
                row.TotalQty = 20m;
                row.OutputQty = 11m;
            });
            await SeedDimStatAsync(host, day, "MealPeriod", "Lunch", row =>
            {
                row.OrderCount = 1;
                row.DetailCount = 1;
                row.TotalQty = 1m;
                row.OutputQty = 1m;
                row.CancelledCount = 1;
                row.CancelledQty = 3m;                 // 7 天 × 3 = 21
                row.CancelledAmount = 30m;
                row.CancelledAmountCount = 1;
            });
            await SeedDimStatAsync(host, day, "MealPeriod", "Dinner", row =>
            {
                row.OrderCount = 1;
                row.DetailCount = 1;
                row.TotalQty = 10m;
                row.OutputQty = 10m;
                row.CancelledCount = offset == 1 ? 1 : 0;
                row.CancelledQty = offset == 1 ? 100m : 0m;   // 晚餐退菜 100 份，不得混入午餐基准
            });
        }

        // 当前日：午餐退菜 8 份、晚餐退菜 0
        await SeedStoreStatAsync(host, anchor, row =>
        {
            row.OrderCount = 2;
            row.DetailCount = 2;
            row.TotalQty = 20m;
            row.OutputQty = 20m;
            row.CancelledCount = 1;
            row.CancelledQty = 8m;
            row.CancelledAmount = 80m;
            row.CancelledAmountCount = 1;
        });
        await SeedDimStatAsync(host, anchor, "MealPeriod", "Lunch", row =>
        {
            row.OrderCount = 1;
            row.DetailCount = 1;
            row.TotalQty = 10m;
            row.OutputQty = 10m;
            row.CancelledCount = 1;
            row.CancelledQty = 8m;
            row.CancelledAmount = 80m;
            row.CancelledAmountCount = 1;
        });
        await SeedDimStatAsync(host, anchor, "MealPeriod", "Dinner", row =>
        {
            row.OrderCount = 1;
            row.DetailCount = 1;
            row.TotalQty = 10m;
            row.OutputQty = 10m;
        });

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-10-20&mealPeriod=Lunch");

        Assert.Equal("Lunch", dto.MealPeriod);
        Assert.True(dto.HasData);
        Assert.Equal(8m, dto.Kpis.CancelledQty);
        Assert.Equal(10m, dto.Kpis.OutputQty);
        Assert.Equal(7, dto.Comparison.CompareDivisor);
        var cancelled = Metric(dto, "CancelledQty");
        Assert.Equal(8m, cancelled.Current);
        Assert.Equal(3m, cancelled.Baseline);           // 21/7（不含晚餐 100）
        Assert.Equal(5m, cancelled.Delta);
        Assert.Equal(1.6667m, cancelled.DeltaPercent);

        // 餐段对比不受 mealPeriod 筛选影响 → 仍含全部餐段（窗口当日：Lunch + Dinner）
        Assert.Equal(["Lunch", "Dinner"], dto.MealPeriodComparison.Select(point => point.MealPeriod).ToArray());
        var lunch = dto.MealPeriodComparison[0];
        var dinner = dto.MealPeriodComparison[1];
        Assert.Equal(0.5m, lunch.OutputShare);
        Assert.Equal(0.5m, dinner.OutputShare);
        Assert.Equal(1m, lunch.BaselineOutputQty);      // (1×7)/7
        Assert.Equal(9.0m, lunch.OutputDeltaPercent);   // (10−1)/1
        Assert.Equal(10m, dinner.BaselineOutputQty);    // (10×7)/7
        Assert.Equal(0m, dinner.OutputDeltaPercent);
    }

    // ── B32 Unspecified 餐段 ────────────────────────────────────────────────────

    [Fact]
    public async Task B32_Null_meal_period_lands_in_unspecified_bucket_and_is_not_filterable()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 24);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B32-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 1m, created,
            produced: true, producedSeconds: 100, workflowStage: WorkflowStage.Done, mealPeriod: null);
        await SeedDetailAsync(host, orderId, tableId, date, 2, dishId, "宫保鸡丁", 1m, created,
            produced: true, producedSeconds: 100, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-24");

        Assert.Equal(2m, dto.Kpis.OutputQty);
        Assert.Equal(["Lunch", "Unspecified"], dto.MealPeriodComparison.Select(point => point.MealPeriod).ToArray());
        Assert.Equal(dto.Kpis.OutputQty, dto.MealPeriodComparison.Sum(point => point.OutputQty));
        Assert.All(dto.MealPeriodComparison, point => Assert.Equal(0.5m, point.OutputShare));

        // mealPeriod=Unspecified 不接受（400）
        await AssertValidationErrorAsync(host, "?range=today&date=2026-11-24&mealPeriod=Unspecified", "InvalidMealPeriod");
    }

    // ── B33 ★ 餐别筛选下榜单 / 时段 ────────────────────────────────────────────

    [Fact]
    public async Task B33_Meal_filter_scopes_rankings_and_hours_but_not_meal_comparison()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 25);
        var kungPaoId = await DishIdAsync(host, KungPao);
        var waterFishId = await DishIdAsync(host, WaterFish);
        var tableId = Guid.NewGuid();

        // 午餐：宫保鸡丁（11:30）；晚餐：水煮鱼（18:30）
        var lunchAt = At(date, 11, 30);
        var lunchOrder = await SeedOrderAsync(host, date, "R-B33-L", lunchAt, tableId);
        await SeedDetailAsync(host, lunchOrder, tableId, date, 1, kungPaoId, "宫保鸡丁", 2m, lunchAt,
            produced: true, producedSeconds: 300, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch, amount: 76m);

        var dinnerAt = At(date, 18, 30);
        var dinnerOrder = await SeedOrderAsync(host, date, "R-B33-D", dinnerAt, Guid.NewGuid());
        await SeedDetailAsync(host, dinnerOrder, Guid.NewGuid(), date, 1, waterFishId, "水煮鱼", 2m, dinnerAt,
            produced: true, producedSeconds: 300, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Dinner, amount: 120m);

        var lunch = await GetSummaryAsync(host, "?range=today&date=2026-11-25&mealPeriod=Lunch");

        Assert.Equal("Lunch", lunch.MealPeriod);
        Assert.Equal(2m, lunch.Kpis.OutputQty);
        Assert.Equal(2m, lunch.Rankings.Hot.Total);
        Assert.Single(lunch.Rankings.Hot.Items);
        Assert.Equal(kungPaoId.ToString("D"), lunch.Rankings.Hot.Items[0].DishItemId);
        Assert.Equal(2m, lunch.Rankings.Hot.Items[0].Qty);
        Assert.Equal(1.0m, lunch.Rankings.Hot.Items[0].Share);

        // 时段只含午餐小时（HourMealPeriod）
        Assert.Equal(2m, lunch.HourDistribution[11].OutputQty);
        Assert.Equal(1, lunch.HourDistribution[11].OrderCount);
        Assert.Equal(1, lunch.HourDistribution[11].DetailCount);
        Assert.Equal(0m, lunch.HourDistribution[18].OutputQty);
        Assert.Equal(0, lunch.HourDistribution[18].OrderCount);
        Assert.Equal(2m, lunch.HourDistribution.Sum(point => point.OutputQty));

        // 餐段对比不受影响（全天午餐 + 晚餐）
        Assert.Equal(["Lunch", "Dinner"], lunch.MealPeriodComparison.Select(point => point.MealPeriod).ToArray());
        Assert.Equal(2m, lunch.MealPeriodComparison[0].OutputQty);
        Assert.Equal(2m, lunch.MealPeriodComparison[1].OutputQty);
        Assert.Equal(0.5m, lunch.MealPeriodComparison[0].OutputShare);

        // 不过滤：两榜菜品都在、两个小时都有数
        var all = await GetSummaryAsync(host, "?range=today&date=2026-11-25");
        Assert.Equal(4m, all.Kpis.OutputQty);
        Assert.Equal(4m, all.Rankings.Hot.Total);
        Assert.Equal(2, all.Rankings.Hot.Items.Count);
        Assert.Equal(2m, all.HourDistribution[11].OutputQty);
        Assert.Equal(2m, all.HourDistribution[18].OutputQty);
    }

    // ── B34 时区 / 小时桶 ───────────────────────────────────────────────────────

    [Fact]
    public async Task B34_Hour_bucket_uses_order_create_local_hour_and_business_date()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 26);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();

        // 23:50 下单（本地小时 23，归当日营业日）
        var lateAt = At(date, 23, 50);
        var lateOrder = await SeedOrderAsync(host, date, "R-B34-A", lateAt, tableId);
        await SeedDetailAsync(host, lateOrder, tableId, date, 1, dishId, "宫保鸡丁", 1m, lateAt,
            produced: true, producedSeconds: 120, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.LateNight);

        // 00:30 下单（次日凌晨但营业日归属 D → 小时桶 0）
        var earlyAt = At(date.AddDays(1), 0, 30);
        var earlyOrder = await SeedOrderAsync(host, date, "R-B34-B", earlyAt, Guid.NewGuid());
        await SeedDetailAsync(host, earlyOrder, Guid.NewGuid(), date, 1, dishId, "宫保鸡丁", 1m, earlyAt,
            produced: true, producedSeconds: 120, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.LateNight);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-26");

        Assert.Equal(1, dto.HourDistribution[23].OrderCount);
        Assert.Equal(1, dto.HourDistribution[23].DetailCount);
        Assert.Equal(1m, dto.HourDistribution[23].OutputQty);
        Assert.Equal(1, dto.HourDistribution[0].OrderCount);
        Assert.Equal(1m, dto.HourDistribution[0].OutputQty);
        Assert.Equal(2m, dto.HourDistribution.Sum(point => point.OutputQty));
        Assert.Equal(["LateNight"], dto.MealPeriodComparison.Select(point => point.MealPeriod).ToArray());
    }

    // ── B56 今日滚动行供 B-03：overview 与 Summary 一致 ─────────────────────────

    [Fact]
    public async Task B56_Today_rolling_row_matches_overview_and_summary()
    {
        await using var host = await StartHostAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var stationId = await StationIdAsync(host, HotLineCode);
        var tableId = Guid.NewGuid();
        var created = At(Today, 11, 30);
        var orderId = await SeedOrderAsync(host, Today, "R-B56-001", created, tableId);
        var detailId = await SeedDetailAsync(host, orderId, tableId, Today, 1, dishId, "宫保鸡丁", 2m, created,
            cancelledQty: 1m, amount: 40m, produced: true, producedSeconds: 300, isTimeout: true,
            workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);
        await SeedDetailAsync(host, orderId, tableId, Today, 2, dishId, "宫保鸡丁", 1m, created,
            voidQty: 1m, amount: 20m, produced: true, producedSeconds: 200, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);
        await SeedStageLogAsync(host, detailId, orderId, Today, Stage.Cook, stationId, created);

        var hosted = host.Services.GetRequiredService<ReportAggregationHostedService>();
        var result = await hosted.EmitOnceAsync(Now);
        Assert.True(result.TodayRolled);

        var overview = await host.GetAsync<OverviewDto>("/api/Admin/overview?range=today");
        var summary = await GetSummaryAsync(host, "?range=today");

        Assert.True(overview.HasData);
        Assert.True(summary.HasData);
        Assert.Equal(1m, overview.CancelledCount);
        Assert.Equal(1m, overview.TimeoutCount);
        Assert.Equal(1m, overview.VoidCount);
        Assert.Equal(overview.CancelledCount, summary.Kpis.CancelledQty);
        Assert.Equal(overview.TimeoutCount, summary.Kpis.TimeoutQty);
        Assert.Equal(overview.VoidCount, summary.Kpis.VoidQty);
        Assert.NotEmpty(overview.StationLoad);
        Assert.Equal("热菜制作1", overview.StationLoad[0].StationName);
    }

    // ── B57 越级完成率 ──────────────────────────────────────────────────────────

    [Fact]
    public async Task B57_Skip_done_rate_is_skipped_over_done_lines()
    {
        await using var host = await StartHostAsync();
        var date = new DateOnly(2026, 11, 27);
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, "R-B57-001", created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 1m, created,
            produced: true, producedSeconds: 100, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch, skippedStages: "Cook");
        await SeedDetailAsync(host, orderId, tableId, date, 2, dishId, "宫保鸡丁", 1m, created,
            produced: true, producedSeconds: 200, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);

        var dto = await GetSummaryAsync(host, "?range=today&date=2026-11-27");

        Assert.Equal(1, dto.Kpis.SkipDoneCount);
        Assert.Equal(2, dto.Kpis.DoneCount);
        Assert.Equal(0.5m, dto.Kpis.SkipDoneRate);       // Round4(1/2)
    }

    // ── B58 / B59 / B60：prev / 3m / 新店首日 ───────────────────────────────────

    [Fact]
    public async Task B58_Range_prev_resolves_previous_business_day_and_prev_business_date()
    {
        await using var host = await StartHostAsync();
        foreach (var date in new[] { Today.AddDays(-3), Today.AddDays(-4) })
        {
            await SeedStoreStatAsync(host, date, row =>
            {
                row.OrderCount = 1;
                row.DetailCount = 1;
                row.TotalQty = 1m;
                row.OutputQty = 1m;
            });
        }

        var dto = await GetSummaryAsync(host, "?range=prev");

        Assert.Equal("prev", dto.Range);
        Assert.Equal("SingleDay", dto.Mode);
        Assert.Equal(Today.AddDays(-3), dto.FromDate);
        Assert.Equal(Today.AddDays(-3), dto.ToDate);
        Assert.Equal(Today, dto.Today);
        Assert.Equal(Today.AddDays(-4), dto.PrevBusinessDate);
        Assert.True(dto.HasData);
    }

    [Fact]
    public async Task B59_Range_3m_window_covers_current_month_plus_two_prior_months()
    {
        await using var host = await StartHostAsync();

        var dto = await GetSummaryAsync(host, "?range=3m&date=2026-01-15");

        Assert.Equal("3m", dto.Range);
        Assert.Equal("Range", dto.Mode);
        Assert.Equal(new DateOnly(2025, 11, 1), dto.FromDate);
        Assert.Equal(new DateOnly(2026, 1, 15), dto.ToDate);
        Assert.Equal(Today, dto.Today);
        Assert.False(dto.HasData);
    }

    [Fact]
    public async Task B60_New_store_first_day_prev_is_anchor_minus_one_with_no_prev_business_date()
    {
        await using var host = await StartHostAsync();
        await UpdateStoreConfigAsync(host, config => config.FirstBusinessDate = Today);

        var dto = await GetSummaryAsync(host, "?range=prev");

        Assert.Equal("prev", dto.Range);
        Assert.Equal(Yesterday, dto.FromDate);
        Assert.Equal(Yesterday, dto.ToDate);
        Assert.Equal(Today, dto.Today);
        Assert.False(dto.HasData);
        Assert.Null(dto.PrevBusinessDate);
        Assert.False(dto.Comparison.Comparable);
        Assert.Equal("NewStore", dto.Comparison.NotComparableReason);
    }

    // ── 参数校验（§6.1 全部 Reason）────────────────────────────────────────────

    [Fact]
    public async Task Invalid_query_parameters_return_validation_failed_with_reason()
    {
        await using var host = await StartHostAsync();

        await AssertValidationErrorAsync(host, "?range=foo", "InvalidRange");
        await AssertValidationErrorAsync(host, "?range=today&date=2026/01/01", "InvalidDate");
        await AssertValidationErrorAsync(host, "?range=today&date=2026-12-20", "DateInFuture");
        await AssertValidationErrorAsync(host, "?range=7d&from=2026-12-01", "DateRangeNotAllowed");
        await AssertValidationErrorAsync(host, "?range=today&to=2026-12-01", "DateRangeNotAllowed");
        await AssertValidationErrorAsync(host, "?range=custom", "InvalidFrom");
        await AssertValidationErrorAsync(host, "?range=custom&from=2026-12-01", "InvalidTo");
        await AssertValidationErrorAsync(host, "?range=custom&from=not-a-date&to=2026-12-01", "InvalidFrom");
        await AssertValidationErrorAsync(host, "?range=custom&from=2026-12-05&to=2026-12-01", "InvalidDateRange");
        await AssertValidationErrorAsync(host, "?range=custom&from=2026-12-05&to=2026-12-20", "DateInFuture");
        await AssertValidationErrorAsync(host, "?range=custom&from=2026-11-20&to=2026-12-05", "CrossMonthNotAllowed");
        await AssertValidationErrorAsync(host, "?range=custom&from=2026-11-14&to=2026-12-15", "DateRangeTooLarge");
        await AssertValidationErrorAsync(host, "?range=today&mealPeriod=brunch", "InvalidMealPeriod");
        await AssertValidationErrorAsync(host, "?range=today&mealPeriod=5", "InvalidMealPeriod");
        await AssertValidationErrorAsync(host, "?range=today&mealPeriod=Unspecified", "InvalidMealPeriod");
    }

    [Fact]
    public async Task Custom_range_ignores_date_and_meal_period_is_case_insensitive()
    {
        await using var host = await StartHostAsync();

        var custom = await GetSummaryAsync(host, "?range=custom&from=2026-12-01&to=2026-12-01&date=not-a-date");
        Assert.Equal("custom", custom.Range);
        Assert.Equal("SingleDay", custom.Mode);
        Assert.Equal(new DateOnly(2026, 12, 1), custom.FromDate);
        Assert.Equal(new DateOnly(2026, 12, 1), custom.ToDate);

        var range = await GetSummaryAsync(host, "?range=custom&from=2026-12-01&to=2026-12-02");
        Assert.Equal("Range", range.Mode);
        Assert.Equal(new DateOnly(2026, 12, 1), range.FromDate);
        Assert.Equal(new DateOnly(2026, 12, 2), range.ToDate);

        var lunch = await GetSummaryAsync(host, "?range=today&mealPeriod=lunch");
        Assert.Equal("Lunch", lunch.MealPeriod);
        var upper = await GetSummaryAsync(host, "?range=today&mealPeriod=LATEnight");
        Assert.Equal("LateNight", upper.MealPeriod);

        // 缺省 range = today
        var defaulted = await GetSummaryAsync(host, string.Empty);
        Assert.Equal("today", defaulted.Range);
        Assert.Equal(Today, defaulted.FromDate);
    }

    // ── 鉴权（§6 / D11）────────────────────────────────────────────────────────

    [Fact]
    public async Task Summary_requires_admin_session_and_view_reports_permission()
    {
        await using var host = await StartHostAsync();
        await host.SeedAccountAsync("viewer1", Password, accountType: "Admin", role: "Viewer");
        await host.SeedAccountAsync("operator1", Password, accountType: "Admin", role: "Operator");

        // 无会话 → 401 AUTH_REQUIRED
        using var anonymous = host.CreateAnonymousClient();
        using (var response = await anonymous.GetAsync(SummaryPath + "?range=today"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
            Assert.Equal("NotAuthenticated", error.Reason);
        }

        // 作业屏账号（无管理端权限）→ 403 FORBIDDEN
        using var operatorClient = host.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(operatorClient, "operator1")));
        using (var response = await operatorClient.GetAsync(SummaryPath + "?range=today"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
        }

        // Viewer（P04 VIEW_REPORTS）→ 200
        using var viewerClient = host.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(viewerClient, "viewer1")));
        using (var response = await viewerClient.GetAsync(SummaryPath + "?range=today"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = KdsApiTestHost.Parse<ReportSummaryDto>(await response.Content.ReadAsStringAsync());
            Assert.Equal("OK", body.ErrorCode);
        }

        // 默认 Owner 会话客户端 → 200
        using var ownerResponse = await host.Client.GetAsync(SummaryPath + "?range=today");
        Assert.Equal(HttpStatusCode.OK, ownerResponse.StatusCode);
    }

    // ── 公共辅助 ───────────────────────────────────────────────────────────────

    private static Task<KdsApiTestHost> StartHostAsync()
        => KdsApiTestHost.StartAsync(clock: new FixedClock(Now));

    private static DateTimeOffset LocalTime(int year, int month, int day, int hour, int minute, int second, int millisecond)
    {
        var local = new DateTime(year, month, day, hour, minute, second, millisecond, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local));
    }

    private static DateTimeOffset At(DateOnly date, int hour, int minute)
        => LocalTime(date.Year, date.Month, date.Day, hour, minute, 0, 0);

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private static Task<ReportSummaryDto> GetSummaryAsync(KdsApiTestHost host, string query)
        => host.GetAsync<ReportSummaryDto>(SummaryPath + query);

    private static async Task AssertValidationErrorAsync(KdsApiTestHost host, string query, string expectedReason)
    {
        using var response = await host.Client.GetAsync(SummaryPath + query);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.BadRequest,
            $"query={query} 期望 400，实际 {(int)response.StatusCode}：{body}");
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("载荷校验失败", error.ErrorMessage);
        Assert.Equal(expectedReason, error.Reason);
    }

    private static ReportMetricDeltaDto Metric(ReportSummaryDto dto, string metricName)
        => Assert.Single(dto.Comparison.Metrics, metric => metric.Metric == metricName);

    private static void AssertKpisZero(ReportKpisDto kpis)
    {
        Assert.Equal(0, kpis.OrderCount);
        Assert.Equal(0, kpis.DetailCount);
        Assert.Equal(0m, kpis.TotalQty);
        Assert.Equal(0m, kpis.OutputQty);
        Assert.Equal(0m, kpis.CancelledQty);
        Assert.Equal(0, kpis.CancelledCount);
        Assert.Equal(0m, kpis.RemindQty);
        Assert.Equal(0, kpis.RemindCount);
        Assert.Equal(0m, kpis.TimeoutQty);
        Assert.Equal(0, kpis.TimeoutCount);
        Assert.Equal(0m, kpis.VoidQty);
        Assert.Equal(0, kpis.VoidCount);
        Assert.Equal(0m, kpis.GiftQty);
        Assert.Equal(0, kpis.GiftCount);
        Assert.Equal(0, kpis.GuestCount);
        Assert.Equal(0, kpis.TableCount);
        Assert.Null(kpis.CancelledAmount);
        Assert.Null(kpis.VoidAmount);
        Assert.Null(kpis.AvgProducedSeconds);
        Assert.Null(kpis.P50ElapsedSeconds);
        Assert.Null(kpis.P90ElapsedSeconds);
        Assert.Null(kpis.MaxElapsedSeconds);
        Assert.Equal(0m, kpis.TimeoutRate);
        Assert.Equal(0m, kpis.CancelledRate);
        Assert.Equal(0m, kpis.VoidRate);
        Assert.Equal(0, kpis.SkipDoneCount);
        Assert.Equal(0, kpis.DoneCount);
        Assert.Null(kpis.SkipDoneRate);
    }

    private static async Task<HttpStatusCode> LoginAsync(HttpClient client, string userName)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
        {
            Content = JsonContent.Create(new AuthLoginRequest(userName, Password)),
        };
        request.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<string> StoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return (await db.StoreConfigs.AsNoTracking().OrderBy(row => row.Uid).FirstAsync()).StoreId;
    }

    private static async Task UpdateStoreConfigAsync(KdsApiTestHost host, Action<StoreConfig> mutate)
    {
        await using var db = host.CreateDbContext();
        var config = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        mutate(config);
        await db.SaveChangesAsync();
    }

    /// <summary>§8.1：配置（<c>CompareDivisorMode</c> 等）变更最迟 5 分钟后生效；测试调 <c>Invalidate(storeId)</c> 立即观察。</summary>
    private static void InvalidateSnapshot(KdsApiTestHost host)
    {
        var storeId = host.Services.GetRequiredService<MasterSnapshot>().Store.StoreId;
        host.Services.GetRequiredService<ReportSnapshotStore>().Invalidate(storeId);
    }

    private static async Task<Guid> DishIdAsync(KdsApiTestHost host, string itemCode)
    {
        await using var db = host.CreateDbContext();
        return (await db.DishItems.AsNoTracking().SingleAsync(row => row.ItemCode == itemCode)).Uid;
    }

    private static async Task<Guid> StationIdAsync(KdsApiTestHost host, string stationCode)
    {
        await using var db = host.CreateDbContext();
        return (await db.Stations.AsNoTracking().SingleAsync(row => row.StationCode == stationCode)).Uid;
    }

    private static async Task<ReportDayStat> AggregateAsync(KdsApiTestHost host, DateOnly date)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var aggregator = scope.ServiceProvider.GetRequiredService<ReportAggregator>();
        return await aggregator.AggregateAsync(date);
    }

    private static async Task<Guid> SeedOrderAsync(
        KdsApiTestHost host,
        DateOnly businessDate,
        string posOrderNo,
        DateTimeOffset orderCreateTime,
        Guid tableId,
        OrderType orderType = OrderType.DineIn,
        int guestCount = 2)
    {
        var storeId = await StoreIdAsync(host);
        var orderId = Guid.NewGuid();
        await using var db = host.CreateDbContext();
        db.OrderHeaders.Add(new OrderHeader
        {
            OrderId = orderId,
            StoreId = storeId,
            PosOrderNo = posOrderNo,
            OrderType = orderType,
            GuestCount = guestCount,
            TableUids = tableId.ToString("D"),
            PosSource = "Tests",
            IsSharedTable = false,
            IsHeld = false,
            OrderCreateTime = orderCreateTime,
            ReceivedAt = orderCreateTime,
            BusinessDate = businessDate,
            OrderStatus = OrderStatus.Normal,
            Version = 1,
            CreatedAt = orderCreateTime,
            CreatedBy = "Tests",
            UpdatedAt = orderCreateTime,
            UpdatedBy = "Tests",
        });
        db.OrderTableRels.Add(new OrderTableRel
        {
            Uid = Guid.NewGuid(),
            OrderId = orderId,
            TableId = tableId,
            TableCodeSnapshot = "T01",
            SortOrderSnapshot = 1,
            AreaNameSnapshot = "一楼大厅",
            Status = "Active",
            OpenedAt = orderCreateTime,
            CreatedAt = orderCreateTime,
            CreatedBy = "Tests",
            UpdatedAt = orderCreateTime,
            UpdatedBy = "Tests",
        });
        await db.SaveChangesAsync();
        return orderId;
    }

    private static async Task<Guid> SeedDetailAsync(
        KdsApiTestHost host,
        Guid orderId,
        Guid tableId,
        DateOnly businessDate,
        int lineNo,
        Guid? dishItemId,
        string dishName,
        decimal qty,
        DateTimeOffset createdAt,
        decimal cancelledQty = 0m,
        decimal? amount = null,
        decimal voidQty = 0m,
        int remindCount = 0,
        bool produced = false,
        int? producedSeconds = null,
        bool isTimeout = false,
        WorkflowStage workflowStage = WorkflowStage.Done,
        MealPeriod? mealPeriod = MealPeriod.Lunch,
        string? skippedStages = null,
        decimal giftQty = 0m,
        bool isGift = false)
    {
        var detailId = Guid.NewGuid();
        await using var db = host.CreateDbContext();
        db.OrderDetails.Add(new OrderDetail
        {
            DetailId = detailId,
            OrderId = orderId,
            TableId = tableId,
            LineNo = lineNo,
            DishItemId = dishItemId,
            DishName = dishName,
            Qty = qty,
            CompletedQty = qty - cancelledQty,
            CancelledQty = cancelledQty,
            QtyStepSnapshot = 1m,
            Unit = "份",
            TableNo = "T01",
            TableSortOrder = 1,
            IsGift = isGift,
            GiftQty = giftQty,
            IsCancel = cancelledQty > 0m,
            IsRemind = remindCount > 0,
            IsTimeout = isTimeout,
            TimeoutSeconds = isTimeout ? 300 : null,
            RemindCount = remindCount,
            Amount = amount,
            VoidQty = voidQty,
            WorkflowStage = workflowStage,
            StageStatus = StageStatus.Waiting,
            StagePathSnapshot = "Prep,Cook,Expo",
            StatusUpdatedAt = createdAt,
            TotalWaitBeginTime = createdAt,
            TotalTimeoutSeconds = 900,
            TotalTimeoutSource = TimeoutSource.Store,
            ProducedAt = produced ? createdAt.AddSeconds(producedSeconds ?? 0) : null,
            ProducedSeconds = producedSeconds,
            SkippedStages = skippedStages,
            BusinessDate = businessDate,
            MealPeriod = mealPeriod,
            Version = 1,
            CreatedAt = createdAt,
            CreatedBy = "Tests",
            UpdatedAt = createdAt,
            UpdatedBy = "Tests",
        });
        await db.SaveChangesAsync();
        return detailId;
    }

    private static async Task SeedStageLogAsync(
        KdsApiTestHost host,
        Guid detailId,
        Guid orderId,
        DateOnly businessDate,
        Stage stage,
        Guid? stationId,
        DateTimeOffset at)
    {
        await using var db = host.CreateDbContext();
        db.OrderDetailStageLogs.Add(new OrderDetailStageLog
        {
            Uid = Guid.NewGuid(),
            DetailId = detailId,
            OrderId = orderId,
            BusinessDate = businessDate,
            Stage = stage,
            EnterAt = at,
            ExitAt = at.AddSeconds(60),
            ElapsedSeconds = 60,
            StationId = stationId,
            OperatorName = "Tests",
            EnterSource = "Order",
            ExitReason = "StageComplete",
            IsReverted = false,
            CreatedAt = at,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>造一天 1 单 1 行（已出品）的明细，走 T2 或今日实时路径。</summary>
    private static async Task SeedSingleProducedDetailAsync(
        KdsApiTestHost host,
        DateOnly date,
        decimal qty,
        string posOrderNo = "R-ONE-001")
    {
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(date, 12, 0);
        var orderId = await SeedOrderAsync(host, date, posOrderNo, created, tableId);
        await SeedDetailAsync(host, orderId, tableId, date, 1, dishId, "宫保鸡丁", qty, created,
            produced: true, producedSeconds: 300, workflowStage: WorkflowStage.Done, mealPeriod: MealPeriod.Lunch);
    }

    private static async Task SeedStoreStatAsync(KdsApiTestHost host, DateOnly date, Action<DailyStoreStat> configure)
    {
        var storeId = await StoreIdAsync(host);
        await using var db = host.CreateDbContext();
        var row = new DailyStoreStat
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            StatDate = date,
            CreatedAt = Now,
            CalcVersion = ReportCalcVersion.Current,
        };
        configure(row);
        db.DailyStoreStats.Add(row);
        await db.SaveChangesAsync();
    }

    private static async Task SeedDimStatAsync(
        KdsApiTestHost host,
        DateOnly date,
        string dimension,
        string dimKey,
        Action<DailyDimStat> configure)
    {
        var storeId = await StoreIdAsync(host);
        await using var db = host.CreateDbContext();
        var row = new DailyDimStat
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            StatDate = date,
            Dimension = dimension,
            DimKey = dimKey,
            CreatedAt = Now,
            CalcVersion = ReportCalcVersion.Current,
        };
        configure(row);
        db.DailyDimStats.Add(row);
        await db.SaveChangesAsync();
    }

    /// <summary>固定时钟（测试用）：UTC 与本地时区偏移均固定为给定时刻。</summary>
    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone(
            "KdsReportTestFixed",
            now.Offset,
            "KdsReportTestFixed",
            "KdsReportTestFixed");
    }
}
