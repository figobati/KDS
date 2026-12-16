namespace Kds.Api.Services;

using Kds.Api.Outbox;
using Kds.Api.Snapshot;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 后台定时心跳（OBS-2）：周期性入队出站 <c>Heartbeat</c> 事件（供 POS 监控 KDS 存活与 Outbox 积压，PRD 08 §10.4）。
/// </summary>
/// <remarks>
/// <para>
/// 周期由配置 <c>Kds:HeartbeatIntervalSeconds</c> 控制（缺省 60 秒，最小 1 秒）。
/// 首拍在间隔之后触发，不阻塞宿主启动；停机由宿主 <c>stoppingToken</c> 取消。
/// </para>
/// <para>
/// 单拍异常只记日志继续下一拍（心跳失败不能把 Master 带下去）。
/// 单拍逻辑抽成 <see cref="EmitOnceAsync"/>，测试直接调一次即可断言 Outbox 有 <c>Heartbeat</c> 记录，
/// 不依赖「等多少毫秒」。
/// </para>
/// </remarks>
public sealed class HeartbeatHostedService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<HeartbeatHostedService> logger) : BackgroundService
{
    /// <summary>心跳周期配置键。</summary>
    public const string IntervalConfigurationKey = "Kds:HeartbeatIntervalSeconds";

    /// <summary>缺省心跳周期（秒）。</summary>
    public const int DefaultIntervalSeconds = 60;

    /// <summary>实际心跳周期。</summary>
    public TimeSpan Interval { get; } = ResolveInterval(configuration);

    /// <summary>执行一次心跳入队（定时循环与测试共用）。</summary>
    /// <param name="now">Master 时钟当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>入队的 <c>Heartbeat</c> 回执 <c>Uid</c>；无法入队时返回 <see langword="null"/>。</returns>
    public async Task<Guid?> EmitOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
            var snapshot = scope.ServiceProvider.GetRequiredService<MasterSnapshot>();

            var storeId = snapshot.Store.StoreId;
            if (string.IsNullOrEmpty(storeId))
            {
                storeId = await db.StoreConfigs
                    .OrderBy(config => config.Uid)
                    .Select(config => config.StoreId)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
            }

            if (string.IsNullOrEmpty(storeId))
            {
                logger.LogWarning("心跳跳过：库内没有门店配置（StoreId 为空）");
                return null;
            }

            var writtenAt = TruncateToSeconds(now);
            var pendingCreatedAt = await db.OutboxMessages
                .AsNoTracking()
                .Where(message => message.Status == OutboxStatuses.Pending || message.Status == OutboxStatuses.Failed)
                .Select(message => message.CreatedAt)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var pendingCount = pendingCreatedAt.Count;
            int? oldestPendingSeconds = null;
            if (pendingCount > 0)
            {
                var oldest = pendingCreatedAt.Min();
                oldestPendingSeconds = (int)Math.Max(
                    0,
                    Math.Round((writtenAt - oldest).TotalSeconds, MidpointRounding.AwayFromZero));
            }

            var message = PosReceipts.Heartbeat(
                storeId,
                writtenAt,
                pendingCount,
                oldestPendingSeconds,
                dbHealthy: true,
                Guid.NewGuid(),
                writtenAt);

            db.OutboxMessages.Add(message);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "心跳已入队：storeId={StoreId} pending={Pending} oldestSeconds={OldestSeconds} outboxUid={OutboxUid}",
                storeId,
                pendingCount,
                oldestPendingSeconds,
                message.Uid);

            return message.Uid;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "心跳入队失败（下一轮继续）");
            return null;
        }
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("心跳后台任务启动：interval={IntervalSeconds}s", Interval.TotalSeconds);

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

    private static TimeSpan ResolveInterval(IConfiguration configuration)
    {
        var configured = configuration[IntervalConfigurationKey];
        return int.TryParse(configured, out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(DefaultIntervalSeconds);
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }
}
