namespace Kds.App.Printing;

using System.Diagnostics;
using System.Globalization;
using Kds.App.Core;

/// <summary>
/// 租约预算纯函数（设计 §4.4 / §8.2 T7）：
/// <c>B = min(90s, max(15s, (LeaseUntil − ServerNow) − (now − ServerNow) − 15s))</c>；
/// 一律用服务端相对时间 + 本地单调时钟，不看终端墙上时钟（P25）。
/// </summary>
public static class PrintLeaseBudget
{
    /// <summary>预算上限 90s。</summary>
    public static readonly TimeSpan MaxBudget = TimeSpan.FromSeconds(90);

    /// <summary>预算下限 15s。</summary>
    public static readonly TimeSpan MinBudget = TimeSpan.FromSeconds(15);

    /// <summary>留给 E3 回执的余量 15s。</summary>
    public static readonly TimeSpan SafetyMargin = TimeSpan.FromSeconds(15);

    /// <summary>计算单笔打印预算。</summary>
    /// <param name="leaseUntil">E1 返回的租约到期时刻（服务端时间）。</param>
    /// <param name="serverNow">E1 返回的 ServerNow。</param>
    /// <param name="now">当前时刻（按 ServerNow + 本地单调流逝推算）。</param>
    public static TimeSpan Compute(DateTimeOffset leaseUntil, DateTimeOffset serverNow, DateTimeOffset now)
    {
        var remaining = (leaseUntil - serverNow) - (now - serverNow);
        var budget = remaining - SafetyMargin;
        if (budget < MinBudget)
        {
            return MinBudget;
        }

        return budget > MaxBudget ? MaxBudget : budget;
    }
}

/// <summary>
/// 本地打印执行器后台循环状态机（设计 §4.3 / §4.4 / §4.10）：
/// 单并发 <c>max=1</c>、空闲 1500ms、401/403/400 降频 10s、网络异常退避 1.5/3/5/10s、
/// E3 回执重试 1/2/4s 后放弃、退出取消不发 E3。
/// </summary>
public sealed class PrintExecutorLoop
{
    private static readonly TimeSpan[] NetworkBackoff =
    [
        TimeSpan.FromMilliseconds(1500),
        TimeSpan.FromSeconds(3),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
    ];

