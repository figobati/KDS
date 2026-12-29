namespace Kds.Infrastructure.Tests.Voice;

using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Voice;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// <see cref="LocalSapiTtsProvider"/>（设计 §3.2 七条口径 + T3/T4）：用内存假合成器验证
/// 夹紧 / 选声（精确→前缀→TtsVoiceUnavailable）/ 纯文本 / ct 取消→SpeakAsyncCancelAll / 每次新建并 Dispose / OutputDevice 忽略记日志。
/// </summary>
public sealed class LocalSapiTtsProviderTests
{
    private static readonly VoiceInstalledVoice[] TwoVoices =
    [
        new("Microsoft Huihui Desktop", "zh-CN", true),
        new("Microsoft Zira Desktop", "en-US", true),
    ];

    [Fact]
    public void Name_IsLocalSapi()
    {
        var provider = Create(new FakeSapiSynthesizer(), TwoVoices);

        Assert.Equal("LocalSapi", provider.Name);
        Assert.Equal(LocalSapiTtsProvider.ProviderName, provider.Name);
    }

    [Theory]
    [InlineData(99, 10)]
    [InlineData(-99, -10)]
    [InlineData(3, 3)]
    [InlineData(0, 0)]
    [InlineData(-10, -10)]
    [InlineData(10, 10)]
    public async Task Rule1_2_Rate_IsClampedToMinus10Through10(int rawRate, int expectedRate)
    {
        var synthesizer = new FakeSapiSynthesizer();

        var ok = await Create(synthesizer, TwoVoices).SpeakAsync(new TtsRequest("A05桌，菜品已好", "zh-CN", Rate: rawRate), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(expectedRate, synthesizer.RateSet);
    }

    [Theory]
    [InlineData(150, 100)]
    [InlineData(-5, 0)]
    [InlineData(100, 100)]
    [InlineData(0, 0)]
    [InlineData(42, 42)]
    public async Task Rule1_2_Volume_IsClampedTo0Through100(int rawVolume, int expectedVolume)
    {
        var synthesizer = new FakeSapiSynthesizer();

        var ok = await Create(synthesizer, TwoVoices).SpeakAsync(new TtsRequest("A05桌，菜品已好", "zh-CN", Volume: rawVolume), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(expectedVolume, synthesizer.VolumeSet);
    }

    [Fact]
    public async Task Rule3_ExactCultureMatch_WinsOverPrefixMatch()
    {
        VoiceInstalledVoice[] voices =
        [
            new("Huihui", "zh-CN", true),
            new("Hanhan-TW", "zh-TW", true),
        ];
        var synthesizer = new FakeSapiSynthesizer();

        var ok = await Create(synthesizer, voices).SpeakAsync(new TtsRequest("A05桌", "zh-TW"), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal("Hanhan-TW", synthesizer.SelectedVoice);
    }

    [Theory]
    [InlineData("zh-CN", "Microsoft Huihui Desktop")]
    [InlineData("zh-TW", "Microsoft Huihui Desktop")]
    [InlineData("zh", "Microsoft Huihui Desktop")]
    [InlineData("en-US", "Microsoft Zira Desktop")]
    [InlineData("en-GB", "Microsoft Zira Desktop")]
    public async Task Rule3_ExactThenLanguagePrefix_PicksExpectedVoice(string lang, string expectedVoiceName)
    {
        var synthesizer = new FakeSapiSynthesizer();

        var ok = await Create(synthesizer, TwoVoices).SpeakAsync(new TtsRequest("A05桌", lang), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(expectedVoiceName, synthesizer.SelectedVoice);
    }

    [Fact]
    public async Task Rule3_NoVoiceForLanguage_ThrowsTtsVoiceUnavailable_WithRequestedLang_NeverSilentlySwapsVoice()
    {
        var factory = new SynthesizerFactory();
        var provider = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>(), factory.Create, () => TwoVoices);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SpeakAsync(new TtsRequest("こんにちは", "ja-JP"), CancellationToken.None));

        Assert.Equal("TtsVoiceUnavailable:ja-JP", ex.Message);
        Assert.Equal(0, factory.CreatedCount);
    }

    [Fact]
    public async Task Rule3_DisabledOrMissingVoices_AreNotUsable_ThrowsTtsVoiceUnavailable()
    {
        VoiceInstalledVoice[] disabledOnly = [new("Huihui", "zh-CN", false)];
        var provider = Create(new FakeSapiSynthesizer(), disabledOnly);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SpeakAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None));

        Assert.Equal("TtsVoiceUnavailable:zh-CN", ex.Message);

        var empty = Create(new FakeSapiSynthesizer(), []);
        var exEmpty = await Assert.ThrowsAsync<InvalidOperationException>(
            () => empty.SpeakAsync(new TtsRequest("A05桌", "en-US"), CancellationToken.None));
        Assert.Equal("TtsVoiceUnavailable:en-US", exEmpty.Message);
    }

