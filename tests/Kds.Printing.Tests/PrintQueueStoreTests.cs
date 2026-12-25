namespace Kds.Printing.Tests;

using Kds.Printing.Queue;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 队列存取层单测（真 SQLite 临时库 + 真迁移 + 真种子；设计 §8.1）：
/// claim 原子性（并发只 1 条）/ 优先级 / BusyKey 串行化 / 退避 / 清空队列 / 租约回收 / 备打切换 / 回执 / 60 天清理。
/// 每个断言均落在「正 + 反」两侧（边界值 / 不该动的行）。
/// </summary>
public sealed class PrintQueueStoreTests
{
    private static readonly DateTimeOffset T0 = PrintQueueTestDb.BaseTime;

    private static readonly Guid PrinterA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid PrinterB = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000002");
    private static readonly Guid PrinterC = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000003");

    private static async Task<ClaimedPrintJob?> ClaimAsync(IPrintQueueStore store, DateTimeOffset now)
    {
        var storeId = await store.ResolveStoreIdAsync();
        Assert.Equal(PrintQueueTestDb.StoreId, storeId);
        var printers = await store.LoadPrintersAsync(storeId!, CancellationToken.None);
        return await store.ClaimNextAsync(storeId!, printers, now, CancellationToken.None);
    }

    // ── claim 原子性 ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Claim_is_atomic_under_concurrency_only_one_winner()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA);
        var jobUid = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(jobUid, PrinterA));

        var now = T0.AddSeconds(30);
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() => ClaimAsync(store, now))).ToArray();
        var results = await Task.WhenAll(tasks);

        var claims = results.Where(r => r is not null).ToList();
        var winner = Assert.Single(claims);
        Assert.Equal(jobUid, winner!.Uid);
        Assert.Equal(PrinterA, winner.PrinterId);

        // 落库：只有 1 条 Printing，LeaseUntil = now + 120s，UpdatedAt = now
        var row = await db.FindJobAsync(jobUid);
        Assert.NotNull(row);
        Assert.Equal(PrintJobStatuses.Printing, row!.Status);
        Assert.Equal(now.AddSeconds(120), row.LeaseUntil);
        Assert.Equal(now, row.UpdatedAt);
    }

    [Fact]
    public async Task Claim_orders_by_priority_desc_then_created_at_asc()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        // 三台不同端口（BusyKey 互不冲突），只验证排序口径
        var printer1 = Guid.NewGuid();
        var printer2 = Guid.NewGuid();
        var printer3 = Guid.NewGuid();
        await db.AddPrinterAsync(printer1, name: "P1", port: 9101);
        await db.AddPrinterAsync(printer2, name: "P2", port: 9102);
        await db.AddPrinterAsync(printer3, name: "P3", port: 9103);

        var lowPriorityEarlier = Guid.NewGuid();      // 40，最早
        var highPriorityLater = Guid.NewGuid();       // 80，最晚
        var highPriorityEarlier = Guid.NewGuid();     // 80，最早
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(lowPriorityEarlier, printer3, priority: 40, createdAt: T0),
            PrintQueueTestDb.BuildJob(highPriorityLater, printer2, priority: 80, createdAt: T0.AddSeconds(3)),
            PrintQueueTestDb.BuildJob(highPriorityEarlier, printer1, priority: 80, createdAt: T0.AddSeconds(1)),
        ]);

        var now = T0.AddSeconds(60);
        Assert.Equal(highPriorityEarlier, (await ClaimAsync(store, now))!.Uid);
        Assert.Equal(highPriorityLater, (await ClaimAsync(store, now))!.Uid);
        Assert.Equal(lowPriorityEarlier, (await ClaimAsync(store, now))!.Uid);
        Assert.Null(await ClaimAsync(store, now));   // 没有第 4 条
    }

    [Fact]
    public async Task Claim_ignores_terminal_direct_jobs()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA);

        // 反：终端直连任务（ExecutorTerminalId 非空）不归 MasterDirect 领取
        var terminalJob = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(terminalJob, PrinterA, executorTerminalId: Guid.NewGuid()));

        Assert.Null(await ClaimAsync(store, T0.AddSeconds(10)));

        var row = await db.FindJobAsync(terminalJob);
        Assert.Equal(PrintJobStatuses.Pending, row!.Status);
        Assert.Null(row.LeaseUntil);

        // 正：同库 MasterDirect 任务照常领到
        var masterJob = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(masterJob, PrinterA, priority: 10));
        Assert.Equal(masterJob, (await ClaimAsync(store, T0.AddSeconds(10)))!.Uid);
    }

    // ── BusyKey 串行化 ────────────────────────────────────────────────────────

    [Fact]
    public async Task Busy_key_network_blocks_same_host_port_but_not_other_port()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        // 两台 PrinterConfig 指同一台网络机（同 host:port → 同一 BusyKey）
        await db.AddPrinterAsync(PrinterA, name: "A", host: "192.168.1.50", port: 9100);
        await db.AddPrinterAsync(PrinterB, name: "B", host: "192.168.1.50", port: 9100);
        // 第三台不同端口 → 不同 BusyKey
        await db.AddPrinterAsync(PrinterC, name: "C", host: "192.168.1.50", port: 9101);

        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();
        var jobC = Guid.NewGuid();
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(jobA, PrinterA, priority: 80, createdAt: T0),
            PrintQueueTestDb.BuildJob(jobB, PrinterB, priority: 80, createdAt: T0.AddSeconds(1)),
            PrintQueueTestDb.BuildJob(jobC, PrinterC, priority: 40, createdAt: T0.AddSeconds(2)),
        ]);

        var now = T0.AddSeconds(30);
        Assert.Equal(jobA, (await ClaimAsync(store, now))!.Uid);       // 先领 A → A 的 BusyKey 占住

        // 反：同 BusyKey 的 B 被串行化挡住，领单循环继续下一候选 → 正：不同 BusyKey 的 C 照常领到
        Assert.Equal(jobC, (await ClaimAsync(store, now))!.Uid);
        var rowB = await db.FindJobAsync(jobB);
        Assert.Equal(PrintJobStatuses.Pending, rowB!.Status);

        // 反：A（9100）与 C（9101）都在途 → 只剩被挡的 B → 无候选可领
        Assert.Null(await ClaimAsync(store, now));

        // 先领的 A 完成后（Success），B 才可领
        Assert.True(await store.MarkSuccessAsync(jobA, PrinterA, 100, now));
        Assert.Equal(jobB, (await ClaimAsync(store, now))!.Uid);
    }

    [Fact]
    public async Task Busy_key_usb_is_per_device_uid()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA, name: "USB-1", connectionType: "Usb", host: null, port: null);
        await db.AddPrinterAsync(PrinterB, name: "USB-2", connectionType: "Usb", host: null, port: null);

        var jobA = Guid.NewGuid();
        var jobB = Guid.NewGuid();
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(jobA, PrinterA, priority: 80),
            PrintQueueTestDb.BuildJob(jobB, PrinterB, priority: 80, createdAt: T0.AddSeconds(1)),
        ]);

        var now = T0.AddSeconds(30);
        Assert.Equal(jobA, (await ClaimAsync(store, now))!.Uid);
        // 反：另一台 USB 设备 BusyKey 不同（DEV:{PrinterUid}）→ 不受影响
        Assert.Equal(jobB, (await ClaimAsync(store, now))!.Uid);
    }

    // ── 退避（claim 谓词） ─────────────────────────────────────────────────────

    [Fact]
    public async Task Backoff_blocks_pending_until_due_but_fresh_job_claims_immediately()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA, port: 9100);
        await db.AddPrinterAsync(PrinterB, port: 9101);

        // 新单（RetryCount=0）：不退避，立即可领
        var fresh = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(fresh, PrinterA, priority: 40, createdAt: T0, updatedAt: T0));
        Assert.Equal(fresh, (await ClaimAsync(store, T0))!.Uid);

        // 退避中的单：RetryCount=2 → 15s（另一台打印机，不受上一条 Printing 的 BusyKey 影响）
        var backingOff = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            backingOff,
            PrinterB,
            priority: 80,
            retryCount: 2,
            createdAt: T0,
            updatedAt: T0.AddSeconds(10)));   // 退避到期 = T0+25s

        Assert.Null(await ClaimAsync(store, T0.AddSeconds(24)));          // 反：差 1 秒不放行
        Assert.Equal(backingOff, (await ClaimAsync(store, T0.AddSeconds(25)))!.Uid);   // 正：到点放行（<=）
    }

    [Fact]
    public void Backoff_table_matches_design()
    {
        Assert.Equal(TimeSpan.FromSeconds(0), PrintQueueRules.BackoffFor(0));
        Assert.Equal(TimeSpan.FromSeconds(5), PrintQueueRules.BackoffFor(1));
        Assert.Equal(TimeSpan.FromSeconds(15), PrintQueueRules.BackoffFor(2));
        Assert.Equal(TimeSpan.FromSeconds(45), PrintQueueRules.BackoffFor(3));
        Assert.Equal(TimeSpan.FromSeconds(120), PrintQueueRules.BackoffFor(4));
        Assert.Equal(TimeSpan.FromSeconds(300), PrintQueueRules.BackoffFor(5));
        Assert.Equal(5, PrintQueueRules.MaxRetryCount);
        Assert.Equal(TimeSpan.FromSeconds(120), PrintQueueRules.LeaseDuration);
        Assert.Equal(TimeSpan.FromSeconds(15), PrintQueueRules.SweepInterval);
        Assert.Equal(TimeSpan.FromSeconds(60), PrintQueueRules.FallbackDelay);
        Assert.Equal(TimeSpan.FromDays(60), PrintQueueRules.RetentionAge);
    }

    // ── 清空队列 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Clear_queue_cancels_older_pending_and_claims_newer()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        var clearedAt = T0.AddSeconds(100);
        await db.AddPrinterAsync(PrinterA, queueClearedAt: clearedAt);

        var olderPending = Guid.NewGuid();      // CreatedAt < T → 就地 Cancelled
        var equalPending = Guid.NewGuid();      // CreatedAt == T → 视为不早于清空点，照常出单（B26）
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(olderPending, PrinterA, priority: 80, createdAt: clearedAt.AddSeconds(-1)),
            PrintQueueTestDb.BuildJob(equalPending, PrinterA, priority: 40, createdAt: clearedAt),
        ]);

        var now = clearedAt.AddSeconds(5);
        var claimed = await ClaimAsync(store, now);

        // 正：老单被就地作废（不删行），继续下一候选拿到新单
        Assert.Equal(equalPending, claimed!.Uid);
        var older = await db.FindJobAsync(olderPending);
        Assert.Equal(PrintJobStatuses.Cancelled, older!.Status);
        Assert.Equal(PrintJobErrorCodes.QueueCleared, older.ErrorCode);
        Assert.Equal(now, older.UpdatedAt);
        Assert.Null(older.LeaseUntil);

        // 反：新单正常工作（Printing），没被误杀
        var equal = await db.FindJobAsync(equalPending);
        Assert.Equal(PrintJobStatuses.Printing, equal!.Status);
        Assert.Null(equal.ErrorCode);
    }

    [Fact]
    public async Task Clear_queue_does_not_touch_in_flight_or_other_printer()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        var clearedAt = T0.AddSeconds(100);
        await db.AddPrinterAsync(PrinterA, queueClearedAt: clearedAt);
        await db.AddPrinterAsync(PrinterB, port: 9101);   // 另一台没清空（不同 BusyKey）

        // 在途 Printing（早于清空点）不受影响；另一台打印机的老 Pending 不受影响
        var inFlight = Guid.NewGuid();
        var otherPrinterJob = Guid.NewGuid();
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(
                inFlight,
                PrinterA,
                status: PrintJobStatuses.Printing,
                priority: 100,
                createdAt: clearedAt.AddSeconds(-10),
                updatedAt: clearedAt.AddSeconds(-9),
                leaseUntil: clearedAt.AddSeconds(60)),
            PrintQueueTestDb.BuildJob(otherPrinterJob, PrinterB, priority: 80, createdAt: clearedAt.AddSeconds(-10)),
        ]);

        var now = clearedAt.AddSeconds(5);
        var claimed = await ClaimAsync(store, now);

        // 正：另一台打印机的老 Pending 照常出单
        Assert.Equal(otherPrinterJob, claimed!.Uid);

        // 反：在途任务保持 Printing + 租约原样（允许其完成回执）
        var inFlightRow = await db.FindJobAsync(inFlight);
        Assert.Equal(PrintJobStatuses.Printing, inFlightRow!.Status);
        Assert.Equal(clearedAt.AddSeconds(60), inFlightRow.LeaseUntil);
        Assert.Null(inFlightRow.ErrorCode);
    }

    // ── 租约回收（sweep） ──────────────────────────────────────────────────────

    [Fact]
    public async Task Sweep_recovers_only_expired_printing_leases()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA);

        var expired = Guid.NewGuid();
        var active = Guid.NewGuid();
        var done = Guid.NewGuid();
        var now = T0.AddSeconds(200);
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(
                expired,
                PrinterA,
                status: PrintJobStatuses.Printing,
                retryCount: 1,
                leaseUntil: now.AddSeconds(-1),
                createdAt: T0,
                updatedAt: T0.AddSeconds(150)),
            PrintQueueTestDb.BuildJob(
                active,
                PrinterA,
                status: PrintJobStatuses.Printing,
                leaseUntil: now.AddSeconds(10),
                createdAt: T0,
                updatedAt: T0),
            PrintQueueTestDb.BuildJob(
                done,
                PrinterA,
                status: PrintJobStatuses.Success,
                createdAt: T0,
                updatedAt: T0,
                completedAt: T0.AddSeconds(5)),
        ]);

        var recovered = await store.RecoverExpiredLeasesAsync(now);

        Assert.Equal(1, recovered);
        var expiredRow = await db.FindJobAsync(expired);
        Assert.Equal(PrintJobStatuses.Failed, expiredRow!.Status);
        Assert.Equal(2, expiredRow.RetryCount);
        Assert.Equal(PrintJobErrorCodes.LeaseExpired, expiredRow.ErrorCode);
        Assert.Null(expiredRow.LeaseUntil);
        Assert.Equal(now, expiredRow.UpdatedAt);

        // 反：未过期租约与已成功任务都不动
        var activeRow = await db.FindJobAsync(active);
        Assert.Equal(PrintJobStatuses.Printing, activeRow!.Status);
        Assert.Equal(now.AddSeconds(10), activeRow.LeaseUntil);
        var doneRow = await db.FindJobAsync(done);
        Assert.Equal(PrintJobStatuses.Success, doneRow!.Status);
        Assert.Null(doneRow.ErrorCode);
    }

    [Fact]
    public async Task Sweep_lease_recovery_marks_dead_letter_at_retry_limit()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA);

        var lastChance = Guid.NewGuid();
        var now = T0.AddSeconds(500);
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            lastChance,
            PrinterA,
            status: PrintJobStatuses.Printing,
            retryCount: 4,
            leaseUntil: now.AddSeconds(-5),
            createdAt: T0,
            updatedAt: now.AddSeconds(-130)));

        Assert.Equal(1, await store.RecoverExpiredLeasesAsync(now));

        var row = await db.FindJobAsync(lastChance);
        Assert.Equal(PrintJobStatuses.DeadLetter, row!.Status);
        Assert.Equal(5, row.RetryCount);
        Assert.Equal(PrintJobErrorCodes.LeaseExpired, row.ErrorCode);
        Assert.Null(row.LeaseUntil);

        // 反：DeadLetter 不会被退避提升回 Pending
        Assert.Equal(0, await store.PromoteRetryableFailedAsync(now.AddHours(1)));
        Assert.Equal(PrintJobStatuses.DeadLetter, (await db.FindJobAsync(lastChance))!.Status);
    }

    // ── 重试退避（Failed → Pending） ───────────────────────────────────────────

    [Fact]
    public async Task Sweep_promotes_failed_retry_only_after_backoff_due()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA);

        var failedAt = T0.AddSeconds(100);
        var retryable = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            retryable,
            PrinterA,
            status: PrintJobStatuses.Failed,
            retryCount: 1,
            errorCode: PrintJobErrorCodes.PrinterOffline,
            createdAt: T0,
            updatedAt: failedAt));   // 退避 5s → 到期 = failedAt+5

        // 反：未到期不提升
        await store.SwitchToFallbackAsync(failedAt.AddSeconds(4));
        Assert.Equal(0, await store.PromoteRetryableFailedAsync(failedAt.AddSeconds(4)));
        Assert.Equal(PrintJobStatuses.Failed, (await db.FindJobAsync(retryable))!.Status);

        // 正：到点（UpdatedAt + Backoff <= now）→ Pending，且 UpdatedAt 保留失败时刻（领单不再二次等待）
        Assert.Equal(1, await store.PromoteRetryableFailedAsync(failedAt.AddSeconds(5)));
        var promoted = await db.FindJobAsync(retryable);
        Assert.Equal(PrintJobStatuses.Pending, promoted!.Status);
        Assert.Equal(failedAt, promoted.UpdatedAt);

        // 提升后可立即 claim（同一退避谓词放行）
        var claimed = await ClaimAsync(store, failedAt.AddSeconds(5));
        Assert.Equal(retryable, claimed!.Uid);
    }

    [Fact]
    public async Task Sweep_promotion_skips_failed_with_retry_not_due()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA);

        var failedAt = T0.AddSeconds(10);
        var job3 = Guid.NewGuid();   // RetryCount=3 → 退避 45s
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            job3,
            PrinterA,
            status: PrintJobStatuses.Failed,
            retryCount: 3,
            createdAt: T0,
            updatedAt: failedAt));

        Assert.Equal(0, await store.PromoteRetryableFailedAsync(failedAt.AddSeconds(44)));
        Assert.Equal(PrintJobStatuses.Failed, (await db.FindJobAsync(job3))!.Status);
        Assert.Equal(1, await store.PromoteRetryableFailedAsync(failedAt.AddSeconds(45)));
        Assert.Equal(PrintJobStatuses.Pending, (await db.FindJobAsync(job3))!.Status);
    }

    // ── 备打切换 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Sweep_switches_failed_job_to_enabled_fallback_after_60s()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterB, name: "备打机");
        await db.AddPrinterAsync(PrinterA, name: "主打印机", fallbackPrinterId: PrinterB);

        var failedAt = T0.AddSeconds(10);
        var jobUid = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            jobUid,
            PrinterA,
            status: PrintJobStatuses.Failed,
            retryCount: 1,
            createdAt: T0,
            updatedAt: failedAt));

        var switchAt = failedAt.AddSeconds(60);

        // 反：差 1 秒（59s）不切换
        Assert.Equal(0, await store.SwitchToFallbackAsync(switchAt.AddSeconds(-1)));
        var before = await db.FindJobAsync(jobUid);
        Assert.Null(before!.LastPrinterId);
        Assert.Equal(PrinterA, before.PrinterId);

        // 正：满 60s（<=）切换：LastPrinterId=备打、Status=Pending、UpdatedAt=now，PrinterId 不动
        Assert.Equal(1, await store.SwitchToFallbackAsync(switchAt));
        var after = await db.FindJobAsync(jobUid);
        Assert.Equal(PrinterB, after!.LastPrinterId);
        Assert.Equal(PrinterA, after.PrinterId);
        Assert.Equal(PrintJobStatuses.Pending, after.Status);
        Assert.Equal(switchAt, after.UpdatedAt);
        Assert.Equal(1, after.RetryCount);
    }

    [Fact]
    public async Task Fallback_switch_requires_enabled_available_fallback_and_no_repeat()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterB, name: "停用的备打", isEnabled: false);
        await db.AddPrinterAsync(PrinterC, name: "已删的备打", isDeleted: true);
        await db.AddPrinterAsync(PrinterA, name: "备打不可用的主打印机", fallbackPrinterId: PrinterB);
        var printerNoFallback = Guid.NewGuid();
        await db.AddPrinterAsync(printerNoFallback, name: "无备打");
        var printerDeletedFallback = Guid.NewGuid();
        await db.AddPrinterAsync(printerDeletedFallback, name: "备打已删", fallbackPrinterId: PrinterC);

        var failedAt = T0.AddSeconds(10);
        var jobDisabledFallback = Guid.NewGuid();
        var jobNoFallback = Guid.NewGuid();
        var jobDeletedFallback = Guid.NewGuid();
        var jobAlreadyOnFallback = Guid.NewGuid();
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(jobDisabledFallback, PrinterA, status: PrintJobStatuses.Failed, retryCount: 1, updatedAt: failedAt),
            PrintQueueTestDb.BuildJob(jobNoFallback, printerNoFallback, status: PrintJobStatuses.Failed, retryCount: 1, updatedAt: failedAt),
            PrintQueueTestDb.BuildJob(jobDeletedFallback, printerDeletedFallback, status: PrintJobStatuses.Failed, retryCount: 1, updatedAt: failedAt),
            // 已在备打上再次失败：不再切换（备打也失败走正常重试至 DeadLetter）
            PrintQueueTestDb.BuildJob(jobAlreadyOnFallback, PrinterA, status: PrintJobStatuses.Failed, retryCount: 2, updatedAt: failedAt, lastPrinterId: PrinterB),
        ]);

        var switchAt = failedAt.AddSeconds(120);
        Assert.Equal(0, await store.SwitchToFallbackAsync(switchAt));

        Assert.Null((await db.FindJobAsync(jobDisabledFallback))!.LastPrinterId);
        Assert.Null((await db.FindJobAsync(jobNoFallback))!.LastPrinterId);
        Assert.Null((await db.FindJobAsync(jobDeletedFallback))!.LastPrinterId);
        Assert.Equal(PrinterB, (await db.FindJobAsync(jobAlreadyOnFallback))!.LastPrinterId);

        // 反：RetryCount=0（从未失败）不切换
        var fallbackAvailable = Guid.NewGuid();
        await db.AddPrinterAsync(fallbackAvailable, name: "可用备打", isEnabled: true, isDeleted: false);
        var printerZeroRetry = Guid.NewGuid();
        await db.AddPrinterAsync(printerZeroRetry, name: "零重试主打印机", fallbackPrinterId: fallbackAvailable);
        var zeroRetry = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            zeroRetry,
            printerZeroRetry,
            status: PrintJobStatuses.Failed,
            retryCount: 0,
            updatedAt: failedAt));
        Assert.Equal(0, await store.SwitchToFallbackAsync(switchAt));
        Assert.Null((await db.FindJobAsync(zeroRetry))!.LastPrinterId);
    }

    // ── 回执（Success / Failed / DeadLetter） ──────────────────────────────────

    [Fact]
    public async Task Mark_success_writes_receipt_fields_and_requires_printing_state()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterB, name: "备打机");
        await db.AddPrinterAsync(PrinterA, fallbackPrinterId: PrinterB);

        var printing = Guid.NewGuid();
        var pending = Guid.NewGuid();
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(
                printing,
                PrinterA,
                status: PrintJobStatuses.Printing,
                lastPrinterId: PrinterB,
                errorCode: PrintJobErrorCodes.PrinterOffline,
                errorMessage: "旧错误",
                leaseUntil: T0.AddSeconds(120),
                updatedAt: T0),
            PrintQueueTestDb.BuildJob(pending, PrinterA, status: PrintJobStatuses.Pending),
        ]);

        var doneAt = T0.AddSeconds(20);

        // 反：非 Printing 行条件 UPDATE 不命中
        Assert.False(await store.MarkSuccessAsync(pending, PrinterA, 10, doneAt));
        Assert.Equal(PrintJobStatuses.Pending, (await db.FindJobAsync(pending))!.Status);

        // 正：Success 写 CompletedAt / ErrorCode=null / ErrorMessage=null / ElapsedMs / LastPrinterId=实际执行者 / LeaseUntil=null
        Assert.True(await store.MarkSuccessAsync(printing, PrinterB, 850, doneAt));
        var row = await db.FindJobAsync(printing);
        Assert.Equal(PrintJobStatuses.Success, row!.Status);
        Assert.Equal(doneAt, row.CompletedAt);
        Assert.Null(row.ErrorCode);
        Assert.Null(row.ErrorMessage);
        Assert.Equal(850, row.ElapsedMs);
        Assert.Equal(PrinterB, row.LastPrinterId);
        Assert.Null(row.LeaseUntil);
        Assert.Equal(doneAt, row.UpdatedAt);
    }

    [Fact]
    public async Task Mark_failed_increments_retry_and_dead_letters_at_limit()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA);

        var printing = Guid.NewGuid();
        var pending = Guid.NewGuid();
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(printing, PrinterA, status: PrintJobStatuses.Printing, retryCount: 0, leaseUntil: T0.AddSeconds(120)),
            PrintQueueTestDb.BuildJob(pending, PrinterA, status: PrintJobStatuses.Pending),
        ]);

        var failAt = T0.AddSeconds(30);

        // 反：非 Printing 行不命中（不改 RetryCount）
        var notApplied = await store.MarkFailedAsync(pending, PrintJobErrorCodes.PrinterOffline, "不应写入", 0, failAt);
        Assert.False(notApplied.Applied);
        Assert.Equal(0, (await db.FindJobAsync(pending))!.RetryCount);

        // 正：第 1 次失败 → Failed + RetryCount=1 + LEASE 清空 + 错误码/信息/耗时落库
        var first = await store.MarkFailedAsync(printing, PrintJobErrorCodes.PrinterOffline, "连接超时", 3100, failAt);
        Assert.True(first.Applied);
        Assert.Equal(PrintJobStatuses.Failed, first.Status);
        Assert.Equal(1, first.RetryCount);
        var row = await db.FindJobAsync(printing);
        Assert.Equal(PrintJobStatuses.Failed, row!.Status);
        Assert.Equal(1, row.RetryCount);
        Assert.Equal(PrintJobErrorCodes.PrinterOffline, row.ErrorCode);
        Assert.Equal("连接超时", row.ErrorMessage);
        Assert.Equal(3100, row.ElapsedMs);
        Assert.Null(row.LeaseUntil);
        Assert.Equal(failAt, row.UpdatedAt);

        // 第 4 → 5 次（达上限）直接 DeadLetter
        await using (var db2 = db.NewDb())
        {
            await db2.PrintJobs.Where(j => j.Uid == printing).ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, PrintJobStatuses.Printing)
                .SetProperty(j => j.RetryCount, 4)
                .SetProperty(j => j.LeaseUntil, failAt.AddSeconds(120)));
        }

        var last = await store.MarkFailedAsync(printing, PrintJobErrorCodes.WriteTimeout, "写入超时", 5000, failAt.AddSeconds(10));
        Assert.True(last.Applied);
        Assert.Equal(PrintJobStatuses.DeadLetter, last.Status);
        Assert.Equal(5, last.RetryCount);
        var dead = await db.FindJobAsync(printing);
        Assert.Equal(PrintJobStatuses.DeadLetter, dead!.Status);
        Assert.Equal(5, dead.RetryCount);
        Assert.Equal(PrintJobErrorCodes.WriteTimeout, dead.ErrorCode);
        Assert.Null(dead.LeaseUntil);
    }

    // ── 60 天清理 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Retention_deletes_only_old_success_and_cancelled_rows()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA);

        var now = T0.AddDays(100);
        var oldSuccess = Guid.NewGuid();
        var oldCancelled = Guid.NewGuid();
        var oldFailed = Guid.NewGuid();
        var oldDeadLetter = Guid.NewGuid();
        var boundarySuccess = Guid.NewGuid();   // CreatedAt == cutoff → 不删（严格小于）
        var recentSuccess = Guid.NewGuid();
        var oldPrinting = Guid.NewGuid();
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(oldSuccess, PrinterA, status: PrintJobStatuses.Success, createdAt: now.AddDays(-61)),
            PrintQueueTestDb.BuildJob(oldCancelled, PrinterA, status: PrintJobStatuses.Cancelled, createdAt: now.AddDays(-61)),
            PrintQueueTestDb.BuildJob(oldFailed, PrinterA, status: PrintJobStatuses.Failed, createdAt: now.AddDays(-61)),
            PrintQueueTestDb.BuildJob(oldDeadLetter, PrinterA, status: PrintJobStatuses.DeadLetter, createdAt: now.AddDays(-61)),
            PrintQueueTestDb.BuildJob(boundarySuccess, PrinterA, status: PrintJobStatuses.Success, createdAt: now.AddDays(-60)),
            PrintQueueTestDb.BuildJob(recentSuccess, PrinterA, status: PrintJobStatuses.Success, createdAt: now.AddDays(-59)),
            PrintQueueTestDb.BuildJob(oldPrinting, PrinterA, status: PrintJobStatuses.Printing, createdAt: now.AddDays(-61)),
        ]);

        var cutoff = now.AddDays(-60);
        Assert.Equal(2, await store.CountRetentionCandidatesAsync(cutoff));

        var deleted = await store.DeleteExpiredAsync(cutoff, PrintQueueRules.RetentionBatchSize);
        Assert.Equal(2, deleted);

        // 正：老的 Success / Cancelled 被删
        Assert.Null(await db.FindJobAsync(oldSuccess));
        Assert.Null(await db.FindJobAsync(oldCancelled));

        // 反：Failed / DeadLetter 不自动删；边界与未满 60 天的保留；在途不删
        Assert.NotNull(await db.FindJobAsync(oldFailed));
        Assert.NotNull(await db.FindJobAsync(oldDeadLetter));
        Assert.NotNull(await db.FindJobAsync(boundarySuccess));
        Assert.NotNull(await db.FindJobAsync(recentSuccess));
        Assert.NotNull(await db.FindJobAsync(oldPrinting));
        Assert.Equal(0, await store.CountRetentionCandidatesAsync(cutoff));
    }

    [Fact]
    public async Task Retention_delete_is_batched_at_500_rows()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var store = db.CreateStore();
        await db.AddPrinterAsync(PrinterA);

        var now = T0.AddDays(100);
        var jobs = new List<Kds.Infrastructure.Persistence.Entities.PrintJob>(501);
        for (var i = 0; i < 501; i++)
        {
            jobs.Add(PrintQueueTestDb.BuildJob(
                Guid.NewGuid(),
                PrinterA,
                status: PrintJobStatuses.Success,
                createdAt: now.AddDays(-61).AddSeconds(i),
                idempotencyKey: $"BATCH:{i:D4}"));
        }

        await db.AddJobsAsync(jobs);

        var cutoff = now.AddDays(-60);
        Assert.Equal(501, await store.CountRetentionCandidatesAsync(cutoff));

        // 单批最多 500：501 条需两批删完
        Assert.Equal(500, await store.DeleteExpiredAsync(cutoff, PrintQueueRules.RetentionBatchSize));
        Assert.Equal(1, await store.DeleteExpiredAsync(cutoff, PrintQueueRules.RetentionBatchSize));
        Assert.Equal(0, await store.CountRetentionCandidatesAsync(cutoff));
        Assert.Equal(0, await store.DeleteExpiredAsync(cutoff, PrintQueueRules.RetentionBatchSize));
    }
}
