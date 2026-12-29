namespace Kds.Infrastructure.Tests.Voice;

using Kds.Infrastructure.Voice;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

/// <summary>
/// <see cref="VoiceOptions"/> 尾部 +4 键（设计 <c>docs/Design/voice-screen-playback.md</c> §4.15）与
/// <c>AddKdsVoice()</c> 屏端播放通道注册（<see cref="VoiceAudioCache"/> / <see cref="VoiceAckTracker"/> / 端口兜底 / TimeProvider）。
/// </summary>
public sealed class VoiceScreenOptionsAndRegistrationTests
{
    [Fact]
    public void VoiceOptions_ScreenPlaybackDefaults_Are60_16_16777216_15()
    {
        var options = new VoiceOptions();

        Assert.Equal(60, options.AudioTtlSeconds);
        Assert.Equal(16, options.AudioCacheMaxEntries);
        Assert.Equal(16777216, options.AudioCacheMaxBytes);
        Assert.Equal(15, options.ScreenAckTimeoutSeconds);
        Assert.Equal(60, VoiceOptions.DefaultAudioTtlSeconds);
        Assert.Equal(16, VoiceOptions.DefaultAudioCacheMaxEntries);
        Assert.Equal(16777216, VoiceOptions.DefaultAudioCacheMaxBytes);
        Assert.Equal(15, VoiceOptions.DefaultScreenAckTimeoutSeconds);
    }

    [Fact]
    public void VoiceOptions_FromConfiguration_BindsScreenPlaybackFourKeys()
    {
        var configuration = new DictionaryConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Voice:AudioTtlSeconds"] = "120",
            ["Kds:Voice:AudioCacheMaxEntries"] = "8",
            ["Kds:Voice:AudioCacheMaxBytes"] = "1048576",
            ["Kds:Voice:ScreenAckTimeoutSeconds"] = "25",
        });

        var options = VoiceOptions.FromConfiguration(configuration);

        Assert.Equal(120, options.AudioTtlSeconds);
        Assert.Equal(8, options.AudioCacheMaxEntries);
        Assert.Equal(1048576, options.AudioCacheMaxBytes);
        Assert.Equal(25, options.ScreenAckTimeoutSeconds);
        // 既有键保持缺省（不串位）
        Assert.Equal(10, options.SpeakTimeoutSeconds);
        Assert.Equal(64, options.QueueCapacity);
        Assert.Null(options.OutputDevice);
    }

    [Fact]
    public void VoiceOptions_FromConfiguration_InvalidScreenPlaybackValues_KeepDefaults()
    {
        var configuration = new DictionaryConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Voice:AudioTtlSeconds"] = "abc",
            ["Kds:Voice:AudioCacheMaxEntries"] = "",
            ["Kds:Voice:AudioCacheMaxBytes"] = "1.5",
            ["Kds:Voice:ScreenAckTimeoutSeconds"] = " ",
        });

        var options = VoiceOptions.FromConfiguration(configuration);

        Assert.Equal(60, options.AudioTtlSeconds);
        Assert.Equal(16, options.AudioCacheMaxEntries);
        Assert.Equal(16777216, options.AudioCacheMaxBytes);
        Assert.Equal(15, options.ScreenAckTimeoutSeconds);
    }

    [Fact]
    public void AddKdsVoice_RegistersAudioCacheAndAckTrackerAsSingletons_WithConfiguredLimits()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new DictionaryConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Voice:AudioTtlSeconds"] = "30",
            ["Kds:Voice:AudioCacheMaxEntries"] = "4",
            ["Kds:Voice:AudioCacheMaxBytes"] = "2048",
            ["Kds:Voice:ScreenAckTimeoutSeconds"] = "20",
        });

        services.AddKdsVoice(configuration);
        using var provider = services.BuildServiceProvider();

        var cache = provider.GetRequiredService<VoiceAudioCache>();
        Assert.Same(cache, provider.GetRequiredService<VoiceAudioCache>());
        Assert.Equal(4, cache.MaxEntries);
        Assert.Equal(2048, cache.MaxBytes);
        Assert.Equal(TimeSpan.FromSeconds(30), cache.Ttl);

        var tracker = provider.GetRequiredService<VoiceAckTracker>();
        Assert.Same(tracker, provider.GetRequiredService<VoiceAckTracker>());
        Assert.Equal(0, tracker.Count);

        var hosted = Assert.Single(provider.GetServices<IHostedService>().OfType<VoiceDispatchService>());
        Assert.NotNull(hosted);
    }

    [Fact]
    public void AddKdsVoice_WithoutHostAdapters_UsesNullPresenceAndPublisherFallbacks()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKdsVoice();
        using var provider = services.BuildServiceProvider();

        var presence = provider.GetRequiredService<IVoiceScreenPresence>();
        var publisher = provider.GetRequiredService<IVoicePlayPublisher>();
        Assert.IsType<NullVoiceScreenPresence>(presence);
        Assert.IsType<NullVoicePlayPublisher>(publisher);
        Assert.False(presence.IsOnline(Guid.NewGuid()));

        // 兜底实现不会让宿主抛，且 VoiceDispatchService 可正常构建
        var hosted = Assert.Single(provider.GetServices<IHostedService>().OfType<VoiceDispatchService>());
        Assert.NotNull(hosted);
    }

    [Fact]
    public void AddKdsVoice_KeepsHostRegisteredAdaptersAndClock()
    {
        var fixedClock = new MutableClock(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
        var hostPresence = new FakeVoiceScreenPresence();
        var hostPublisher = new RecordingVoicePlayPublisher();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(fixedClock);
        services.AddSingleton<IVoiceScreenPresence>(hostPresence);
        services.AddSingleton<IVoicePlayPublisher>(hostPublisher);

        services.AddKdsVoice();
        using var provider = services.BuildServiceProvider();

        Assert.Same(fixedClock, provider.GetRequiredService<TimeProvider>());
        Assert.Same(hostPresence, provider.GetRequiredService<IVoiceScreenPresence>());
        Assert.Same(hostPublisher, provider.GetRequiredService<IVoicePlayPublisher>());

        // 跟踪器用的是宿主时钟（不是 TimeProvider.System）
        var tracker = provider.GetRequiredService<VoiceAckTracker>();
        var entry = tracker.Register(Guid.NewGuid(), Guid.NewGuid(), fixedClock.GetUtcNow().AddSeconds(15));
        Assert.Equal(fixedClock.GetUtcNow(), entry.RegisteredAt);
        Assert.Empty(hostPublisher.Published);
        Assert.Single(provider.GetServices<IHostedService>().OfType<VoiceDispatchService>());
    }
}
