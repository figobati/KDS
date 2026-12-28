namespace Kds.Api.Maintenance;

using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 统一维护宿主（设计 <c>docs/Design/archive-businessday-logs.md</c> §5.3 / §8.2）：<see cref="BackgroundService"/>，
/// 每 <c>Kds:Maintenance:ScanSeconds</c>（缺省 60s）一拍，<see cref="EmitOnceAsync"/> 可直调（测试确定性）。
/// </summary>
/// <remarks>
/// 承接 <c>ReportAggregationHostedService</c> 模式：首拍在间隔之后触发；整拍异常只 <c>LogWarning</c> 不抛；
/// 单拍逻辑委托 <see cref="MaintenanceService"/>（每拍独立 scope / <c>KdsDbContext</c>）。
/// </remarks>
public sealed class MaintenanceHostedService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<MaintenanceHostedService> logger) : BackgroundService
{
    /// <summary>拍周期配置键（秒）。</summary>
    public const string ScanSecondsConfigurationKey = "Kds:Maintenance:ScanSeconds";

    /// <summary>缺省拍周期（秒）。</summary>
    public const int DefaultScanSeconds = 60;

    /// <summary>实际拍周期。</summary>
    public TimeSpan Interval { get; } = TimeSpan.FromSeconds(
        ResolvePositiveInt(configuration, ScanSecondsConfigurationKey, DefaultScanSeconds));

    /// <summary>执行一拍（定时循环与测试直调共用）。</summary>
    /// <param name="now">Master 时钟当前时刻（测试可指定确定性时点）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本拍结果；取消 / 异常时返回空结果。</returns>
    public async Task<MaintenanceTickResult> EmitOnceAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var service = scope.ServiceProvider.GetRequiredService<MaintenanceService>();
            return await service.RunOnceAsync(now, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return MaintenanceTickResult.Empty;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "统一维护任务失败（下一拍继续）");
            return MaintenanceTickResult.Empty;
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("统一维护后台任务启动：interval={IntervalSeconds}s", Interval.TotalSeconds);

        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await EmitOnceAsync(clock.GetLocalNow(), stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 宿主停机：正常退出
        }
    }

    private static int ResolvePositiveInt(IConfiguration configuration, string key, int defaultValue)
    {
        var configured = configuration[key];
        return int.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value
            : defaultValue;
    }
}
