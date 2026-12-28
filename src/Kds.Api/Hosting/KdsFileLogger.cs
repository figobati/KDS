namespace Kds.Api.Hosting;

using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Kds.Api.Configuration;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>文件日志参数（<c>Kds:Logging:*</c>，架构方案 §3.1.1 / §3.2）。</summary>
public sealed class KdsFileLoggerOptions
{
    /// <summary>日志根目录（绝对路径；<c>Kds:LogsPath</c>）。</summary>
    public string LogsRoot { get; init; } = string.Empty;

    /// <summary>单文件上限（MB，缺省 100）。</summary>
    public int FileSizeLimitMb { get; init; } = 100;

    /// <summary>测试/细粒度用：直接指定单文件字节上限（非空时覆盖 <see cref="FileSizeLimitMb"/>）。</summary>
    public long? FileSizeLimitBytes { get; init; }

    /// <summary>普通日志保留天数（按文件名日期，缺省 30，最小 7）。</summary>
    public int RetentionDays { get; init; } = 30;

    /// <summary>
    /// 运行期夹取前的原始保留天数（仅当 <see cref="RetentionDays"/> 因低于下限 7 被夹取时非空；
    /// 供 <c>LOG_RETENTION_DAYS_CLAMPED</c> 告警与 selfcheck <c>Logs</c> 类使用）。
    /// </summary>
    public int? RetentionDaysClampedFrom { get; init; }

    /// <summary>超过 N 天压缩归档到 <c>archive\</c>（缺省 7）。</summary>
    public int CompressAfterDays { get; init; } = 7;

    /// <summary>logs 目录总容量上限（MB，缺省 2048）。</summary>
    public int MaxTotalMb { get; init; } = 2048;

    /// <summary>crash 目录单独保留天数（缺省 90）。</summary>
    public int CrashRetentionDays { get; init; } = 90;

    /// <summary>时钟（测试可注入）。</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>生效的单文件字节上限。</summary>
    public long EffectiveFileSizeLimitBytes =>
        FileSizeLimitBytes ?? Math.Max(1, FileSizeLimitMb) * 1024L * 1024L;

    /// <summary>按宿主参数派生文件日志参数。</summary>
    /// <param name="options">宿主参数。</param>
    /// <param name="timeProvider">可选时钟（缺省系统时钟）。</param>
    public static KdsFileLoggerOptions FromApiOptions(KdsApiOptions options, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var root = string.IsNullOrWhiteSpace(options.LogsPath)
            ? Path.Combine(options.ContentRootPath ?? AppContext.BaseDirectory, "logs")
            : options.LogsPath;

        return new KdsFileLoggerOptions
        {
            LogsRoot = root,
            FileSizeLimitMb = options.FileSizeLimitMb,
            RetentionDays = options.RetentionDays,
            CompressAfterDays = options.CompressAfterDays,
            MaxTotalMb = options.MaxTotalMb,
            CrashRetentionDays = options.CrashRetentionDays,
            TimeProvider = timeProvider ?? TimeProvider.System,
        };
    }

    /// <summary>
    /// 按 <c>StoreConfig</c> 派生文件日志参数（设计 <c>docs/Design/archive-businessday-logs.md</c> §10.2；
    /// C18：StoreConfig 为准，缺省 / 非法值兜底 <see cref="KdsApiOptions"/>，<c>LogRetentionDays</c> 运行期夹取最小 7）。
    /// </summary>
    /// <param name="storeConfig">门店配置（<c>StoreConfig</c> 行）。</param>
    /// <param name="apiOptions">宿主参数（日志根 / 单文件上限 / 兜底值）。</param>
    /// <param name="clock">可选时钟（缺省系统时钟）。</param>
    /// <returns>文件日志参数（<see cref="RetentionDaysClampedFrom"/> 非空 = 发生过下限夹取）。</returns>
    public static KdsFileLoggerOptions FromStoreConfig(
        StoreConfig storeConfig,
        KdsApiOptions apiOptions,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(storeConfig);
        ArgumentNullException.ThrowIfNull(apiOptions);

        var baseOptions = FromApiOptions(apiOptions, clock);
        var sourceRetention = storeConfig.LogRetentionDays > 0 ? storeConfig.LogRetentionDays : apiOptions.RetentionDays;
        int? clampedFrom = null;
        if (sourceRetention < 7)
        {
            clampedFrom = sourceRetention;
            sourceRetention = 7;
        }

        return new KdsFileLoggerOptions
        {
            LogsRoot = baseOptions.LogsRoot,
            FileSizeLimitMb = baseOptions.FileSizeLimitMb,
            FileSizeLimitBytes = baseOptions.FileSizeLimitBytes,
            RetentionDays = sourceRetention,
            RetentionDaysClampedFrom = clampedFrom,
            CompressAfterDays = storeConfig.LogCompressAfterDays >= 0
                ? storeConfig.LogCompressAfterDays
                : apiOptions.CompressAfterDays,
            MaxTotalMb = storeConfig.LogMaxTotalMb > 0 ? storeConfig.LogMaxTotalMb : apiOptions.MaxTotalMb,
            CrashRetentionDays = storeConfig.CrashLogRetentionDays > 0
                ? storeConfig.CrashLogRetentionDays
                : apiOptions.CrashRetentionDays,
            TimeProvider = baseOptions.TimeProvider,
        };
    }
}

