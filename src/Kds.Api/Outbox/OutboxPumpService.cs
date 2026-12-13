namespace Kds.Api.Outbox;

using Kds.Api.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Outbox 轮询投递的后台循环（把 <see cref="OutboxPump"/> 挂到宿主生命周期上）。
/// </summary>
/// <remarks>
/// <para>
/// 只在真实宿主上开（<see cref="KdsApiOptions.RunOutboxPump"/>）：测试宿主默认不开，
/// 用例直接调一次 <see cref="OutboxPump.DeliverPendingAsync"/> —— 断言不依赖「等多少毫秒」。
/// </para>
/// <para>
/// 单轮异常只记日志继续下一轮：投递器的问题不能把整个 Master 带下去（POS 不可达是常态）。
/// </para>
/// </remarks>
public sealed class OutboxPumpService(
    OutboxPump pump,
    KdsApiOptions options,
    ILogger<OutboxPumpService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(Math.Max(50, options.OutboxPumpIntervalMilliseconds));
        logger.LogInformation("Outbox 投递器启动：interval={Interval}ms batch={Batch}", interval.TotalMilliseconds, options.OutboxBatchSize);

        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try
                {
                    await pump.DeliverPendingAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    logger.LogError(exception, "Outbox 投递轮次异常（下一轮继续）");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 宿主停机：正常退出
        }
    }
}
