namespace Kds.Printing.Queue;

using Kds.Printing.Delivery;
using Kds.Printing.Rendering;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>打印队列执行器参数（测试可缩短轮询间隔；超时/租约/退避等规格值在 <see cref="PrintQueueRules"/> 写死）。</summary>
public sealed record PrintDispatcherOptions
{
    /// <summary>无任务时的轮询间隔（缺省 200ms）。</summary>
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>sweep 周期（缺省 15s，设计 §8.1）。</summary>
    public TimeSpan SweepInterval { get; init; } = PrintQueueRules.SweepInterval;
}

/// <summary>单次 <see cref="PrintDispatcher.DispatchOnceAsync"/> 的结果类别。</summary>
public enum PrintDispatchOutcome
{
    /// <summary>无候选任务（队列空 / 全部在退避 / BusyKey 忙）。</summary>
    NoJob = 0,

    /// <summary>已发送并回执 <c>Success</c>。</summary>
    Success = 1,

    /// <summary>发送失败并回执 <c>Failed</c>（等待退避重试 / 备打切换）。</summary>
    Failed = 2,

    /// <summary>发送失败且 <c>RetryCount</c> 达到上限 → 回执 <c>DeadLetter</c>。</summary>
    DeadLetter = 3,
}

/// <summary>单次调度结果。</summary>
public sealed record PrintDispatchResult
{
    /// <summary>无任务（静态单例）。</summary>
    public static PrintDispatchResult NoJob { get; } = new() { Outcome = PrintDispatchOutcome.NoJob };

    /// <summary>结果类别。</summary>
    public required PrintDispatchOutcome Outcome { get; init; }

    /// <summary>任务主键（有任务时非空）。</summary>
    public Guid? JobUid { get; init; }

    /// <summary>失败错误码（<c>Failed</c> / <c>DeadLetter</c> 时非空）。</summary>
    public string? ErrorCode { get; init; }

    /// <summary>失败信息（已截断 ≤500）。</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>回执后的任务状态（<c>Success</c> / <c>Failed</c> / <c>DeadLetter</c>）。</summary>
    public string? Status { get; init; }

    /// <summary>已发送字节数（<c>Success</c> 有值）。</summary>
    public int BytesSent { get; init; }
}

/// <summary>sweep 一轮的回收结果（§8.1）。</summary>
/// <param name="RecoveredLeases">回收的过期租约条数（<c>Printing</c> → <c>Failed</c> / <c>DeadLetter</c>）。</param>
/// <param name="SwitchedToFallback">备打切换条数（<c>LastPrinterId=FallbackPrinterId</c>，回 <c>Pending</c>）。</param>
/// <param name="PromotedRetries">退避到期提升条数（<c>Failed</c> → <c>Pending</c>）。</param>
public sealed record PrintSweepResult(int RecoveredLeases, int SwitchedToFallback, int PromotedRetries);

/// <summary>
/// 打印队列执行器（设计 §8.1 / §3.1 <c>Queue/PrintDispatcher.cs</c>，MasterDirect 后台循环）。
/// <para>
/// <b>主循环</b>：Master 启动先执行一次 sweep（主动恢复：回收过期租约 + Failed 退避到期/备打切换 → Pending），
/// 此后每 15s sweep；有任务时 <c>claim → 渲染 → Tcp9100Sender → 回执</c> 串行推进，无任务时按 <see cref="PrintDispatcherOptions.PollInterval"/> 轮询。
/// </para>
/// <para>
/// <b>状态机</b>：<c>Pending → claim(Printing, LeaseUntil=now+120s) → Success | Failed(RetryCount+1) →(退避到期) Pending | (RetryCount≥5) DeadLetter</c>；
/// 备打切换 <c>Failed(RetryCount≥1, UpdatedAt≤now-60s, 备打可用) → LastPrinterId=FallbackPrinterId + Pending</c>；
/// 清空队列在领单循环内就地 <c>Cancelled + QUEUE_CLEARED</c>。
/// </para>
/// <para>
/// <b>测试友好</b>：单步逻辑在 <see cref="DispatchOnceAsync(CancellationToken)"/> / <see cref="SweepAsync(CancellationToken)"/>，
/// 不依赖等待；时刻来自 <see cref="TimeProvider"/>（可注入假时钟）。
/// </para>
/// </summary>
public sealed class PrintDispatcher : BackgroundService
{
    /// <summary>错误信息入库截断长度（设计 §8.1 回执字段：<c>ErrorMessage</c> ≤500）。</summary>
    public const int MaxErrorMessageLength = 500;

    private const string NetworkConnectionType = "Network";

    private readonly IPrintQueueStore _store;
    private readonly PrintJobRenderer _renderer;
    private readonly IPrintPayloadSender _sender;
    private readonly TimeProvider _clock;
    private readonly ILogger<PrintDispatcher> _logger;
    private readonly PrintDispatcherOptions _options;