/// <summary>一条待落盘日志（JSON 行字段 <c>ts/lvl/cat/msg/traceId/ex/attrs</c> 的源数据）。</summary>
/// <param name="Timestamp">日志时间戳（落盘时换算为本地时区）。</param>
/// <param name="Level">级别。</param>
/// <param name="Category"><c>ILogger</c> 类别全名。</param>
/// <param name="Message">已渲染消息。</param>
/// <param name="TraceId">可选 TraceId。</param>
/// <param name="Exception">可选异常文本。</param>
/// <param name="Attributes">可选结构化状态键值。</param>
public sealed record KdsLogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Category,
    string Message,
    string? TraceId = null,
    string? Exception = null,
    IReadOnlyDictionary<string, object?>? Attributes = null);

/// <summary>日志目录预建与类别路由（<c>app/http/print/db/crash/archive</c>）。</summary>
public static class KdsLogDirectories
{
    /// <summary>预建的全部日志子目录名。</summary>
    public static readonly string[] Categories = ["app", "http", "print", "db", "crash", "archive"];

    /// <summary>预建日志目录（失败静默：日志路径异常不得打断启动/业务）。</summary>
    /// <param name="logsRoot">日志根目录。</param>
    public static void Ensure(string logsRoot)
    {
        if (string.IsNullOrWhiteSpace(logsRoot))
        {
            return;
        }

        foreach (var category in Categories)
        {
            Try(() => Directory.CreateDirectory(Path.Combine(logsRoot, category)));
        }
    }

    internal static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (NotSupportedException)
        {
        }
        catch (ArgumentException)
        {
        }
    }
}

/// <summary>日志行格式化：单行 JSON、字段固定、脱敏、异常截断 8KB。</summary>
public static class KdsLogFormatter
{
    /// <summary>异常文本截断上限（字节）。</summary>
    public const int MaxExceptionBytes = 8 * 1024;

    /// <summary>脱敏替换值。</summary>
    public const string Redacted = "***";

