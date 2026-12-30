namespace Kds.Infrastructure.Tests.Voice;

using System.Collections.Concurrent;
using System.Diagnostics;
using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Voice;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Xunit.Sdk;

/// <summary>语音叫号测试夹具（设计 <c>docs/Design/voice-call.md</c> §5.4：<c>RecordingTtsProvider</c> 记录 <c>TtsRequest[]</c>、可返回 false/抛异常/延迟）。</summary>
internal sealed class RecordingTtsProvider : ITtsProvider
{
    private readonly Func<TtsRequest, int, CancellationToken, Task<bool>> _handler;
    private readonly List<TtsRequest> _requests = [];
    private readonly object _gate = new();
    private int _callCount;
    private int _active;
    private int _maxActive;

    public RecordingTtsProvider(string name, Func<TtsRequest, int, CancellationToken, Task<bool>>? handler = null)
    {
        Name = name;
        _handler = handler ?? ((_, _, _) => Task.FromResult(true));
    }

    public string Name { get; }

    public int CallCount => Volatile.Read(ref _callCount);

    public int MaxConcurrentCalls => Volatile.Read(ref _maxActive);

    public IReadOnlyList<TtsRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    public async Task<bool> SpeakAsync(TtsRequest req, CancellationToken ct)
    {
        lock (_gate)
        {
            _requests.Add(req);
        }

        var callIndex = Interlocked.Increment(ref _callCount);
        var active = Interlocked.Increment(ref _active);
        UpdateMax(active);
        try
        {
            return await _handler(req, callIndex, ct).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
        }
    }

    public static RecordingTtsProvider Returning(string name, bool result)
        => new(name, (_, _, _) => Task.FromResult(result));

    public static RecordingTtsProvider Throwing(string name, Exception exception)
        => new(name, (_, _, _) => Task.FromException<bool>(exception));

    public static RecordingTtsProvider Delaying(string name, TimeSpan delay, bool result = true)
        => new(name, async (_, _, ct) =>
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return result;
        });

    private void UpdateMax(int active)
    {
        while (true)
        {
            var current = Volatile.Read(ref _maxActive);
            if (active <= current || Interlocked.CompareExchange(ref _maxActive, active, current) == current)
            {
                return;
            }
        }
    }
}

/// <summary>记录日志（级别 + 格式化消息），线程安全。</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

    public IReadOnlyList<(LogLevel Level, string Message)> Entries => _entries.ToArray();

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var message = formatter(state, exception);
        if (exception is not null)
        {
            message = message + " | " + exception.GetType().Name + ": " + exception.Message;
        }

        _entries.Enqueue((logLevel, message));
    }

    public int Count(LogLevel level) => _entries.Count(entry => entry.Level == level);
}

/// <summary>临时 SQLite 库（迁移建表）+ <c>CallLog</c> / <c>StoreConfig</c> 读写助手。</summary>
internal sealed class VoiceTestDb : IDisposable
{
    private readonly SqliteTestDatabase _database = new();

    public string DatabasePath => _database.DatabasePath;

    public string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = _database.DatabasePath,
        Pooling = false,
    }.ToString();

    public async Task InitializeAsync()
    {
        await using var context = _database.CreateContext();
        await context.Database.MigrateAsync();
    }

    public KdsDbContext CreateContext() => _database.CreateContext();

    public async Task AddCallLogAsync(CallLog log)
    {
        await using var context = CreateContext();
        context.CallLogs.Add(log);
        await context.SaveChangesAsync();
    }

    public async Task<CallLog?> ReadCallLogAsync(Guid uid)
    {
        await using var context = CreateContext();
        return await context.CallLogs.AsNoTracking().SingleOrDefaultAsync(log => log.Uid == uid);
    }

    public async Task AddStoreConfigAsync(string ttsProvider, string? quietHours = null, int cooldownSeconds = 30)
    {
        await using var context = CreateContext();
        context.StoreConfigs.Add(new StoreConfig
        {
            Uid = Guid.NewGuid(),
            StoreId = "S-VOICE",
            StoreCode = "VOICE",
            StoreName = "语音测试门店",
            DefaultLang = "zh-CN",
            MainLang = "zh-CN",
            SoldOutMode = "PosConfirm",
            CrossDayHandleMode = "MarkOnly",
            LocalHistoryMode = "MoveToArchive",
            LogLevel = "Information",
            SqlServerRecoveryMode = "SIMPLE",
            StaffSource = "Local",
            HqUploadScope = "StatOnly",
            CompareDivisorMode = "EffectiveDays",
            TtsProvider = ttsProvider,
            CallCooldownSeconds = cooldownSeconds,
            CallQuietHours = quietHours,
            CreatedAt = VoiceTestData.Now,
            CreatedBy = "test",
            UpdatedAt = VoiceTestData.Now,
            UpdatedBy = "test",
        });
        await context.SaveChangesAsync();

        if (cooldownSeconds == 0)
        {
            // EF 的 HasDefaultValue(30)：INSERT 时 CLR 默认值 0 被当成「未赋值」落成 30，这里显式改回 0
            await context.StoreConfigs
                .Where(config => config.StoreId == "S-VOICE")
                .ExecuteUpdateAsync(setters => setters.SetProperty(config => config.CallCooldownSeconds, 0));
        }
    }

    public void Dispose() => _database.Dispose();
}