    private static readonly TimeSpan[] ResultRetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
    ];

    private static readonly TimeSpan RejectedThrottle = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan E2RetryDelay = TimeSpan.FromSeconds(1);

    private readonly PrintExecutorOptions _options;
    private readonly PrintApiClient _api;
    private readonly IPrinterQueueTransport _transport;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<TimeSpan> _elapsed;
    private readonly Action<string, string> _log;
    private readonly Guid _terminalId;
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();

    /// <summary>构造执行器循环；<paramref name="delay"/> / <paramref name="elapsed"/> / <paramref name="log"/> 可注入（测试用）。</summary>
    public PrintExecutorLoop(
        PrintExecutorOptions options,
        PrintApiClient api,
        IPrinterQueueTransport transport,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<TimeSpan>? elapsed = null,
        Action<string, string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(api);
        ArgumentNullException.ThrowIfNull(transport);
        _options = options;
        _api = api;
        _transport = transport;
        _terminalId = Guid.Parse(options.TerminalId);
        _delay = delay ?? ((duration, token) => Task.Delay(duration, token));
        _elapsed = elapsed ?? (() => _stopwatch.Elapsed);
        _log = log ?? DefaultLog;
    }

    /// <summary>主循环；<paramref name="ct"/> 取消（应用退出）后尽快退出，在途单不发 E3。</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        Log("INFO", $"打印执行器启动 terminal={_options.TerminalId} server={_options.ServerBaseUrl} poll={_options.PollIdleMs}ms");
        var backoffIndex = 0;
        string? rejectedKey = null;
        var waitBeforeClaim = false;
        var wait = TimeSpan.Zero;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (waitBeforeClaim)
                {
                    await _delay(wait, ct).ConfigureAwait(false);
                    waitBeforeClaim = false;
                }

                var claim = await _api.ClaimAsync(_terminalId, 1, ct).ConfigureAwait(false);
                if (claim.Kind == PrintApiResultKind.NetworkError)
                {
                    wait = NextBackoff(ref backoffIndex);
                    waitBeforeClaim = true;
                    continue;
                }

                if (!claim.IsSuccess)
                {
                    var status = claim.HttpStatus ?? 0;
                    if (status is 400 or 401 or 403)
                    {
                        // 401 / 403 / 400：配置错误，10s 降频 + 状态切换 1 行 WARN
                        var key = status switch
                        {
                            400 => "TerminalIdRequired",
                            401 => claim.Reason ?? claim.ErrorCode ?? "UNAUTHORIZED",
                            _ => claim.Reason ?? claim.ErrorCode ?? "FORBIDDEN",
                        };
                        if (!string.Equals(rejectedKey, key, StringComparison.Ordinal))
                        {
                            rejectedKey = key;
                            Log("WARN", $"打印执行器被拒：{key}（降频 10s）");
                        }

                        wait = RejectedThrottle;
                        waitBeforeClaim = true;
                        continue;
                    }

                    // 404 / 5xx / 其他 → 退避 1.5/3/5/10s
                    wait = NextBackoff(ref backoffIndex);
                    waitBeforeClaim = true;
                    continue;
                }

                backoffIndex = 0;
                rejectedKey = null;

                var response = claim.Value!;
                if (response.Jobs is null || response.Jobs.Count == 0)
                {
                    wait = TimeSpan.FromMilliseconds(_options.PollIdleMs);
                    waitBeforeClaim = true;
                    continue;
                }

                // max=1：每轮只处理 1 条（D6）
                var job = response.Jobs[0];
                var claimClock = _elapsed();
                Log(
                    "INFO",
                    $"打印认领 job={job.JobId:N} printer=\"{job.PrinterName}\" mode={job.RenderMode} bytes={job.TotalBytes} lease={job.LeaseUntil:o}");

                await ExecuteJobAsync(job, response.ServerNow, claimClock, ct).ConfigureAwait(false);

                // 领到过 → 立刻再 E1（不在轮次间等待）
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log("ERROR", $"打印执行器异常：{ex.GetType().Name}: {ex.Message}");
                wait = NextBackoff(ref backoffIndex);
                waitBeforeClaim = true;
            }
        }
    }

    private async Task ExecuteJobAsync(PrintClaimJob job, DateTimeOffset serverNow, TimeSpan claimClock, CancellationToken ct)
    {
        // E2 取字节（网络异常重试 1 次，间隔 1s）
        var payloadOutcome = await _api.GetPayloadAsync(job.JobId, _terminalId, ct).ConfigureAwait(false);
        if (payloadOutcome.Kind == PrintApiResultKind.NetworkError)
        {
            await _delay(E2RetryDelay, ct).ConfigureAwait(false);
            payloadOutcome = await _api.GetPayloadAsync(job.JobId, _terminalId, ct).ConfigureAwait(false);
        }

        if (payloadOutcome.Kind == PrintApiResultKind.NetworkError)
        {
            Log("WARN", $"E2 取载荷失败 job={job.JobId:N} 原因={payloadOutcome.ErrorMessage}");
            await ReportResultAsync(job.JobId, false, "UNKNOWN", $"E2 fetch failed: {payloadOutcome.ErrorMessage}", 0, ct).ConfigureAwait(false);
            return;
        }

        if (!payloadOutcome.IsSuccess)
        {
            var status = payloadOutcome.HttpStatus ?? 0;
            if (status is 404 or 409)
            {
                // 已不归本终端：不送打印、不发 E3，回 E1
                Log("WARN", $"E2 放弃 job={job.JobId:N} http={status} reason={payloadOutcome.Reason ?? payloadOutcome.ErrorCode}");
                return;
            }

            if (status is 400 or 401 or 403)
            {
                Log("WARN", $"E2 被拒 job={job.JobId:N} http={status} reason={payloadOutcome.Reason ?? payloadOutcome.ErrorCode}");
                return;
            }

            // 5xx（渲染异常）→ 不送打印 → E3 Failed UNKNOWN
            await ReportResultAsync(job.JobId, false, "UNKNOWN", $"E2 render failed: HTTP {status}", 0, ct).ConfigureAwait(false);
            return;
        }

        var payload = payloadOutcome.Value!;
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(payload.PayloadBase64 ?? string.Empty);
        }
        catch (FormatException)
        {
            Log("WARN", $"E2 载荷 base64 非法 job={job.JobId:N}");
            await ReportResultAsync(job.JobId, false, "UNKNOWN", "E2 payload invalid base64", 0, ct).ConfigureAwait(false);
            return;
        }

        if (bytes.Length != payload.TotalBytes)
        {
            Log("WARN", $"E2 载荷长度不符 job={job.JobId:N} expected={payload.TotalBytes} actual={bytes.Length}");
            await ReportResultAsync(
                job.JobId,
                false,
                "UNKNOWN",
                $"E2 payload length mismatch: expected {payload.TotalBytes}, actual {bytes.Length}",
                0,
                ct).ConfigureAwait(false);
            return;
        }

        // 预算从「E2 返回 200、准备写打印机」开始量（§4.4）
        var nowEstimate = serverNow + (_elapsed() - claimClock);
        var budget = PrintLeaseBudget.Compute(job.LeaseUntil, serverNow, nowEstimate);
        var chunkBytes = payload.SuggestedChunkBytes > 0
            ? payload.SuggestedChunkBytes
            : (job.SuggestedChunkBytes > 0 ? job.SuggestedChunkBytes : 1024);
        var submit = new PrintSubmitRequest(
            (job.PrinterName ?? string.Empty).Trim(),
            $"Kds:{job.JobId:N}",
            bytes,
            chunkBytes,
            budget);

        var printStart = _elapsed();
        PrintTransportResult result;
        try
        {
            result = await _transport.PrintAsync(submit, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 退出取消：不发 E3（该单由租约到期回收）
            throw;
        }
        catch (OperationCanceledException)
        {
            result = new PrintTransportResult(PrintJobOutcome.WriteTimeout, "transport cancelled", _elapsed() - printStart);
        }
        catch (Exception ex)
        {
            result = new PrintTransportResult(PrintJobOutcome.Unknown, $"{ex.GetType().Name}: {ex.Message}", _elapsed() - printStart);
        }

        var elapsedMs = (int)Math.Max(0, (_elapsed() - printStart).TotalMilliseconds);
        var success = result.Outcome == PrintJobOutcome.Success;
        if (success)
        {
            Log("INFO", $"打印完成 job={job.JobId:N} elapsed={elapsedMs}ms");
            await ReportResultAsync(job.JobId, true, null, null, elapsedMs, ct).ConfigureAwait(false);
            return;
        }

        var code = PrintErrorMapper.ToErrorCode(result.Outcome) ?? "UNKNOWN";
        Log("WARN", $"打印失败 job={job.JobId:N} code={code} detail=\"{Truncate(result.Detail ?? string.Empty, 200)}\" elapsed={elapsedMs}ms");
        await ReportResultAsync(job.JobId, false, code, result.Detail, elapsedMs, ct).ConfigureAwait(false);
    }

    /// <summary>E3 回执：网络 / 5xx 失败按 1s/2s/4s 重试 ≤3 次后放弃；409 等非重试错误直接记 WARN。</summary>
    private async Task ReportResultAsync(
        Guid jobId,
        bool success,
        string? errorCode,
        string? errorMessage,
        int elapsedMs,
        CancellationToken ct)
    {
        var request = new PrintResultRequest
        {
            TerminalId = _options.TerminalId,
            Success = success,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage is null ? null : Truncate(errorMessage, 500),
            ElapsedMs = elapsedMs,
        };

        for (var attempt = 1; ; attempt++)
        {
            var outcome = await _api.SubmitResultAsync(jobId, request, ct).ConfigureAwait(false);
            if (outcome.IsSuccess)
            {
                Log("INFO", $"打印回执 job={jobId:N} status={outcome.Value?.Status ?? "Unknown"}");
                return;
            }

            if (outcome.Kind == PrintApiResultKind.HttpError)
            {
                var status = outcome.HttpStatus ?? 0;
                if (status is 400 or 401 or 403 or 409)
                {
                    Log("WARN", $"打印回执被拒 job={jobId:N} http={status} reason={outcome.Reason ?? outcome.ErrorCode}");
                    return;
                }
            }

            var httpText = outcome.HttpStatus?.ToString(CultureInfo.InvariantCulture) ?? "network";
            Log("WARN", $"打印回执失败 job={jobId:N} attempt={attempt} http={httpText}");
            if (attempt > ResultRetryDelays.Length)
            {
                Log("ERROR", $"打印回执放弃 job={jobId:N}（等待租约回收）");
                return;
            }

            await _delay(ResultRetryDelays[attempt - 1], ct).ConfigureAwait(false);
        }
    }

    private static TimeSpan NextBackoff(ref int index)
    {
        var value = NetworkBackoff[Math.Min(index, NetworkBackoff.Length - 1)];
        if (index < NetworkBackoff.Length - 1)
        {
            index++;
        }

        return value;
    }

    private static string Truncate(string text, int maxLength) => text.Length <= maxLength ? text : text[..maxLength];

    private void Log(string level, string message) => _log(level, message);

    private static void DefaultLog(string level, string message)
    {
        switch (level)
        {
            case "WARN":
                ShellLog.Warn(message);
                break;
            case "ERROR":
                ShellLog.Error(message);
                break;
            default:
                ShellLog.Info(message);
                break;
        }
    }
}
