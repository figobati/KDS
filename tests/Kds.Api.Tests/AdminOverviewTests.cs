namespace Kds.Api.Tests;

using System.Net;
using Kds.Api.Contracts;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 概览看板 B-03 聚合端点（<c>GET /api/Admin/overview</c>）契约测试。
/// </summary>
/// <remarks>
/// 口径锚点（PRD 10 §13.6.7 / §13.6.8 / PRD 03 §2.17.3）：
/// ① 超时 / 退单 / 报损 KPI 均为**份数**（Qty），不是明细条数；
/// ② 平均出品 = 总出品时长（起菜→制作完成）的加权平均 <c>ΣSumElapsedSeconds / ΣElapsedCount</c>，不是日平均再平均；
/// ③ 单日对比取前 7 个营业日日均，分母取 <c>CompareDivisorMode</c>（EffectiveDays = 实际有数据的天数 / FixedSeven = 7）；
/// ④ 区间对比取上一等长营业日区间的**合计**（不除），Divisor 记录上一区间天数 N。
/// 测试往隔离的临时 SQLite 库直插 L3 汇总行（DailyStoreStat / DailyDimStat），再走真 HTTP 端点断言。
/// </remarks>
public sealed class AdminOverviewTests
{
    private const string OverviewPath = "/api/Admin/overview";

