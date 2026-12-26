namespace Kds.Api.Services;

using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Sockets;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Queue;
using Kds.Printing.Rendering;
using Kds.Printing.Templates;

/// <summary>打印端点共享常量与小工具（设计 §9.5–§9.8）。</summary>
internal static class PrintWire
{
    /// <summary>触发点：进阶段（V1.1 预留）。</summary>
    public const string TriggerOnStageEnter = "OnStageEnter";

    /// <summary>触发点：划单完成。</summary>
    public const string TriggerOnStageComplete = "OnStageComplete";

    /// <summary>触发点：整单完成。</summary>
    public const string TriggerOnOrderDone = "OnOrderDone";

    /// <summary>触发点：退菜/撤销作废单。</summary>
    public const string TriggerOnItemCancel = "OnItemCancel";

    /// <summary>触发点：催菜。</summary>
    public const string TriggerOnRemind = "OnRemind";

    /// <summary>触发点：不打印。</summary>
    public const string TriggerNone = "None";

    /// <summary>触发点：测试页（系统内部）。</summary>
    public const string TriggerTest = "Test";

    /// <summary>规则允许的 6 个触发点（设计 §9.6 A5）。</summary>
    public static IReadOnlyList<string> RuleTriggers { get; } =
        [TriggerOnStageEnter, TriggerOnStageComplete, TriggerOnOrderDone, TriggerOnItemCancel, TriggerOnRemind, TriggerNone];

    /// <summary>可补打的终态集合（设计 §9.5 E4 / §9.6 A11）。</summary>
    public static IReadOnlyList<string> PrintableStatuses { get; } =
        [PrintJobStatuses.Success, PrintJobStatuses.Failed, PrintJobStatuses.DeadLetter, PrintJobStatuses.Cancelled];

    /// <summary>全部 6 个任务状态（A9 <c>status</c> 筛选值域）。</summary>
    public static IReadOnlyList<string> AllStatuses { get; } =
        [PrintJobStatuses.Pending, PrintJobStatuses.Printing, PrintJobStatuses.Success, PrintJobStatuses.Failed, PrintJobStatuses.Cancelled, PrintJobStatuses.DeadLetter];

    /// <summary>终端回执错误码白名单（设计 §9.5 E3）。</summary>
    public static IReadOnlyList<string> ResultErrorCodes { get; } =
    [
        PrintJobErrorCodes.PrinterOffline,
        PrintJobErrorCodes.PaperOut,
        PrintJobErrorCodes.CoverOpen,
        PrintJobErrorCodes.Busy,
        PrintJobErrorCodes.WriteTimeout,
        PrintJobErrorCodes.IoError,
        PrintJobErrorCodes.Unknown,
    ];

    /// <summary>连接类型 3 值（设计 §9.6 A2）。</summary>
    public static IReadOnlyList<string> ConnectionTypes { get; } = ["Network", "Usb", "Bluetooth"];

    /// <summary>渲染模式 2 值。</summary>
    public static IReadOnlyList<string> RenderModes { get; } = ["Image", "EscPos"];

    /// <summary>建议分块字节数（设计 §9.5 E1：<c>Network→4096、Usb→1024、Bluetooth→512</c>）。</summary>
    /// <param name="connectionType">连接类型。</param>
    public static int SuggestedChunkBytes(string? connectionType) => connectionType switch
    {
        "Usb" => 1024,
        "Bluetooth" => 512,
        _ => PrintPayload.NetworkSuggestedChunkBytes,
    };

    /// <summary>E3 回执错误码白名单归一：未知值 → <c>UNKNOWN</c>（设计 §9.5 E3）。</summary>
    /// <param name="raw">回执里的错误码原文。</param>
    public static string NormalizeResultErrorCode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return PrintJobErrorCodes.Unknown;
        var trimmed = raw.Trim();
        return ResultErrorCodes.Contains(trimmed, StringComparer.Ordinal) ? trimmed : PrintJobErrorCodes.Unknown;
    }

    /// <summary>Guid 的 <c>D</c> 格式文本（<c>Reason</c> 里的 <c>{uid}</c> 用）。</summary>
    /// <param name="uid">主键。</param>
    public static string FormatGuid(Guid uid) => uid.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>当前时刻截断到秒（写库时间统一秒级）。</summary>
    /// <param name="value">原始时刻。</param>
    public static DateTimeOffset Truncate(DateTimeOffset value) => PrintQueueRules.TruncateToSeconds(value);

    /// <summary>ISO 8601 文本（响应里时间字段统一带时区）。</summary>
    /// <param name="value">时刻。</param>
    public static string Iso(DateTimeOffset value) => value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
}