/// <summary>构造 <c>CallLog</c> / <c>VoiceJob</c> / <c>TtsRequest</c> 的样板值。</summary>
internal static class VoiceTestData
{
    public static DateTimeOffset Now { get; } = new(2026, 12, 26, 12, 0, 0, TimeSpan.FromHours(8));

    public static CallLog CallLog(
        Guid uid,
        string speakResult = VoiceSpeakResults.Skipped,
        string? skipReason = null,
        string? errorMessage = null,
        string? ttsProvider = "LocalSapi",
        string? renderedText = "A05桌，菜品已好")
        => new()
        {
            Uid = uid,
            StoreId = "S001",
            OrderId = Guid.NewGuid(),
            TableId = Guid.NewGuid(),
            TableCodeSnapshot = "A05",
            TerminalId = null,
            OperatorName = "张三",
            TriggerSource = "Manual",
            RenderedText = renderedText,
            TemplateKind = "Call",
            Lang = "zh-CN",
            TtsProvider = ttsProvider,
            SpeakResult = speakResult,
            SkipReason = skipReason,
            ErrorMessage = errorMessage,
            BusinessDate = new DateOnly(2026, 12, 26),
            CreatedAt = Now,
        };

    public static VoiceJob Job(
        Guid callLogUid,
        string providerName = "LocalSapi",
        int repeatCount = 1,
        string text = "A05桌，菜品已好",
        string lang = "zh-CN",
        int volume = 100,
        int rate = 0,
        string? outputDevice = null)
        => new(callLogUid, text, lang, volume, rate, outputDevice, repeatCount, providerName);

    public static VoiceJob ScreenJob(
        Guid callLogUid,
        Guid targetTerminalId,
        string providerName = "LocalSapi",
        int repeatCount = 1,
        string text = "A05桌，菜品已好",
        string lang = "zh-CN",
        int volume = 100,
        int rate = 0)
        => new(callLogUid, text, lang, volume, rate, null, repeatCount, providerName, "Screen", targetTerminalId);
}

/// <summary>可控时钟（只覆 <see cref="GetUtcNow"/>；<c>TimeProvider.CreateTimer</c> 默认走系统定时器，1 s 扫描循环照常滴答）。</summary>
internal sealed class MutableClock : TimeProvider
{
    private DateTimeOffset _now;

    public MutableClock(DateTimeOffset now) => _now = now;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan delta) => _now += delta;

    public void SetUtcNow(DateTimeOffset now) => _now = now;
}

/// <summary>同时实现 <see cref="ITtsProvider"/> + <see cref="ITtsSynthesizer"/> 的假提供者（Screen 分支测试用）。</summary>
internal sealed class RecordingTtsSynthesizer : ITtsProvider, ITtsSynthesizer
{
    private readonly Func<TtsRequest, CancellationToken, Task<TtsAudio>> _handler;
    private readonly List<TtsRequest> _requests = [];
    private readonly object _gate = new();
    private int _speakCount;
    private int _synthCount;

    public RecordingTtsSynthesizer(string name = "LocalSapi", Func<TtsRequest, CancellationToken, Task<TtsAudio>>? handler = null)
    {
        Name = name;
        _handler = handler ?? ((_, _) => Task.FromResult(DefaultAudio()));
    }

    public string Name { get; }

    public int SpeakCount => Volatile.Read(ref _speakCount);

    public int SynthCount => Volatile.Read(ref _synthCount);

    public IReadOnlyList<TtsRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    public static TtsAudio DefaultAudio(byte[]? bytes = null, int durationMs = 3183, string contentType = "audio/wav")
        => new(contentType, bytes ?? [0x52, 0x49, 0x46, 0x46, 0x01, 0x02], durationMs, "LocalSapi");

