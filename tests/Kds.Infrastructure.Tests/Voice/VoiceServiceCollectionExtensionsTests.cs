namespace Kds.Infrastructure.Tests.Voice;

using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

/// <summary>
/// <c>AddKdsVoice()</c> 装配（设计 §3.2 DI 注册）+ <c>Kds:Voice</c> 配置绑定（§3.4：SpeakTimeoutSeconds=10 / QueueCapacity=64 / OutputDevice）。
/// </summary>
public sealed class VoiceServiceCollectionExtensionsTests
{
    [Fact]
    public void AddKdsVoice_RegistersProvidersRegistryOptionsQueueDispatcherAndSelfCheck()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        var returned = services.AddKdsVoice();

        Assert.Same(services, returned);
        using var provider = services.BuildServiceProvider();

        var ttsProviders = provider.GetServices<ITtsProvider>().ToArray();
        Assert.Equal(2, ttsProviders.Length);
        Assert.Contains(ttsProviders, item => item is ConsoleTtsProvider && item.Name == "Console");
        Assert.Contains(ttsProviders, item => item is LocalSapiTtsProvider && item.Name == "LocalSapi");

        // 合成端口（voice-screen-playback §4.2 S5 + 语音-美团卡 t_ae0b8bc7）：LocalSapi（同时是 ITtsProvider）与
        // Meituan（仅 ITtsSynthesizer，Master 模式 NoTts）各一个单例
        var synthesizers = provider.GetServices<ITtsSynthesizer>().ToArray();
        Assert.Equal(2, synthesizers.Length);
        var localSapi = provider.GetRequiredService<LocalSapiTtsProvider>();
        var meituan = provider.GetRequiredService<MeituanTtsProvider>();
        Assert.Same(localSapi, Assert.Single(synthesizers, item => item is LocalSapiTtsProvider));
        Assert.Same(meituan, Assert.Single(synthesizers, item => item is MeituanTtsProvider));
        Assert.Equal("LocalSapi", localSapi.Name);
        Assert.Equal("Meituan", meituan.Name);
        Assert.False(typeof(ITtsProvider).IsAssignableFrom(typeof(MeituanTtsProvider)));

        var registry = provider.GetRequiredService<TtsProviderRegistry>();
        Assert.IsType<ConsoleTtsProvider>(registry.Find("Console"));
        Assert.IsType<LocalSapiTtsProvider>(registry.Find("localsapi"));
        Assert.Null(registry.Find("Http"));
        Assert.False(registry.IsDispatchable("Console"));
        Assert.True(registry.IsDispatchable("LocalSapi"));
        Assert.Same(localSapi, registry.FindSynthesizer("LocalSapi"));
        Assert.Same(meituan, registry.FindSynthesizer("Meituan")); // 仅合成器实现 → Screen 模式可派发
        Assert.Null(registry.Find("Meituan"));                     // Master 模式取不到出声实现 → NoTts
        Assert.False(registry.IsDispatchable("Meituan"));

        var options = provider.GetRequiredService<VoiceOptions>();
        Assert.Equal(10, options.SpeakTimeoutSeconds);
        Assert.Equal(64, options.QueueCapacity);
        Assert.Null(options.OutputDevice);

        var queue = provider.GetRequiredService<VoiceCallQueue>();
        Assert.Equal(64, queue.Capacity);

        var hosted = Assert.Single(provider.GetServices<IHostedService>().OfType<VoiceDispatchService>());
        Assert.NotNull(hosted);