/// <summary>
/// 网络打印机在线探针结果（进程内内存，设计 §9.6 A1 <c>IsOnline</c>）：
/// 最近 60s 内 TCP 探测成功即在线（后台 / A3 测试成功时写入；重启清空，由后台探测重建）。
/// </summary>
public sealed class PrintPrinterHealth
{
    /// <summary>在线判定窗口（秒，设计 §9.6 A1：最近 60s 内 TCP 探测成功）。</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _lastSuccess = new();

    /// <summary>记录一次探测成功（写内存）。</summary>
    /// <param name="printerUid">打印机主键。</param>
    /// <param name="now">探测时刻。</param>
    public void RecordSuccess(Guid printerUid, DateTimeOffset now) => _lastSuccess[printerUid] = now;

    /// <summary>记录一次探测失败（清掉成功时刻）。</summary>
    /// <param name="printerUid">打印机主键。</param>
    public void RecordFailure(Guid printerUid) => _lastSuccess.TryRemove(printerUid, out _);

    /// <summary>该打印机是否在线（最近 60s 内成功且未被失败清掉）。</summary>
    /// <param name="printerUid">打印机主键。</param>
    /// <param name="now">当前时刻。</param>
    public bool IsOnline(Guid printerUid, DateTimeOffset now)
        => _lastSuccess.TryGetValue(printerUid, out var seenAt) && now - seenAt <= OnlineWindow;

    /// <summary>清空在线态（测试用）。</summary>
    public void Clear() => _lastSuccess.Clear();
}

/// <summary>
/// 渲染字节流进程内 LRU 缓存（设计 §9.5 E2：key = <c>JobUid:RetryCount:LastPrinterId</c>，重试不重渲）。
/// </summary>
public sealed class PrintPayloadCache
{
    /// <summary>缺省容量（条）。</summary>
    public const int DefaultCapacity = 64;

    private readonly object _gate = new();
    private readonly int _capacity;
    private readonly Dictionary<string, LinkedListNode<Entry>> _index = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> _lru = new();

    /// <summary>构造缓存。</summary>
    /// <param name="capacity">容量上限（≤0 取 <see cref="DefaultCapacity"/>）。</param>
    public PrintPayloadCache(int capacity = DefaultCapacity)
    {
        _capacity = capacity > 0 ? capacity : DefaultCapacity;
    }

    /// <summary>当前缓存条数（测试/诊断用）。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _index.Count;
            }
        }
    }

    /// <summary>构造缓存键：<c>JobUid:RetryCount:LastPrinterId</c>。</summary>
    /// <param name="jobUid">任务主键。</param>
    /// <param name="retryCount">累计失败次数。</param>
    /// <param name="lastPrinterId">备打实际执行者（空写 <c>-</c>）。</param>
    public static string BuildKey(Guid jobUid, int retryCount, Guid? lastPrinterId)
        => $"{(lastPrinterId is null ? "-" : lastPrinterId.Value.ToString("D", CultureInfo.InvariantCulture))}"
            .Insert(0, $"{jobUid.ToString("D", CultureInfo.InvariantCulture)}:{retryCount.ToString(CultureInfo.InvariantCulture)}:");

    /// <summary>取缓存（命中会移到表头）。</summary>
    /// <param name="key">缓存键。</param>
    /// <param name="payload">命中时的渲染结果。</param>
    public bool TryGet(string key, out PrintPayload payload)
    {
        lock (_gate)
        {
            if (_index.TryGetValue(key, out var node))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                payload = node.Value.Payload;
                return true;
            }
        }

        payload = null!;
        return false;
    }

    /// <summary>写入缓存（超容量踢表尾）。</summary>
    /// <param name="key">缓存键。</param>
    /// <param name="payload">渲染结果。</param>
    public void Set(string key, PrintPayload payload)
    {
        lock (_gate)
        {
            if (_index.TryGetValue(key, out var existing))
            {
                existing.Value = new Entry(key, payload);
                _lru.Remove(existing);
                _lru.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<Entry>(new Entry(key, payload));
            _lru.AddFirst(node);
            _index[key] = node;
            while (_index.Count > _capacity && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _index.Remove(last.Value.Key);
            }
        }
    }

    /// <summary>清空缓存（测试用）。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _index.Clear();
            _lru.Clear();
        }
    }

    private sealed record Entry(string Key, PrintPayload Payload);
}