    public Task<bool> SpeakAsync(TtsRequest req, CancellationToken ct)
    {
        Interlocked.Increment(ref _speakCount);
        lock (_gate)
        {
            _requests.Add(req);
        }

        return Task.FromResult(true);
    }

    public Task<TtsAudio> SynthesizeAsync(TtsRequest req, CancellationToken ct)
    {
        Interlocked.Increment(ref _synthCount);
        lock (_gate)
        {
            _requests.Add(req);
        }

        return _handler(req, ct);
    }
}

/// <summary>假屏在线查询（按终端 Uid 显式登记在线）。</summary>
internal sealed class FakeVoiceScreenPresence : IVoiceScreenPresence
{
    private readonly ConcurrentDictionary<Guid, bool> _online = new();

    public void SetOnline(Guid terminalId, bool online = true) => _online[terminalId] = online;

    public bool IsOnline(Guid terminalId) => _online.TryGetValue(terminalId, out var online) && online;
}

/// <summary>假 VoicePlay 推送端口（记录每次推送的终端与载荷；可注入异常模拟 Hub 失败）。</summary>
internal sealed class RecordingVoicePlayPublisher : IVoicePlayPublisher
{
    private readonly ConcurrentQueue<(Guid TerminalId, VoicePlayDto Dto)> _published = new();

    public Func<Guid, VoicePlayDto, Exception?>? OnPublish { get; set; }

    public IReadOnlyList<(Guid TerminalId, VoicePlayDto Dto)> Published => _published.ToArray();

    public Task PublishAsync(Guid terminalId, VoicePlayDto dto, CancellationToken cancellationToken = default)
    {
        if (OnPublish?.Invoke(terminalId, dto) is { } error)
        {
            throw error;
        }

        _published.Enqueue((terminalId, dto));
        return Task.CompletedTask;
    }
}

/// <summary>把 <see cref="VoiceDispatchService"/> 的依赖（DbContext / 单例 / 日志）装进一个独立 <see cref="ServiceProvider"/>，测试直接起停。</summary>
internal sealed class VoiceDispatcherHost : IAsyncDisposable
{
    private readonly ServiceProvider _provider;

    private VoiceDispatcherHost(
        ServiceProvider provider,
        TtsProviderRegistry registry,
        VoiceCallQueue queue,
        VoiceOptions options,
        ListLogger<VoiceDispatchService> log,
        TimeProvider clock,
        VoiceAudioCache audioCache,
        VoiceAckTracker ackTracker,
        IVoiceScreenPresence presence,
        IVoicePlayPublisher publisher)
    {
        _provider = provider;
        Registry = registry;
        Queue = queue;
        Options = options;
        Log = log;
        Clock = clock;
        AudioCache = audioCache;
        AckTracker = ackTracker;
        Presence = presence;
        Publisher = publisher;
        Service = new VoiceDispatchService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            registry,
            queue,
            options,
            log,
            audioCache,
            ackTracker,
            presence,
            publisher,
            clock);
    }

    public VoiceDispatchService Service { get; }

    public VoiceCallQueue Queue { get; }

    public TtsProviderRegistry Registry { get; }

    public VoiceOptions Options { get; }

    public ListLogger<VoiceDispatchService> Log { get; }

    public TimeProvider Clock { get; }

    public VoiceAudioCache AudioCache { get; }

    public VoiceAckTracker AckTracker { get; }

    public IVoiceScreenPresence Presence { get; }

    public IVoicePlayPublisher Publisher { get; }

    public static VoiceDispatcherHost Create(
        VoiceTestDb db,
        VoiceOptions? options = null,
        IEnumerable<ITtsProvider>? providers = null,
        TimeProvider? clock = null,
        IVoiceScreenPresence? presence = null,
        IVoicePlayPublisher? publisher = null,
        TtsProviderRegistry? registry = null)
    {
        options ??= new VoiceOptions();
        var resolvedClock = clock ?? TimeProvider.System;
        var log = new ListLogger<VoiceDispatchService>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KdsDbContext>(builder => builder.UseSqlite(db.ConnectionString));
        foreach (var ttsProvider in providers ?? [])
        {
            services.AddSingleton<ITtsProvider>(ttsProvider);
        }

        services.AddSingleton(options);
        if (registry is null)
        {
            services.AddSingleton<TtsProviderRegistry>();
        }
        else
        {
            // 显式注入注册表（如仅合成器实现 Meituan：不经 ITtsProvider）
            services.AddSingleton(registry);
        }

        services.AddSingleton<VoiceCallQueue>();
        var serviceProvider = services.BuildServiceProvider();
        return new VoiceDispatcherHost(
            serviceProvider,
            registry ?? serviceProvider.GetRequiredService<TtsProviderRegistry>(),
            serviceProvider.GetRequiredService<VoiceCallQueue>(),
            options,
            log,
            resolvedClock,
            new VoiceAudioCache(options, resolvedClock),
            new VoiceAckTracker(resolvedClock),
            presence ?? new FakeVoiceScreenPresence(),
            publisher ?? new RecordingVoicePlayPublisher());
    }

    public async ValueTask DisposeAsync()
    {
        await Service.StopAsync(CancellationToken.None).ConfigureAwait(false);
        Service.Dispose();
        await _provider.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>轮询等待条件成立（避免「等固定毫秒」的脆弱断言）。</summary>
internal static class VoiceTestWait
{
    public static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(10);
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < limit)
        {
            if (await condition().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(15).ConfigureAwait(false);
        }

        throw new XunitException($"条件在 {limit.TotalSeconds:0.#}s 内未满足");
    }
}