    [Fact]
    public async Task Today_overview_aggregates_five_kpis_from_l3_store_stats()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var storeId = await StoreIdAsync(db);
            db.DailyStoreStats.AddRange(
                StoreStat(
                    storeId,
                    new DateOnly(2026, 1, 15),
                    outputQty: 80m,
                    totalQty: 100m,
                    sumElapsed: 6000,
                    elapsedCount: 10,
                    timeoutQty: 3m,
                    cancelledQty: 8m,
                    voidQty: 2m,
                    voidAmount: 88.50m,
                    timeoutCount: 5,
                    cancelledCount: 7,
                    voidCount: 9,
                    avgElapsed: 600),
                StoreStat(
                    storeId,
                    new DateOnly(2026, 1, 14),
                    outputQty: 50m,
                    totalQty: 60m,
                    sumElapsed: 1800,
                    elapsedCount: 20,
                    timeoutQty: 4m,
                    cancelledQty: 1m,
                    voidQty: 1m,
                    voidAmount: 10m));
            await db.SaveChangesAsync();
        }

        var dto = await host.GetAsync<OverviewDto>($"{OverviewPath}?range=today&date=2026-01-15");

        Assert.Equal("OK", dto.ErrorCode);
        Assert.Equal("today", dto.Range);
        Assert.Equal(new DateOnly(2026, 1, 15), dto.FromDate);
        Assert.Equal(new DateOnly(2026, 1, 15), dto.ToDate);
        Assert.True(dto.HasData);

        // 待制作：内存投影的 4 行在制演示明细（2+1+2+1 = 6 份），不查明细表
        Assert.Equal(6m, dto.PendingCount);

        // 平均出品 = 6000 / 10 = 600 秒（只取锚点当日窗口，不混入 01-14）
        Assert.Equal(600, dto.AvgProducedSeconds);

        // KPI 全部按「份数」：TimeoutQty=3 / CancelledQty=8 / VoidQty=2（不是行数 5 / 7 / 9）
        Assert.Equal(3m, dto.TimeoutCount);
        Assert.Equal(0.0375m, dto.TimeoutRate);
        Assert.Equal(8m, dto.CancelledCount);
        Assert.Equal(0.08m, dto.CancelledRate);
        Assert.Equal(2m, dto.VoidCount);
        Assert.Equal(0.025m, dto.VoidRate);
        Assert.Equal(88.50m, dto.VoidAmount);

        // 异常提醒固定 6 项，类型齐全（第 6 型路由自检错误：stage-no-station-degradation.md §4.7）
        Assert.Equal(6, dto.Alerts.Count);
        Assert.Equal(
            ["CrossDayOpen", "SoldOutPending", "PrintBacklog", "ArchiveFailed", "OutboxDeadLetter", "RoutingSelfCheckErrors"],
            dto.Alerts.Select(alert => alert.Type).ToArray());

        // 数据新鲜度时间戳：秒级精度、带偏移
        Assert.Equal(0, dto.UpdatedAt.Ticks % TimeSpan.TicksPerSecond);
        Assert.Equal(DateTimeOffset.Now.Offset, dto.UpdatedAt.Offset);
    }

    [Fact]
    public async Task Avg_produced_is_weighted_sum_over_count_not_average_of_daily_averages()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var storeId = await StoreIdAsync(db);
            // 01-11：600 秒 × 10 份 = 6000；01-15：1800 秒 × 20 份 = 36000
            // 加权平均 = 42000 / 30 = 1400 秒；若错误地「日均再平均」会得到 (600+1800)/2 = 1200
            db.DailyStoreStats.AddRange(
                StoreStat(storeId, new DateOnly(2026, 1, 11), outputQty: 10m, sumElapsed: 6000, elapsedCount: 10),
                StoreStat(storeId, new DateOnly(2026, 1, 15), outputQty: 20m, sumElapsed: 36000, elapsedCount: 20));
            await db.SaveChangesAsync();
        }

        var dto = await host.GetAsync<OverviewDto>($"{OverviewPath}?range=7d&date=2026-01-15");

        Assert.Equal(new DateOnly(2026, 1, 9), dto.FromDate);
        Assert.Equal(new DateOnly(2026, 1, 15), dto.ToDate);
        Assert.Equal(1400, dto.AvgProducedSeconds);

        // 窗口 = 01-09..01-15，只有 01-11（10 份）与 01-15（20 份）贡献 → 30 份
        Assert.Equal(30m, dto.ProducedTrend.Sum(point => point.ProducedQty));

        // 趋势固定近 7 个营业日（止于锚点日），无数据日补 0
        Assert.Equal(7, dto.ProducedTrend.Count);
        Assert.Equal(new DateOnly(2026, 1, 9), dto.ProducedTrend[0].Date);
        Assert.Equal(new DateOnly(2026, 1, 15), dto.ProducedTrend[^1].Date);
        Assert.Equal(10m, dto.ProducedTrend.Single(point => point.Date == new DateOnly(2026, 1, 11)).ProducedQty);
        Assert.Equal(600, dto.ProducedTrend.Single(point => point.Date == new DateOnly(2026, 1, 11)).AvgProducedSeconds);
        Assert.Equal(0m, dto.ProducedTrend.Single(point => point.Date == new DateOnly(2026, 1, 12)).ProducedQty);
        Assert.Null(dto.ProducedTrend.Single(point => point.Date == new DateOnly(2026, 1, 12)).AvgProducedSeconds);
    }

    [Fact]
    public async Task Single_day_comparison_uses_effective_days_or_fixed_seven_as_divisor()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var storeId = await StoreIdAsync(db);
            // 锚点 02-10；前 7 个营业日（02-03 ~ 02-09）里只有 3 天有数据：
            // 02-03 超时 30 份、02-05 / 02-07 超时 0 份 → 7 日均值分母：EffectiveDays=3 → 10；FixedSeven=7 → 30/7
            db.DailyStoreStats.AddRange(
                StoreStat(storeId, new DateOnly(2026, 2, 3), outputQty: 100m, timeoutQty: 30m),
                StoreStat(storeId, new DateOnly(2026, 2, 5), outputQty: 100m, timeoutQty: 0m),
                StoreStat(storeId, new DateOnly(2026, 2, 7), outputQty: 100m, timeoutQty: 0m),
                StoreStat(storeId, new DateOnly(2026, 2, 10), outputQty: 100m, timeoutQty: 20m));
            await db.SaveChangesAsync();
        }

        var effective = await host.GetAsync<OverviewDto>($"{OverviewPath}?range=today&date=2026-02-10");
        Assert.Equal("EffectiveDays", effective.Comparison.DivisorMode);
        Assert.Equal("SingleDay", effective.Comparison.Mode);
        Assert.Equal(3, effective.Comparison.Divisor);
        var effectiveTimeout = Metric(effective, "TimeoutCount");
        Assert.Equal(20m, effectiveTimeout.Current);
        Assert.Equal(10m, effectiveTimeout.Baseline);
        Assert.Equal(1.0m, effectiveTimeout.DeltaRate);

        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(config => config.Uid).FirstAsync();
            store.CompareDivisorMode = "FixedSeven";
            await db.SaveChangesAsync();
        }

        var fixedSeven = await host.GetAsync<OverviewDto>($"{OverviewPath}?range=today&date=2026-02-10");
        Assert.Equal("FixedSeven", fixedSeven.Comparison.DivisorMode);
        Assert.Equal(7, fixedSeven.Comparison.Divisor);
        var fixedTimeout = Metric(fixedSeven, "TimeoutCount");
        Assert.Equal(20m, fixedTimeout.Current);
        Assert.Equal(4.2857m, fixedTimeout.Baseline);
        Assert.Equal(3.6667m, fixedTimeout.DeltaRate);
    }

    [Fact]
    public async Task Range_comparison_uses_previous_equal_length_interval_totals()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var storeId = await StoreIdAsync(db);
            // range=5d @ 2026-02-10 → 当前 02-06..02-10；上一等长区间 02-01..02-05（N=5）
            db.DailyStoreStats.AddRange(
                StoreStat(storeId, new DateOnly(2026, 2, 3), outputQty: 100m, timeoutQty: 30m),
                StoreStat(storeId, new DateOnly(2026, 2, 5), outputQty: 100m, timeoutQty: 0m),
                StoreStat(storeId, new DateOnly(2026, 2, 7), outputQty: 100m, timeoutQty: 0m),
                StoreStat(storeId, new DateOnly(2026, 2, 10), outputQty: 100m, timeoutQty: 20m));
            await db.SaveChangesAsync();
        }

        var dto = await host.GetAsync<OverviewDto>($"{OverviewPath}?range=5d&date=2026-02-10");

        Assert.Equal("5d", dto.Range);
        Assert.Equal(new DateOnly(2026, 2, 6), dto.FromDate);
        Assert.Equal(new DateOnly(2026, 2, 10), dto.ToDate);
        Assert.Equal(20m, dto.TimeoutCount);
        Assert.Equal("Range", dto.Comparison.Mode);
        Assert.Equal(5, dto.Comparison.Divisor);
        var timeout = Metric(dto, "TimeoutCount");
        Assert.Equal(20m, timeout.Current);
        Assert.Equal(30m, timeout.Baseline);
        Assert.Equal(-0.3333m, timeout.DeltaRate);
    }

    [Fact]
    public async Task Three_month_range_covers_current_month_and_two_previous_months()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var storeId = await StoreIdAsync(db);
            db.DailyStoreStats.AddRange(
                StoreStat(storeId, new DateOnly(2026, 2, 28), outputQty: 999m, timeoutQty: 50m),
                StoreStat(storeId, new DateOnly(2026, 3, 1), outputQty: 10m, timeoutQty: 1m, cancelledQty: 2m, voidQty: 1m, voidAmount: 10m),
                StoreStat(storeId, new DateOnly(2026, 5, 20), outputQty: 20m, timeoutQty: 2m, cancelledQty: 3m, voidQty: 2m, voidAmount: 30m));
            await db.SaveChangesAsync();
        }

        var dto = await host.GetAsync<OverviewDto>($"{OverviewPath}?range=3m&date=2026-05-20");

        Assert.Equal(new DateOnly(2026, 3, 1), dto.FromDate);
        Assert.Equal(new DateOnly(2026, 5, 20), dto.ToDate);
        Assert.Equal(3m, dto.TimeoutCount);
        Assert.Equal(5m, dto.CancelledCount);
        Assert.Equal(3m, dto.VoidCount);
        Assert.Equal(40m, dto.VoidAmount);
    }

    [Fact]
    public async Task Void_kpi_uses_qty_not_row_count_and_amount_is_summed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var storeId = await StoreIdAsync(db);
            db.DailyStoreStats.Add(
                StoreStat(
                    storeId,
                    new DateOnly(2026, 4, 1),
                    outputQty: 100m,
                    totalQty: 120m,
                    timeoutCount: 5,
                    cancelledCount: 7,
                    voidCount: 9,
                    timeoutQty: 3m,
                    cancelledQty: 8m,
                    voidQty: 2.5m,
                    voidAmount: 88.88m));
            await db.SaveChangesAsync();
        }

        var dto = await host.GetAsync<OverviewDto>($"{OverviewPath}?range=today&date=2026-04-01");

        Assert.Equal(2.5m, dto.VoidCount);
        Assert.Equal(88.88m, dto.VoidAmount);
        Assert.Equal(0.025m, dto.VoidRate);
        Assert.Equal(8m, dto.CancelledCount);
        Assert.Equal(3m, dto.TimeoutCount);
        Assert.Equal(0.03m, dto.TimeoutRate);
    }

    [Fact]
    public async Task Station_load_returns_share_percent_from_station_dimension_only()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var storeId = await StoreIdAsync(db);
            var day = new DateOnly(2026, 3, 5);
            db.DailyDimStats.AddRange(
                DimStat(storeId, day, "Station", "st-hot", "热菜", 68m),
                DimStat(storeId, day, "Station", "st-cold", "凉菜", 32m),
                DimStat(storeId, day, "Item", "item-1", "宫保鸡丁", 500m),
                DimStat(storeId, day.AddDays(-1), "Station", "st-old", "昨天档口", 999m));
            await db.SaveChangesAsync();
        }

        var dto = await host.GetAsync<OverviewDto>($"{OverviewPath}?range=today&date=2026-03-05");

        Assert.Equal(2, dto.StationLoad.Count);
        Assert.Equal("热菜", dto.StationLoad[0].StationName);
        Assert.Equal("st-hot", dto.StationLoad[0].StationId);
        Assert.Equal(68m, dto.StationLoad[0].OutputQty);
        Assert.Equal(68.0m, dto.StationLoad[0].LoadPercent);
        Assert.Equal("凉菜", dto.StationLoad[1].StationName);
        Assert.Equal(32.0m, dto.StationLoad[1].LoadPercent);
    }

    [Fact]
    public async Task Alerts_count_cross_day_soldout_print_archive_and_outbox_deadletter()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var today = await BusinessDateAsync(host);

        await using (var db = host.CreateDbContext())
        {
            var storeId = await StoreIdAsync(db);
            var now = DateTimeOffset.Now;

            // 跨日未完成：把一行在制演示明细的营业日改到昨天
            var activeLine = await db.OrderDetails
                .Where(row => !row.IsDeleted && row.WorkflowStage == Kds.Core.Domain.Enums.WorkflowStage.Cook)
                .OrderBy(row => row.DetailId)
                .FirstAsync();
            activeLine.BusinessDate = today.AddDays(-1);
            activeLine.IsCrossDay = true;

            // 沽清：1 条 Requested 计 1；Active 不计
            db.SoldOutLogs.AddRange(
                SoldOut(storeId, today, "Requested", Guid.NewGuid()),
                SoldOut(storeId, today, "Active", Guid.NewGuid()));

            // 打印积压：Pending + Printing 计 2；Success 不计
            db.PrintJobs.AddRange(
                PrintJob(storeId, "Pending", "job-1"),
                PrintJob(storeId, "Printing", "job-2"),
                PrintJob(storeId, "Success", "job-3"));

            // 归档失败：Corrupted 计 1；Sealed 不计
            db.ArchiveVolumes.AddRange(
                ArchiveVolume(storeId, "2026-01", "Corrupted"),
                ArchiveVolume(storeId, "2026-02", "Sealed"));

            // Outbox 死信：DeadLetter 计 1；Pending 不计
            db.OutboxMessages.AddRange(
                Outbox(storeId, "DeadLetter", "outbox-dead"),
                Outbox(storeId, "Pending", "outbox-pending"));

            await db.SaveChangesAsync();
        }

        var dto = await host.GetAsync<OverviewDto>(OverviewPath);

        Assert.Equal(1, AlertCount(dto, "CrossDayOpen"));
        Assert.Equal(1, AlertCount(dto, "SoldOutPending"));
        Assert.Equal(2, AlertCount(dto, "PrintBacklog"));
        Assert.Equal(1, AlertCount(dto, "ArchiveFailed"));
        Assert.Equal(1, AlertCount(dto, "OutboxDeadLetter"));
    }

    [Fact]
    public async Task Empty_l3_tables_return_zero_kpis_and_seven_zero_filled_trend_points()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var today = await BusinessDateAsync(host);

        var dto = await host.GetAsync<OverviewDto>(OverviewPath);

        Assert.Equal("OK", dto.ErrorCode);
        Assert.Equal("today", dto.Range);
        Assert.Equal(today, dto.FromDate);
        Assert.Equal(today, dto.ToDate);
        Assert.False(dto.HasData);
        Assert.Null(dto.AvgProducedSeconds);
        Assert.Equal(0m, dto.TimeoutCount);
        Assert.Equal(0m, dto.TimeoutRate);
        Assert.Equal(0m, dto.CancelledCount);
        Assert.Equal(0m, dto.VoidCount);
        Assert.Equal(0m, dto.VoidAmount);
        Assert.Empty(dto.StationLoad);
        Assert.Equal(7, dto.ProducedTrend.Count);
        Assert.Equal(today.AddDays(-6), dto.ProducedTrend[0].Date);
        Assert.Equal(today, dto.ProducedTrend[^1].Date);
        Assert.All(dto.ProducedTrend, point =>
        {
            Assert.Equal(0m, point.ProducedQty);
            Assert.Null(point.AvgProducedSeconds);
        });
        Assert.Equal(6, dto.Alerts.Count);
        Assert.All(dto.Alerts.Take(5), alert => Assert.Equal(0, alert.Count));
        Assert.Equal("RoutingSelfCheckErrors", dto.Alerts[5].Type);
    }

    [Fact]
    public async Task Invalid_range_and_date_return_validation_failed_envelope()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using (var badRange = await host.Client.GetAsync($"{OverviewPath}?range=year"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badRange.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await badRange.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("InvalidRange", error.Reason);
        }

        using (var badDate = await host.Client.GetAsync($"{OverviewPath}?range=today&date=2026/01/01"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badDate.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await badDate.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("InvalidDate", error.Reason);
        }
    }

    private static async Task<string> StoreIdAsync(KdsDbContext db)
        => await db.StoreConfigs.OrderBy(config => config.Uid).Select(config => config.StoreId).FirstAsync();

    private static async Task<DateOnly> BusinessDateAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(config => config.Uid).FirstAsync();
        var local = DateTimeOffset.Now.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < store.BusinessDayStartHour ? date.AddDays(-1) : date;
    }

    private static MetricComparisonDto Metric(OverviewDto dto, string key)
        => dto.Comparison.Metrics.Single(metric => metric.Metric == key);

    private static int AlertCount(OverviewDto dto, string type)
        => dto.Alerts.Single(alert => alert.Type == type).Count;

    private static DailyStoreStat StoreStat(
        string storeId,
        DateOnly statDate,
        decimal outputQty,
        decimal totalQty = 0m,
        long sumElapsed = 0,
        int elapsedCount = 0,
        decimal timeoutQty = 0m,
        decimal cancelledQty = 0m,
        decimal voidQty = 0m,
        decimal voidAmount = 0m,
        int timeoutCount = 0,
        int cancelledCount = 0,
        int voidCount = 0,
        int avgElapsed = 0)
        => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            StatDate = statDate,
            TotalQty = totalQty,
            OutputQty = outputQty,
            SumElapsedSeconds = sumElapsed,
            ElapsedCount = elapsedCount,
            AvgElapsedSeconds = avgElapsed,
            TimeoutQty = timeoutQty,
            TimeoutCount = timeoutCount,
            CancelledQty = cancelledQty,
            CancelledCount = cancelledCount,
            VoidQty = voidQty,
            VoidCount = voidCount,
            VoidAmount = voidAmount,
            CreatedAt = DateTimeOffset.Now,
            CalcVersion = 1,
        };

    private static DailyDimStat DimStat(
        string storeId,
        DateOnly statDate,
        string dimension,
        string dimKey,
        string dimName,
        decimal outputQty)
        => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            StatDate = statDate,
            Dimension = dimension,
            DimKey = dimKey,
            DimNameSnapshot = dimName,
            OutputQty = outputQty,
            TotalQty = outputQty,
            CreatedAt = DateTimeOffset.Now,
            CalcVersion = 1,
        };

    private static SoldOutLog SoldOut(string storeId, DateOnly businessDate, string status, Guid dishItemId)
        => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            DishItemId = dishItemId,
            SoldOutType = "UntilManual",
            StartAt = DateTimeOffset.Now,
            Status = status,
            RequestedFrom = "Kds",
            BusinessDate = businessDate,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };

    private static PrintJob PrintJob(string storeId, string status, string idempotencyKey)
        => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            Trigger = "ItemFired",
            PrinterId = Guid.NewGuid(),
            RenderMode = "Image",
            ContentSnapshot = "{}",
            PrintIndex = 1,
            IdempotencyKey = idempotencyKey,
            Status = status,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };

    private static ArchiveVolume ArchiveVolume(string storeId, string volumeMonth, string status)
        => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            VolumeMonth = volumeMonth,
            Engine = "Sqlite",
            Status = status,
            CreatedAt = DateTimeOffset.Now,
            UpdatedAt = DateTimeOffset.Now,
        };

    private static OutboxMessage Outbox(string storeId, string status, string idempotencyKey)
        => new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            TargetKind = "Pos",
            EventType = "Item.Done",
            Payload = "{}",
            IdempotencyKey = idempotencyKey,
            Status = status,
            CreatedAt = DateTimeOffset.Now,
        };
}
