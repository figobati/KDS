namespace Kds.Api.Tests;

using System.Data.Common;
using System.Reflection;
using Kds.Api.Contracts;
using Kds.Api.Reporting;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

/// <summary>
/// 报表-卡4：聚合落库 + 调度（<see cref="ReportAggregator"/> + <see cref="ReportAggregationHostedService"/> +
/// <see cref="ReportDirtyTracker"/>）。覆盖设计 <c>docs/Design/reporting.md</c> §4.1 / §4.3 / §4.4 与边界用例
/// B22 / B23 / B25 / B26 / B27 / B28 / B56（B24 读时补齐 T2 在卡 6 的 <c>AdminReportService</c> 落地）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），用例直插隔离库的订单 / 明细 / 阶段日志，
/// 直调 <see cref="ReportAggregationHostedService.EmitOnceAsync"/>（确定性 <c>now</c>，不等定时器）。
/// 固定使用 2026-12-10..16 的营业日，与测试宿主演示订单（真实今日）互不干扰。
/// </remarks>
public sealed class ReportAggregationTests
{
    private const string KungPao = "d_kungpao";
    private const string WaterFish = "d_waterfish";
    private const string Rice = "d_rice";
    private const string HotLineCode = "ST-HTC01";

    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private static readonly DateOnly Today = new(2026, 12, 15);
    private static readonly DateOnly Yesterday = new(2026, 12, 14);

    // ── B22 ★ 迟到改数修正（T3）────────────────────────────────────────────────

    [Fact]
    public async Task B22_Dirty_day_marked_by_tracker_is_recalculated_on_next_tick()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(Yesterday, 12, 30);
        var orderId = await SeedOrderAsync(host, Yesterday, "R-B22-001", created, tableId);
        var detailId = await SeedDetailAsync(
            host, orderId, tableId, Yesterday, 1, dishId, "宫保鸡丁", 2m, created, amount: 76m);

        // D−1 已聚合（终值；明细 UpdatedAt 早于 CreatedAt）
        await AggregateAsync(host, Yesterday, At(Yesterday, 23, 0));

        var tracker = host.Services.GetRequiredService<ReportDirtyTracker>();
        var service = host.Services.GetRequiredService<ReportAggregationHostedService>();

        // 第 1 拍（12-15 07:00）：T1 已是当前版本、T4 无脏、T5 无缺行 → 不重算
        var first = await service.EmitOnceAsync(At(Today, 7, 0));
        Assert.False(first.TodayRolled);
        Assert.Empty(first.ClosedDays);
        Assert.Empty(first.DirtyDays);
        Assert.Empty(first.ReconciledDays);
        Assert.Empty(first.BackfilledDays);

        // 模拟 Item.Remove：对 D−1 明细退 1 份（整行 Amount 不折算），事务提交后登记脏日
        await MutateDetailAsync(host, detailId, detail =>
        {
            detail.CancelledQty = 1m;
            detail.IsCancel = true;
            detail.UpdatedAt = At(Today, 7, 1);
        });
        tracker.Mark(Yesterday, Today);

        // 第 2 拍：T3 Drain 到 D−1 → 全量重算（CreatedAt 刷新）
        var second = await service.EmitOnceAsync(At(Today, 7, 1));
        Assert.Equal(new[] { Yesterday }, second.DirtyDays.ToArray());
        Assert.Empty(tracker.Drain());