/// <summary>最小 <see cref="IConfiguration"/> 实现（读扁平 <c>Kds:Voice:*</c> 键，避免测试引入 Configuration 包）。</summary>
internal sealed class DictionaryConfiguration : IConfiguration, IConfigurationSection
{
    private readonly Dictionary<string, string?> _values;

    public DictionaryConfiguration(IReadOnlyDictionary<string, string?> values)
    {
        _values = new Dictionary<string, string?>(values, StringComparer.OrdinalIgnoreCase);
    }

    public string Key => string.Empty;

    public string Path => string.Empty;

    public string? Value { get => null; set { } }

    public string? this[string key]
    {
        get => _values.TryGetValue(key, out var value) ? value : null;
        set => _values[key] = value;
    }

    public IEnumerable<IConfigurationSection> GetChildren() => [];

    public IChangeToken GetReloadToken() => throw new NotSupportedException("测试用配置不支持热加载");

    public IConfigurationSection GetSection(string key)
    {
        var prefix = key + ":";
        var children = _values
            .Where(pair => pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(pair => pair.Key[prefix.Length..], pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        return new DictionaryConfiguration(children);
    }
}

/// <summary>捕获到的一次 HTTP 请求（方法 / 完整 URL / Content-Type 头原文 / 请求体原文）。</summary>
internal sealed record CapturedHttpRequest(string Method, string Url, string? ContentType, string? Body);

/// <summary>假 HTTP 消息处理器（美团 TTS 单测用）：记录每次请求并按次数返回响应或抛异常。</summary>
internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> _handler;
    private readonly List<CapturedHttpRequest> _requests = [];
    private readonly object _gate = new();
    private int _callCount;

    public StubHttpMessageHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> handler)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    }

    /// <summary>按调用序号（1 起）决定响应的便捷构造。</summary>
    public static StubHttpMessageHandler FromResponder(Func<int, HttpResponseMessage> responder)
        => new((_, index, _) => Task.FromResult(responder(index)));

    public int CallCount => Volatile.Read(ref _callCount);

    public IReadOnlyList<CapturedHttpRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        var index = Interlocked.Increment(ref _callCount);
        lock (_gate)
        {
            _requests.Add(new CapturedHttpRequest(
                request.Method.Method,
                request.RequestUri?.ToString() ?? string.Empty,
                request.Content?.Headers.ContentType?.ToString(),
                body));
        }

        return await _handler(request, index, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>只实现 <see cref="ITtsSynthesizer"/> 的假提供者（模拟 Meituan：无 ITtsProvider 出声能力）。</summary>
internal sealed class SynthesizerOnlyTts : ITtsSynthesizer
{
    private readonly Func<TtsRequest, CancellationToken, Task<TtsAudio>> _handler;
    private readonly List<TtsRequest> _requests = [];
    private readonly object _gate = new();
    private int _synthCount;

    public SynthesizerOnlyTts(string name = "Meituan", Func<TtsRequest, CancellationToken, Task<TtsAudio>>? handler = null)
    {
        Name = name;
        _handler = handler ?? ((_, _) => Task.FromResult(RecordingTtsSynthesizer.DefaultAudio()));
    }

    public string Name { get; }

    public int SynthCount => Volatile.Read(ref _synthCount);

    public IReadOnlyList<TtsRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    public Task<TtsAudio> SynthesizeAsync(TtsRequest req, CancellationToken ct)
    {
        Interlocked.Increment(ref _synthCount);
        lock (_gate)
        {
            _requests.Add(req);
        }

        return _handler(req, ct);
    }
}
