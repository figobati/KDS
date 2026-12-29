namespace Kds.Printing.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text;
using Kds.Printing.Delivery;
using Kds.Printing.Queue;
using Kds.Printing.Rendering;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// <see cref="PrintDispatcher"/> 集成单测（真 SQLite 临时库 + 真渲染 + 真 Tcp9100Sender + 真 loopback TCP；设计 §8.1）：
/// MasterDirect claim → 渲染 → 发送 → 回执全链路；失败回执 / DeadLetter / 备打切换 + 页首提示；sweep 与启动主动恢复。
/// </summary>
public sealed class PrintDispatcherTests
{
    private static readonly DateTimeOffset T0 = PrintQueueTestDb.BaseTime;
    private static readonly Encoding Gb18030 = CreateGb18030();

    private static readonly Guid PrinterMain = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    private static readonly Guid PrinterFallback = Guid.Parse("cccccccc-0000-0000-0000-000000000002");

    private static Encoding CreateGb18030()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding("GB18030");
    }

    private static PrintDispatcher CreateDispatcher(PrintQueueTestDb db, ManualClock clock)
        => new(
            db.CreateStore(),
            PrintRenderTestData.CreateRenderer(),
            new Tcp9100Sender(),
            clock,
            NullLogger<PrintDispatcher>.Instance);

    private static (TcpListener Listener, int Port) StartListener()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return (listener, port);
    }

    private static int ReserveClosedPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    /// <summary>领取一次任务并从回环监听端收下完整字节流。</summary>
    private static async Task<(byte[] Received, PrintDispatchResult Result)> DispatchAndCaptureAsync(
        PrintDispatcher dispatcher,
        TcpListener listener)
    {
        var acceptTask = listener.AcceptTcpClientAsync();
        var dispatchTask = dispatcher.DispatchOnceAsync();
        using var server = await acceptTask.WaitAsync(TimeSpan.FromSeconds(15));
        await using var stream = server.GetStream();
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        using var readCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            var read = await stream.ReadAsync(chunk, readCts.Token);
            if (read == 0)
                break;
            buffer.Write(chunk, 0, read);
        }

        var result = await dispatchTask;
        return (buffer.ToArray(), result);
    }

    private static async Task AddItemSlipJobAsync(
        PrintQueueTestDb db,
        Guid jobUid,
        Guid printerUid,
        string renderMode = "Image",
        string? bindingsJson = null,
        string? contentSnapshot = null,
        DateTimeOffset? updatedAt = null)
    {
        var draft = PrintRenderTestData.BuildItemSlipDraft(
            printerUid,
            renderMode: renderMode,
            bindingsJson: bindingsJson ?? (renderMode == "EscPos" ? PrintRenderTestData.BuiltinBindingsJson : null));

        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            jobUid,
            printerUid,
            priority: 80,
            createdAt: T0,
            updatedAt: updatedAt ?? T0,
            contentSnapshot: contentSnapshot ?? draft.ContentSnapshot,
            renderMode: draft.RenderMode));
    }

    // ── 正常出单：claim → 渲染 → TCP 发送 → Success 回执 ───────────────────────

    [Fact]
    public async Task Dispatch_success_sends_rendered_bytes_and_writes_success_receipt()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var (listener, port) = StartListener();
        try
        {
            await db.AddPrinterAsync(PrinterMain, name: "热菜打印机", host: "127.0.0.1", port: port);
            var jobUid = Guid.NewGuid();
            await AddItemSlipJobAsync(db, jobUid, PrinterMain);

            var clock = new ManualClock(T0.AddSeconds(5));
            var dispatcher = CreateDispatcher(db, clock);

            var (received, result) = await DispatchAndCaptureAsync(dispatcher, listener);

            Assert.Equal(PrintDispatchOutcome.Success, result.Outcome);
            Assert.Equal(jobUid, result.JobUid);
            Assert.Equal(PrintJobStatuses.Success, result.Status);

            // 收到的字节 = 渲染器对同一快照的 Image 产物（GS v 0 分带 + 末尾 ESC d 4）
            var row = await db.FindJobAsync(jobUid);
            var expected = PrintRenderTestData.CreateRenderer().Render(new PrintJobRenderInput
            {
                ContentSnapshot = row!.ContentSnapshot,
                RenderMode = row.RenderMode,
                PrinterId = row.PrinterId,
                LastPrinterId = row.LastPrinterId,
                ActualPrinterName = "热菜打印机",
                PrintIndex = row.PrintIndex,
                Trigger = row.Trigger,
            });
            Assert.Equal(expected.Bytes, received);
            Assert.Equal(PrintPayload.ContentTypeRasterGsv0, expected.ContentType);

            // 回执字段：Success / CompletedAt / ErrorCode=null / ElapsedMs / LastPrinterId=实际执行者 / LeaseUntil=null
            var now = clock.GetLocalNow();
            Assert.Equal(PrintJobStatuses.Success, row.Status);
            Assert.Equal(now, row.CompletedAt);
            Assert.Null(row.ErrorCode);
            Assert.Null(row.ErrorMessage);
            Assert.Equal(PrinterMain, row.LastPrinterId);
            Assert.Null(row.LeaseUntil);
            Assert.NotNull(row.ElapsedMs);
            Assert.Equal(now, row.UpdatedAt);

            // 队列已空：再调度返回 NoJob
            var again = await dispatcher.DispatchOnceAsync();
            Assert.Equal(PrintDispatchOutcome.NoJob, again.Outcome);
        }
        finally
        {
            listener.Stop();
        }
    }

    // ── 失败回执 / 退避 / DeadLetter ───────────────────────────────────────────

    [Fact]
    public async Task Dispatch_unreachable_printer_marks_failed_and_backoff_then_dead_letter_after_five()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var closedPort = ReserveClosedPort();
        await db.AddPrinterAsync(PrinterMain, name: "离线打印机", host: "127.0.0.1", port: closedPort);

        var jobUid = Guid.NewGuid();
        await AddItemSlipJobAsync(db, jobUid, PrinterMain, renderMode: "EscPos");

        var clock = new ManualClock(T0.AddSeconds(1));
        var dispatcher = CreateDispatcher(db, clock);

        // 第 1 次失败：Failed + RetryCount=1 + PRINTER_OFFLINE + LeaseUntil=null
        var first = await dispatcher.DispatchOnceAsync();
        Assert.Equal(PrintDispatchOutcome.Failed, first.Outcome);
        Assert.Equal(PrintJobErrorCodes.PrinterOffline, first.ErrorCode);

        var row = await db.FindJobAsync(jobUid);
        Assert.Equal(PrintJobStatuses.Failed, row!.Status);
        Assert.Equal(1, row.RetryCount);
        Assert.Equal(PrintJobErrorCodes.PrinterOffline, row.ErrorCode);
        Assert.Null(row.LeaseUntil);
        Assert.NotNull(row.ElapsedMs);
        Assert.NotNull(row.ErrorMessage);
        Assert.Equal(clock.GetLocalNow(), row.UpdatedAt);

        // 反：退避未到期（差 1 秒）不提升，也不可领
        clock.Advance(TimeSpan.FromSeconds(4));
        var beforeDue = await dispatcher.SweepAsync();
        Assert.Equal(0, beforeDue.PromotedRetries);
        Assert.Equal(PrintJobStatuses.Failed, (await db.FindJobAsync(jobUid))!.Status);
        Assert.Equal(PrintDispatchOutcome.NoJob, (await dispatcher.DispatchOnceAsync()).Outcome);

        // 正：退避到期（5s）→ Pending → 立刻可领并再次失败
        clock.Advance(TimeSpan.FromSeconds(1));
        var due = await dispatcher.SweepAsync();
        Assert.Equal(1, due.PromotedRetries);
        Assert.Equal(PrintJobStatuses.Pending, (await db.FindJobAsync(jobUid))!.Status);

        var second = await dispatcher.DispatchOnceAsync();
        Assert.Equal(PrintDispatchOutcome.Failed, second.Outcome);
        Assert.Equal(2, (await db.FindJobAsync(jobUid))!.RetryCount);

        // 依次走完 15s / 45s / 120s：第 3、4 次失败仍是 Failed，第 5 次失败 → DeadLetter
        var backoffs = new[] { 15, 45, 120 };
        for (var i = 0; i < backoffs.Length; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(backoffs[i]));
            Assert.Equal(1, (await dispatcher.SweepAsync()).PromotedRetries);
            var outcome = await dispatcher.DispatchOnceAsync();
            var expectedOutcome = i == backoffs.Length - 1 ? PrintDispatchOutcome.DeadLetter : PrintDispatchOutcome.Failed;
            Assert.Equal(expectedOutcome, outcome.Outcome);
            Assert.Equal(i + 3, (await db.FindJobAsync(jobUid))!.RetryCount);
        }

        var dead = await db.FindJobAsync(jobUid);
        Assert.Equal(PrintJobStatuses.DeadLetter, dead!.Status);
        Assert.Equal(PrintQueueRules.MaxRetryCount, dead.RetryCount);
        Assert.Null(dead.LeaseUntil);

        // 反：DeadLetter 不再被退避提升，也不再被领取
        clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, (await dispatcher.SweepAsync()).PromotedRetries);
        Assert.Equal(PrintDispatchOutcome.NoJob, (await dispatcher.DispatchOnceAsync()).Outcome);
        Assert.Equal(PrintJobStatuses.DeadLetter, (await db.FindJobAsync(jobUid))!.Status);
    }

    [Fact]
    public async Task Dispatch_disabled_missing_or_non_network_printer_fails_with_printer_unavailable()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var disabledPrinter = Guid.NewGuid();
        var usbPrinter = Guid.NewGuid();
        var missingPrinter = Guid.NewGuid();
        await db.AddPrinterAsync(disabledPrinter, name: "停用打印机", isEnabled: false);
        await db.AddPrinterAsync(usbPrinter, name: "USB 打印机", connectionType: "Usb", host: null, port: null);

        var jobDisabled = Guid.NewGuid();
        var jobUsb = Guid.NewGuid();
        var jobMissing = Guid.NewGuid();
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(jobDisabled, disabledPrinter, priority: 100, contentSnapshot: "{}"),
            PrintQueueTestDb.BuildJob(jobUsb, usbPrinter, priority: 90, contentSnapshot: "{}"),
            PrintQueueTestDb.BuildJob(jobMissing, missingPrinter, priority: 80, contentSnapshot: "{}"),
        ]);

        var clock = new ManualClock(T0.AddSeconds(5));
        var dispatcher = CreateDispatcher(db, clock);

        foreach (var expectedJob in new[] { jobDisabled, jobUsb, jobMissing })
        {
            var result = await dispatcher.DispatchOnceAsync();
            Assert.Equal(PrintDispatchOutcome.Failed, result.Outcome);
            Assert.Equal(expectedJob, result.JobUid);
            Assert.Equal(PrintJobErrorCodes.PrinterUnavailable, result.ErrorCode);

            var row = await db.FindJobAsync(expectedJob);
            Assert.Equal(PrintJobStatuses.Failed, row!.Status);
            Assert.Equal(PrintJobErrorCodes.PrinterUnavailable, row.ErrorCode);
            Assert.Equal(1, row.RetryCount);
            Assert.Null(row.LeaseUntil);
            Assert.Null(row.LastPrinterId);   // 从没出过纸，不写实际执行者
        }

        Assert.Equal(PrintDispatchOutcome.NoJob, (await dispatcher.DispatchOnceAsync()).Outcome);
    }

    [Fact]
    public async Task Dispatch_render_failure_marks_unknown_without_touching_printer()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        await db.AddPrinterAsync(PrinterMain, host: "127.0.0.1", port: ReserveClosedPort());

        var jobUid = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            jobUid,
            PrinterMain,
            contentSnapshot: "not-a-snapshot",
            renderMode: "Image"));

        var clock = new ManualClock(T0.AddSeconds(5));
        var dispatcher = CreateDispatcher(db, clock);

        var result = await dispatcher.DispatchOnceAsync();

        Assert.Equal(PrintDispatchOutcome.Failed, result.Outcome);
        Assert.Equal(PrintJobErrorCodes.Unknown, result.ErrorCode);
        var row = await db.FindJobAsync(jobUid);
        Assert.Equal(PrintJobStatuses.Failed, row!.Status);
        Assert.Equal(PrintJobErrorCodes.Unknown, row.ErrorCode);
        Assert.NotNull(row.ErrorMessage);
        Assert.True(row.ErrorMessage!.Length <= PrintDispatcher.MaxErrorMessageLength);
    }

    // ── 租约过期回收（sweep） ──────────────────────────────────────────────────

    [Fact]
    public async Task Sweep_recovers_expired_lease_to_failed_then_promotes_after_backoff()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        await db.AddPrinterAsync(PrinterMain, host: "127.0.0.1", port: ReserveClosedPort());

        var jobUid = Guid.NewGuid();
        var leaseExpiredAt = T0.AddSeconds(100);
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            jobUid,
            PrinterMain,
            status: PrintJobStatuses.Printing,
            createdAt: T0,
            updatedAt: T0.AddSeconds(1),
            leaseUntil: leaseExpiredAt));

        var clock = new ManualClock(leaseExpiredAt.AddSeconds(1));
        var dispatcher = CreateDispatcher(db, clock);

        // 正：过期租约回收 → Failed + RetryCount=1 + LEASE_EXPIRED + LeaseUntil=null
        var sweep = await dispatcher.SweepAsync();
        Assert.Equal(1, sweep.RecoveredLeases);
        Assert.Equal(0, sweep.PromotedRetries);   // 同一轮不提升（退避 5s 未到）

        var row = await db.FindJobAsync(jobUid);
        Assert.Equal(PrintJobStatuses.Failed, row!.Status);
        Assert.Equal(1, row.RetryCount);
        Assert.Equal(PrintJobErrorCodes.LeaseExpired, row.ErrorCode);
        Assert.Null(row.LeaseUntil);
        Assert.Equal(clock.GetLocalNow(), row.UpdatedAt);

        // 反：退避未到期（4s）不提升
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(0, (await dispatcher.SweepAsync()).PromotedRetries);
        Assert.Equal(PrintJobStatuses.Failed, (await db.FindJobAsync(jobUid))!.Status);

        // 正：到点（5s）→ Pending，可再次领取
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, (await dispatcher.SweepAsync()).PromotedRetries);
        Assert.Equal(PrintJobStatuses.Pending, (await db.FindJobAsync(jobUid))!.Status);
    }

    // ── 备打切换（Failed → 备打 → 页首提示 → Success 记实际执行者） ─────────────

    [Fact]
    public async Task Fallback_flow_switches_after_60s_prints_banner_and_records_actual_printer()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var (listener, fallbackPort) = StartListener();
        try
        {
            await db.AddPrinterAsync(PrinterFallback, name: "备打打印机", host: "127.0.0.1", port: fallbackPort);
            await db.AddPrinterAsync(
                PrinterMain,
                name: "主打印机",
                host: "127.0.0.1",
                port: ReserveClosedPort(),
                fallbackPrinterId: PrinterFallback);

            var jobUid = Guid.NewGuid();
            await AddItemSlipJobAsync(db, jobUid, PrinterMain, renderMode: "EscPos");

            var clock = new ManualClock(T0.AddSeconds(1));
            var dispatcher = CreateDispatcher(db, clock);

            // 主打印机离线 → Failed + RetryCount=1
            var fail = await dispatcher.DispatchOnceAsync();
            Assert.Equal(PrintDispatchOutcome.Failed, fail.Outcome);
            Assert.Equal(PrintJobErrorCodes.PrinterOffline, fail.ErrorCode);
            Assert.Equal(1, (await db.FindJobAsync(jobUid))!.RetryCount);

            // 反：失败只过了 59s → 不切备打（不跑 sweep：此间 Failed 也不会被领单；59s/60s 边界见 PrintQueueStoreTests）
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(PrintDispatchOutcome.NoJob, (await dispatcher.DispatchOnceAsync()).Outcome);
            Assert.Null((await db.FindJobAsync(jobUid))!.LastPrinterId);

            // 正：满 60s → 同一轮 sweep 先切备打（LastPrinterId=备打、PrinterId 不动、Status=Pending），再做退避提升（已无 Failed）
            clock.Advance(TimeSpan.FromSeconds(1));
            var switched = await dispatcher.SweepAsync();
            Assert.Equal(1, switched.SwitchedToFallback);
            Assert.Equal(0, switched.PromotedRetries);

            var switchedRow = await db.FindJobAsync(jobUid);
            Assert.Equal(PrinterFallback, switchedRow!.LastPrinterId);
            Assert.Equal(PrinterMain, switchedRow.PrinterId);
            Assert.Equal(PrintJobStatuses.Pending, switchedRow.Status);

            // 切备打后仍按该 RetryCount 的退避（5s）再领单
            Assert.Equal(PrintDispatchOutcome.NoJob, (await dispatcher.DispatchOnceAsync()).Outcome);
            clock.Advance(TimeSpan.FromSeconds(5));

            // 备打：渲染页首注入 print.banner.fallback（含备打打印机名）；字节流走 EscPos
            var (received, success) = await DispatchAndCaptureAsync(dispatcher, listener);
            Assert.Equal(PrintDispatchOutcome.Success, success.Outcome);

            var text = Gb18030.GetString(received);
            Assert.Contains("** 备打：备打打印机 **", text);
            Assert.Contains("宫保鸡丁", text);

            // Success 写 LastPrinterId=实际执行者（备打），PrinterId 仍为路由原值
            var done = await db.FindJobAsync(jobUid);
            Assert.Equal(PrintJobStatuses.Success, done!.Status);
            Assert.Equal(PrinterFallback, done.LastPrinterId);
            Assert.Equal(PrinterMain, done.PrinterId);
            Assert.Null(done.ErrorCode);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task Fallback_printer_also_failing_goes_dead_letter_without_switching_again()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        await db.AddPrinterAsync(PrinterFallback, name: "备打也离线", host: "127.0.0.1", port: ReserveClosedPort());
        await db.AddPrinterAsync(
            PrinterMain,
            name: "主打印机",
            host: "127.0.0.1",
            port: ReserveClosedPort(),
            fallbackPrinterId: PrinterFallback);

        var jobUid = Guid.NewGuid();
        await AddItemSlipJobAsync(db, jobUid, PrinterMain, renderMode: "EscPos");

        var clock = new ManualClock(T0.AddSeconds(1));
        var dispatcher = CreateDispatcher(db, clock);

        // 第 1 次（主打印机）失败 → 60s 后切备打 → 退避 5s 后再打（备打）→ Failed RetryCount=2
        Assert.Equal(PrintDispatchOutcome.Failed, (await dispatcher.DispatchOnceAsync()).Outcome);
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(1, (await dispatcher.SweepAsync()).SwitchedToFallback);
        clock.Advance(TimeSpan.FromSeconds(5));
        var onFallback = await dispatcher.DispatchOnceAsync();
        Assert.Equal(PrintDispatchOutcome.Failed, onFallback.Outcome);

        var row = await db.FindJobAsync(jobUid);
        Assert.Equal(PrintJobStatuses.Failed, row!.Status);
        Assert.Equal(2, row.RetryCount);
        Assert.Equal(PrinterFallback, row.LastPrinterId);   // 已在备打上

        // 反：备打也失败且已超 60s → 不再重复切备打（LastPrinterId 不变），走正常退避重试
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(0, (await dispatcher.SweepAsync()).SwitchedToFallback);
        var stillFailedOrPending = await db.FindJobAsync(jobUid);
        Assert.Equal(PrinterFallback, stillFailedOrPending!.LastPrinterId);
        Assert.Equal(PrinterMain, stillFailedOrPending.PrinterId);
        Assert.Equal(2, stillFailedOrPending.RetryCount);
        Assert.True(stillFailedOrPending.Status is PrintJobStatuses.Failed or PrintJobStatuses.Pending);
    }

    // ── 启动主动恢复（IHostedService 启动即 sweep） ────────────────────────────

    [Fact]
    public async Task Hosted_service_startup_sweep_recovers_expired_lease()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        await db.AddPrinterAsync(PrinterMain, host: "127.0.0.1", port: ReserveClosedPort());

        var jobUid = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            jobUid,
            PrinterMain,
            status: PrintJobStatuses.Printing,
            retryCount: 0,
            createdAt: T0,
            updatedAt: T0.AddSeconds(1),
            leaseUntil: T0.AddSeconds(100)));

        var clock = new ManualClock(T0.AddSeconds(300));
        var dispatcher = new PrintDispatcher(
            db.CreateStore(),
            PrintRenderTestData.CreateRenderer(),
            new Tcp9100Sender(),
            clock,
            NullLogger<PrintDispatcher>.Instance,
            new PrintDispatcherOptions { PollInterval = TimeSpan.FromMilliseconds(30) });

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            // 启动即 sweep：过期租约 → Failed + LEASE_EXPIRED + RetryCount=1
            var deadline = DateTime.UtcNow.AddSeconds(10);
            Kds.Infrastructure.Persistence.Entities.PrintJob? row = null;
            while (DateTime.UtcNow < deadline)
            {
                row = await db.FindJobAsync(jobUid);
                if (row is not null && row.ErrorCode == PrintJobErrorCodes.LeaseExpired)
                    break;
                await Task.Delay(50);
            }

            Assert.NotNull(row);
            Assert.Equal(PrintJobStatuses.Failed, row!.Status);
            Assert.Equal(PrintJobErrorCodes.LeaseExpired, row.ErrorCode);
            Assert.Equal(1, row.RetryCount);
            Assert.Null(row.LeaseUntil);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
            dispatcher.Dispose();
        }
    }
}