    /// <summary>敏感键名规则（架构方案 §3.2 脱敏红线）。</summary>
    public static readonly Regex SensitiveKeyPattern = new(
        @"(password|pwd|token|secret|apikey|connectionstring|devicekey|authorization)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>级别缩写（固定 <c>Trace|Debug|Info|Warn|Error|Critical</c>）。</summary>
    /// <param name="level">日志级别。</param>
    public static string LevelText(LogLevel level) => level switch
    {
        LogLevel.Trace => "Trace",
        LogLevel.Debug => "Debug",
        LogLevel.Information => "Info",
        LogLevel.Warning => "Warn",
        LogLevel.Error => "Error",
        LogLevel.Critical => "Critical",
        _ => "Info",
    };

    /// <summary>键名是否命中敏感规则。</summary>
    /// <param name="key">结构化状态键。</param>
    public static bool IsSensitiveKey(string key) => SensitiveKeyPattern.IsMatch(key);

    /// <summary>把已渲染消息里出现的敏感键值替换为 <c>***</c>（脱敏红线：日志不得留明文凭据）。</summary>
    /// <param name="message">已渲染消息。</param>
    /// <param name="attributes">结构化状态键值。</param>
    public static string RedactMessage(string message, IReadOnlyDictionary<string, object?>? attributes)
    {
        if (string.IsNullOrEmpty(message) || attributes is null || attributes.Count == 0)
        {
            return message;
        }

        var result = message;
        foreach (var pair in attributes)
        {
            if (!IsSensitiveKey(pair.Key) || pair.Value is null)
            {
                continue;
            }

            var sensitive = Convert.ToString(pair.Value, CultureInfo.InvariantCulture);
            if (!string.IsNullOrEmpty(sensitive))
            {
                result = result.Replace(sensitive, Redacted, StringComparison.Ordinal);
            }
        }

        return result;
    }

    /// <summary>按类别前缀路由到日志子目录（缺省 <c>app</c>）。</summary>
    /// <param name="category"><c>ILogger</c> 类别。</param>
    public static string ResolveCategory(string category)
    {
        if (category.StartsWith("Kds.Api.Http", StringComparison.Ordinal))
        {
            return "http";
        }

        if (category.StartsWith("Kds.Printing", StringComparison.Ordinal))
        {
            return "print";
        }

        if (category.StartsWith("Kds.Infrastructure.Sql", StringComparison.Ordinal))
        {
            return "db";
        }

        return "app";
    }

    /// <summary>异常文本格式化：<c>AggregateException</c> 展开 + 截断到 8KB。</summary>
    /// <param name="exception">异常。</param>
    public static string? FormatException(Exception? exception)
    {
        if (exception is null)
        {
            return null;
        }

        var text = exception is AggregateException aggregate
            ? string.Join(
                Environment.NewLine,
                aggregate.Flatten().InnerExceptions.Select(inner => inner.ToString()))
            : exception.ToString();

        return TruncateUtf8(text, MaxExceptionBytes);
    }

    /// <summary>把字符串截断到不超过 <paramref name="maxBytes"/> 个 UTF-8 字节（不切断字符）。</summary>
    /// <param name="text">原文。</param>
    /// <param name="maxBytes">字节上限。</param>
    public static string TruncateUtf8(string text, int maxBytes)
    {
        if (string.IsNullOrEmpty(text) || Encoding.UTF8.GetByteCount(text) <= maxBytes)
        {
            return text;
        }

        var builder = new StringBuilder(Math.Min(text.Length, maxBytes));
        var used = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > maxBytes)
            {
                break;
            }

            builder.Append(rune.ToString());
            used += rune.Utf8SequenceLength;
        }

        return builder.ToString();
    }

    /// <summary>把一条日志格式化为单行 JSON（不含换行符）。</summary>
    /// <param name="entry">日志条目。</param>
    /// <param name="localTimeZone">写文件名/ts 用的本地时区。</param>
    public static string BuildLine(KdsLogEntry entry, TimeZoneInfo localTimeZone)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(localTimeZone);

        var localTimestamp = TimeZoneInfo.ConvertTime(entry.Timestamp, localTimeZone);
        var timestampText = localTimestamp.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

        var attributes = new List<KeyValuePair<string, object?>>();
        if (entry.Attributes is not null)
        {
            foreach (var pair in entry.Attributes)
            {
                if (string.Equals(pair.Key, "{OriginalFormat}", StringComparison.Ordinal))
                {
                    continue;
                }

                attributes.Add(pair);
            }
        }

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false }))
        {
            writer.WriteStartObject();
            writer.WriteString("ts", timestampText);
            writer.WriteString("lvl", LevelText(entry.Level));
            writer.WriteString("cat", entry.Category);
            writer.WriteString("msg", entry.Message);

            if (!string.IsNullOrEmpty(entry.TraceId))
            {
                writer.WriteString("traceId", entry.TraceId);
            }

            if (!string.IsNullOrEmpty(entry.Exception))
            {
                writer.WriteString("ex", TruncateUtf8(entry.Exception, MaxExceptionBytes));
            }

            if (attributes.Count > 0)
            {
                writer.WriteStartObject("attrs");
                foreach (var pair in attributes)
                {
                    writer.WritePropertyName(pair.Key);
                    if (IsSensitiveKey(pair.Key))
                    {
                        writer.WriteStringValue(Redacted);
                        continue;
                    }

                    WriteValue(writer, pair.Value);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case string text:
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteBooleanValue(flag);
                break;
            case int number:
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteNumberValue(number);
                break;
            case short number:
                writer.WriteNumberValue(number);
                break;
            case byte number:
                writer.WriteNumberValue(number);
                break;
            case uint number:
                writer.WriteNumberValue(number);
                break;
            case ulong number:
                writer.WriteNumberValue(number);
                break;
            case float number:
                writer.WriteNumberValue(number);
                break;
            case double number:
                writer.WriteNumberValue(number);
                break;
            case decimal number:
                writer.WriteNumberValue(number);
                break;
            case DateTimeOffset time:
                writer.WriteStringValue(time.ToString("O", CultureInfo.InvariantCulture));
                break;
            case DateTime time:
                writer.WriteStringValue(time.ToString("O", CultureInfo.InvariantCulture));
                break;
            case Guid guid:
                writer.WriteStringValue(guid.ToString());
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                break;
        }
    }
}

