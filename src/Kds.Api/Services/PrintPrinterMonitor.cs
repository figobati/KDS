namespace Kds.Api.Services;

using Kds.Infrastructure.Persistence;
using Kds.Printing.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 网络打印机后台巡检（设计 §9.6 A1）：每 30s 对本店启用的 <c>Network</c> 打印机做 TCP 探测（3s 超时），
/// 结果写内存（<see cref="PrintPrinterHealth"/>），成功时 <c>LastSeenAt</c> 落库 ≤ 1 次/分钟。
/// 由宿主按 <c>Kds:RunPrintQueue</c> 开关挂载（测试宿主默认不挂，保持确定性）。
/// </summary>
public sealed class PrintPrinterMonitor(
    IServiceScopeFactory scopeFactory,
    PrintPrinterHealth health,
    TimeProvider clock,
    ILogger<PrintPrinterMonitor> logger) : BackgroundService
{
    /// <summary>巡检周期（秒，设计 §9.6 A1：后台每 30s 探测）。</summary>
    public static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(30);

    /// <summary><c>LastSeenAt</c> 落库节流（≤ 1 次/分钟）。</summary>
    public static readonly TimeSpan LastSeenPersistInterval = TimeSpan.FromMinutes(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProbeOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "打印打印机巡检异常（下一轮继续）");
            }

            try
            {
                await Task.Delay(ProbeInterval, clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>执行一轮巡检（单测/诊断可直接调用）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task ProbeOnceAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IPrintQueueStore>();
        var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();

        var storeId = await store.ResolveStoreIdAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(storeId))
            return;

        var printers = await store.LoadPrintersAsync(storeId, cancellationToken).ConfigureAwait(false);
        if (printers.Count == 0)
            return;

        var now = clock.GetLocalNow();
        var nowTruncated = PrintWire.Truncate(now);
        var lastSeenRows = await db.PrinterConfigs
            .Where(p => p.StoreId == storeId && !p.IsDeleted)
            .Select(p => new { p.Uid, p.LastSeenAt })
            .ToDictionaryAsync(p => p.Uid, p => p.LastSeenAt, cancellationToken)
            .ConfigureAwait(false);

        var dirty = false;
        foreach (var printer in printers)
        {
            if (!printer.IsAvailable
                || !string.Equals(printer.ConnectionType, "Network", StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(printer.PrinterHost))
            {
                continue;
            }

            var reachable = await PrintTcpProbe
                .CanConnectAsync(printer.PrinterHost, printer.EffectivePort, PrintTcpProbe.DefaultTimeout, cancellationToken)
                .ConfigureAwait(false);
            if (!reachable)
            {
                health.RecordFailure(printer.Uid);
                continue;
            }

            health.RecordSuccess(printer.Uid, now);
            var lastSeen = lastSeenRows.GetValueOrDefault(printer.Uid);
            if (lastSeen is not null && now - lastSeen.Value < LastSeenPersistInterval)
                continue;

            var row = await db.PrinterConfigs
                .FirstOrDefaultAsync(p => p.Uid == printer.Uid && !p.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (row is null)
                continue;
            row.LastSeenAt = nowTruncated;
            dirty = true;
        }

        if (dirty)
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