    /// <summary>构造执行器。</summary>
    /// <param name="store">队列存取（SQL 实现见 <see cref="PrintQueueStore"/>）。</param>
    /// <param name="renderer">快照渲染器（Image / EscPos + 备打提示）。</param>
    /// <param name="sender">字节流发送器（网络机 TCP 9100）。</param>
    /// <param name="clock">Master 时钟（租约 / 退避 / 回执时刻）。</param>
    /// <param name="logger">日志。</param>
    /// <param name="options">轮询参数（缺省 200ms / 15s）。</param>
    public PrintDispatcher(
        IPrintQueueStore store,
        PrintJobRenderer renderer,
        IPrintPayloadSender sender,
        TimeProvider clock,
        ILogger<PrintDispatcher> logger,
        PrintDispatcherOptions? options = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
        _sender = sender ?? throw new ArgumentNullException(nameof(sender));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _options = options ?? new PrintDispatcherOptions();
    }

    /// <summary>当前时刻（秒级；所有写库时间统一秒级）。</summary>
    public DateTimeOffset Now() => PrintQueueRules.TruncateToSeconds(_clock.GetLocalNow());

    /// <summary>
    /// 执行一次调度：claim 一条 MasterDirect 任务 → 渲染 → 发送 → 回执（设计 §8.1）。
    /// </summary>
    /// <param name="cancellationToken">取消令牌（宿主停机；取消后不写失败回执，租约过期由 sweep 回收）。</param>
    public Task<PrintDispatchResult> DispatchOnceAsync(CancellationToken cancellationToken = default)
        => DispatchOnceAsync(Now(), cancellationToken);

    /// <summary>
    /// 执行一次调度（指定当前时刻；测试用）。
    /// </summary>
    /// <param name="now">当前时刻（秒级）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<PrintDispatchResult> DispatchOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        now = PrintQueueRules.TruncateToSeconds(now);