/// <summary>
/// 文件日志 <see cref="ILoggerProvider"/>：非阻塞写有界 Channel（8192）+ 单写线程落盘（架构方案 §3.2）。
/// </summary>
/// <remarks>
/// 任何日志路径异常（目录不可写、磁盘满、IO 失败）都不得向业务调用方抛出；队列满丢弃并计数，
/// 写线程补记一条 <c>Warn</c>「file log dropped N entries」；<see cref="Dispose"/> 最多等 2s 冲刷。
/// </remarks>
public sealed class KdsFileLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private const int ChannelCapacity = 8192;

    private readonly KdsFileLoggerOptions _options;
    private readonly Channel<KdsLogEntry> _channel;
    private readonly KdsLogFileWriter _writer;
    private readonly Task _pump;
    private IExternalScopeProvider? _scopeProvider;
    private long _dropped;
    private int _disposed;

    /// <summary>按参数创建 provider（预建日志目录并启动单写线程）。</summary>
    /// <param name="options">文件日志参数。</param>
    public KdsFileLoggerProvider(KdsFileLoggerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.LogsRoot))
        {
            throw new ArgumentException("KdsFileLoggerOptions.LogsRoot 不能为空。", nameof(options));
        }

        _options = options;
        _channel = Channel.CreateBounded<KdsLogEntry>(new BoundedChannelOptions(ChannelCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });

        _writer = new KdsLogFileWriter(options);
        KdsLogDirectories.Ensure(options.LogsRoot);
        _pump = Task.Run(PumpAsync);
    }

    /// <summary>因队列满被丢弃的日志条数（累计）。</summary>
    public long DroppedCount => Interlocked.Read(ref _dropped);

    /// <summary>时钟（日志器取时间戳用）。</summary>
    internal TimeProvider TimeProvider => _options.TimeProvider;

    /// <summary>外部作用域提供器（LoggerFactory 注入）。</summary>
    internal IExternalScopeProvider? ScopeProvider => _scopeProvider;

    /// <inheritdoc />
    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopeProvider = scopeProvider;

    /// <summary>非阻塞入队（队满丢弃计数；永不抛出）。</summary>
    /// <param name="entry">日志条目。</param>
    public void Enqueue(KdsLogEntry entry)
    {
        if (Volatile.Read(ref _disposed) != 0 || entry is null)
        {
            return;
        }

        try
        {
            if (!_channel.Writer.TryWrite(entry))
            {
                Interlocked.Increment(ref _dropped);
            }
        }
        catch (Exception)
        {
            // 日志路径异常不得向业务调用方抛出
        }
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new KdsFileLogger(this, categoryName);

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _channel.Writer.TryComplete();
            _pump.Wait(TimeSpan.FromSeconds(2));
        }
        catch (Exception)
        {
        }

        try
        {
            _writer.Dispose();
        }
        catch (Exception)
        {
        }
    }

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var entry in _channel.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try
                {
                    var dropped = Interlocked.Exchange(ref _dropped, 0);
                    if (dropped > 0)
                    {
                        _writer.TryWrite(new KdsLogEntry(
                            _options.TimeProvider.GetLocalNow(),
                            LogLevel.Warning,
                            "Kds.Api.Hosting.KdsFileLogger",
                            $"file log dropped {dropped} entries"));
                    }

                    _writer.TryWrite(entry);
                }
                catch (Exception)
                {
                }
            }
        }
        catch (Exception)
        {
        }
    }
}

