namespace Kds.Api.Tests;

using System.Text.Json;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Api.Health;
using Kds.Api.Hosting;
using Kds.Api.Maintenance;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 归档/营业日/日志-卡6：统一维护宿主 + 营业日切换 + 日志保留接 StoreConfig + DB 维护步 +
/// selfcheck <c>Logs</c> / <c>Database</c> 类。覆盖设计 <c>docs/Design/archive-businessday-logs.md</c>
/// §8.1–§8.5 / §10.2 / §10.6 与边界用例 B33 / B34 / B39 / B40。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），直调 <see cref="MaintenanceHostedService.EmitOnceAsync"/>
/// （确定性 <c>now</c>，不等 60s 定时器）。固定营业日 2026-12-16 / 17（+08:00），与测试宿主演示订单互不干扰。
/// </remarks>
public sealed class MaintenanceTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private static readonly DateOnly Day = new(2026, 12, 16);
    private static readonly DateOnly NextDay = new(2026, 12, 17);

    // ── B33 日志保留天数边界（FromStoreConfig 夹取 + selfcheck 告警）────────────────

    [Fact]
    public async Task B33_LogRetentionDays_6_is_clamped_to_7_and_selfcheck_warns()
    {
        var store = new StoreConfig { LogRetentionDays = 6, LogCompressAfterDays = 7, LogMaxTotalMb = 2048 };
        var apiOptions = new KdsApiOptions { ConnectionString = "Data Source=:memory:", LogsPath = CreateTempDirectory() };
        try
        {
            var options = KdsFileLoggerOptions.FromStoreConfig(store, apiOptions, TimeProvider.System);
            Assert.Equal(7, options.RetentionDays);
            Assert.Equal(6, options.RetentionDaysClampedFrom);
        }
        finally
        {
            DeleteDirectory(apiOptions.LogsPath!);
        }

        await using var host = await KdsApiTestHost.StartAsync();
        await UpdateStoreAsync(host, row => row.LogRetentionDays = 6);

        var health = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");
        var logs = health.Categories.Single(category => category.Category == "Logs");
        Assert.Contains(
            logs.Items,
            item => item.Code == "LogRetentionDaysClamped:6->7" && item.Level == "Warn" && item.Category == "Logs");
        Assert.True(logs.Warnings >= 1);
        Assert.Equal(0, logs.Errors);
    }

    [Fact]
    public void B33_LogRetentionDays_7_is_accepted_without_clamp()
    {
        var store = new StoreConfig { LogRetentionDays = 7 };
        var apiOptions = new KdsApiOptions { ConnectionString = "Data Source=:memory:", LogsPath = CreateTempDirectory() };
        try
        {
            var options = KdsFileLoggerOptions.FromStoreConfig(store, apiOptions, TimeProvider.System);
            Assert.Equal(7, options.RetentionDays);
            Assert.Null(options.RetentionDaysClampedFrom);
        }
        finally
        {
            DeleteDirectory(apiOptions.LogsPath!);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void B33_LogRetentionDays_zero_or_negative_falls_back_to_api_option_30(int configured)
    {
        var store = new StoreConfig { LogRetentionDays = configured };
        var apiOptions = new KdsApiOptions
        {
            ConnectionString = "Data Source=:memory:",
            LogsPath = CreateTempDirectory(),
            RetentionDays = 30,
        };
        try
        {
            var options = KdsFileLoggerOptions.FromStoreConfig(store, apiOptions, TimeProvider.System);
            Assert.Equal(30, options.RetentionDays);
            Assert.Null(options.RetentionDaysClampedFrom);
        }
        finally
        {
            DeleteDirectory(apiOptions.LogsPath!);
        }
    }

    /// <summary>
    /// B33：<c>LogRetentionDays=9999</c> 接受（不删未过期文件）。
    /// <para>
    /// PENDING-CONFIG-ENDPOINT（不跑）：<c>PUT /api/Admin/StoreConfig {LogRetentionDays:6}</c> →
    /// <c>400 VALIDATION_FAILED Reason=LogRetentionDaysTooSmall</c> 依赖配置写端点（Q4 另立卡），本卡只做运行期夹取。
    /// </para>
    /// </summary>
    [Fact]
    public void B33_LogRetentionDays_9999_is_accepted_and_keeps_unexpired_files()
    {
        var directory = CreateTempDirectory();
        try
        {
            var now = At(Day, 6, 30);
            var appDirectory = Path.Combine(directory, "app");
            Directory.CreateDirectory(appDirectory);
            var oldFile = Path.Combine(appDirectory, $"kds-app-{now.AddDays(-100):yyyyMMdd}.log");
            File.WriteAllText(oldFile, "old\n");

            var store = new StoreConfig { LogRetentionDays = 9999, LogCompressAfterDays = 0 };
            var apiOptions = new KdsApiOptions { ConnectionString = "Data Source=:memory:", LogsPath = directory };
            var options = KdsFileLoggerOptions.FromStoreConfig(store, apiOptions, TimeProvider.System);

            Assert.Equal(9999, options.RetentionDays);
            KdsLogMaintenance.RunOnce(options, now);

            Assert.True(File.Exists(oldFile), "RetentionDays=9999 must not delete files within 9999 days");
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    // ── B34 清理顺序 / 压缩 / 上限 / 幂等 + CrashLogRetentionDays=90 ────────────────

    [Fact]
    public void B34_FromStoreConfig_cleans_in_order_compresses_caps_and_is_idempotent()
    {
        var directory = CreateTempDirectory();
        try
        {
            var now = At(Day, 6, 30);
            var appDirectory = Path.Combine(directory, "app");
            var crashDirectory = Path.Combine(directory, "crash");
            Directory.CreateDirectory(appDirectory);
            Directory.CreateDirectory(crashDirectory);

            var expiredFile = Path.Combine(appDirectory, $"kds-app-{now.AddDays(-40):yyyyMMdd}.log");
            var compressFile = Path.Combine(appDirectory, $"kds-app-{now.AddDays(-20):yyyyMMdd}.log");
            var todayFile = Path.Combine(appDirectory, $"kds-app-{now:yyyyMMdd}.log");
            var crashRecentFile = Path.Combine(crashDirectory, $"kds-crash-{now.AddDays(-50):yyyyMMdd}.log");
            var crashExpiredFile = Path.Combine(crashDirectory, $"kds-crash-{now.AddDays(-95):yyyyMMdd}.log");

            File.WriteAllText(expiredFile, "expired\n");
            File.WriteAllText(compressFile, "compress-me\n");
            File.WriteAllText(todayFile, "today\n");
            File.WriteAllText(crashRecentFile, "crash-recent\n");
            File.WriteAllText(crashExpiredFile, "crash-expired\n");

            // CrashLogRetentionDays=0 → 兜底 apiOptions.CrashRetentionDays=90
            var store = new StoreConfig
            {
                LogRetentionDays = 30,
                LogCompressAfterDays = 7,
                LogMaxTotalMb = 2048,
                CrashLogRetentionDays = 0,
            };
            var apiOptions = new KdsApiOptions
            {
                ConnectionString = "Data Source=:memory:",
                LogsPath = directory,
                CrashRetentionDays = 90,
            };
            var options = KdsFileLoggerOptions.FromStoreConfig(store, apiOptions, TimeProvider.System);
            Assert.Equal(90, options.CrashRetentionDays);

            KdsLogMaintenance.RunOnce(options, now);

            Assert.False(File.Exists(expiredFile), "40 天前（>30）必须删除");
            Assert.False(File.Exists(compressFile), "20 天前（>7 压缩）原 .log 必须删除");
            Assert.True(File.Exists(todayFile), "当天文件必须保留");
            var zip = Path.Combine(directory, "archive", $"kds-app-{now.AddDays(-20):yyyyMMdd}.zip");
            Assert.True(File.Exists(zip), $"20 天前应压成 {zip}");
            Assert.True(File.Exists(crashRecentFile), "crash 50 天前（<=90）不删");
            Assert.False(File.Exists(crashExpiredFile), "crash 95 天前（>90）删除");

            // 连续 RunOnce 两次结果一致（幂等）
            KdsLogMaintenance.RunOnce(options, now);
            Assert.False(File.Exists(expiredFile));
            Assert.False(File.Exists(compressFile));
            Assert.True(File.Exists(todayFile));
            Assert.True(File.Exists(zip));
            Assert.True(File.Exists(crashRecentFile));
            Assert.False(File.Exists(crashExpiredFile));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    [Fact]
    public void B34_MaxTotalMb_cap_deletes_oldest_files_first_until_under_limit()
    {
        var directory = CreateTempDirectory();
        try
        {
            var now = At(Day, 6, 30);
            var appDirectory = Path.Combine(directory, "app");
            Directory.CreateDirectory(appDirectory);

            var oldest = Path.Combine(appDirectory, $"kds-app-{now.AddDays(-3):yyyyMMdd}.log");
            var newer = Path.Combine(appDirectory, $"kds-app-{now.AddDays(-1):yyyyMMdd}.log");
            var today = Path.Combine(appDirectory, $"kds-app-{now:yyyyMMdd}.log");
            File.WriteAllBytes(oldest, new byte[700 * 1024]);
            File.WriteAllBytes(newer, new byte[700 * 1024]);
            File.WriteAllBytes(today, new byte[100 * 1024]);

            var store = new StoreConfig
            {
                LogRetentionDays = 30,
                LogCompressAfterDays = 0,
                LogMaxTotalMb = 1,
            };
            var apiOptions = new KdsApiOptions { ConnectionString = "Data Source=:memory:", LogsPath = directory };
            var options = KdsFileLoggerOptions.FromStoreConfig(store, apiOptions, TimeProvider.System);
            Assert.Equal(0, options.CompressAfterDays);

            KdsLogMaintenance.RunOnce(options, now);

            Assert.False(File.Exists(oldest), "最老日期先删");
            Assert.True(File.Exists(newer), "删到 <= 上限即停");
            Assert.True(File.Exists(today));
            var total = new FileInfo(newer).Length + new FileInfo(today).Length;
            Assert.True(total <= 1024L * 1024L, $"total {total} must be <= 1MB");

            KdsLogMaintenance.RunOnce(options, now);
            Assert.False(File.Exists(oldest));
            Assert.True(File.Exists(newer));
            Assert.True(File.Exists(today));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    // ── B39 营业日切换幂等（同日 3 次拍 / 重启仅 1 行；营业日起点变更不回退）──────────

    [Fact]
    public async Task B39_Business_day_switch_is_idempotent_across_ticks_and_restart()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await UpdateStoreAsync(host, store =>
        {
            store.BusinessDayStartHour = 6;
            store.MaintenanceWindowStartMinute = 30;
            store.ArchiveEnabled = false;
            store.CrossDayHandleMode = "MarkOnly";
        });

        var service = host.Services.GetRequiredService<MaintenanceHostedService>();

        var first = await service.EmitOnceAsync(At(Day, 6, 30));
        Assert.True(first.SwitchWritten);
        Assert.Equal(Day, first.EffectiveToday);

        var second = await service.EmitOnceAsync(At(Day, 6, 31));
        var third = await service.EmitOnceAsync(At(Day, 6, 32));
        Assert.False(second.SwitchWritten);
        Assert.False(third.SwitchWritten);

        // 模拟宿主重启：全新 MaintenanceState（内存清零）→ 事实真源在 DB，标记仍在 → 不重复写
        await using (var db = host.CreateDbContext())
        {
            var freshService = new MaintenanceService(
                db,
                host.Options,
                new ConfigurationBuilder().Build(),
                TimeProvider.System,
                new MaintenanceState(),
                NullLogger<MaintenanceService>.Instance);
            var afterRestart = await freshService.RunOnceAsync(At(Day, 6, 40));
            Assert.False(afterRestart.SwitchWritten);
        }

        await using (var db = host.CreateDbContext())
        {
            var switches = await db.OperationLogs
                .AsNoTracking()
                .Where(log => log.Action == "BusinessDaySwitch")
                .ToListAsync();
            var single = Assert.Single(switches);
            Assert.Equal(Day, single.BusinessDate);
            Assert.Equal("System", single.OperatorName);
            Assert.Equal("Success", single.Result);
            Assert.StartsWith("init:", single.AfterState);
        }

        // 营业日起点 6 → 4：同营业日不再重复切换
        await UpdateStoreAsync(host, store => store.BusinessDayStartHour = 4);
        var sameDay = await service.EmitOnceAsync(At(Day, 23, 0));
        Assert.Equal(Day, sameDay.EffectiveToday);
        Assert.False(sameDay.SwitchWritten);

        // 新边界下 04:40 属于 NextDay（windowOpen = 新边界 04:00 + 30min）→ 正常切换一次（prev 记录上一营业日）
        var nextDay = await service.EmitOnceAsync(At(NextDay, 4, 40));
        Assert.Equal(NextDay, nextDay.EffectiveToday);
        Assert.True(nextDay.SwitchWritten);

        // 再把起点改回 6：05:30 现算回退到 Day，但 effectiveToday = max(现算, 最近标记) = NextDay → 不回退、不重复写
        await UpdateStoreAsync(host, store => store.BusinessDayStartHour = 6);
        var rollback = await service.EmitOnceAsync(At(NextDay, 5, 30));
        Assert.Equal(NextDay, rollback.EffectiveToday);
        Assert.False(rollback.SwitchWritten);
        Assert.True(rollback.IsEmpty);

        await using (var db = host.CreateDbContext())
        {
            var switches = await db.OperationLogs
                .AsNoTracking()
                .Where(log => log.Action == "BusinessDaySwitch")
                .ToListAsync();
            Assert.Equal(2, switches.Count);
            Assert.Equal(1, switches.Count(log => log.BusinessDate == Day));
            Assert.Equal(1, switches.Count(log => log.BusinessDate == NextDay));
            var secondSwitch = switches.Single(log => log.BusinessDate == NextDay);
            Assert.Equal("prev:2026-12-16;mode:MarkOnly", secondSwitch.AfterState);
        }
    }

    // ── B40 切换时点与窗口（06:15 不跑 / 06:30 只 P0/P1 / 07:00 P2+ / 在制明细闸）────

    [Fact]
    public async Task B40_Tick_window_runs_p0_p1_first_then_p2_plus_and_respects_active_detail_gate()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await UpdateStoreAsync(host, store =>
        {
            store.BusinessDayStartHour = 6;
            store.MaintenanceWindowStartMinute = 30;
            store.ArchiveEnabled = true;
        });

        var service = host.Services.GetRequiredService<MaintenanceHostedService>();
        var state = host.Services.GetRequiredService<MaintenanceState>();

        // 06:15 < windowOpen（06:30）→ 无动作
        var beforeWindow = await service.EmitOnceAsync(At(Day, 6, 15));
        Assert.True(beforeWindow.IsEmpty);
        Assert.Equal(Day, beforeWindow.EffectiveToday);
        Assert.False(beforeWindow.WindowOpen);
        Assert.Equal(0, await CountAsync(host, "BusinessDaySwitch", "Maintenance"));

        // 06:30 → 只 P0/P1（+P7 记录）；archiveGate（07:00）未到 → P2+ 不跑
        var opened = await service.EmitOnceAsync(At(Day, 6, 30));
        Assert.True(opened.SwitchWritten);
        Assert.True(opened.LogMaintenanceRan);
        Assert.False(opened.ArchiveGateOpen);
        Assert.False(opened.DbMaintenanceRan);
        Assert.True(opened.MaintenanceRecorded);
        Assert.Equal("P0,P1,P7", string.Join(",", opened.PhasesRun));

        // 07:00 → P2+ 跑（占位委托）+ P6；P0/P1 不重复
        var archiveTick = await service.EmitOnceAsync(At(Day, 7, 0));
        Assert.False(archiveTick.SwitchWritten);
        Assert.False(archiveTick.LogMaintenanceRan);
        Assert.True(archiveTick.ArchiveGateOpen);
        Assert.True(archiveTick.DbMaintenanceRan);
        Assert.True(archiveTick.MaintenanceRecorded);
        Assert.Equal("P2,P3,P4,P5,P6,P7", string.Join(",", archiveTick.PhasesRun));

        await using (var db = host.CreateDbContext())
        {
            var rows = await db.OperationLogs
                .AsNoTracking()
                .Where(log => log.Action == "Maintenance")
                .Select(log => new { log.AfterState, log.Result })
                .ToListAsync();
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, row => row.AfterState!.Contains("Switch:1;", StringComparison.Ordinal)
                && row.AfterState.Contains("Db:skip;", StringComparison.Ordinal));
            Assert.Contains(rows, row => row.AfterState!.Contains("Switch:0;", StringComparison.Ordinal)
                && row.AfterState.Contains("Db:checkpoint", StringComparison.Ordinal));
            Assert.All(rows, row => Assert.Equal("Success", row.Result));
        }

        // 本营业日有在制明细（Prep）→ P2+ 跳过，RetrySeconds（300s）后重试
        await SeedPrepDetailAsync(host, Day);
        var blocked = await service.EmitOnceAsync(At(Day, 7, 5));
        Assert.True(blocked.ArchiveSkippedForActiveDetails);
        Assert.False(blocked.ArchiveGateOpen);
        Assert.False(blocked.DbMaintenanceRan);
        Assert.True(blocked.IsEmpty);
        Assert.Equal(At(Day, 7, 10), state.RetryAfter);
        Assert.Equal(2, await CountAsync(host, "Maintenance"));

        // 重试间隔内不再尝试
        var withinRetry = await service.EmitOnceAsync(At(Day, 7, 6));
        Assert.True(withinRetry.ArchiveSkippedForRetry);
        Assert.True(withinRetry.IsEmpty);
        Assert.Equal(At(Day, 7, 10), state.RetryAfter);

        // 过 RetryAfter 再试：在制明细仍在 → 继续跳过并顺延重试时刻
        var retried = await service.EmitOnceAsync(At(Day, 7, 11));
        Assert.True(retried.ArchiveSkippedForActiveDetails);
        Assert.Equal(At(Day, 7, 16), state.RetryAfter);
        Assert.Equal(2, await CountAsync(host, "Maintenance"));

        // 05:00（deadline = 次日 05:00）→ 本营业日不跑重阶段（P0 已做过，不补跑）
        var pastDeadline = await service.EmitOnceAsync(At(NextDay, 5, 0));
        Assert.Equal(Day, pastDeadline.EffectiveToday);
        Assert.True(pastDeadline.PastDeadline);
        Assert.True(pastDeadline.IsEmpty);
        Assert.Equal(1, await CountAsync(host, "BusinessDaySwitch"));
        Assert.Equal(2, await CountAsync(host, "Maintenance"));
    }

    // ── selfcheck Logs / Database 类 ───────────────────────────────────────────────

    [Fact]
    public async Task SelfCheck_appends_Logs_and_Database_categories_and_reports_db_warnings()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var baseline = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");

        // 路由自检-卡4+卡7（设计 §8.3 / §8.1）：类别清单 = HealthSelfCheckAggregator.CategoryOrder 全等（固定 8 类顺序）
        Assert.Equal(
            HealthSelfCheckAggregator.CategoryOrder,
            baseline.Categories.Select(category => category.Category).ToArray());
        var logs = baseline.Categories.Single(category => category.Category == "Logs");
        Assert.Equal(0, logs.Errors);
        var database = baseline.Categories.Single(category => category.Category == "Database");
        Assert.Equal(0, database.Errors);
        Assert.DoesNotContain(database.Items, item => item.Code.StartsWith("MaintenanceLastFailed", StringComparison.Ordinal));

        // logs 总大小超 LogMaxTotalMb → Warn LogDirSizeOverLimit:{mb}/{limit}
        var logsRoot = KdsFileLoggerOptions.FromApiOptions(host.Options).LogsRoot;
        var appDirectory = Path.Combine(logsRoot, "app");
        Directory.CreateDirectory(appDirectory);
        var bigFile = Path.Combine(appDirectory, $"kds-app-{DateTime.Now:yyyyMMdd}-selfcheck.log");
        try
        {
            await UpdateStoreAsync(host, row => row.LogMaxTotalMb = 1);
            File.WriteAllBytes(bigFile, new byte[1200 * 1024]);
            var withSizeWarn = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");
            var logsWithWarn = withSizeWarn.Categories.Single(category => category.Category == "Logs");
            Assert.Contains(
                logsWithWarn.Items,
                item => item.Code.StartsWith("LogDirSizeOverLimit:", StringComparison.Ordinal) && item.Level == "Warn");
        }
        finally
        {
            if (File.Exists(bigFile))
            {
                File.Delete(bigFile);
            }
        }

        // 最近维护记录 Result=Rejected → Warn MaintenanceLastFailed:{code}
        await using (var db = host.CreateDbContext())
        {
            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = (await db.StoreConfigs.AsNoTracking().FirstAsync()).StoreId,
                OperatorName = "System",
                Action = "Maintenance",
                Result = "Rejected",
                Remark = "ARCHIVE_WRITE_FAILED",
                AfterState = "Switch:0;CrossDay:0/0;Archive:0/0;Log:0/0;Db:skip;ElapsedMs:1",
                BusinessDate = Day,
                OccurredAt = At(Day, 7, 0),
                CreatedAt = At(Day, 7, 0),
            });
            await db.SaveChangesAsync();
        }

        var withFailure = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");
        var databaseWithWarn = withFailure.Categories.Single(category => category.Category == "Database");
        Assert.Contains(
            databaseWithWarn.Items,
            item => item.Code == "MaintenanceLastFailed:ARCHIVE_WRITE_FAILED" && item.Level == "Warn");
        Assert.True(databaseWithWarn.Warnings >= 1);
    }

    // ── 辅助 ──────────────────────────────────────────────────────────────────────

    private static DateTimeOffset At(DateOnly date, int hour, int minute)
        => new(date.Year, date.Month, date.Day, hour, minute, 0, Offset);

    private static async Task UpdateStoreAsync(KdsApiTestHost host, Action<StoreConfig> mutate)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        mutate(store);
        await db.SaveChangesAsync();
    }

    private static async Task<int> CountAsync(KdsApiTestHost host, params string[] actions)
    {
        await using var db = host.CreateDbContext();
        return await db.OperationLogs.AsNoTracking().CountAsync(log => actions.Contains(log.Action));
    }

    private static async Task SeedPrepDetailAsync(KdsApiTestHost host, DateOnly businessDate)
    {
        await using var db = host.CreateDbContext();
        var storeId = (await db.StoreConfigs.AsNoTracking().FirstAsync()).StoreId;
        var dish = await db.DishItems.AsNoTracking().FirstAsync();
        var orderId = Guid.NewGuid();
        var tableId = Guid.NewGuid();
        var createdAt = At(businessDate, 8, 0);
        db.OrderHeaders.Add(new OrderHeader
        {
            OrderId = orderId,
            StoreId = storeId,
            PosOrderNo = "M-B40-001",
            OrderType = OrderType.DineIn,
            GuestCount = 2,
            TableUids = tableId.ToString("D"),
            PosSource = "Tests",
            IsSharedTable = false,
            IsHeld = false,
            OrderCreateTime = createdAt,
            ReceivedAt = createdAt,
            BusinessDate = businessDate,
            OrderStatus = OrderStatus.Normal,
            Version = 1,
            CreatedAt = createdAt,
            CreatedBy = "Tests",
            UpdatedAt = createdAt,
            UpdatedBy = "Tests",
        });
        db.OrderDetails.Add(new OrderDetail
        {
            DetailId = Guid.NewGuid(),
            OrderId = orderId,
            TableId = tableId,
            LineNo = 1,
            DishItemId = dish.Uid,
            DishName = dish.ItemName,
            Qty = 1m,
            CompletedQty = 0m,
            CancelledQty = 0m,
            QtyStepSnapshot = 1m,
            Unit = "份",
            TableNo = "T01",
            TableSortOrder = 1,
            IsGift = false,
            GiftQty = 0m,
            IsCancel = false,
            IsRemind = false,
            IsTimeout = false,
            RemindCount = 0,
            VoidQty = 0m,
            WorkflowStage = WorkflowStage.Prep,
            StageStatus = StageStatus.Waiting,
            StagePathSnapshot = "Prep,Cook,Expo",
            StatusUpdatedAt = createdAt,
            TotalWaitBeginTime = createdAt,
            TotalTimeoutSeconds = 900,
            TotalTimeoutSource = TimeoutSource.Store,
            BusinessDate = businessDate,
            MealPeriod = MealPeriod.Breakfast,
            Version = 1,
            CreatedAt = createdAt,
            CreatedBy = "Tests",
            UpdatedAt = createdAt,
            UpdatedBy = "Tests",
            IsDeleted = false,
        });
        await db.SaveChangesAsync();
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-maint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
