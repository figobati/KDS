namespace Kds.Api.Tests;

using System.Net;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Kds.Printing.Queue;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 执行端打印端点 E1–E4（设计 §9.5）：deviceKey 鉴权 + <c>EnablePrint</c>/<c>EnableReprint</c>、
/// 原子 claim（并发只 1 个赢家、BusyKey 串行）、Payload 渲染与 LRU 缓存、回执（幂等 / 白名单归一）、屏端补打。
/// </summary>
public sealed class PrintTerminalEndpointsTests
{
    [Fact]
    public async Task E1_rejects_missing_enable_print_bad_device_key_and_returns_empty_when_no_jobs()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var disabledPrint = await PrintTestKit.SeedTerminalAsync(host, enablePrint: false, enableReprint: false);
        var enabled = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);

        // ① EnablePrint=0 → 403 TERMINAL_NOT_ALLOWED Reason=EnablePrintDisabled
        var (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={disabledPrint.Uid}", PrintTestKit.DeviceKey);
        PrintTestKit.AssertError(status, body, HttpStatusCode.Forbidden, "TERMINAL_NOT_ALLOWED", "EnablePrintDisabled");

        // ② deviceKey 不匹配 → 401 UNAUTHORIZED DeviceKeyMismatch
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={enabled.Uid}", "wrong-key");
        PrintTestKit.AssertError(status, body, HttpStatusCode.Unauthorized, "UNAUTHORIZED", "DeviceKeyMismatch");

        // ③ query deviceKey 也接受
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={enabled.Uid}&deviceKey={PrintTestKit.DeviceKey}");
        Assert.Equal(HttpStatusCode.OK, status);
        var claimed = KdsApiTestHost.Parse<PrintClaimResponse>(body);
        Assert.Equal("OK", claimed.ErrorCode);
        Assert.Empty(claimed.Jobs);

        // ④ 终端不存在 → 401 UNAUTHORIZED TerminalNotFound
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={Guid.NewGuid()}", PrintTestKit.DeviceKey);
        PrintTestKit.AssertError(status, body, HttpStatusCode.Unauthorized, "UNAUTHORIZED", "TerminalNotFound");
    }

    [Fact]
    public async Task E1_concurrent_claim_has_single_winner_and_does_not_claim_other_channel()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var printer = await PrintTestKit.CreateUsbPrinterAsync(host, "切配打印机", terminal.Uid);
        var job = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Pending);
        // 另一条 MasterDirect 任务（ExecutorTerminalId=null）不应被终端领走
        var masterJob = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: null, status: PrintJobStatuses.Pending);

        var path = $"/api/Print/Jobs?terminalId={terminal.Uid}";
        var first = PrintTestKit.SendDeviceAsync(host, HttpMethod.Get, path, PrintTestKit.DeviceKey);
        var second = PrintTestKit.SendDeviceAsync(host, HttpMethod.Get, path, PrintTestKit.DeviceKey);
        var results = await Task.WhenAll(first, second);

        var firstClaim = KdsApiTestHost.Parse<PrintClaimResponse>(results[0].Body);
        var secondClaim = KdsApiTestHost.Parse<PrintClaimResponse>(results[1].Body);
        var all = firstClaim.Jobs.Concat(secondClaim.Jobs).ToList();

        // 并发两个终端请求：同一条任务只能被一个领到（B11）
        Assert.Single(all);
        Assert.Equal(job.Uid, all[0].JobId);
        Assert.Equal(printer.Uid, all[0].PrinterId);
        Assert.Equal("切配打印机", all[0].PrinterName);
        Assert.Equal("RasterGsv0", all[0].ContentType);
        Assert.True(all[0].TotalBytes > 0);
        Assert.Equal(1024, all[0].SuggestedChunkBytes);   // Usb → 1024
        Assert.Equal(1, all[0].PrintIndex);
        Assert.Equal($"/api/Print/Jobs/{job.Uid:D}/Payload", all[0].PayloadPath);
        Assert.True(all[0].LeaseUntil > DateTimeOffset.Now);

        await using var db = host.CreateDbContext();
        var claimedRow = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == job.Uid);
        Assert.Equal(PrintJobStatuses.Printing, claimedRow.Status);
        Assert.NotNull(claimedRow.LeaseUntil);

        var masterRow = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == masterJob.Uid);
        Assert.Equal(PrintJobStatuses.Pending, masterRow.Status);
    }

    [Fact]
    public async Task E1_busy_key_serializes_same_printer_and_max_limits_claim_count()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var printerA = await PrintTestKit.CreateUsbPrinterAsync(host, "打印机A", terminal.Uid);
        var printerB = await PrintTestKit.CreateUsbPrinterAsync(host, "打印机B", terminal.Uid);

        var jobA1 = await PrintTestKit.SeedJobAsync(host, printerA.Uid, executorTerminalId: terminal.Uid);
        var jobA2 = await PrintTestKit.SeedJobAsync(host, printerA.Uid, executorTerminalId: terminal.Uid);
        await PrintTestKit.SeedJobAsync(host, printerB.Uid, executorTerminalId: terminal.Uid);

        // 同一台机同时只 1 条 Printing（BusyKey 守卫）：A 只能领到 1 条，另一条跳过；B 的另一台仍可领
        var (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={terminal.Uid}", PrintTestKit.DeviceKey);
        Assert.Equal(HttpStatusCode.OK, status);
        var claimed = KdsApiTestHost.Parse<PrintClaimResponse>(body);
        Assert.Equal(2, claimed.Jobs.Count);
        var claimedA = claimed.Jobs.Single(j => j.PrinterId == printerA.Uid);
        Assert.Contains(claimed.Jobs, j => j.PrinterId == printerB.Uid);
        var remainingA = claimedA.JobId == jobA1.Uid ? jobA2 : jobA1;

        await using (var db = host.CreateDbContext())
        {
            var stillPending = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == remainingA.Uid);
            Assert.Equal(PrintJobStatuses.Pending, stillPending.Status);
        }

        // 领到的 A 回执成功后同打印机释放 → max=1 能再领到 remainingA
        var result = await PrintTestKit.SendDeviceAsync(
            host,
            HttpMethod.Post,
            $"/api/Print/Jobs/{claimedA.JobId}/Result",
            PrintTestKit.DeviceKey,
            new PrintResultRequest { TerminalId = terminal.Uid, Success = true, ElapsedMs = 100 });
        Assert.Equal(HttpStatusCode.OK, result.Status);

        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={terminal.Uid}&max=1", PrintTestKit.DeviceKey);
        Assert.Equal(HttpStatusCode.OK, status);
        claimed = KdsApiTestHost.Parse<PrintClaimResponse>(body);
        Assert.Single(claimed.Jobs);
        Assert.Equal(remainingA.Uid, claimed.Jobs[0].JobId);
    }

    [Fact]
    public async Task E1_max_one_claims_one_job_per_poll_and_next_poll_claims_the_next()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var printerA = await PrintTestKit.CreateUsbPrinterAsync(host, "打印机A", terminal.Uid);
        var printerB = await PrintTestKit.CreateUsbPrinterAsync(host, "打印机B", terminal.Uid);
        var jobA = await PrintTestKit.SeedJobAsync(host, printerA.Uid, executorTerminalId: terminal.Uid);
        var jobB = await PrintTestKit.SeedJobAsync(host, printerB.Uid, executorTerminalId: terminal.Uid);

        // 执行器节奏的服务端前提：max=1 时一次只领 1 条（尽管两台打印机各有一条可领）
        var (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={terminal.Uid}&max=1", PrintTestKit.DeviceKey);
        Assert.Equal(HttpStatusCode.OK, status);
        var first = KdsApiTestHost.Parse<PrintClaimResponse>(body);
        var firstJob = Assert.Single(first.Jobs);

        // 不先回执，直接第二次 E1 max=1 → 领到下一条（另一台打印机未被 BusyKey 占）
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={terminal.Uid}&max=1", PrintTestKit.DeviceKey);
        Assert.Equal(HttpStatusCode.OK, status);
        var second = KdsApiTestHost.Parse<PrintClaimResponse>(body);
        var secondJob = Assert.Single(second.Jobs);
        Assert.NotEqual(firstJob.JobId, secondJob.JobId);
        Assert.Equal(
            new[] { jobA.Uid, jobB.Uid }.OrderBy(id => id),
            new[] { firstJob.JobId, secondJob.JobId }.OrderBy(id => id));

        // 第三次 E1 max=1 → 已无 Pending，返回空 Jobs
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={terminal.Uid}&max=1", PrintTestKit.DeviceKey);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(KdsApiTestHost.Parse<PrintClaimResponse>(body).Jobs);

        await using var db = host.CreateDbContext();
        var rows = await db.PrintJobs.AsNoTracking().Where(j => j.Uid == jobA.Uid || j.Uid == jobB.Uid).ToListAsync();
        Assert.All(rows, j => Assert.Equal(PrintJobStatuses.Printing, j.Status));
    }

    [Fact]
    public async Task E2_payload_renders_base64_and_rejects_unclaimed_or_expired_lease()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var printer = await PrintTestKit.CreateUsbPrinterAsync(host, "打印机", terminal.Uid);
        var job = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid);

        // ① 未领取（Pending）→ 409 PRINT_JOB_STATE_INVALID NotClaimedByTerminal
        var (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs/{job.Uid}/Payload?terminalId={terminal.Uid}", PrintTestKit.DeviceKey);
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_JOB_STATE_INVALID", "NotClaimedByTerminal");

        // ② 任务不存在 → 404 PRINT_JOB_NOT_FOUND
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs/{Guid.NewGuid()}/Payload?terminalId={terminal.Uid}", PrintTestKit.DeviceKey);
        PrintTestKit.AssertError(status, body, HttpStatusCode.NotFound, "PRINT_JOB_NOT_FOUND");

        // ③ 领取后取 Payload：Base64 解码 = GS v 0 指令流；两次一致（LRU 缓存）
        var claim = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={terminal.Uid}", PrintTestKit.DeviceKey);
        Assert.Equal(HttpStatusCode.OK, claim.Status);

        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs/{job.Uid}/Payload?terminalId={terminal.Uid}", PrintTestKit.DeviceKey);
        Assert.Equal(HttpStatusCode.OK, status);
        var payload = KdsApiTestHost.Parse<PrintPayloadResponse>(body);
        Assert.Equal("OK", payload.ErrorCode);
        Assert.Equal(job.Uid, payload.JobId);
        Assert.Equal("Image", payload.RenderMode);
        Assert.Equal("RasterGsv0", payload.ContentType);
        Assert.Equal(384, payload.WidthDots);
        Assert.True(payload.TotalRows > 0);
        Assert.Equal(1024, payload.SuggestedChunkBytes);
        Assert.True(payload.TotalBytes > 0);
        var bytes = Convert.FromBase64String(payload.PayloadBase64);
        Assert.Equal(payload.TotalBytes, bytes.Length);
        Assert.Equal(new byte[] { 0x1D, 0x76, 0x30, 0x00 }, bytes[..4]);

        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs/{job.Uid}/Payload?terminalId={terminal.Uid}", PrintTestKit.DeviceKey);
        var second = KdsApiTestHost.Parse<PrintPayloadResponse>(body);
        Assert.Equal(payload.PayloadBase64, second.PayloadBase64);
        Assert.True(host.Services.GetService(typeof(Kds.Api.Services.PrintPayloadCache)) is not null);

        // ④ 租约过期 → 409 LeaseExpired
        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrintJobs.SingleAsync(j => j.Uid == job.Uid);
            row.LeaseUntil = PrintTestKit.Truncate(DateTimeOffset.Now.AddMinutes(-5));
            await db.SaveChangesAsync();
        }

        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs/{job.Uid}/Payload?terminalId={terminal.Uid}", PrintTestKit.DeviceKey);
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_JOB_STATE_INVALID", "LeaseExpired");
    }

    [Fact]
    public async Task E3_result_success_is_idempotent_and_updates_job()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var otherTerminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true, deviceKey: "device-key-2");
        var printer = await PrintTestKit.CreateUsbPrinterAsync(host, "打印机", terminal.Uid);
        var job = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Printing, leaseUntil: DateTimeOffset.Now.AddMinutes(2));

        // 非本终端任务 → 409 NotClaimedByTerminal
        var (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Print/Jobs/{job.Uid}/Result", "device-key-2",
            new PrintResultRequest { TerminalId = otherTerminal.Uid, Success = true, ElapsedMs = 10 });
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_JOB_STATE_INVALID", "NotClaimedByTerminal");

        // deviceKey 错 → 401
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Print/Jobs/{job.Uid}/Result", "bad-key",
            new PrintResultRequest { TerminalId = terminal.Uid, Success = true, ElapsedMs = 10 });
        PrintTestKit.AssertError(status, body, HttpStatusCode.Unauthorized, "UNAUTHORIZED", "DeviceKeyMismatch");

        // 成功回执
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Print/Jobs/{job.Uid}/Result", PrintTestKit.DeviceKey,
            new PrintResultRequest { TerminalId = terminal.Uid, Success = true, ElapsedMs = 850 });
        Assert.Equal(HttpStatusCode.OK, status);
        var ok = KdsApiTestHost.Parse<PrintResultResponse>(body);
        Assert.Equal("OK", ok.ErrorCode);
        Assert.Equal("Success", ok.Status);
        Assert.NotNull(ok.FinishedAt);
        Assert.False(ok.Idempotent);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == job.Uid);
            Assert.Equal(PrintJobStatuses.Success, row.Status);
            Assert.Equal(850, row.ElapsedMs);
            Assert.Equal(printer.Uid, row.LastPrinterId);
            Assert.Null(row.LeaseUntil);
            Assert.NotNull(row.CompletedAt);
        }

        // 重复回执 → 200 幂等且不改库
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Print/Jobs/{job.Uid}/Result", PrintTestKit.DeviceKey,
            new PrintResultRequest { TerminalId = terminal.Uid, Success = true, ElapsedMs = 999 });
        Assert.Equal(HttpStatusCode.OK, status);
        var idempotent = KdsApiTestHost.Parse<PrintResultResponse>(body);
        Assert.Equal("Success", idempotent.Status);
        Assert.True(idempotent.Idempotent);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == job.Uid);
            Assert.Equal(850, row.ElapsedMs);
        }
    }

    [Fact]
    public async Task E3_result_failure_requires_error_code_normalizes_unknown_and_rejects_cancelled()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true);
        var printer = await PrintTestKit.CreateUsbPrinterAsync(host, "打印机", terminal.Uid);
        var job = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Printing, leaseUntil: DateTimeOffset.Now.AddMinutes(2));

        // 失败缺 ErrorCode → 400 ErrorCodeRequired
        var (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Print/Jobs/{job.Uid}/Result", PrintTestKit.DeviceKey,
            new PrintResultRequest { TerminalId = terminal.Uid, Success = false });
        PrintTestKit.AssertError(status, body, HttpStatusCode.BadRequest, "VALIDATION_FAILED", "ErrorCodeRequired");

        // 未知 ErrorCode 归一为 UNKNOWN；ErrorMessage 截断 500；RetryCount+1 + NextRetryAt
        var longMessage = new string('x', 600);
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Print/Jobs/{job.Uid}/Result", PrintTestKit.DeviceKey,
            new PrintResultRequest { TerminalId = terminal.Uid, Success = false, ErrorCode = "BOGUS_CODE", ErrorMessage = longMessage, ElapsedMs = 120 });
        Assert.Equal(HttpStatusCode.OK, status);
        var failed = KdsApiTestHost.Parse<PrintResultResponse>(body);
        Assert.Equal("Failed", failed.Status);
        Assert.Equal(1, failed.RetryCount);
        Assert.NotNull(failed.NextRetryAt);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == job.Uid);
            Assert.Equal(PrintJobStatuses.Failed, row.Status);
            Assert.Equal("UNKNOWN", row.ErrorCode);
            Assert.Equal(500, row.ErrorMessage!.Length);
            Assert.Equal(1, row.RetryCount);
            Assert.Null(row.LeaseUntil);
        }

        // 已 Cancelled → 409 StatusNotPrintable
        var cancelled = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Cancelled);
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Print/Jobs/{cancelled.Uid}/Result", PrintTestKit.DeviceKey,
            new PrintResultRequest { TerminalId = terminal.Uid, Success = true, ElapsedMs = 1 });
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_JOB_STATE_INVALID", "StatusNotPrintable");
    }

    [Fact]
    public async Task E4_reprint_requires_enable_reprint_and_creates_new_print_index_for_terminal_jobs()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: true, enableReprint: false);
        var printer = await PrintTestKit.CreateUsbPrinterAsync(host, "打印机", terminal.Uid);
        var successJob = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Success, completedAt: DateTimeOffset.Now);
        var pendingJob = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid, status: PrintJobStatuses.Pending);

        // EnableReprint=0 → 403 TERMINAL_NOT_ALLOWED EnableReprintDisabled
        var (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Terminal/{terminal.Uid}/Print/Reprint", PrintTestKit.DeviceKey,
            new PrintTerminalReprintRequest { JobId = successJob.Uid });
        PrintTestKit.AssertError(status, body, HttpStatusCode.Forbidden, "TERMINAL_NOT_ALLOWED", "EnableReprintDisabled");

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(t => t.Uid == terminal.Uid);
            row.EnableReprint = true;
            await db.SaveChangesAsync();
        }

        // Pending 任务不可补打 → 409 StatusNotPrintable
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Terminal/{terminal.Uid}/Print/Reprint", PrintTestKit.DeviceKey,
            new PrintTerminalReprintRequest { JobId = pendingJob.Uid });
        PrintTestKit.AssertError(status, body, HttpStatusCode.Conflict, "PRINT_JOB_STATE_INVALID", "StatusNotPrintable");

        // 不存在 → 404 PRINT_JOB_NOT_FOUND
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Terminal/{terminal.Uid}/Print/Reprint", PrintTestKit.DeviceKey,
            new PrintTerminalReprintRequest { JobId = Guid.NewGuid() });
        PrintTestKit.AssertError(status, body, HttpStatusCode.NotFound, "PRINT_JOB_NOT_FOUND");

        // deviceKey 错 → 401
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Terminal/{terminal.Uid}/Print/Reprint", "bad-key",
            new PrintTerminalReprintRequest { JobId = successJob.Uid });
        PrintTestKit.AssertError(status, body, HttpStatusCode.Unauthorized, "UNAUTHORIZED", "DeviceKeyMismatch");

        // 成功补打（ReRender 缺省 false → 逐字复制快照）
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Post, $"/api/Terminal/{terminal.Uid}/Print/Reprint", PrintTestKit.DeviceKey,
            new PrintTerminalReprintRequest { JobId = successJob.Uid });
        Assert.Equal(HttpStatusCode.OK, status);
        var reprint = KdsApiTestHost.Parse<AdminWriteResponse<PrintJobDto>>(body);
        Assert.Equal("OK", reprint.ErrorCode);
        Assert.Equal(2, reprint.Item.PrintIndex);
        Assert.Equal(successJob.Uid, reprint.Item.SourceJobId);
        Assert.Equal(PrintJobStatuses.Pending, reprint.Item.Status);
        Assert.Equal(printer.Uid, reprint.Item.PrinterId);
        Assert.Equal(terminal.Uid, reprint.Item.ExecutorTerminalId);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Uid == reprint.Item.Uid);
            Assert.Equal(successJob.ContentSnapshot, row.ContentSnapshot);
            Assert.Equal(90, row.Priority);
            Assert.Equal(successJob.IdempotencyKey, row.IdempotencyKey);
            Assert.Equal(successJob.RenderMode, row.RenderMode);
        }
    }
}