    [Fact]
    public void SelectVoice_NullOrBlankLang_ReturnsNull_AndIgnoresDisabled()
    {
        Assert.Null(LocalSapiTtsProvider.SelectVoice(TwoVoices, null));
        Assert.Null(LocalSapiTtsProvider.SelectVoice(TwoVoices, "  "));
        Assert.Null(LocalSapiTtsProvider.SelectVoice(null, "zh-CN"));
        Assert.Null(LocalSapiTtsProvider.SelectVoice([new("Huihui", "zh-CN", false)], "zh-CN"));
        Assert.Equal("Microsoft Huihui Desktop", LocalSapiTtsProvider.SelectVoice(TwoVoices, "zh-cn")!.Name);
    }

    [Fact]
    public async Task Rule4_SpeakReceivesPlainTextVerbatim_NoSsmlWrappingOrEscaping()
    {
        const string text = "<speak><mark name=\"x\"/>A05 & {TableNo} 干锅</speak>";
        var synthesizer = new FakeSapiSynthesizer();

        var ok = await Create(synthesizer, TwoVoices).SpeakAsync(new TtsRequest(text, "zh-CN"), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(text, synthesizer.SpokenText);
    }

    [Fact]
    public async Task Rule5_Cancellation_CallsSpeakAsyncCancelAll_AndThrowsOperationCanceledException()
    {
        var synthesizer = new FakeSapiSynthesizer { BlockSpeakUntilCancelled = true };
        var provider = Create(synthesizer, TwoVoices);
        using var cts = new CancellationTokenSource();

        var speakTask = provider.SpeakAsync(new TtsRequest("A05桌，菜品已好", "zh-CN"), cts.Token);
        Assert.True(synthesizer.SpeakStarted.Wait(TimeSpan.FromSeconds(5)), "Speak 未开始");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => speakTask);
        Assert.Equal(1, synthesizer.CancelCalls);
        Assert.True(synthesizer.Disposed);
    }

