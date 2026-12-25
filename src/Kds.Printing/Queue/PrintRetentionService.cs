namespace Kds.Printing.Queue;

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 打印任务 60 天清理服务（设计 §8.1 <c>PrintRetentionService</c>）：每日本地 03:30 + 启动时补跑。
/// <para>
/// 清理口径：<c>DELETE FROM PrintJob WHERE Status IN ('Success','Cancelled') AND CreatedAt &lt; @now-60d</c>，
/// 分批 ≤500/批（避免长事务）；<c>Failed</c> / <c>DeadLetter</c> <b>不自动删</b>（人工处置）。
/// </para>
/// <para>
/// 测试友好：单次清理逻辑在 <see cref="RunOnceAsync(CancellationToken)"/>；下次运行时刻在 <see cref="NextRunAfter"/>。
/// </para>
/// </summary>
public sealed class PrintRetentionService : BackgroundService
{
    /// <summary>保留天数（≤180 天红线内的 60 天，设计 §8.1 / C4）。</summary>
    public const int RetentionDays = 60;

    /// <summary>单批删除上限（避免长事务）。</summary>
    public const int BatchSize = PrintQueueRules.RetentionBatchSize;

    /// <summary>每日运行时刻（本地时间 03:30）。</summary>
    public static TimeSpan DailyRunTime => PrintQueueRules.RetentionLocalTime;

    private readonly IPrintQueueStore _store;
    private readonly TimeProvider _clock;
    private readonly ILogger<PrintRetentionService> _logger;

    /// <summary>构造清理服务。</summary>
    /// <param name="store">队列存取（删除 SQL 见 <see cref="PrintClaimSql.DeleteExpired"/>）。</param>
    /// <param name="clock">Master 时钟（按本地时间算 03:30）。</param>
    /// <param name="logger">日志。</param>
    public PrintRetentionService(IPrintQueueStore store, TimeProvider clock, ILogger<PrintRetentionService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// 执行一次清理（启动补跑与每日 03:30 共用）：删 <c>Success</c>/<c>Cancelled</c> 中创建满 60 天的任务，
    /// 分批 ≤<see cref="BatchSize"/>，直到剩余不足一批。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>删除的任务总数。</returns>
    public Task<int> RunOnceAsync(CancellationToken cancellationToken = default)
        => RunOnceAsync(PrintQueueRules.TruncateToSeconds(_clock.GetLocalNow()), cancellationToken);

    /// <summary>执行一次清理（指定当前时刻；测试用）。</summary>
    /// <param name="now">当前时刻（本地时间，秒级）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>删除的任务总数。</returns>
    public async Task<int> RunOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var cutoff = PrintQueueRules.TruncateToSeconds(now - TimeSpan.FromDays(RetentionDays));
        var total = 0;

        while (true)
        {
            var deleted = await _store.DeleteExpiredAsync(cutoff, BatchSize, cancellationToken).ConfigureAwait(false);
            total += deleted;
            if (deleted < BatchSize)
                break;
        }

        if (total > 0)
            _logger.LogInformation("打印任务清理完成：cutoff={Cutoff} deleted={Deleted}", cutoff, total);
        return total;
    }

    /// <summary>
    /// 下一次本地 03:30 的时刻（<paramref name="now"/> 之后最近一次；正好 03:30 视为已过 → 次日 03:30）。
    /// </summary>
    /// <param name="now">当前时刻（带本地偏移）。</param>
    public static DateTimeOffset NextRunAfter(DateTimeOffset now)
    {
        var todayRun = new DateTimeOffset(
            now.Year,
            now.Month,
            now.Day,
            DailyRunTime.Hours,
            DailyRunTime.Minutes,
            DailyRunTime.Seconds,
            now.Offset);
        return todayRun > now ? todayRun : todayRun.AddDays(1);
    }

    /// <summary>距下一次 03:30 的等待时长（已过今日时刻则取次日）。</summary>
    /// <param name="now">当前时刻。</param>
    public static TimeSpan DelayUntilNextRun(DateTimeOffset now) => NextRunAfter(now) - now;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("打印任务清理服务启动：每日 {RunAt}（本地时间）+ 启动补跑，保留 {Days} 天", DailyRunTime, RetentionDays);

        // 启动补跑：上次运行后 Master 可能停过机 → 立刻清一次
        try
        {
            await RunOnceAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "打印任务启动补跑失败（下一轮继续）");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = DelayUntilNextRun(_clock.GetLocalNow());
            if (delay < TimeSpan.Zero)
                delay = TimeSpan.Zero;

            try
            {
                await Task.Delay(delay, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await RunOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "打印任务每日清理失败（下一轮继续）");
            }
        }
    }
}
