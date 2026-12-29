namespace Kds.Api.Services;

using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Printing;
using Kds.Printing.Queue;
using Kds.Printing.Rendering;
using Kds.Printing.Rules;
using Kds.Printing.Snapshot;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 执行端打印端点服务（设计 §9.5 E1–E4）：鉴权（<c>X-Kds-DeviceKey</c> / query <c>deviceKey</c>）、
/// 原子 claim、渲染字节流（LRU 缓存）、回执、屏端补打。
/// </summary>
public sealed class PrintTerminalService(
    KdsDbContext db,
    IPrintQueueStore queueStore,
    PrintJobRenderer renderer,
    PrintPayloadCache cache,
    PrintAdminJobService adminJobs,
    TimeProvider clock)
{
    private const int DefaultClaimMax = 10;
    private const int MinClaimMax = 1;
    private const int MaxClaimMax = 20;
    private const int MaxErrorMessageLength = 500;

    private DateTimeOffset Now() => PrintWire.Truncate(clock.GetLocalNow());

    // ───────────────────────── E1 原子 claim ─────────────────────────

    /// <summary>E1 <c>GET /api/Print/Jobs?terminalId=&amp;max=</c>：原子 claim（只领本终端通道任务）。</summary>
    /// <param name="terminalId">执行终端 <c>Uid</c>。</param>
    /// <param name="deviceKeyHeader">请求头 <c>X-Kds-DeviceKey</c>。</param>
    /// <param name="deviceKeyQuery">query <c>deviceKey</c>（可空）。</param>
    /// <param name="max">最多领取条数（缺省 10，范围 1–20）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintClaimResponse>> ClaimJobsAsync(
        Guid terminalId,
        string? deviceKeyHeader,
        string? deviceKeyQuery,
        int? max,
        CancellationToken cancellationToken = default)
    {
        var (terminal, authError, authReason) = await AuthenticateAsync(terminalId, deviceKeyHeader, deviceKeyQuery, cancellationToken).ConfigureAwait(false);
        if (terminal is null)
            return PrintOutcome.Fail<PrintClaimResponse>(authError!.Value, authReason);

        if (!terminal.EnablePrint)
            return PrintOutcome.Fail<PrintClaimResponse>(ErrorCode.TerminalNotAllowed, "EnablePrintDisabled");

        var resolvedMax = max is null ? DefaultClaimMax : Math.Clamp(max.Value, MinClaimMax, MaxClaimMax);
        var now = Now();
        var storeId = await queueStore.ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(storeId))
            return PrintOutcome.Ok(new PrintClaimResponse(ErrorCode.Ok.ToWireName(), now, []));

        var printers = await queueStore.LoadPrintersAsync(storeId, cancellationToken).ConfigureAwait(false);
        var printersByUid = printers.ToDictionary(static p => p.Uid);

        var jobs = new List<PrintClaimJobDto>();
        for (var index = 0; index < resolvedMax; index++)
        {
            var job = await queueStore
                .ClaimNextForTerminalAsync(storeId, terminalId, printers, now, cancellationToken)
                .ConfigureAwait(false);
            if (job is null)
                break;

            var actualPrinterId = job.LastPrinterId ?? job.PrinterId;
            printersByUid.TryGetValue(actualPrinterId, out var printer);
            printer ??= printersByUid.GetValueOrDefault(job.PrinterId);

            PrintPayload? payload = null;
            try
            {
                payload = RenderAndCache(job, printer?.PrinterName);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or JsonException)
            {
                // 渲染失败不阻断领单：任务已进入 Printing，E2 会在终端取字节时再次渲染并暴露错误
            }

            var contentType = payload?.ContentType
                ?? (string.Equals(job.RenderMode, nameof(PrintRenderMode.EscPos), StringComparison.Ordinal)
                    ? PrintPayload.ContentTypeEscPosStream
                    : PrintPayload.ContentTypeRasterGsv0);

            jobs.Add(new PrintClaimJobDto(
                job.Uid,
                job.PrinterId,
                printer?.PrinterName ?? string.Empty,
                printer?.PaperWidth ?? PrintPaperWidth.Mm58,
                job.RenderMode,
                job.RenderModeSource,
                contentType,
                payload?.Bytes.Length ?? 0,
                PrintWire.SuggestedChunkBytes(printer?.ConnectionType),
                now + PrintQueueRules.LeaseDuration,
                job.PrintIndex,
                $"/api/Print/Jobs/{job.Uid:D}/Payload"));
        }

        return PrintOutcome.Ok(new PrintClaimResponse(ErrorCode.Ok.ToWireName(), now, jobs));
    }

    // ───────────────────────── E2 取字节流 ─────────────────────────

    /// <summary>E2 <c>GET /api/Print/Jobs/{jobId}/Payload?terminalId=</c>：渲染 + LRU 缓存 + 页首页脚注入。</summary>
    /// <param name="jobId">任务主键。</param>
    /// <param name="terminalId">执行终端 <c>Uid</c>。</param>
    /// <param name="deviceKeyHeader">请求头 <c>X-Kds-DeviceKey</c>。</param>
    /// <param name="deviceKeyQuery">query <c>deviceKey</c>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintPayloadResponse>> GetPayloadAsync(
        Guid jobId,
        Guid terminalId,
        string? deviceKeyHeader,
        string? deviceKeyQuery,
        CancellationToken cancellationToken = default)
    {
        var (terminal, authError, authReason) = await AuthenticateAsync(terminalId, deviceKeyHeader, deviceKeyQuery, cancellationToken).ConfigureAwait(false);
        if (terminal is null)
            return PrintOutcome.Fail<PrintPayloadResponse>(authError!.Value, authReason);

        var job = await db.PrintJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Uid == jobId, cancellationToken)
            .ConfigureAwait(false);
        if (job is null)
            return PrintOutcome.Fail<PrintPayloadResponse>(ErrorCode.PrintJobNotFound);

        if (job.ExecutorTerminalId != terminalId || !string.Equals(job.Status, PrintJobStatuses.Printing, StringComparison.Ordinal))
            return PrintOutcome.Fail<PrintPayloadResponse>(ErrorCode.PrintJobStateInvalid, "NotClaimedByTerminal");

        var now = Now();
        if (job.LeaseUntil is { } leaseUntil && leaseUntil < now)
            return PrintOutcome.Fail<PrintPayloadResponse>(ErrorCode.PrintJobStateInvalid, "LeaseExpired");

        var actualPrinterId = job.LastPrinterId ?? job.PrinterId;
        var printer = await db.PrinterConfigs
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Uid == actualPrinterId, cancellationToken)
            .ConfigureAwait(false);

        var cacheKey = PrintPayloadCache.BuildKey(job.Uid, job.RetryCount, job.LastPrinterId);
        if (!cache.TryGet(cacheKey, out var payload))
        {
            payload = RenderJob(job.ContentSnapshot, job.RenderMode, job.PrinterId, job.LastPrinterId, printer?.PrinterName, job.PrintIndex, job.Trigger);
            cache.Set(cacheKey, payload);
        }

        var warnings = new List<string>();
        foreach (var warning in payload.Warnings)
            AddUnique(warnings, warning);
        var snapshot = ContentSnapshotJson.Deserialize(job.ContentSnapshot);
        if (snapshot is not null)
        {
            foreach (var warning in snapshot.Warnings)
                AddUnique(warnings, warning);
        }

        return PrintOutcome.Ok(new PrintPayloadResponse(
            ErrorCode.Ok.ToWireName(),
            job.Uid,
            job.RenderMode,
            payload.ContentType,
            payload.WidthDots,
            payload.TotalRows,
            payload.Bytes.Length,
            PrintWire.SuggestedChunkBytes(printer?.ConnectionType),
            Convert.ToBase64String(payload.Bytes),
            warnings));
    }

    // ───────────────────────── E3 回执 ─────────────────────────

    /// <summary>E3 <c>POST /api/Print/Jobs/{jobId}/Result</c>：回执（幂等；ErrorCode 白名单归一）。</summary>
    /// <param name="jobId">任务主键。</param>
    /// <param name="request">回执请求。</param>
    /// <param name="deviceKeyHeader">请求头 <c>X-Kds-DeviceKey</c>。</param>
    /// <param name="deviceKeyQuery">query <c>deviceKey</c>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<PrintResultResponse>> SubmitResultAsync(
        Guid jobId,
        PrintResultRequest request,
        string? deviceKeyHeader,
        string? deviceKeyQuery,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TerminalId is not { } terminalId || terminalId == Guid.Empty)
            return PrintOutcome.Fail<PrintResultResponse>(ErrorCode.ValidationFailed, "TerminalIdRequired");

        var (terminal, authError, authReason) = await AuthenticateAsync(terminalId, deviceKeyHeader, deviceKeyQuery, cancellationToken).ConfigureAwait(false);
        if (terminal is null)
            return PrintOutcome.Fail<PrintResultResponse>(authError!.Value, authReason);

        var job = await db.PrintJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Uid == jobId, cancellationToken)
            .ConfigureAwait(false);
        if (job is null)
            return PrintOutcome.Fail<PrintResultResponse>(ErrorCode.PrintJobNotFound);

        if (job.ExecutorTerminalId != terminal.Uid)
            return PrintOutcome.Fail<PrintResultResponse>(ErrorCode.PrintJobStateInvalid, "NotClaimedByTerminal");

        if (string.Equals(job.Status, PrintJobStatuses.Success, StringComparison.Ordinal))
        {
            // 对已 Success 的任务重复回执 → 200 幂等，不改库（设计 §9.5 E3）
            return PrintOutcome.Ok(new PrintResultResponse(
                ErrorCode.Ok.ToWireName(),
                job.Uid,
                PrintJobStatuses.Success,
                FinishedAt: job.CompletedAt,
                Idempotent: true));
        }

        if (!string.Equals(job.Status, PrintJobStatuses.Printing, StringComparison.Ordinal))
            return PrintOutcome.Fail<PrintResultResponse>(ErrorCode.PrintJobStateInvalid, "StatusNotPrintable");

        var now = Now();
        var elapsedMs = Math.Max(0, request.ElapsedMs ?? 0);

        if (request.Success)
        {
            var actualPrinterId = job.LastPrinterId ?? job.PrinterId;
            var applied = await queueStore.MarkSuccessAsync(job.Uid, actualPrinterId, elapsedMs, now, cancellationToken).ConfigureAwait(false);
            if (applied)
            {
                return PrintOutcome.Ok(new PrintResultResponse(
                    ErrorCode.Ok.ToWireName(),
                    job.Uid,
                    PrintJobStatuses.Success,
                    FinishedAt: now));
            }

            return await ResolveRacedSuccessAsync(job.Uid, cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(request.ErrorCode))
            return PrintOutcome.Fail<PrintResultResponse>(ErrorCode.ValidationFailed, "ErrorCodeRequired");

        var errorCode = PrintWire.NormalizeResultErrorCode(request.ErrorCode);
        var message = Truncate(request.ErrorMessage, MaxErrorMessageLength);
        var update = await queueStore
            .MarkFailedAsync(job.Uid, errorCode, message, elapsedMs, now, cancellationToken)
            .ConfigureAwait(false);
        if (!update.Applied)
            return await ResolveRacedSuccessAsync(job.Uid, cancellationToken).ConfigureAwait(false);

        var status = string.IsNullOrEmpty(update.Status) ? PrintJobStatuses.Failed : update.Status;
        DateTimeOffset? nextRetryAt = string.Equals(status, PrintJobStatuses.Failed, StringComparison.Ordinal)
            ? now + PrintQueueRules.BackoffFor(update.RetryCount)
            : null;
        return PrintOutcome.Ok(new PrintResultResponse(
            ErrorCode.Ok.ToWireName(),
            job.Uid,
            status,
            RetryCount: update.RetryCount,
            NextRetryAt: nextRetryAt));
    }

    // ───────────────────────── E4 屏端补打 ─────────────────────────

    /// <summary>E4 <c>POST /api/Terminal/{terminalId}/Print/Reprint</c>：屏端补打（需 <c>EnableReprint=1</c>）。</summary>
    /// <param name="terminalId">执行终端 <c>Uid</c>。</param>
    /// <param name="request">补打请求（<c>{ JobId, ReRender }</c>）。</param>
    /// <param name="deviceKeyHeader">请求头 <c>X-Kds-DeviceKey</c>。</param>
    /// <param name="deviceKeyQuery">query <c>deviceKey</c>。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<ApiOutcome<AdminWriteResponse<PrintJobDto>>> TerminalReprintAsync(
        Guid terminalId,
        PrintTerminalReprintRequest request,
        string? deviceKeyHeader,
        string? deviceKeyQuery,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var (terminal, authError, authReason) = await AuthenticateAsync(terminalId, deviceKeyHeader, deviceKeyQuery, cancellationToken).ConfigureAwait(false);
        if (terminal is null)
            return PrintOutcome.Fail<AdminWriteResponse<PrintJobDto>>(authError!.Value, authReason);

        if (!terminal.EnableReprint)
            return PrintOutcome.Fail<AdminWriteResponse<PrintJobDto>>(ErrorCode.TerminalNotAllowed, "EnableReprintDisabled");

        if (request.JobId is not { } jobId || jobId == Guid.Empty)
            return PrintOutcome.Fail<AdminWriteResponse<PrintJobDto>>(ErrorCode.ValidationFailed, "JobIdRequired");

        var operatorName = string.IsNullOrWhiteSpace(terminal.StaffName) ? terminal.TerminalName : terminal.StaffName!;
        return await adminJobs
            .ReprintAsync(jobId, request.ReRender ?? false, operatorName, cancellationToken)
            .ConfigureAwait(false);
    }

    // ───────────────────────── 内部 ─────────────────────────

    /// <summary>
    /// 终端鉴权（设计 §9.5：<c>X-Kds-DeviceKey</c> 或 query <c>deviceKey</c>）：
    /// 终端不存在 → 401 <c>UNAUTHORIZED</c> <c>TerminalNotFound</c>；
    /// 配置了 <c>DeviceKey</c> 而请求缺失/不等 → 401 <c>UNAUTHORIZED</c> <c>DeviceKeyMismatch</c>；
    /// 终端停用 → 403 <c>TERMINAL_DISABLED</c>。
    /// </summary>
    private async Task<(TerminalConfig? Terminal, ErrorCode? Error, string? Reason)> AuthenticateAsync(
        Guid terminalId,
        string? deviceKeyHeader,
        string? deviceKeyQuery,
        CancellationToken cancellationToken)
    {
        var terminal = await db.TerminalConfigs
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Uid == terminalId && !t.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (terminal is null)
            return (null, ErrorCode.Unauthorized, "TerminalNotFound");

        if (!string.IsNullOrWhiteSpace(terminal.DeviceKey))
        {
            var provided = !string.IsNullOrWhiteSpace(deviceKeyHeader) ? deviceKeyHeader : deviceKeyQuery;
            if (string.IsNullOrWhiteSpace(provided) || !string.Equals(terminal.DeviceKey, provided, StringComparison.Ordinal))
                return (null, ErrorCode.Unauthorized, "DeviceKeyMismatch");
        }

        if (!terminal.IsEnabled)
            return (null, ErrorCode.TerminalDisabled, "TerminalDisabled");

        return (terminal, null, null);
    }

    private PrintPayload RenderAndCache(ClaimedPrintJob job, string? actualPrinterName)
    {
        var key = PrintPayloadCache.BuildKey(job.Uid, job.RetryCount, job.LastPrinterId);
        if (cache.TryGet(key, out var cached))
            return cached;

        var payload = RenderJob(
            job.ContentSnapshot,
            job.RenderMode,
            job.PrinterId,
            job.LastPrinterId,
            actualPrinterName,
            job.PrintIndex,
            job.Trigger);
        cache.Set(key, payload);
        return payload;
    }

    private PrintPayload RenderJob(
        string contentSnapshot,
        string renderMode,
        Guid printerId,
        Guid? lastPrinterId,
        string? actualPrinterName,
        int printIndex,
        string? trigger)
        => renderer.Render(new PrintJobRenderInput
        {
            ContentSnapshot = contentSnapshot,
            RenderMode = renderMode,
            PrinterId = printerId,
            LastPrinterId = lastPrinterId,
            ActualPrinterName = actualPrinterName,
            PrintIndex = printIndex,
            Trigger = trigger,
        });

    private async Task<ApiOutcome<PrintResultResponse>> ResolveRacedSuccessAsync(Guid jobUid, CancellationToken cancellationToken)
    {
        var current = await db.PrintJobs
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Uid == jobUid, cancellationToken)
            .ConfigureAwait(false);
        if (current is not null && string.Equals(current.Status, PrintJobStatuses.Success, StringComparison.Ordinal))
        {
            return PrintOutcome.Ok(new PrintResultResponse(
                ErrorCode.Ok.ToWireName(),
                jobUid,
                PrintJobStatuses.Success,
                FinishedAt: current.CompletedAt,
                Idempotent: true));
        }

        return PrintOutcome.Fail<PrintResultResponse>(ErrorCode.PrintJobStateInvalid, "StatusNotPrintable");
    }

    private static string? Truncate(string? message, int maxLength)
    {
        if (message is null)
            return null;
        return message.Length <= maxLength ? message : message[..maxLength];
    }

    private static void AddUnique(List<string> list, string value)
    {
        if (!list.Contains(value, StringComparer.Ordinal))
            list.Add(value);
    }
}