    [Fact]
    public async Task T3_PreCancelledToken_ThrowsBeforeCreatingSynthesizer()
    {
        var factory = new SynthesizerFactory();
        var provider = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>(), factory.Create, () => TwoVoices);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SpeakAsync(new TtsRequest("A05桌", "zh-CN"), cts.Token));

        Assert.Equal(0, factory.CreatedCount);
    }

    [Fact]
    public async Task Rule6_EachCall_CreatesNewSynthesizer_AndDisposesIt()
    {
        var factory = new SynthesizerFactory();
        var provider = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>(), factory.Create, () => TwoVoices);

        Assert.True(await provider.SpeakAsync(new TtsRequest("第一句", "zh-CN"), CancellationToken.None));
        Assert.True(await provider.SpeakAsync(new TtsRequest("第二句", "zh-CN"), CancellationToken.None));

        Assert.Equal(2, factory.CreatedCount);
        Assert.NotSame(factory.All[0], factory.All[1]);
        Assert.All(factory.All, synthesizer => Assert.True(synthesizer.Disposed));
        Assert.Equal("第一句", factory.All[0].SpokenText);
        Assert.Equal("第二句", factory.All[1].SpokenText);
    }

    [Fact]
    public async Task Rule6_SpeakThrows_SynthesizerStillDisposed_AndExceptionSurfaces()
    {
        var factory = new SynthesizerFactory { ThrowOnSpeak = new InvalidOperationException("AudioDeviceUnavailable") };
        var provider = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>(), factory.Create, () => TwoVoices);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SpeakAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None));

        Assert.Equal("AudioDeviceUnavailable", ex.Message);
        Assert.True(Assert.Single(factory.All).Disposed);
    }

    [Fact]
    public async Task Rule7_OutputDevice_IsIgnored_WithOneInformationLog_OnlyWhenProvided()
    {
        var logger = new ListLogger<LocalSapiTtsProvider>();
        var factory = new SynthesizerFactory();
        var provider = new LocalSapiTtsProvider(logger, factory.Create, () => TwoVoices);
        var callLogUid = Guid.NewGuid();

        Assert.True(await provider.SpeakAsync(
            new TtsRequest("A05桌，菜品已好", "zh-CN", OutputDevice: "KitchenSpeaker", CallLogUid: callLogUid),
            CancellationToken.None));

        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("OutputDeviceIgnored=KitchenSpeaker", entry.Message);
        Assert.Contains($"callLogUid={callLogUid}", entry.Message);

        // 无 OutputDevice → 不记这条 Information（合成器照常工作，恒用默认播放设备）
        var before = logger.Entries.Count;
        Assert.True(await provider.SpeakAsync(new TtsRequest("A05桌，菜品已好", "zh-CN"), CancellationToken.None));
        Assert.Equal(before, logger.Entries.Count);
    }

    [Fact]
    public async Task T4_NoSelfTimeout_SlowSpeakCompletesWhenCallerGivesNoDeadline()
    {
        var synthesizer = new FakeSapiSynthesizer { SpeakDelay = TimeSpan.FromMilliseconds(250) };
        var provider = Create(synthesizer, TwoVoices);

        var ok = await provider.SpeakAsync(new TtsRequest("A05桌，菜品已好", "zh-CN"), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(1, synthesizer.SpeakCalls);
    }

    [Fact]
    public async Task NonWindows_ThrowsPlatformNotSupported()
    {
        if (OperatingSystem.IsWindows())
        {
            // 设计 §3.2：非 Windows 由单测跳过（本机是 Windows）
            return;
        }

        var provider = Create(new FakeSapiSynthesizer(), TwoVoices);

        var ex = await Assert.ThrowsAsync<PlatformNotSupportedException>(
            () => provider.SpeakAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None));

        Assert.Equal("PlatformNotSupported", ex.Message);
    }

    [Fact]
    public void GetInstalledVoices_OnWindows_EnumeratesWithoutThrowing_AndNeverThrowsOnSourceFailure()
    {
        if (OperatingSystem.IsWindows())
        {
            var real = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>());
            var voices = real.GetInstalledVoices();
            Assert.NotNull(voices);
            Assert.All(voices, voice =>
            {
                Assert.False(string.IsNullOrWhiteSpace(voice.Name));
                Assert.False(string.IsNullOrWhiteSpace(voice.Culture));
            });
        }

        var failing = new LocalSapiTtsProvider(
            new ListLogger<LocalSapiTtsProvider>(),
            () => new FakeSapiSynthesizer(),
            () => throw new InvalidOperationException("SAPI unavailable"));
        Assert.Empty(failing.GetInstalledVoices());
    }

    private static LocalSapiTtsProvider Create(ISapiSynthesizer synthesizer, IReadOnlyList<VoiceInstalledVoice> voices)
        => Create(new SynthesizerFactory(synthesizer), voices);

    private static LocalSapiTtsProvider Create(SynthesizerFactory factory, IReadOnlyList<VoiceInstalledVoice> voices)
        => new(new ListLogger<LocalSapiTtsProvider>(), factory.Create, () => voices);

    /// <summary>假 SAPI 合成器：记录被设置的 Rate/Volume/选声/播报文本/取消次数/释放状态。</summary>
    internal sealed class FakeSapiSynthesizer : ISapiSynthesizer
    {
        private readonly ManualResetEventSlim _cancelled = new(false);

        public ManualResetEventSlim SpeakStarted { get; } = new(false);

        public int? RateSet { get; private set; }

        public int? VolumeSet { get; private set; }

        public string? SelectedVoice { get; private set; }

        public string? SpokenText { get; private set; }

        public int SpeakCalls { get; private set; }

        public int CancelCalls { get; private set; }

        public bool Disposed { get; private set; }

        public bool BlockSpeakUntilCancelled { get; init; }

        public TimeSpan? SpeakDelay { get; init; }

        public Exception? ThrowOnSpeak { get; init; }

        public int Rate
        {
            get => RateSet ?? 0;
            set => RateSet = value;
        }

        public int Volume
        {
            get => VolumeSet ?? 0;
            set => VolumeSet = value;
        }

        public void SelectVoice(string name) => SelectedVoice = name;

        public void Speak(string text)
        {
            if (ThrowOnSpeak is not null)
            {
                throw ThrowOnSpeak;
            }

            SpokenText = text;
            SpeakCalls++;
            SpeakStarted.Set();
            if (BlockSpeakUntilCancelled)
            {
                _cancelled.Wait(TimeSpan.FromSeconds(10));
            }

            if (SpeakDelay is { } delay)
            {
                Thread.Sleep(delay);
            }
        }

        public void SpeakAsyncCancelAll()
        {
            CancelCalls++;
            _cancelled.Set();
        }

        // 本类只测 SpeakAsync；wave 输出方法为接口契约最小实现（SynthesizeAsync 用例见 LocalSapiSynthesizerTests）
        public void SetOutputToWaveStream(Stream output)
        {
        }

        public void SetOutputToWaveFile(string path)
        {
        }

        public void SetOutputToNull()
        {
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>合成器工厂：记录每次新建的实例（验证「每次调用新建并 Dispose」）。</summary>
    internal sealed class SynthesizerFactory
    {
        private readonly List<FakeSapiSynthesizer> _created = [];
        private readonly ISapiSynthesizer? _single;

        public SynthesizerFactory(ISapiSynthesizer? single = null) => _single = single;

        public Exception? ThrowOnSpeak { get; init; }

        public IReadOnlyList<FakeSapiSynthesizer> All
        {
            get
            {
                lock (_created)
                {
                    return _created.ToArray();
                }
            }
        }

        public int CreatedCount
        {
            get
            {
                lock (_created)
                {
                    return _created.Count;
                }
            }
        }

        public ISapiSynthesizer Create()
        {
            if (_single is not null)
            {
                return _single;
            }

            var synthesizer = new FakeSapiSynthesizer { ThrowOnSpeak = ThrowOnSpeak };
            lock (_created)
            {
                _created.Add(synthesizer);
            }

            return synthesizer;
        }
    }
}