        var storeId = await _store.ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(storeId))
            return PrintDispatchResult.NoJob;

        var printers = await _store.LoadPrintersAsync(storeId, cancellationToken).ConfigureAwait(false);
        var job = await _store.ClaimNextAsync(storeId, printers, now, cancellationToken).ConfigureAwait(false);
        if (job is null)
            return PrintDispatchResult.NoJob;

        var printersByUid = new Dictionary<Guid, PrintQueuePrinter>(printers.Count);
        foreach (var printer in printers)
            printersByUid[printer.Uid] = printer;

        var actualPrinterId = job.LastPrinterId ?? job.PrinterId;
        printersByUid.TryGetValue(actualPrinterId, out var actualPrinter);

        // ① 打印机配置校验：缺失 / 停用 / 软删 / 非 Network / 主机非法 → PRINTER_UNAVAILABLE（不走 TCP）
        var unavailableReason = CheckPrinter(actualPrinter);
        if (unavailableReason is not null)
        {
            _logger.LogWarning("打印任务 {JobUid} 无法执行：{Reason}", job.Uid, unavailableReason);
            return await MarkFailedAsync(job, PrintJobErrorCodes.PrinterUnavailable, unavailableReason, 0, cancellationToken)
                .ConfigureAwait(false);
        }

        // ② 渲染（快照 → 布局 → 位图 / EscPos；备打时页首注入 print.banner.fallback）
        PrintPayload payload;
        try
        {
            payload = _renderer.Render(new PrintJobRenderInput
            {
                ContentSnapshot = job.ContentSnapshot,
                RenderMode = job.RenderMode,
                PrinterId = job.PrinterId,
                LastPrinterId = job.LastPrinterId,
                ActualPrinterName = actualPrinter!.PrinterName,
                PrintIndex = job.PrintIndex,
                Trigger = job.Trigger,
            });
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "打印任务 {JobUid} 渲染失败", job.Uid);
            return await MarkFailedAsync(job, PrintJobErrorCodes.Unknown, exception.Message, 0, cancellationToken)
                .ConfigureAwait(false);
        }

        // ③ 发送（TCP 9100；外部取消原样上抛，不写失败回执）
        var sendResult = await _sender
            .SendAsync(actualPrinter!.PrinterHost!, actualPrinter.EffectivePort, payload.Bytes, cancellationToken)
            .ConfigureAwait(false);

        if (sendResult.Success)
        {
            var completedAt = Now();
            await _store.MarkSuccessAsync(job.Uid, actualPrinterId, sendResult.ElapsedMs, completedAt, cancellationToken)
                .ConfigureAwait(false);
            _logger.LogInformation(
                "打印任务 {JobUid} 成功：printer={PrinterId} bytes={Bytes} elapsed={Elapsed}ms",
                job.Uid,
                actualPrinterId,
                sendResult.BytesSent,
                sendResult.ElapsedMs);
            return new PrintDispatchResult
            {
                Outcome = PrintDispatchOutcome.Success,
                JobUid = job.Uid,
                Status = PrintJobStatuses.Success,
                BytesSent = sendResult.BytesSent,
            };
        }

        var errorCode = string.IsNullOrEmpty(sendResult.ErrorCode) ? PrintJobErrorCodes.Unknown : sendResult.ErrorCode;
        _logger.LogWarning(
            "打印任务 {JobUid} 发送失败：code={ErrorCode} message={Message}",
            job.Uid,
            errorCode,
            sendResult.ErrorMessage);
        return await MarkFailedAsync(job, errorCode, sendResult.ErrorMessage, sendResult.ElapsedMs, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>执行一次 sweep（§8.1）：过期租约回收 → 备打切换 → 退避到期提升。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public Task<PrintSweepResult> SweepAsync(CancellationToken cancellationToken = default)
        => SweepAsync(Now(), cancellationToken);

    /// <summary>执行一次 sweep（指定当前时刻；测试用）。</summary>
    /// <param name="now">当前时刻（秒级）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<PrintSweepResult> SweepAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        now = PrintQueueRules.TruncateToSeconds(now);

        // 顺序敏感：先回收过期租约（→ Failed），再备打切换（UpdatedAt≤now-60s），最后退避到期提升（Failed→Pending）
        var recovered = await _store.RecoverExpiredLeasesAsync(now, cancellationToken).ConfigureAwait(false);
        var switched = await _store.SwitchToFallbackAsync(now, cancellationToken).ConfigureAwait(false);
        var promoted = await _store.PromoteRetryableFailedAsync(now, cancellationToken).ConfigureAwait(false);

        if (recovered > 0 || switched > 0 || promoted > 0)
        {
            _logger.LogInformation(
                "打印队列 sweep：leaseRecovered={Recovered} fallbackSwitched={Switched} retryPromoted={Promoted}",
                recovered,
                switched,
                promoted);
        }

        return new PrintSweepResult(recovered, switched, promoted);
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "打印队列执行器启动：poll={Poll}ms sweep={Sweep}s",
            _options.PollInterval.TotalMilliseconds,
            _options.SweepInterval.TotalSeconds);

        // 主动恢复（启动即 sweep 一次：回收过期租约 + Failed 退避到期/备打切换 → Pending；Pending 原样继续消费）
        try
        {
            await SweepAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "打印队列启动恢复失败（后续 sweep 继续）");
        }

        var nextSweepAt = _clock.GetUtcNow() + _options.SweepInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            var processed = false;
            try
            {
                if (_clock.GetUtcNow() >= nextSweepAt)
                {
                    await SweepAsync(stoppingToken).ConfigureAwait(false);
                    nextSweepAt = _clock.GetUtcNow() + _options.SweepInterval;
                }

                var result = await DispatchOnceAsync(stoppingToken).ConfigureAwait(false);
                processed = result.Outcome != PrintDispatchOutcome.NoJob;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                // 单轮异常只记日志：数据库瞬时不可用 / 单任务问题不能把 Master 带下去
                _logger.LogError(exception, "打印队列轮次异常（下一轮继续）");
            }

            if (processed)
                continue;

            try
            {
                await Task.Delay(_options.PollInterval, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task<PrintDispatchResult> MarkFailedAsync(
        ClaimedPrintJob job,
        string errorCode,
        string? errorMessage,
        int elapsedMs,
        CancellationToken cancellationToken)
    {
        var truncated = Truncate(errorMessage, MaxErrorMessageLength);
        var update = await _store
            .MarkFailedAsync(job.Uid, errorCode, truncated, elapsedMs, Now(), cancellationToken)
            .ConfigureAwait(false);
        var deadLetter = string.Equals(update.Status, PrintJobStatuses.DeadLetter, StringComparison.Ordinal);
        return new PrintDispatchResult
        {
            Outcome = deadLetter ? PrintDispatchOutcome.DeadLetter : PrintDispatchOutcome.Failed,
            JobUid = job.Uid,
            ErrorCode = errorCode,
            ErrorMessage = truncated,
            Status = update.Status,
        };
    }

    private static string? CheckPrinter(PrintQueuePrinter? printer)
    {
        if (printer is null)
            return "打印机配置不存在。";
        if (printer.IsDeleted)
            return $"打印机已删除：{printer.Uid}";
        if (!printer.IsEnabled)
            return $"打印机已停用：{printer.Uid}";
        if (!string.Equals(printer.ConnectionType, NetworkConnectionType, StringComparison.OrdinalIgnoreCase))
            return $"MasterDirect 仅支持 Network 打印机（实际 {printer.ConnectionType}，由执行终端直连）。";
        if (string.IsNullOrWhiteSpace(printer.PrinterHost))
            return "网络打印机未配置 PrinterHost。";
        var port = printer.EffectivePort;
        if (port is <= 0 or > 65535)
            return $"网络打印机端口非法：{port}";
        return null;
    }

    /// <summary>错误信息入库截断（≤<paramref name="maxLength"/> 字符）。</summary>
    /// <param name="message">原始信息。</param>
    /// <param name="maxLength">上限。</param>
    public static string? Truncate(string? message, int maxLength)
    {
        if (message is null)
            return null;
        return message.Length <= maxLength ? message : message[..maxLength];
    }
}
