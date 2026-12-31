namespace Kds.Api.Routing;

using Kds.Api.Snapshot;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// 配置投影重载后自动跑路由自检（方案 <c>docs/Design/stage-no-station-degradation.md</c> §3 D3 ② / §4.6 触发 2 / §6 B11、B16）：
/// 轮询 <see cref="MasterSnapshot.ConfigRevision"/>，变化后 debounce 1.5s 合并多次重载，再调
/// <see cref="RoutingSelfCheckRunner.RunAsync(string, CancellationToken)"/>（<c>Remark="config"</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 启动时首次加载不在此处触发（<see cref="KdsApiHost.InitializeAsync"/> 的启动钩子负责 <c>Remark="startup"</c>）：
/// <see cref="ExecuteAsync"/> 起始先记住当时的 <c>ConfigRevision</c>，只响应其后的变化。
/// </para>
/// <para>整拍异常只 <c>LogWarning</c>，绝不抛出（B15）；停机走 <paramref name="stoppingToken"/> 正常取消。</para>
/// </remarks>
public sealed class RoutingSelfCheckWatchService : BackgroundService
{
    /// <summary>debounce 间隔（毫秒，设计 §3 D3 ② 写死 1.5s）。</summary>
    public const int DebounceMilliseconds = 1500;

    /// <summary>轮询 <c>ConfigRevision</c> 的间隔（毫秒）。</summary>
    public const int PollMilliseconds = 100;

    private readonly MasterSnapshot _snapshot;
    private readonly RoutingSelfCheckRunner _runner;
    private readonly ILogger<RoutingSelfCheckWatchService> _logger;
    private readonly TimeSpan _debounce;
    private readonly TimeSpan _poll;

    private long _lastSeenRevision;

    /// <summary>构造后台监听服务（DI 用：debounce 1.5s / 轮询 100ms）。</summary>
    /// <param name="snapshot">Master 内存投影（<c>ConfigRevision</c> 失效判据）。</param>
    /// <param name="runner">路由自检运行器（写 OperationLog(Action="RoutingSelfCheck", Remark="config")）。</param>
    /// <param name="logger">日志。</param>
    public RoutingSelfCheckWatchService(
        MasterSnapshot snapshot,
        RoutingSelfCheckRunner runner,
        ILogger<RoutingSelfCheckWatchService> logger)
        : this(snapshot, runner, logger, TimeSpan.FromMilliseconds(DebounceMilliseconds), TimeSpan.FromMilliseconds(PollMilliseconds))
    {
    }

    /// <summary>构造后台监听服务（测试可直接指定 debounce / 轮询间隔）。</summary>
    /// <param name="snapshot">Master 内存投影。</param>
    /// <param name="runner">路由自检运行器。</param>
    /// <param name="logger">日志。</param>
    /// <param name="debounce">连续静默多久才落一次自检。</param>
    /// <param name="poll">轮询间隔。</param>
    public RoutingSelfCheckWatchService(
        MasterSnapshot snapshot,
        RoutingSelfCheckRunner runner,
        ILogger<RoutingSelfCheckWatchService> logger,
        TimeSpan debounce,
        TimeSpan poll)
    {
        _snapshot = snapshot;
        _runner = runner;
        _logger = logger;
        _debounce = debounce;
        _poll = poll;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 启动加载（InitializeAsync 里的 snapshot.Load）不触发 config 运行：以此刻的 ConfigRevision 作为基线
        _lastSeenRevision = _snapshot.ConfigRevision;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_poll, stoppingToken).ConfigureAwait(false);
                if (_snapshot.ConfigRevision == _lastSeenRevision)
                {
                    continue;
                }

                // debounce：连续 1.5s 不再变化才落一次（合并一次保存引发的多次投影重载）
                while (true)
                {
                    var pending = _snapshot.ConfigRevision;
                    await Task.Delay(_debounce, stoppingToken).ConfigureAwait(false);
                    if (_snapshot.ConfigRevision == pending)
                    {
                        _lastSeenRevision = pending;
                        break;
                    }
                }

                await _runner.RunAsync(RoutingSelfCheckRunner.RemarkConfig, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "路由自检配置监听循环异常（继续运行）");
            }
        }
    }
}