        Assert.Contains(services, descriptor =>
            descriptor.ServiceType == typeof(VoiceSelfCheckService) && descriptor.Lifetime == ServiceLifetime.Scoped);
    }

    [Fact]
    public void AddKdsVoice_WithConfiguration_BindsKdsVoiceSection()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new DictionaryConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Voice:SpeakTimeoutSeconds"] = "3",
            ["Kds:Voice:QueueCapacity"] = "8",
            ["Kds:Voice:OutputDevice"] = "KitchenSpeaker",
        });

        services.AddKdsVoice(configuration);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<VoiceOptions>();
        Assert.Equal(3, options.SpeakTimeoutSeconds);
        Assert.Equal(8, options.QueueCapacity);
        Assert.Equal("KitchenSpeaker", options.OutputDevice);
        Assert.Equal(8, provider.GetRequiredService<VoiceCallQueue>().Capacity);
    }

    [Fact]
    public void AddKdsVoice_WithMeituanConfiguration_BindsMeituanOptions()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var configuration = new DictionaryConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Voice:Meituan:DeveloperId"] = "100107",
            ["Kds:Voice:Meituan:BusinessId"] = "31",
            ["Kds:Voice:Meituan:VoiceName"] = "vivian",
            ["Kds:Voice:Meituan:BaseUrl"] = "https://api-open-cater.meituan.com",
            ["Kds:Voice:Meituan:TimeoutSeconds"] = "7",
        });

        services.AddKdsVoice(configuration);
        using var provider = services.BuildServiceProvider();

        var meituanOptions = provider.GetRequiredService<MeituanTtsOptions>();
        Assert.Equal("100107", meituanOptions.DeveloperId);
        Assert.Equal("31", meituanOptions.BusinessId);
        Assert.Equal("vivian", meituanOptions.VoiceName);
        Assert.Equal("https://api-open-cater.meituan.com", meituanOptions.BaseUrl);
        Assert.Equal(7, meituanOptions.TimeoutSeconds);
        Assert.Equal(TimeSpan.FromSeconds(7), provider.GetRequiredService<MeituanTtsProvider>().Timeout);
    }

    [Fact]
    public void AddKdsVoice_WithoutConfiguration_RegistersMeituanWithDebugDefaults()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddKdsVoice();
        using var provider = services.BuildServiceProvider();

        var meituanOptions = provider.GetRequiredService<MeituanTtsOptions>();
        Assert.Equal("105309", meituanOptions.DeveloperId);
        Assert.Equal("29", meituanOptions.BusinessId);
        Assert.Equal("meifanyu", meituanOptions.VoiceName);
        Assert.Equal("https://api-open-cater.meituan.com", meituanOptions.BaseUrl);
        Assert.Equal(10, meituanOptions.TimeoutSeconds);
        Assert.Equal(TimeSpan.FromSeconds(10), provider.GetRequiredService<MeituanTtsProvider>().Timeout);
    }

    [Fact]
    public void AddKdsVoice_SelfCheckResolvesInScope_WithDbContextRegistered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<KdsDbContext>(builder => builder.UseSqlite("Data Source=:memory:"));
        services.AddKdsVoice();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var selfCheck = scope.ServiceProvider.GetRequiredService<VoiceSelfCheckService>();

        Assert.NotNull(selfCheck);
    }

    [Fact]
    public void AddKdsVoice_NullServices_ThrowsArgumentNullException()
    {
        IServiceCollection services = null!;

        Assert.Throws<ArgumentNullException>(() => services.AddKdsVoice());
    }

    [Fact]
    public void VoiceOptions_Defaults_Are10Seconds_64Capacity_NullOutputDevice()
    {
        var options = new VoiceOptions();

        Assert.Equal(10, options.SpeakTimeoutSeconds);
        Assert.Equal(64, options.QueueCapacity);
        Assert.Null(options.OutputDevice);
        Assert.Equal("Kds:Voice", VoiceOptions.SectionName);
    }

    [Fact]
    public void VoiceOptions_FromConfiguration_NullOrMissingSection_ReturnsDefaults()
    {
        var fromNull = VoiceOptions.FromConfiguration(null);
        var fromEmpty = VoiceOptions.FromConfiguration(new DictionaryConfiguration(new Dictionary<string, string?>()));

        foreach (var options in new[] { fromNull, fromEmpty })
        {
            Assert.Equal(10, options.SpeakTimeoutSeconds);
            Assert.Equal(64, options.QueueCapacity);
            Assert.Null(options.OutputDevice);
        }
    }

    [Theory]
    [InlineData("abc", "xyz", null, 10, 64, null)]
    [InlineData("0", "0", "", 0, 0, null)]
    [InlineData("-4", "-9", "  ", -4, -9, null)]
    [InlineData("15", "128", "HallSpeaker", 15, 128, "HallSpeaker")]
    public void VoiceOptions_FromConfiguration_ReadsSection_KeepsRawNumbersAndNormalizesBlankOutputDevice(
        string timeout,
        string capacity,
        string? device,
        int expectedTimeout,
        int expectedCapacity,
        string? expectedDevice)
    {
        var configuration = new DictionaryConfiguration(new Dictionary<string, string?>
        {
            ["Kds:Voice:SpeakTimeoutSeconds"] = timeout,
            ["Kds:Voice:QueueCapacity"] = capacity,
            ["Kds:Voice:OutputDevice"] = device,
        });

        var options = VoiceOptions.FromConfiguration(configuration);

        Assert.Equal(expectedTimeout, options.SpeakTimeoutSeconds);
        Assert.Equal(expectedCapacity, options.QueueCapacity);
        Assert.Equal(expectedDevice, options.OutputDevice);
    }

    [Fact]
    public async Task DispatchTimeoutAndQueueCapacity_AreClampedToAtLeastOne()
    {
        var options = new VoiceOptions { SpeakTimeoutSeconds = 0, QueueCapacity = 0 };
        var queue = new VoiceCallQueue(options, new ListLogger<VoiceCallQueue>());
        Assert.Equal(1, queue.Capacity);

        var service = new VoiceDispatchService(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new TtsProviderRegistry([]),
            queue,
            new VoiceOptions { SpeakTimeoutSeconds = -3 },
            new ListLogger<VoiceDispatchService>());
        Assert.Equal(TimeSpan.FromSeconds(1), service.SpeakTimeout);
        service.Dispose();
        await Task.CompletedTask;
    }
}
