namespace Kds.Api.Printing;

using System.Globalization;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>一台网络打印机的探测目标。</summary>
/// <param name="PrinterId">打印机 <c>Uid</c>（缓存键 + 结果键）。</param>
/// <param name="Host">主机地址（空 = 必失败）。</param>
/// <param name="Port">端口（<c>PrinterPort ?? 9100</c>）。</param>
public sealed record PrinterProbeTarget(Guid PrinterId, string Host, int Port);

/// <summary>
/// 打印机连通性探测缓存（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §6.1 #1 / §6.4 / D8）。
/// <para>
/// <b>只做 TCP connect + close</b>：<see cref="Socket.ConnectAsync(string, int, CancellationToken)"/> 成功后立即
/// <c>Dispose</c>（发 FIN），<b>绝不发送任何字节</b>、绝不调 <c>POST /api/Admin/Print/Printers/{id}/Test</c>、绝不写 <c>PrintJob</c>。
/// </para>
/// <para>
/// 参数：单次超时 <c>Kds:Printing:ProbeTimeoutMs</c>（默认 1500ms）；并发 4；整批截止 10s；
/// 结果按 <c>(PrinterId, Host, Port)</c> 缓存 <c>Kds:Printing:ProbeCacheSeconds</c> 秒（默认 30；0 = 关缓存）。
/// 打印机改配置后（Host/Port 变化）旧缓存自然不再命中；也可由写端点调 <see cref="Invalidate"/> 立即失效。
/// </para>
/// </summary>
public sealed class PrinterProbeCache
{
    /// <summary>单次探测超时配置键（毫秒）。</summary>
    public const string ProbeTimeoutMsConfigurationKey = "Kds:Printing:ProbeTimeoutMs";

    /// <summary>探测结果缓存秒数配置键（0 = 关缓存）。</summary>
    public const string ProbeCacheSecondsConfigurationKey = "Kds:Printing:ProbeCacheSeconds";

    /// <summary>缺省单次探测超时（毫秒）。</summary>
    public const int DefaultProbeTimeoutMs = 1500;

    /// <summary>缺省缓存秒数。</summary>
    public const int DefaultProbeCacheSeconds = 30;

    /// <summary>同时探测的打印机上限（并发 4）。</summary>
    public const int MaxConcurrency = 4;

    /// <summary>整批探测截止时间（10s）。</summary>
    public static readonly TimeSpan BatchDeadline = TimeSpan.FromSeconds(10);

    private readonly IConfiguration _configuration;
    private readonly TimeProvider _clock;
    private readonly ILogger<PrinterProbeCache> _logger;
    private readonly int _timeoutMs;
    private readonly int _cacheSeconds;
    private readonly object _gate = new();
    private readonly Dictionary<(Guid PrinterId, string Host, int Port), CacheEntry> _cache = [];