        await using var db = host.CreateDbContext();
        var store = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == Yesterday);
        Assert.Equal(1m, store.CancelledQty);
        Assert.Equal(1, store.CancelledCount);
        Assert.Equal(76m, store.CancelledAmount);
        Assert.Equal(1, store.CancelledAmountCount);
        Assert.Equal(At(Today, 7, 1), store.CreatedAt);

        var lunch = await db.DailyDimStats.AsNoTracking().SingleAsync(row =>
            row.StatDate == Yesterday && row.Dimension == "MealPeriod" && row.DimKey == "Lunch");
        Assert.Equal(1m, lunch.CancelledQty);
        Assert.Equal(76m, lunch.CancelledAmount);
    }

    // ── B23 当日改数无需脏标 + Drain 原子取出 ───────────────────────────────────

    [Fact]
    public void B23_Mark_today_is_ignored_and_drain_is_atomic()
    {
        var tracker = new ReportDirtyTracker();
        var today = new DateOnly(2026, 12, 15);

        tracker.Mark(today, today);
        tracker.Mark(today.AddDays(1), today);
        Assert.Empty(tracker.Drain());

        // 同一日多次 Mark 只重算 1 次；Drain 升序返回并清空
        tracker.Mark(today.AddDays(-1), today);
        tracker.Mark(today.AddDays(-2), today);
        tracker.Mark(today.AddDays(-2), today);
        Assert.Equal(new[] { today.AddDays(-2), today.AddDays(-1) }, tracker.Drain().ToArray());
        Assert.Empty(tracker.Drain());
    }

    // ── B25 闭店日不写行 ───────────────────────────────────────────────────────

    [Fact]
    public async Task B25_Closed_day_without_details_writes_no_row()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(Yesterday, 12, 0);
        var orderId = await SeedOrderAsync(host, Yesterday, "R-B25-001", created, tableId);
        await SeedDetailAsync(
            host, orderId, tableId, Yesterday, 1, dishId, "宫保鸡丁", 1m, created,
            amount: 38m, produced: true, producedSeconds: 300);

        var service = host.Services.GetRequiredService<ReportAggregationHostedService>();
        var result = await service.EmitOnceAsync(At(Today, 7, 0));

        Assert.Equal(new[] { Yesterday }, result.ClosedDays.ToArray());
        Assert.False(result.TodayRolled);

        await using var db = host.CreateDbContext();
        var storeDates = await db.DailyStoreStats.AsNoTracking().Select(row => row.StatDate).ToListAsync();
        Assert.Equal(new[] { Yesterday }, storeDates.ToArray());
        var dimDates = await db.DailyDimStats.AsNoTracking().Select(row => row.StatDate).Distinct().ToListAsync();
        Assert.Equal(new[] { Yesterday }, dimDates.ToArray());
    }

    // ── B26 T1 钟点：06:29 不聚合 / 06:30 聚合 today−1 / 二次拍不重写 ────────────

    [Fact]
    public async Task B26_T1_waits_30_minutes_after_business_day_start_and_does_not_rewrite()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(Yesterday, 12, 0);
        var orderId = await SeedOrderAsync(host, Yesterday, "R-B26-001", created, tableId);
        await SeedDetailAsync(
            host, orderId, tableId, Yesterday, 1, dishId, "宫保鸡丁", 1m, created,
            amount: 38m, produced: true, producedSeconds: 300);

        var service = host.Services.GetRequiredService<ReportAggregationHostedService>();

        // 06:29（营业日 06:00 起 + 29min）→ 不聚合（T1/T4/T5 同窗口都不碰历史日）
        var before = await service.EmitOnceAsync(At(Today, 6, 29));
        Assert.Empty(before.ClosedDays);
        Assert.Empty(before.ReconciledDays);
        Assert.Empty(before.BackfilledDays);
        await using (var db = host.CreateDbContext())
        {
            Assert.False(await db.DailyStoreStats.AsNoTracking().AnyAsync(row => row.StatDate == Yesterday));
        }

        // 06:30 → 收口 today−1，CreatedAt = 06:30:00
        var onTime = await service.EmitOnceAsync(At(Today, 6, 30));
        Assert.Equal(new[] { Yesterday }, onTime.ClosedDays.ToArray());
        var closedAt = At(Today, 6, 30);
        await using (var db = host.CreateDbContext())
        {
            var row = await db.DailyStoreStats.AsNoTracking().SingleAsync(stat => stat.StatDate == Yesterday);
            Assert.Equal(closedAt, row.CreatedAt);
            Assert.Equal(ReportCalcVersion.Current, row.CalcVersion);
        }

        // 06:31 二次拍：行已存在且 CalcVersion == Current → 不重写
        var again = await service.EmitOnceAsync(At(Today, 6, 31));
        Assert.Empty(again.ClosedDays);
        await using (var db = host.CreateDbContext())
        {
            var row = await db.DailyStoreStats.AsNoTracking().SingleAsync(stat => stat.StatDate == Yesterday);
            Assert.Equal(closedAt, row.CreatedAt);
        }
    }

    // ── B27 ★ 聚合幂等：连跑 N 次 + 并发两拍 ────────────────────────────────────

    [Fact]
    public async Task B27_Aggregate_is_idempotent_and_preserves_uid_and_hq_uploaded_at()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(Yesterday, 12, 0);
        var orderId = await SeedOrderAsync(host, Yesterday, "R-B27-001", created, tableId);
        await SeedDetailAsync(
            host, orderId, tableId, Yesterday, 1, dishId, "宫保鸡丁", 2m, created,
            amount: 76m, produced: true, producedSeconds: 600, isTimeout: true);
        await SeedDetailAsync(
            host, orderId, tableId, Yesterday, 2, dishId, "宫保鸡丁", 1m, created,
            cancelledQty: 1m, amount: 38m, workflowStage: WorkflowStage.Cancelled);

        var t1 = At(Yesterday, 22, 0);
        var first = await AggregateAsync(host, Yesterday, t1);

        Guid storeUid;
        string dimsSnapshotFirst;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == Yesterday);
            storeUid = store.Uid;
            Assert.NotEqual(Guid.Empty, storeUid);
            Assert.Equal(t1, store.CreatedAt);
            Assert.Null(store.HqUploadedAt);
            Assert.Equal(ReportCalcVersion.Current, store.CalcVersion);
            Assert.Equal(first.StoreStat.DetailCount, store.DetailCount);
            Assert.Equal(first.StoreStat.TotalQty, store.TotalQty);
            Assert.Equal(first.StoreStat.OutputQty, store.OutputQty);
            Assert.Equal(first.StoreStat.CancelledQty, store.CancelledQty);

            var dims = await db.DailyDimStats.AsNoTracking().Where(row => row.StatDate == Yesterday).ToListAsync();
            Assert.NotEmpty(dims);
            Assert.Equal(dims.Count, dims.Select(row => row.Uid).Distinct().Count());
            Assert.All(dims, row => Assert.NotEqual(Guid.Empty, row.Uid));
            dimsSnapshotFirst = Snapshot(dims.Select(row => StableSnapshot(row, "Uid", "CreatedAt")).ToList());
        }

        // 模拟 HQ 已上传 + 行被外部篡改：重算要保留 Uid / HqUploadedAt，业务字段回到重算值
        var hqUploadedAt = At(Today, 1, 0);
        await MutateStoreAsync(host, Yesterday, row =>
        {
            row.HqUploadedAt = hqUploadedAt;
            row.DetailCount = 999;
        });

        var t2 = At(Today, 7, 0);
        await AggregateAsync(host, Yesterday, t2);
        var t3 = At(Today, 7, 5);
        await AggregateAsync(host, Yesterday, t3);

        await using (var db = host.CreateDbContext())
        {
            var stores = await db.DailyStoreStats.AsNoTracking().Where(row => row.StatDate == Yesterday).ToListAsync();
            var store = Assert.Single(stores);
            Assert.Equal(storeUid, store.Uid);
            Assert.Equal(hqUploadedAt, store.HqUploadedAt);
            Assert.Equal(t3, store.CreatedAt);
            Assert.Equal(first.StoreStat.DetailCount, store.DetailCount);
            Assert.Equal(2, store.DetailCount);
            Assert.Equal(ReportCalcVersion.Current, store.CalcVersion);

            var dims = await db.DailyDimStats.AsNoTracking().Where(row => row.StatDate == Yesterday).ToListAsync();
            Assert.All(dims, row => Assert.Equal(t3, row.CreatedAt));
            Assert.Equal(dimsSnapshotFirst, Snapshot(dims.Select(row => StableSnapshot(row, "Uid", "CreatedAt")).ToList()));
        }
    }

    [Fact]
    public async Task B27b_Concurrent_aggregates_are_serialized_and_leave_one_row()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(Yesterday, 12, 0);
        var orderId = await SeedOrderAsync(host, Yesterday, "R-B27B-001", created, tableId);
        await SeedDetailAsync(
            host, orderId, tableId, Yesterday, 1, dishId, "宫保鸡丁", 2m, created,
            amount: 76m, produced: true, producedSeconds: 420);

        var builtAt = At(Today, 8, 0);
        await using var scope1 = host.Services.CreateAsyncScope();
        await using var scope2 = host.Services.CreateAsyncScope();
        var aggregator1 = scope1.ServiceProvider.GetRequiredService<ReportAggregator>();
        var aggregator2 = scope2.ServiceProvider.GetRequiredService<ReportAggregator>();

        await Task.WhenAll(
            aggregator1.AggregateAsync(Yesterday, builtAt),
            aggregator2.AggregateAsync(Yesterday, builtAt));

        // 再跑一次做基线（内容应与并发两拍一致）
        var baseline = await AggregateAsync(host, Yesterday, builtAt);

        await using var db = host.CreateDbContext();
        var stores = await db.DailyStoreStats.AsNoTracking().Where(row => row.StatDate == Yesterday).ToListAsync();
        var store = Assert.Single(stores);
        Assert.Equal(builtAt, store.CreatedAt);
        Assert.Equal(baseline.StoreStat.DetailCount, store.DetailCount);
        Assert.Equal(baseline.StoreStat.OutputQty, store.OutputQty);

        var dims = await db.DailyDimStats.AsNoTracking().Where(row => row.StatDate == Yesterday).ToListAsync();
        Assert.Equal(baseline.DimStats.Count, dims.Count);
        Assert.Equal(dims.Count, dims.Select(row => row.Uid).Distinct().Count());
    }

    // ── B28 全量重算无残值 ─────────────────────────────────────────────────────

    [Fact]
    public async Task B28_Full_recompute_drops_stale_dimension_buckets()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var kungPaoId = await DishIdAsync(host, KungPao);
        var waterFishId = await DishIdAsync(host, WaterFish);
        var tableId = Guid.NewGuid();
        var created = At(Yesterday, 12, 0);
        var orderId = await SeedOrderAsync(host, Yesterday, "R-B28-001", created, tableId);
        await SeedDetailAsync(
            host, orderId, tableId, Yesterday, 1, kungPaoId, "宫保鸡丁", 2m, created,
            amount: 76m, produced: true, producedSeconds: 300);
        var fishDetailId = await SeedDetailAsync(
            host, orderId, tableId, Yesterday, 2, waterFishId, "水煮鱼", 1m, created,
            amount: 88m, produced: true, producedSeconds: 600);

        var builtAt = At(Yesterday, 22, 0);
        await AggregateAsync(host, Yesterday, builtAt);

        await using (var db = host.CreateDbContext())
        {
            var itemKeysBefore = await db.DailyDimStats.AsNoTracking()
                .Where(row => row.StatDate == Yesterday && row.Dimension == "Item")
                .Select(row => row.DimKey)
                .ToListAsync();
            Assert.Equal(2, itemKeysBefore.Count);
            Assert.Contains(kungPaoId.ToString("D"), itemKeysBefore);
            Assert.Contains(waterFishId.ToString("D"), itemKeysBefore);
        }

        // 删掉水煮鱼这行（软删）→ 重算后该品项桶消失（先删后插，无残值）
        await MutateDetailAsync(host, fishDetailId, detail =>
        {
            detail.IsDeleted = true;
            detail.UpdatedAt = At(Today, 7, 0);
        });
        await AggregateAsync(host, Yesterday, At(Today, 7, 1));

        await using (var db = host.CreateDbContext())
        {
            var dims = await db.DailyDimStats.AsNoTracking().Where(row => row.StatDate == Yesterday).ToListAsync();
            var itemKeysAfter = dims
                .Where(row => row.Dimension == "Item")
                .Select(row => row.DimKey)
                .ToList();
            Assert.Equal(new[] { kungPaoId.ToString("D") }, itemKeysAfter.ToArray());
            Assert.DoesNotContain(dims, row => row.DimKey.Contains(waterFishId.ToString("D"), StringComparison.Ordinal));

            var store = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == Yesterday);
            Assert.Equal(1, store.DetailCount);
            Assert.Equal(2m, store.TotalQty);

            // Σ(MealPeriod) == store 仍成立
            var lunch = Assert.Single(dims, row => row.Dimension == "MealPeriod" && row.DimKey == "Lunch");
            Assert.Equal(store.DetailCount, lunch.DetailCount);
            Assert.Equal(store.TotalQty, lunch.TotalQty);
            Assert.Equal(store.OutputQty, lunch.OutputQty);
            Assert.Equal(store.DoneCount, lunch.DoneCount);
            Assert.Equal(store.CancelledQty, lunch.CancelledQty);
            Assert.Equal(store.VoidQty, lunch.VoidQty);
        }
    }

    // ── B56 今日滚动行供 B-03 overview ─────────────────────────────────────────

    [Fact]
    public async Task B56_T0_today_rolling_row_feeds_overview_endpoint()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var kungPaoId = await DishIdAsync(host, KungPao);
        var riceId = await DishIdAsync(host, Rice);
        var stationId = await StationIdAsync(host, HotLineCode);
        var tableId = Guid.NewGuid();
        var created = At(Today, 11, 30);
        var orderId = await SeedOrderAsync(host, Today, "R-B56-001", created, tableId);

        var doneId = await SeedDetailAsync(
            host, orderId, tableId, Today, 1, kungPaoId, "宫保鸡丁", 2m, created,
            amount: 76m, produced: true, producedSeconds: 600, isTimeout: true,
            workflowStage: WorkflowStage.Done);
        await SeedDetailAsync(
            host, orderId, tableId, Today, 2, kungPaoId, "宫保鸡丁", 1m, created,
            cancelledQty: 1m, amount: 38m, workflowStage: WorkflowStage.Cancelled);
        await SeedDetailAsync(
            host, orderId, tableId, Today, 3, riceId, "米饭", 3m, created,
            amount: 9m, voidQty: 1m, produced: true, producedSeconds: 200,
            workflowStage: WorkflowStage.Done);
        await SeedStageLogAsync(host, doneId, orderId, Today, Stage.Cook, stationId, created.AddMinutes(1));

        var service = host.Services.GetRequiredService<ReportAggregationHostedService>();
        var tick = await service.EmitOnceAsync(At(Today, 12, 0));

        // T0 今日滚动：今日有明细 → 写今日滚动行
        Assert.True(tick.TodayRolled);

        // 同 Builder 现算（唯一口径）作为对照
        ReportDayStat live;
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var aggregator = scope.ServiceProvider.GetRequiredService<ReportAggregator>();
            live = ReportStatBuilder.Build(await aggregator.LoadInputAsync(Today));
        }

        Assert.Equal(2m, live.StoreStat.TimeoutQty);
        Assert.Equal(1m, live.StoreStat.CancelledQty);
        Assert.Equal(1m, live.StoreStat.VoidQty);

        var dto = await host.GetAsync<OverviewDto>("/api/Admin/overview?range=today&date=2026-12-15");

        Assert.True(dto.HasData);
        Assert.Equal(new DateOnly(2026, 12, 15), dto.FromDate);
        Assert.Equal(new DateOnly(2026, 12, 15), dto.ToDate);
        Assert.Equal(live.StoreStat.TimeoutQty, dto.TimeoutCount);
        Assert.Equal(live.StoreStat.CancelledQty, dto.CancelledCount);
        Assert.Equal(live.StoreStat.VoidQty, dto.VoidCount);
        Assert.Equal(2m, dto.TimeoutCount);
        Assert.Equal(1m, dto.CancelledCount);
        Assert.Equal(1m, dto.VoidCount);
        Assert.Equal(live.StoreStat.VoidAmount, dto.VoidAmount);

        // 档口负荷来自 Station 维度（DimNameSnapshot 已从 LocalizedText 解析为展示名）
        var load = Assert.Single(dto.StationLoad);
        Assert.Equal(stationId.ToString("D"), load.StationId);
        Assert.Equal("热菜制作1", load.StationName);
        Assert.Equal(2m, load.OutputQty);
    }

    // ── T0 今日滚动节奏 ────────────────────────────────────────────────────────

    [Fact]
    public async Task T0_rolls_today_only_when_details_exist_and_after_rolling_interval()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var created = At(Today, 11, 0);
        var orderId = await SeedOrderAsync(host, Today, "R-T0-001", created, tableId);
        await SeedDetailAsync(
            host, orderId, tableId, Today, 1, dishId, "宫保鸡丁", 1m, created,
            amount: 38m, produced: true, producedSeconds: 300);

        var service = host.Services.GetRequiredService<ReportAggregationHostedService>();

        // 首拍（12:00）：今日有明细 → T0 写滚动行
        var first = await service.EmitOnceAsync(At(Today, 12, 0));
        Assert.True(first.TodayRolled);

        // 新增一行后 1 分钟内再拍：滚动间隔 300s 未到 → 不重写
        await SeedDetailAsync(
            host, orderId, tableId, Today, 2, dishId, "宫保鸡丁", 1m, created,
            amount: 38m, produced: true, producedSeconds: 300);
        var tooSoon = await service.EmitOnceAsync(At(Today, 12, 1));
        Assert.False(tooSoon.TodayRolled);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.DailyStoreStats.AsNoTracking().SingleAsync(stat => stat.StatDate == Today);
            Assert.Equal(1, row.DetailCount);
            Assert.Equal(At(Today, 12, 0), row.CreatedAt);
        }

        // 12:05（≥ 300s）→ 重写，DetailCount=2
        var rolled = await service.EmitOnceAsync(At(Today, 12, 5));
        Assert.True(rolled.TodayRolled);
        await using (var db = host.CreateDbContext())
        {
            var row = await db.DailyStoreStats.AsNoTracking().SingleAsync(stat => stat.StatDate == Today);
            Assert.Equal(2, row.DetailCount);
            Assert.Equal(At(Today, 12, 5), row.CreatedAt);
        }
    }

    // ── T4 每日对账（每自然日一次）─────────────────────────────────────────────

    [Fact]
    public async Task T4_reconciles_stale_and_missing_days_once_per_natural_day()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var dMissing = new DateOnly(2026, 12, 12);
        var dStale = new DateOnly(2026, 12, 13);
        var dYesterday = Yesterday;

        async Task<Guid> SeedDayAsync(DateOnly date, string orderNo)
        {
            var created = At(date, 12, 0);
            var orderId = await SeedOrderAsync(host, date, orderNo, created, tableId);
            return await SeedDetailAsync(
                host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 1m, created,
                amount: 38m, produced: true, producedSeconds: 300);
        }

        await SeedDayAsync(dMissing, "R-T4-001");       // 有明细、无 L3 行
        var staleDetailId = await SeedDayAsync(dStale, "R-T4-002");
        var yesterdayDetailId = await SeedDayAsync(dYesterday, "R-T4-003");

        // 12-13 / 12-14 先聚合（终值 12-14 23:00）；12-12 故意留空
        await AggregateAsync(host, dStale, At(dYesterday, 23, 0));
        await AggregateAsync(host, dYesterday, At(dYesterday, 23, 0));

        // 12-13 明细在聚合后被改（UpdatedAt 晚于 CreatedAt）；12-14 明细未动
        await MutateDetailAsync(host, staleDetailId, detail => detail.UpdatedAt = At(Today, 1, 25));
        Assert.True(yesterdayDetailId != Guid.Empty);

        var service = host.Services.GetRequiredService<ReportAggregationHostedService>();
        var first = await service.EmitOnceAsync(At(Today, 7, 0));

        // T1 不动（12-14 行已是 Current）；T4 重算「缺行」12-12 与「脏」12-13
        Assert.Empty(first.ClosedDays.ToArray());
        Assert.Equal(new[] { dMissing, dStale }, first.ReconciledDays.ToArray());

        await using (var db = host.CreateDbContext())
        {
            var missing = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == dMissing);
            Assert.Equal(At(Today, 7, 0), missing.CreatedAt);
            Assert.Equal(1, missing.DetailCount);

            var stale = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == dStale);
            Assert.Equal(At(Today, 7, 0), stale.CreatedAt);

            var yesterday = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == dYesterday);
            Assert.Equal(At(dYesterday, 23, 0), yesterday.CreatedAt);
        }

        // 同一自然日第二次拍：即使 12-14 明细被改，T4 当天不再跑
        await MutateDetailAsync(host, yesterdayDetailId, detail => detail.UpdatedAt = At(Today, 7, 5));
        var second = await service.EmitOnceAsync(At(Today, 7, 6));
        Assert.Empty(second.ReconciledDays);
        await using (var db = host.CreateDbContext())
        {
            var yesterday = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == dYesterday);
            Assert.Equal(At(dYesterday, 23, 0), yesterday.CreatedAt);
        }

        // 次日（新自然日）→ T4 再次运行，补上 12-14
        var nextDay = await service.EmitOnceAsync(At(Today.AddDays(1), 7, 0));
        Assert.Equal(new[] { dYesterday }, nextDay.ReconciledDays.ToArray());
        await using (var db = host.CreateDbContext())
        {
            var yesterday = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == dYesterday);
            Assert.Equal(At(Today.AddDays(1), 7, 0), yesterday.CreatedAt);
        }
    }

    // ── T5 回填（每拍至多 BackfillDaysPerTick 天，升序）─────────────────────────

    [Fact]
    public async Task T5_backfills_up_to_configured_days_per_tick_ascending()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var service = host.Services.GetRequiredService<ReportAggregationHostedService>();

        // 先空拍一次：T4 本自然日已跑过（当时无数据），后续拍只剩 T5 兜底
        var idle = await service.EmitOnceAsync(At(Today, 7, 0));
        Assert.Empty(idle.ReconciledDays);
        Assert.Empty(idle.BackfilledDays);

        // 6 个历史营业日（均在 today−2 之前，避开 T1 的 today−1）各有 1 行明细
        var dates = Enumerable.Range(7, 6).Select(day => new DateOnly(2026, 12, day)).ToList();
        foreach (var date in dates)
        {
            var created = At(date, 12, 0);
            var orderId = await SeedOrderAsync(host, date, $"R-T5-{date:yyyyMMdd}", created, tableId);
            await SeedDetailAsync(
                host, orderId, tableId, date, 1, dishId, "宫保鸡丁", 1m, created,
                amount: 38m, produced: true, producedSeconds: 300);
        }

        // 最老那天预置旧口径行（CalcVersion = 0）→ 仍属候选，重算后保留 Uid
        var legacyUid = Guid.NewGuid();
        await SeedStoreRowAsync(host, dates[0], legacyUid, calcVersion: 0, At(dates[0], 23, 0));

        // 拍 1（07:01）：取升序前 5 天 = 12-07..12-11
        var first = await service.EmitOnceAsync(At(Today, 7, 1));
        Assert.Equal(dates.Take(5).ToArray(), first.BackfilledDays.ToArray());
        Assert.Empty(first.ReconciledDays);

        await using (var db = host.CreateDbContext())
        {
            var storedDates = await db.DailyStoreStats.AsNoTracking().Select(row => row.StatDate).ToListAsync();
            Assert.Equal(dates.Take(5).ToArray(), storedDates.OrderBy(date => date).ToArray());
            var legacy = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == dates[0]);
            Assert.Equal(legacyUid, legacy.Uid);
            Assert.Equal(ReportCalcVersion.Current, legacy.CalcVersion);
            Assert.Equal(At(Today, 7, 1), legacy.CreatedAt);
            Assert.Equal(1, legacy.DetailCount);
        }

        // 拍 2（07:02）：只剩 12-12 一天
        var second = await service.EmitOnceAsync(At(Today, 7, 2));
        Assert.Equal(new[] { dates[5] }, second.BackfilledDays.ToArray());
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(6, await db.DailyStoreStats.AsNoTracking().CountAsync());
        }

        // 拍 3：全部 Current → 不再回填
        var third = await service.EmitOnceAsync(At(Today, 7, 3));
        Assert.Empty(third.BackfilledDays);
        Assert.Empty(third.DirtyDays);
        Assert.Empty(third.ReconciledDays);
        Assert.False(third.TodayRolled);
    }

    // ── B41 ★ 跨日计数（卡9 / 设计 archive-businessday-logs.md §9.8 / 附录 B）──────

    [Fact]
    public async Task B41_Cross_day_counts_are_aggregated_into_store_stat_only()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var day = Yesterday;
        var created = At(day, 12, 0);
        var orderId = await SeedOrderAsync(host, day, "R-B41-CROSS-001", created, tableId);

        // D 日 3 行：① 挂到 D+1 仍 Prep（IsCrossDay=1，BusinessDate 仍属 D）；
        //           ② D 日被手工关（Closed, CrossDayManual）；③ D 日 Done（IsCrossDay=0）
        await SeedDetailAsync(
            host, orderId, tableId, day, 1, dishId, "宫保鸡丁", 1m, created,
            produced: false, workflowStage: WorkflowStage.Prep, isCrossDay: true);
        await SeedDetailAsync(
            host, orderId, tableId, day, 2, dishId, "宫保鸡丁", 1m, created,
            produced: false, workflowStage: WorkflowStage.Closed,
            isCrossDay: true, closedReason: "CrossDayManual");
        await SeedDetailAsync(
            host, orderId, tableId, day, 3, dishId, "宫保鸡丁", 1m, created,
            amount: 38m, produced: true, producedSeconds: 300, workflowStage: WorkflowStage.Done);

        var built = await AggregateAsync(host, day, At(Today, 6, 30));
        Assert.Equal(1, built.StoreStat.CrossDayOpenCount);
        Assert.Equal(1, built.StoreStat.CrossDayClosedCount);

        await using (var db = host.CreateDbContext())
        {
            var store = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == day);
            Assert.Equal(1, store.CrossDayOpenCount);
            Assert.Equal(1, store.CrossDayClosedCount);

            var dims = await db.DailyDimStats.AsNoTracking().Where(row => row.StatDate == day).ToListAsync();
            Assert.NotEmpty(dims);

            // Q9：DailyDimStat 不加这两列（只落 L3 门店级）
            Assert.Null(typeof(DailyDimStat).GetProperty("CrossDayOpenCount"));
            Assert.Null(typeof(DailyDimStat).GetProperty("CrossDayClosedCount"));

            // 跨日行 BusinessDate 仍属 D → D+1 无明细行
            Assert.False(await db.OrderDetails.AsNoTracking().AnyAsync(row => row.BusinessDate == Today));
        }

        // 聚合 D+1：取数无明细（跨日行的 BusinessDate 仍为 D）
        await using (var scope = host.Services.CreateAsyncScope())
        {
            var aggregator = scope.ServiceProvider.GetRequiredService<ReportAggregator>();
            var nextInput = await aggregator.LoadInputAsync(Today);
            Assert.Empty(nextInput.Details);
        }
    }

    // ── DI 注册 + 配置缺省 ─────────────────────────────────────────────────────

    [Fact]
    public async Task Host_registers_reporting_services_with_configured_defaults()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var service = host.Services.GetRequiredService<ReportAggregationHostedService>();
        Assert.Same(service, host.Services.GetRequiredService<ReportAggregationHostedService>());
        Assert.Equal(TimeSpan.FromSeconds(60), service.Interval);
        Assert.Equal(TimeSpan.FromSeconds(300), service.RollingInterval);
        Assert.Equal(5, service.BackfillDaysPerTick);
        Assert.Contains(host.Services.GetServices<IHostedService>(), hosted => ReferenceEquals(hosted, service));

        var tracker = host.Services.GetRequiredService<ReportDirtyTracker>();
        Assert.Same(tracker, host.Services.GetRequiredService<ReportDirtyTracker>());

        await using var scope1 = host.Services.CreateAsyncScope();
        await using var scope2 = host.Services.CreateAsyncScope();
        var aggregator1 = scope1.ServiceProvider.GetRequiredService<ReportAggregator>();
        var aggregator2 = scope2.ServiceProvider.GetRequiredService<ReportAggregator>();
        Assert.NotSame(aggregator1, aggregator2);
        Assert.Same(aggregator1, scope1.ServiceProvider.GetRequiredService<ReportAggregator>());
    }

    // ── 禁 N+1：LoadInputAsync 查询条数不随明细数增长 ───────────────────────────

    [Fact]
    public async Task Load_input_issues_constant_number_of_queries_regardless_of_detail_count()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishId = await DishIdAsync(host, KungPao);
        var tableId = Guid.NewGuid();
        var oneDetailDate = new DateOnly(2026, 12, 10);
        var manyDetailDate = new DateOnly(2026, 12, 11);

        var oneOrderId = await SeedOrderAsync(host, oneDetailDate, "R-N1-001", At(oneDetailDate, 12, 0), tableId);
        await SeedDetailAsync(
            host, oneOrderId, tableId, oneDetailDate, 1, dishId, "宫保鸡丁", 1m, At(oneDetailDate, 12, 0), amount: 38m);

        var manyOrderId = await SeedOrderAsync(host, manyDetailDate, "R-N1-002", At(manyDetailDate, 12, 0), tableId);
        for (var line = 1; line <= 5; line++)
        {
            await SeedDetailAsync(
                host, manyOrderId, tableId, manyDetailDate, line, dishId, "宫保鸡丁", 1m,
                At(manyDetailDate, 12, 0), amount: 38m);
        }

        var interceptor = new CountingCommandInterceptor();
        var options = new DbContextOptionsBuilder<KdsDbContext>()
            .UseSqlite(host.Options.ConnectionString)
            .AddInterceptors(interceptor)
            .Options;
        await using var db = new KdsDbContext(options);
        var aggregator = new ReportAggregator(db, TimeProvider.System);

        interceptor.Reset();
        var oneInput = await aggregator.LoadInputAsync(oneDetailDate);
        var oneQueryCount = interceptor.Count;

        interceptor.Reset();
        var manyInput = await aggregator.LoadInputAsync(manyDetailDate);
        var manyQueryCount = interceptor.Count;

        Assert.Single(oneInput.Details);
        Assert.Equal(5, manyInput.Details.Count);
        Assert.Equal(oneQueryCount, manyQueryCount);
        Assert.InRange(oneQueryCount, 4, 8);
    }

    // ── 种子辅助 ───────────────────────────────────────────────────────────────

    private static DateTimeOffset At(DateOnly date, int hour, int minute)
        => new(date.Year, date.Month, date.Day, hour, minute, 0, Offset);

    private static string Snapshot(IEnumerable<string> rows)
        => string.Join("\n", rows.OrderBy(row => row, StringComparer.Ordinal));

    private static string StableSnapshot(object row, params string[] excluded)
    {
        var skip = new HashSet<string>(excluded, StringComparer.Ordinal);
        var properties = row.GetType()
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.CanRead && !skip.Contains(property.Name))
            .OrderBy(property => property.Name, StringComparer.Ordinal);
        return string.Join("|", properties.Select(property => $"{property.Name}={property.GetValue(row)}"));
    }

    private static async Task<string> StoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var config = await db.StoreConfigs.AsNoTracking().OrderBy(row => row.Uid).FirstAsync();
        return config.StoreId;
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

    private static async Task<Guid> SeedOrderAsync(
        KdsApiTestHost host,
        DateOnly businessDate,
        string posOrderNo,
        DateTimeOffset orderCreateTime,
        Guid tableId,
        OrderType orderType = OrderType.DineIn,
        int guestCount = 2,
        string? areaName = "一楼大厅")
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
        if (areaName is not null)
        {
            db.OrderTableRels.Add(new OrderTableRel
            {
                Uid = Guid.NewGuid(),
                OrderId = orderId,
                TableId = tableId,
                TableCodeSnapshot = "T01",
                SortOrderSnapshot = 1,
                AreaNameSnapshot = areaName,
                Status = "Active",
                OpenedAt = orderCreateTime,
                CreatedAt = orderCreateTime,
                CreatedBy = "Tests",
                UpdatedAt = orderCreateTime,
                UpdatedBy = "Tests",
            });
        }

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
        DateTimeOffset? updatedAt = null,
        bool isDeleted = false,
        bool isCrossDay = false,
        string? closedReason = null)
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
            CompletedQty = qty,
            CancelledQty = cancelledQty,
            QtyStepSnapshot = 1m,
            Unit = "份",
            TableNo = "T01",
            TableSortOrder = 1,
            IsGift = false,
            GiftQty = 0m,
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
            StatusUpdatedAt = updatedAt ?? createdAt,
            TotalWaitBeginTime = createdAt,
            TotalTimeoutSeconds = 900,
            TotalTimeoutSource = TimeoutSource.Store,
            ProducedAt = produced ? createdAt.AddSeconds(producedSeconds ?? 0) : null,
            ProducedSeconds = producedSeconds,
            BusinessDate = businessDate,
            MealPeriod = mealPeriod,
            IsCrossDay = isCrossDay,
            ClosedReason = closedReason,
            Version = 1,
            CreatedAt = createdAt,
            CreatedBy = "Tests",
            UpdatedAt = updatedAt ?? createdAt,
            UpdatedBy = "Tests",
            IsDeleted = isDeleted,
        });
        await db.SaveChangesAsync();
        return detailId;
    }

    private static async Task<Guid> SeedStageLogAsync(
        KdsApiTestHost host,
        Guid detailId,
        Guid orderId,
        DateOnly businessDate,
        Stage stage,
        Guid? stationId,
        DateTimeOffset at)
    {
        var uid = Guid.NewGuid();
        await using var db = host.CreateDbContext();
        db.OrderDetailStageLogs.Add(new OrderDetailStageLog
        {
            Uid = uid,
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
        return uid;
    }

    private static async Task SeedStoreRowAsync(
        KdsApiTestHost host,
        DateOnly date,
        Guid uid,
        int calcVersion,
        DateTimeOffset createdAt)
    {
        var storeId = await StoreIdAsync(host);
        await using var db = host.CreateDbContext();
        db.DailyStoreStats.Add(new DailyStoreStat
        {
            Uid = uid,
            StoreId = storeId,
            StatDate = date,
            CreatedAt = createdAt,
            CalcVersion = calcVersion,
        });
        await db.SaveChangesAsync();

        // HasDefaultValue(1)：插入时 CalcVersion=0 走库默认值 → 用 UPDATE 显式改回旧版本
        await db.DailyStoreStats
            .Where(row => row.Uid == uid)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.CalcVersion, calcVersion));
    }

    private static async Task MutateDetailAsync(KdsApiTestHost host, Guid detailId, Action<OrderDetail> mutate)
    {
        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.SingleAsync(row => row.DetailId == detailId);
        mutate(detail);
        await db.SaveChangesAsync();
    }

    private static async Task MutateStoreAsync(KdsApiTestHost host, DateOnly date, Action<DailyStoreStat> mutate)
    {
        await using var db = host.CreateDbContext();
        var row = await db.DailyStoreStats.SingleAsync(stat => stat.StatDate == date);
        mutate(row);
        await db.SaveChangesAsync();
    }

    private static async Task<ReportDayStat> AggregateAsync(
        KdsApiTestHost host,
        DateOnly date,
        DateTimeOffset builtAt)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var aggregator = scope.ServiceProvider.GetRequiredService<ReportAggregator>();
        return await aggregator.AggregateAsync(date, builtAt);
    }

    /// <summary>统计 EF 命令执行次数（禁 N+1 断言用）。</summary>
    private sealed class CountingCommandInterceptor : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public void Reset() => Count = 0;

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Count++;
            return result;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<object> ScalarExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        {
            Count++;
            return result;
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Count++;
            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Count++;
            return ValueTask.FromResult(result);
        }
    }
}
