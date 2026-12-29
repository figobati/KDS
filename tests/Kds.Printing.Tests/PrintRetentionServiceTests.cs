namespace Kds.Printing.Tests;

using Kds.Printing.Queue;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// <see cref="PrintRetentionService"/> 单测（设计 §8.1：每日本地 03:30 + 启动补跑；60 天保留；
/// <c>Success</c>/<c>Cancelled</c> 分批 ≤500 清理，<c>Failed</c>/<c>DeadLetter</c> 不自动删）。
/// </summary>
public sealed class PrintRetentionServiceTests
{
    [Fact]
    public void Next_run_is_local_0330_today_or_tomorrow()
    {
        var offset = TimeSpan.FromHours(8);

        // 凌晨 02:00 → 当天 03:30
        Assert.Equal(
            new DateTimeOffset(2026, 12, 26, 3, 30, 0, offset),
            PrintRetentionService.NextRunAfter(new DateTimeOffset(2026, 12, 26, 2, 0, 0, offset)));

        // 正好 03:30 → 视为已到点 → 次日 03:30
        Assert.Equal(
            new DateTimeOffset(2026, 12, 27, 3, 30, 0, offset),
            PrintRetentionService.NextRunAfter(new DateTimeOffset(2026, 12, 26, 3, 30, 0, offset)));

        // 白天 12:00 → 次日 03:30
        Assert.Equal(
            new DateTimeOffset(2026, 12, 27, 3, 30, 0, offset),
            PrintRetentionService.NextRunAfter(new DateTimeOffset(2026, 12, 26, 12, 0, 0, offset)));

        Assert.Equal(
            TimeSpan.FromHours(15.5),
            PrintRetentionService.DelayUntilNextRun(new DateTimeOffset(2026, 12, 26, 12, 0, 0, offset)));
        Assert.Equal(60, PrintRetentionService.RetentionDays);
        Assert.Equal(500, PrintRetentionService.BatchSize);
    }

    [Fact]
    public async Task Run_once_deletes_old_success_and_cancelled_but_keeps_failed_dead_letter_and_recent()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var printerUid = Guid.NewGuid();
        await db.AddPrinterAsync(printerUid);

        var now = PrintQueueTestDb.BaseTime.AddDays(100);
        var oldSuccess = Guid.NewGuid();
        var oldCancelled = Guid.NewGuid();
        var oldFailed = Guid.NewGuid();
        var oldDeadLetter = Guid.NewGuid();
        var recentSuccess = Guid.NewGuid();
        await db.AddJobsAsync(
        [
            PrintQueueTestDb.BuildJob(oldSuccess, printerUid, status: PrintJobStatuses.Success, createdAt: now.AddDays(-61)),
            PrintQueueTestDb.BuildJob(oldCancelled, printerUid, status: PrintJobStatuses.Cancelled, createdAt: now.AddDays(-61)),
            PrintQueueTestDb.BuildJob(oldFailed, printerUid, status: PrintJobStatuses.Failed, createdAt: now.AddDays(-61)),
            PrintQueueTestDb.BuildJob(oldDeadLetter, printerUid, status: PrintJobStatuses.DeadLetter, createdAt: now.AddDays(-61)),
            PrintQueueTestDb.BuildJob(recentSuccess, printerUid, status: PrintJobStatuses.Success, createdAt: now.AddDays(-30)),
        ]);

        var service = new PrintRetentionService(db.CreateStore(), new ManualClock(now), NullLogger<PrintRetentionService>.Instance);

        var deleted = await service.RunOnceAsync(now);

        Assert.Equal(2, deleted);
        Assert.Null(await db.FindJobAsync(oldSuccess));
        Assert.Null(await db.FindJobAsync(oldCancelled));
        Assert.NotNull(await db.FindJobAsync(oldFailed));
        Assert.NotNull(await db.FindJobAsync(oldDeadLetter));
        Assert.NotNull(await db.FindJobAsync(recentSuccess));

        // 幂等：再跑一次无行可删
        Assert.Equal(0, await service.RunOnceAsync(now));
    }

    [Fact]
    public async Task Run_once_drains_multiple_batches_over_500_rows()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var printerUid = Guid.NewGuid();
        await db.AddPrinterAsync(printerUid);

        var now = PrintQueueTestDb.BaseTime.AddDays(100);
        var old = now.AddDays(-61);
        var jobs = new List<Kds.Infrastructure.Persistence.Entities.PrintJob>(501);
        for (var i = 0; i < 501; i++)
        {
            jobs.Add(PrintQueueTestDb.BuildJob(
                Guid.NewGuid(),
                printerUid,
                status: i % 2 == 0 ? PrintJobStatuses.Success : PrintJobStatuses.Cancelled,
                createdAt: old.AddSeconds(i),
                idempotencyKey: $"RETENTION:{i:D4}"));
        }

        await db.AddJobsAsync(jobs);

        var service = new PrintRetentionService(db.CreateStore(), new ManualClock(now), NullLogger<PrintRetentionService>.Instance);
        var deleted = await service.RunOnceAsync(now);

        Assert.Equal(501, deleted);
        Assert.Equal(0, await db.CreateStore().CountRetentionCandidatesAsync(now.AddDays(-60)));
    }

    [Fact]
    public async Task Hosted_service_runs_catch_up_on_startup()
    {
        await using var db = await PrintQueueTestDb.CreateAsync();
        var printerUid = Guid.NewGuid();
        await db.AddPrinterAsync(printerUid);

        var now = PrintQueueTestDb.BaseTime.AddDays(100);
        var oldSuccess = Guid.NewGuid();
        await db.AddJobAsync(PrintQueueTestDb.BuildJob(
            oldSuccess,
            printerUid,
            status: PrintJobStatuses.Success,
            createdAt: now.AddDays(-61)));

        var service = new PrintRetentionService(db.CreateStore(), new ManualClock(now), NullLogger<PrintRetentionService>.Instance);
        await service.StartAsync(CancellationToken.None);
        try
        {
            // 启动补跑：不等 03:30 就先清一次
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && await db.FindJobAsync(oldSuccess) is not null)
                await Task.Delay(50);

            Assert.Null(await db.FindJobAsync(oldSuccess));
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
        }
    }
}