/// <summary>TCP 探测（3s 超时；A3 测试页 / A12 自检 / 后台巡检共用）。</summary>
internal static class PrintTcpProbe
{
    /// <summary>3 秒超时（设计 §9.6 A3：TCP 探测 3s）。</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(3);

    /// <summary>尝试 TCP 连接（超时 / 拒绝 / 主机非法一律返回 <see langword="false"/>，不抛异常）。</summary>
    /// <param name="host">主机（IP 或主机名）。</param>
    /// <param name="port">端口。</param>
    /// <param name="timeout">超时。</param>
    /// <param name="cancellationToken">外部取消令牌（外部取消会上抛）。</param>
    public static async Task<bool> CanConnectAsync(string? host, int port, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host) || port is <= 0 or > 65535)
            return false;

        try
        {
            using var client = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SocketException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}

/// <summary>
/// <c>ITemplateFontCatalog</c> 适配（模板保存校验 §4.4-6/7 用）：编译期 <see cref="FontCatalog"/> +
/// 本机可用性（<see cref="FontResolver"/>）；<c>Builtin</c> 为设备字库，无文件也视为可用（不产生 FontUnavailable 告警）。
/// </summary>
public sealed class PrintTemplateFontCatalogAdapter : ITemplateFontCatalog
{
    private readonly FontResolver _resolver;

    /// <summary>构造适配器。</summary>
    /// <param name="resolver">字体解析器。</param>
    public PrintTemplateFontCatalogAdapter(FontResolver resolver)
    {
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <inheritdoc />
    public bool IsKnownFont(string fontId) => FontCatalog.TryGet(fontId, out _);

    /// <inheritdoc />
    public IReadOnlyCollection<string> LangsOf(string fontId)
        => FontCatalog.TryGet(fontId, out var descriptor) ? descriptor.Langs : Array.Empty<string>();

    /// <inheritdoc />
    public bool IsAvailable(string fontId)
    {
        if (string.Equals(fontId, FontCatalog.Builtin, StringComparison.Ordinal))
            return true;
        return _resolver.IsAvailable(fontId);
    }

    /// <inheritdoc />
    public string DefaultForLang(string lang) => FontCatalog.DefaultForLang(lang);
}

/// <summary>基准语言包（zh-CN）key 集合（模板 §4.4-2 校验基准，进程级只读缓存）。</summary>
internal static class PrintTemplateKeys
{
    private static readonly Lazy<IReadOnlySet<string>> ZhCnLazy = new(() =>
    {
        var json = PrintLanguagePacks.ReadEmbeddedJson(FontCatalog.LangZhCn);
        return json is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : TemplateLanguagePack.ParseKeys(json);
    }, isThreadSafe: true);

    /// <summary>zh-CN 语言包顶层 key 集合。</summary>
    public static IReadOnlySet<string> ZhCn => ZhCnLazy.Value;
}

/// <summary>宿主机预设错误码 → <c>ApiOutcome</c> 小工具（打印端点共用）。</summary>
internal static class PrintOutcome
{
    /// <summary>失败信封。</summary>
    /// <typeparam name="T">成功载荷类型。</typeparam>
    /// <param name="code">错误码。</param>
    /// <param name="reason">机器可读原因。</param>
    public static ApiOutcome<T> Fail<T>(ErrorCode code, string? reason = null)
        where T : class
        => ApiOutcome<T>.Fail(code, reason);

    /// <summary>成功信封。</summary>
    /// <typeparam name="T">成功载荷类型。</typeparam>
    /// <param name="value">载荷。</param>
    public static ApiOutcome<T> Ok<T>(T value)
        where T : class
        => ApiOutcome<T>.Ok(value);
}