/// <summary>单个 <c>ILogger</c>：把状态渲染为 <see cref="KdsLogEntry"/> 后非阻塞入队。</summary>
internal sealed class KdsFileLogger(KdsFileLoggerProvider provider, string category) : ILogger
{
    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull
        => provider.ScopeProvider?.Push(state);

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    /// <inheritdoc />
    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        try
        {
            var message = formatter is not null ? formatter(state, exception) : string.Empty;
            var attributes = ExtractAttributes(state);
            var safeMessage = KdsLogFormatter.RedactMessage(message ?? string.Empty, attributes);
            provider.Enqueue(new KdsLogEntry(
                provider.TimeProvider.GetLocalNow(),
                logLevel,
                category,
                safeMessage,
                ResolveTraceId(),
                KdsLogFormatter.FormatException(exception),
                attributes));
        }
        catch (Exception)
        {
            // 日志路径异常不得向业务调用方抛出
        }
    }

    private string? ResolveTraceId()
    {
        var activity = Activity.Current;
        if (activity is not null && activity.TraceId != default)
        {
            return activity.TraceId.ToString();
        }

        string? found = null;
        provider.ScopeProvider?.ForEachScope<string?>(
            (scope, _) =>
            {
                if (found is not null || scope is null)
                {
                    return;
                }

                if (scope is IEnumerable<KeyValuePair<string, object?>> pairs)
                {
                    foreach (var pair in pairs)
                    {
                        if (string.Equals(pair.Key, "TraceId", StringComparison.OrdinalIgnoreCase) && pair.Value is not null)
                        {
                            found = Convert.ToString(pair.Value, CultureInfo.InvariantCulture);
                            break;
                        }
                    }
                }
                else if (scope is string text && text.StartsWith("TraceId=", StringComparison.OrdinalIgnoreCase))
                {
                    found = text["TraceId=".Length..];
                }
            },
            state: null);

        return found;
    }

    private static IReadOnlyDictionary<string, object?>? ExtractAttributes<TState>(TState state)
    {
        if (state is not IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            return null;
        }

        Dictionary<string, object?>? attributes = null;
        foreach (var pair in pairs)
        {
            if (string.Equals(pair.Key, "{OriginalFormat}", StringComparison.Ordinal))
            {
                continue;
            }

            attributes ??= new Dictionary<string, object?>(StringComparer.Ordinal);
            attributes[pair.Key] = pair.Value;
        }

        return attributes;
    }
}

/// <summary>单写线程落盘：按类别/日期/大小分卷、UTF-8 无 BOM、<c>\n</c>、磁盘 &lt;5% 只写 Error/Critical。</summary>
internal sealed class KdsLogFileWriter : IDisposable
{
    private readonly KdsFileLoggerOptions _options;
    private readonly TimeZoneInfo _localTimeZone;
    private readonly Dictionary<string, OpenFile> _open = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastDiskCheck;
    private bool _lowDisk;

    public KdsLogFileWriter(KdsFileLoggerOptions options)
    {
        _options = options;
        _localTimeZone = options.TimeProvider.LocalTimeZone ?? TimeZoneInfo.Local;
    }