    /// <summary>构造探测缓存。</summary>
    /// <param name="configuration">配置（超时 / 缓存秒数）。</param>
    /// <param name="clock">时钟（缓存过期判定；测试可推进）。</param>
    /// <param name="logger">日志。</param>
    public PrinterProbeCache(
        IConfiguration configuration,
        TimeProvider clock,
        ILogger<PrinterProbeCache> logger)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeoutMs = Math.Max(1, ResolveInt(configuration, ProbeTimeoutMsConfigurationKey, DefaultProbeTimeoutMs));
        _cacheSeconds = Math.Max(0, ResolveInt(configuration, ProbeCacheSecondsConfigurationKey, DefaultProbeCacheSeconds));
    }

    /// <summary>生效的单次探测超时（毫秒）。</summary>
    public int TimeoutMs => _timeoutMs;

    /// <summary>生效的结果缓存秒数（0 = 关缓存）。</summary>
    public int CacheSeconds => _cacheSeconds;

    /// <summary>
    /// 批量探测（并发 4、整批 10s 截止、命中缓存不建连）。
    /// </summary>
    /// <param name="targets">探测目标（按 <c>PrinterId</c> 去重返回）。</param>
    /// <param name="cancellationToken">调用方取消令牌。</param>
    /// <returns><c>PrinterId → 是否可达</c>；超时/失败一律 <see langword="false"/>。</returns>
    public async Task<IReadOnlyDictionary<Guid, bool>> ProbeAsync(
        IReadOnlyList<PrinterProbeTarget> targets,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(targets);

        var results = new Dictionary<Guid, bool>();
        if (targets.Count == 0)
        {
            return results;
        }

        var toProbe = new List<PrinterProbeTarget>();
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            if (_cache.Count > 0)
            {
                foreach (var stale in _cache.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToList())
                    _cache.Remove(stale);
            }

            foreach (var target in targets)
            {
                var key = KeyOf(target);
                if (_cacheSeconds > 0 && _cache.TryGetValue(key, out var entry) && entry.ExpiresAt > now)
                {
                    results[target.PrinterId] = entry.Reachable;
                }
                else
                {
                    toProbe.Add(target);
                }
            }
        }

        if (toProbe.Count == 0)
        {
            return results;
        }

        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        batchCts.CancelAfter(BatchDeadline);
        using var semaphore = new SemaphoreSlim(MaxConcurrency, MaxConcurrency);

        var tasks = toProbe
            .Select(target => ProbeOneAsync(target, semaphore, results, batchCts, cancellationToken))
            .ToArray();
        try
        {
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // 整批 10s 截止：未完成的按不可达处理（下面兜底）。
        }

        foreach (var target in toProbe)
        {
            if (!results.ContainsKey(target.PrinterId))
            {
                results[target.PrinterId] = false;
            }
        }

        return results;
    }

    /// <summary>让某台打印机的缓存立即失效（打印机配置写入后调用；当前无写端点，留给打印配置端点卡）。</summary>
    /// <param name="printerId">打印机 <c>Uid</c>。</param>
    public void Invalidate(Guid printerId)
    {
        lock (_gate)
        {
            foreach (var key in _cache.Keys.Where(k => k.PrinterId == printerId).ToList())
                _cache.Remove(key);
        }
    }

    /// <summary>清空全部探测缓存。</summary>
    public void InvalidateAll()
    {
        lock (_gate)
        {
            _cache.Clear();
        }
    }

    private async Task ProbeOneAsync(
        PrinterProbeTarget target,
        SemaphoreSlim semaphore,
        Dictionary<Guid, bool> results,
        CancellationTokenSource batchCts,
        CancellationToken callerToken)
    {
        try
        {
            await semaphore.WaitAsync(batchCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (callerToken.IsCancellationRequested)
            {
                throw;
            }

            Record(target, reachable: false, results);
            return;
        }

        try
        {
            using var perProbeCts = CancellationTokenSource.CreateLinkedTokenSource(batchCts.Token);
            perProbeCts.CancelAfter(_timeoutMs);
            var reachable = await ConnectAndCloseAsync(target.Host, target.Port, perProbeCts.Token).ConfigureAwait(false);
            Record(target, reachable, results);
            _logger.LogDebug(
                "打印连通性探测：printerId={PrinterId} host={Host}:{Port} reachable={Reachable}",
                target.PrinterId,
                target.Host,
                target.Port,
                reachable);
        }
        finally
        {
            semaphore.Release();
        }
    }

    private void Record(PrinterProbeTarget target, bool reachable, Dictionary<Guid, bool> results)
    {
        lock (_gate)
        {
            results[target.PrinterId] = reachable;
            if (_cacheSeconds > 0)
            {
                _cache[KeyOf(target)] = new CacheEntry(reachable, _clock.GetUtcNow().AddSeconds(_cacheSeconds));
            }
        }
    }

    /// <summary>
    /// TCP connect + 立即 close（<b>不发任何字节</b>，设计 §6.4 写死）。任何失败/超时返回 <see langword="false"/>。
    /// </summary>
    private static async Task<bool> ConnectAndCloseAsync(string host, int port, CancellationToken cancellationToken)
    {
        var trimmedHost = host?.Trim();
        if (string.IsNullOrEmpty(trimmedHost) || port is <= 0 or > 65535)
        {
            return false;
        }

        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(trimmedHost, port, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static (Guid PrinterId, string Host, int Port) KeyOf(PrinterProbeTarget target)
        => (target.PrinterId, target.Host?.Trim() ?? string.Empty, target.Port);

    private static int ResolveInt(IConfiguration configuration, string key, int defaultValue)
        => int.TryParse(configuration[key], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : defaultValue;

    private readonly record struct CacheEntry(bool Reachable, DateTimeOffset ExpiresAt);
}