    public bool TryWrite(KdsLogEntry entry)
    {
        try
        {
            if (IsLowDisk() && entry.Level < LogLevel.Error)
            {
                return false;
            }

            var local = TimeZoneInfo.ConvertTime(entry.Timestamp, _localTimeZone);
            var line = KdsLogFormatter.BuildLine(entry, _localTimeZone) + "\n";
            var bytes = Encoding.UTF8.GetBytes(line);
            var category = KdsLogFormatter.ResolveCategory(entry.Category);
            Write(category, local, bytes);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        foreach (var file in _open.Values)
        {
            try
            {
                file.Dispose();
            }
            catch (Exception)
            {
            }
        }

        _open.Clear();
    }

    private void Write(string category, DateTimeOffset local, byte[] bytes)
    {
        var dateText = local.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var directory = Path.Combine(_options.LogsRoot, category);
        Directory.CreateDirectory(directory);

        var limit = _options.EffectiveFileSizeLimitBytes;
        if (!_open.TryGetValue(category, out var file)
            || file.Date != dateText
            || (limit > 0 && file.Length > 0 && file.Length + bytes.Length > limit))
        {
            file?.Dispose();
            _open.Remove(category);
            file = Open(directory, category, dateText, bytes.Length, limit);
            _open[category] = file;
        }

        try
        {
            file.Stream.Write(bytes, 0, bytes.Length);
            file.Stream.Flush();
            file.Length += bytes.Length;
        }
        catch (Exception)
        {
            file.Dispose();
            _open.Remove(category);
        }
    }

    private static OpenFile Open(string directory, string category, string dateText, int nextBytes, long limit)
    {
        for (var seq = 0; seq < 10_000; seq++)
        {
            var name = seq == 0
                ? $"kds-{category}-{dateText}.log"
                : $"kds-{category}-{dateText}-{seq}.log";
            var path = Path.Combine(directory, name);
            var existing = File.Exists(path) ? new FileInfo(path).Length : 0L;
            if (limit > 0 && existing > 0 && existing + nextBytes > limit)
            {
                continue;
            }

            var stream = new FileStream(
                path,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 4096,
                FileOptions.None);
            return new OpenFile(dateText, stream, existing);
        }

        throw new IOException($"日志分卷序号耗尽：{category} {dateText}");
    }

    private bool IsLowDisk()
    {
        var now = DateTimeOffset.UtcNow;
        if (_lastDiskCheck != default && (now - _lastDiskCheck).TotalSeconds < 10)
        {
            return _lowDisk;
        }

        _lastDiskCheck = now;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_options.LogsRoot));
            if (string.IsNullOrEmpty(root))
            {
                _lowDisk = false;
                return false;
            }

            var drive = new DriveInfo(root);
            _lowDisk = drive.TotalSize > 0 && (double)drive.AvailableFreeSpace / drive.TotalSize < 0.05;
            return _lowDisk;
        }
        catch (Exception)
        {
            _lowDisk = false;
            return false;
        }
    }

    private sealed class OpenFile(string date, FileStream stream, long length) : IDisposable
    {
        public string Date { get; } = date;

        public FileStream Stream { get; } = stream;

        public long Length { get; set; } = length;

        public void Dispose() => Stream.Dispose();
    }
}

/// <summary>日志保留/压缩/容量清理（按文件名日期，不按 mtime；架构方案 §3.2）。</summary>
public static class KdsLogMaintenance
{
    private static readonly Regex FileNamePattern = new(
        @"^kds-(?<cat>app|http|print|db|crash)-(?<date>\d{8})(?:-(?<seq>\d+))?\.(?:log|zip)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>执行一次清理：压缩 → 过期删除 → 总容量上限（永不删除 DB/备份）。</summary>
    /// <param name="options">日志参数。</param>
    /// <param name="now">当前本地时间（测试可注入）。</param>
    public static void RunOnce(KdsFileLoggerOptions options, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(options);
        try
        {
            if (string.IsNullOrWhiteSpace(options.LogsRoot) || !Directory.Exists(options.LogsRoot))
            {
                return;
            }

            KdsLogDirectories.Ensure(options.LogsRoot);
            var today = DateOnly.FromDateTime(now.Date);

            CompressOldLogs(options, today);
            DeleteExpired(options, today);
            EnforceTotalSize(options);
        }
        catch (Exception)
        {
            // 维护任务异常不得影响宿主
        }
    }

    private static void CompressOldLogs(KdsFileLoggerOptions options, DateOnly today)
    {
        if (options.CompressAfterDays <= 0)
        {
            return;
        }

        foreach (var category in new[] { "app", "http", "print", "db" })
        {
            var directory = Path.Combine(options.LogsRoot, category);
            foreach (var file in SafeEnumerateFiles(directory))
            {
                if (!TryParse(file, out var parsedCategory, out var date, out _)
                    || parsedCategory == "crash"
                    || !file.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (today.DayNumber - date.DayNumber <= options.CompressAfterDays)
                {
                    continue;
                }

                if (Compress(file, options.LogsRoot))
                {
                    TryDelete(file);
                }
            }
        }
    }

    private static void DeleteExpired(KdsFileLoggerOptions options, DateOnly today)
    {
        for (var index = 0; index < KdsLogDirectories.Categories.Length; index++)
        {
            var category = KdsLogDirectories.Categories[index];
            if (category == "archive")
            {
                continue;
            }

            var directory = Path.Combine(options.LogsRoot, category);
            foreach (var file in SafeEnumerateFiles(directory))
            {
                if (!TryParse(file, out var parsedCategory, out var date, out _))
                {
                    continue;
                }

                var retention = parsedCategory == "crash"
                    ? options.CrashRetentionDays
                    : options.RetentionDays;
                if (today.DayNumber - date.DayNumber > retention)
                {
                    TryDelete(file);
                }
            }
        }

        var archiveDirectory = Path.Combine(options.LogsRoot, "archive");
        foreach (var file in SafeEnumerateFiles(archiveDirectory))
        {
            if (TryParse(file, out _, out var date, out _)
                && today.DayNumber - date.DayNumber > options.RetentionDays)
            {
                TryDelete(file);
            }
        }
    }

    private static void EnforceTotalSize(KdsFileLoggerOptions options)
    {
        var limitBytes = Math.Max(1, options.MaxTotalMb) * 1024L * 1024L;
        var entries = new List<(string Path, DateOnly Date, long Size)>();
        long total = 0;

        foreach (var category in KdsLogDirectories.Categories)
        {
            var directory = Path.Combine(options.LogsRoot, category);
            foreach (var file in SafeEnumerateFiles(directory))
            {
                if (!TryParse(file, out _, out var date, out _))
                {
                    continue;
                }

                long length;
                try
                {
                    length = new FileInfo(file).Length;
                }
                catch (Exception)
                {
                    continue;
                }

                entries.Add((file, date, length));
                total += length;
            }
        }

        if (total <= limitBytes)
        {
            return;
        }

        entries.Sort(static (left, right) =>
        {
            var byDate = left.Date.CompareTo(right.Date);
            return byDate != 0 ? byDate : string.CompareOrdinal(left.Path, right.Path);
        });

        foreach (var entry in entries)
        {
            if (total <= limitBytes)
            {
                break;
            }

            if (TryDelete(entry.Path))
            {
                total -= entry.Size;
            }
        }
    }

    private static bool Compress(string sourceFile, string logsRoot)
    {
        try
        {
            var archiveDirectory = Path.Combine(logsRoot, "archive");
            Directory.CreateDirectory(archiveDirectory);
            var name = Path.GetFileName(sourceFile);
            var zipName = name[..^".log".Length] + ".zip";
            var destination = Path.Combine(archiveDirectory, zipName);
            if (File.Exists(destination))
            {
                File.Delete(destination);
            }

            using (var archive = ZipFile.Open(destination, ZipArchiveMode.Create))
            {
                archive.CreateEntryFromFile(sourceFile, name, CompressionLevel.Optimal);
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryParse(string path, out string category, out DateOnly date, out int sequence)
    {
        category = string.Empty;
        date = default;
        sequence = 0;
        var match = FileNamePattern.Match(Path.GetFileName(path));
        if (!match.Success)
        {
            return false;
        }

        if (!DateOnly.TryParseExact(
            match.Groups["date"].Value,
            "yyyyMMdd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out date))
        {
            return false;
        }

        category = match.Groups["cat"].Value.ToLowerInvariant();
        if (match.Groups["seq"].Success)
        {
            _ = int.TryParse(match.Groups["seq"].Value, CultureInfo.InvariantCulture, out sequence);
        }

        return true;
    }

    private static IEnumerable<string> SafeEnumerateFiles(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly).ToArray()
                : [];
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch (Exception)
        {
        }

        return false;
    }
}

/// <summary>
/// 日志维护后台任务：<b>仅启动后首跑一次</b>（设计 <c>docs/Design/archive-businessday-logs.md</c> §10.2 / C1 / C18）。
/// </summary>
/// <remarks>
/// 周期性日志保留已并入统一维护宿主 <c>MaintenanceHostedService</c> 的 P1（接 <c>StoreConfig</c>），
/// 本服务只保留启动兜底首跑（启动时 DB 可能未就绪 → 用 <see cref="KdsApiOptions"/> 派生的参数），取消原 6h 周期。
/// </remarks>
public sealed class KdsLogMaintenanceService(
    KdsApiOptions options,
    ILogger<KdsLogMaintenanceService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            KdsLogMaintenance.RunOnce(KdsFileLoggerOptions.FromApiOptions(options), DateTimeOffset.Now);
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "日志清理首跑异常（忽略）");
        }

        return Task.CompletedTask;
    }
}
