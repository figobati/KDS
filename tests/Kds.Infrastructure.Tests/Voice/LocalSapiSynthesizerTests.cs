namespace Kds.Infrastructure.Tests.Voice;

using System.Text.RegularExpressions;
using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Voice;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// <see cref="LocalSapiTtsProvider.SynthesizeAsync"/>（设计 <c>docs/Design/voice-screen-playback.md</c> §4.2 实现口径 1–4 + S1–S5）：
/// 用内存假合成器喂固定 WAV 字节，验证 ContentType / ProviderName / DurationMs（chunk 遍历，含 fmt=18 样本）/
/// 流→文件退路（读回 + finally 删文件）/ S1 异常透传 / S3 Volume 不参与合成 / S4 选声与每次新建 Dispose / ct 取消。
/// </summary>
public sealed class LocalSapiSynthesizerTests
{
    private static readonly VoiceInstalledVoice[] TwoVoices =
    [
        new("Microsoft Huihui Desktop", "zh-CN", true),
        new("Microsoft Zira Desktop", "en-US", true),
    ];

    [Fact]
    public void S5_LocalSapi_ImplementsBothPorts_ConsoleDoesNotImplementSynthesizer()
    {
        Assert.True(typeof(ITtsSynthesizer).IsAssignableFrom(typeof(LocalSapiTtsProvider)));
        Assert.True(typeof(ITtsProvider).IsAssignableFrom(typeof(LocalSapiTtsProvider)));
        Assert.False(typeof(ITtsSynthesizer).IsAssignableFrom(typeof(ConsoleTtsProvider)));

        var provider = Create(new FakeWaveSapiSynthesizer());
        Assert.Equal("LocalSapi", ((ITtsSynthesizer)provider).Name);
        Assert.Equal("LocalSapi", ((ITtsProvider)provider).Name);
    }

    [Fact]
    public async Task Synthesize_ReturnsWavBytes_WithContentTypeAudioWav_AndProviderNameLocalSapi()
    {
        var sample = WavTestSamples.MeasuredSapiWave();
        var synthesizer = new FakeWaveSapiSynthesizer { StreamPayload = sample };

        var audio = await Create(synthesizer).SynthesizeAsync(new TtsRequest("A05桌，菜品已好", "zh-CN"), CancellationToken.None);

        Assert.Equal("audio/wav", audio.ContentType);
        Assert.Equal("LocalSapi", audio.ProviderName);
        Assert.Equal(sample, audio.Bytes);
        Assert.Equal(WavTestSamples.MeasuredExpectedDurationMs, audio.DurationMs);
        Assert.Equal("A05桌，菜品已好", synthesizer.SpokenText);
        Assert.Equal(["waveStream", "null"], synthesizer.OutputCalls);
    }

    [Fact]
    public async Task Synthesize_FmtChunkSize18_ComputesDurationByWalkingChunks_NotFixedOffset44()
    {
        // 实测样本：fmt size=18 → data 在偏移 46；写死偏移 44 会读出错误的 data size/时长
        var sample = WavTestSamples.MeasuredSapiWave();
        Assert.Equal(46, sample.Length - WavTestSamples.MeasuredDataSize);

        var audio = await Create(new FakeWaveSapiSynthesizer { StreamPayload = sample })
            .SynthesizeAsync(new TtsRequest("A05桌，菜品已好", "zh-CN"), CancellationToken.None);

        Assert.Equal(3184, audio.DurationMs);
    }

    [Fact]
    public async Task Synthesize_UnparsableDuration_ButRiffHeaderValid_ReturnsDurationZero_WithoutFallback()
    {
        // RIFF/WAVE 头合法（不再退文件），但 chunk 畸形（缺 fmt）→ DurationMs=0
        var noFmt = WavTestSamples.BuildWave(includeFmtChunk: false);
        var synthesizer = new FakeWaveSapiSynthesizer { StreamPayload = noFmt };

        var audio = await Create(synthesizer).SynthesizeAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None);

        Assert.Equal(noFmt, audio.Bytes);
        Assert.Equal(0, audio.DurationMs);
        Assert.Equal("audio/wav", audio.ContentType);
        Assert.Equal(["waveStream", "null"], synthesizer.OutputCalls);
    }

    [Fact]
    public async Task S3_Volume_IsNeverSet_AndDoesNotChangeProducedBytes()
    {
        var sample = WavTestSamples.MeasuredSapiWave();
        var low = new FakeWaveSapiSynthesizer { StreamPayload = sample };
        var high = new FakeWaveSapiSynthesizer { StreamPayload = sample };

        var lowAudio = await Create(low).SynthesizeAsync(new TtsRequest("A05桌", "zh-CN", Volume: 0), CancellationToken.None);
        var highAudio = await Create(high).SynthesizeAsync(new TtsRequest("A05桌", "zh-CN", Volume: 100), CancellationToken.None);

        // S3：SAPI5 的 Volume 只作用输出设备，对 wave 流无效 → 合成时不得设置 Volume
        Assert.Null(low.VolumeSet);
        Assert.Null(high.VolumeSet);
        Assert.Equal(lowAudio.Bytes, highAudio.Bytes);
        Assert.Equal(lowAudio.DurationMs, highAudio.DurationMs);
    }

    [Theory]
    [InlineData(99, 10)]
    [InlineData(-99, -10)]
    [InlineData(3, 3)]
    [InlineData(0, 0)]
    [InlineData(-10, -10)]
    [InlineData(10, 10)]
    public async Task S3_Rate_IsClampedToMinus10Through10_AndApplied(int rawRate, int expectedRate)
    {
        var synthesizer = new FakeWaveSapiSynthesizer();

        await Create(synthesizer).SynthesizeAsync(
            new TtsRequest("A05桌", "zh-CN", Rate: rawRate),
            CancellationToken.None);

        Assert.Equal(expectedRate, synthesizer.RateSet);
        Assert.Null(synthesizer.VolumeSet);
    }

    [Fact]
    public async Task S1_SpeakThrows_ExceptionSurfaces_AndSynthesizerDisposed_NoFileFallback()
    {
        var factory = new WaveFactory { ThrowOnSpeak = new InvalidOperationException("AudioDeviceUnavailable") };
        var provider = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>(), factory.Create, () => TwoVoices);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SynthesizeAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None));

        Assert.Equal("AudioDeviceUnavailable", ex.Message);
        var created = Assert.Single(factory.All);
        Assert.True(created.Disposed);
        Assert.DoesNotContain(created.OutputCalls, call => call.StartsWith("waveFile", StringComparison.Ordinal));
    }

    [Fact]
    public async Task S1_StreamOutputNotRiff_InvalidHeader_FallsBackToTempWaveFile_ReadsBack_AndDeletesFileInFinally()
    {
        var fileSample = WavTestSamples.BuildWave(byteRate: 44100, dataSize: 88200, fmtChunkSize: 18);
        var synthesizer = new FakeWaveSapiSynthesizer
        {
            StreamPayload = [0x00, 0x01, 0x02, 0x03], // 不是 RIFF/WAVE → 必须退文件
            FilePayload = fileSample,
        };

        var audio = await Create(synthesizer).SynthesizeAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None);

        Assert.Equal(fileSample, audio.Bytes);
        Assert.Equal(2000, audio.DurationMs);
        Assert.Equal("audio/wav", audio.ContentType);
        Assert.Equal(["waveStream", "null", "waveFile", "null"], synthesizer.OutputCalls);
        Assert.Equal(2, synthesizer.SpeakCalls);

        var path = Assert.IsType<string>(synthesizer.WrittenFilePath);
        Assert.Matches(new Regex(@"^kds-voice-[0-9a-fA-F\-]{36}\.wav$"), Path.GetFileName(path));
        Assert.Equal(Path.GetTempPath(), Path.GetDirectoryName(path) + Path.DirectorySeparatorChar);
        // finally 已删临时文件
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task S1_EmptyStreamOutput_FallsBackToWaveFile_Too()
    {
        var fileSample = WavTestSamples.MeasuredSapiWave();
        var synthesizer = new FakeWaveSapiSynthesizer { StreamPayload = [], FilePayload = fileSample };

        var audio = await Create(synthesizer).SynthesizeAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None);

        Assert.Equal(fileSample, audio.Bytes);
        Assert.Equal(3184, audio.DurationMs);
        Assert.False(File.Exists(synthesizer.WrittenFilePath!));
    }

    [Fact]
    public async Task S1_WaveFileFallback_WhenFileNeverCreated_ThrowsAndStillCleansUp()
    {
        // 退路文件输出也没写出文件（造不出音频）→ 异常透传（调用方记 Failed）
        var synthesizer = new FakeWaveSapiSynthesizer { StreamPayload = [], SkipFileWrite = true };

        await Assert.ThrowsAnyAsync<IOException>(
            () => Create(synthesizer).SynthesizeAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None));

        Assert.True(synthesizer.Disposed);
    }

    [Fact]
    public async Task S4_SelectVoice_ExactThenPrefix_ThenThrowsTtsVoiceUnavailable_WithoutCreatingSynthesizer()
    {
        // 精确
        var exact = new FakeWaveSapiSynthesizer();
        await Create(exact, [new("Hanhan-TW", "zh-TW", true), new("Huihui", "zh-CN", true)])
            .SynthesizeAsync(new TtsRequest("A05桌", "zh-TW"), CancellationToken.None);
        Assert.Equal("Hanhan-TW", exact.SelectedVoice);

        // 前缀（zh-TW → zh-CN 音色；en-GB → en-US 音色）
        var prefixTw = new FakeWaveSapiSynthesizer();
        await Create(prefixTw).SynthesizeAsync(new TtsRequest("A05桌", "zh-TW"), CancellationToken.None);
        Assert.Equal("Microsoft Huihui Desktop", prefixTw.SelectedVoice);

        var prefixGb = new FakeWaveSapiSynthesizer();
        await Create(prefixGb).SynthesizeAsync(new TtsRequest("A05桌", "en-GB"), CancellationToken.None);
        Assert.Equal("Microsoft Zira Desktop", prefixGb.SelectedVoice);

        // 无语音 → TtsVoiceUnavailable:{lang}，且不新建合成器
        var factory = new WaveFactory();
        var provider = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>(), factory.Create, () => TwoVoices);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.SynthesizeAsync(new TtsRequest("こんにちは", "ja-JP"), CancellationToken.None));
        Assert.Equal("TtsVoiceUnavailable:ja-JP", ex.Message);
        Assert.Equal(0, factory.CreatedCount);

        // 语音被禁用也不可用
        var disabled = Create(new FakeWaveSapiSynthesizer(), [new("Huihui", "zh-CN", false)]);
        var exDisabled = await Assert.ThrowsAsync<InvalidOperationException>(
            () => disabled.SynthesizeAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None));
        Assert.Equal("TtsVoiceUnavailable:zh-CN", exDisabled.Message);
    }

    [Fact]
    public async Task S4_EachCall_CreatesNewSynthesizer_AndDisposesIt()
    {
        var factory = new WaveFactory();
        var provider = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>(), factory.Create, () => TwoVoices);

        await provider.SynthesizeAsync(new TtsRequest("第一句", "zh-CN"), CancellationToken.None);
        await provider.SynthesizeAsync(new TtsRequest("第二句", "zh-CN"), CancellationToken.None);

        Assert.Equal(2, factory.CreatedCount);
        Assert.NotSame(factory.All[0], factory.All[1]);
        Assert.All(factory.All, synthesizer => Assert.True(synthesizer.Disposed));
        Assert.Equal("第一句", factory.All[0].SpokenText);
        Assert.Equal("第二句", factory.All[1].SpokenText);
    }

    [Fact]
    public async Task S1_PreCancelledToken_ThrowsOperationCanceledException_BeforeCreatingSynthesizer()
    {
        var factory = new WaveFactory();
        var provider = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>(), factory.Create, () => TwoVoices);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => provider.SynthesizeAsync(new TtsRequest("A05桌", "zh-CN"), cts.Token));

        Assert.Equal(0, factory.CreatedCount);
    }

    [Fact]
    public async Task S1_CancelledDuringSpeak_CallsSpeakAsyncCancelAll_AndThrowsOperationCanceledException()
    {
        var synthesizer = new FakeWaveSapiSynthesizer { BlockSpeakUntilCancelled = true };
        var provider = Create(synthesizer);
        using var cts = new CancellationTokenSource();

        var task = provider.SynthesizeAsync(new TtsRequest("A05桌，菜品已好", "zh-CN"), cts.Token);
        Assert.True(synthesizer.SpeakStarted.Wait(TimeSpan.FromSeconds(5)), "Speak 未开始");

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(1, synthesizer.CancelCalls);
        Assert.True(synthesizer.Disposed);
        Assert.Null(synthesizer.WrittenFilePath);
    }

    [Fact]
    public async Task Synthesize_NullRequest_ThrowsArgumentNullException()
    {
        var provider = Create(new FakeWaveSapiSynthesizer());

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => provider.SynthesizeAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task NonWindows_Synthesize_ThrowsPlatformNotSupported()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // 设计 §4.2：非 Windows 行为由单测保护，本机是 Windows
        }

        var provider = Create(new FakeWaveSapiSynthesizer());

        var ex = await Assert.ThrowsAsync<PlatformNotSupportedException>(
            () => provider.SynthesizeAsync(new TtsRequest("A05桌", "zh-CN"), CancellationToken.None));

        Assert.Equal("PlatformNotSupported", ex.Message);
    }

    [Fact]
    public async Task S2_Synthesize_DoesNotReadConfiguration_NoLoggerSideEffects_AndDoesNotMutateRequest()
    {
        // 回调输出（WaveFile/Stream）+ 无 OutputDevice 日志；S2：不读 DB/配置（构造签名已由 TtsContractTests 反射检查）
        var logger = new ListLogger<LocalSapiTtsProvider>();
        var loggerFactory = new WaveFactory();
        var provider = new LocalSapiTtsProvider(logger, loggerFactory.Create, () => TwoVoices);
        var request = new TtsRequest("A05桌，菜品已好", "zh-CN", Volume: 80, Rate: 3, OutputDevice: "KitchenSpeaker", CallLogUid: Guid.NewGuid());
        var snapshot = request with { };

        await provider.SynthesizeAsync(request, CancellationToken.None);

        Assert.Equal(snapshot, request);
        Assert.Empty(logger.Entries);
        foreach (var constructor in typeof(LocalSapiTtsProvider).GetConstructors())
        {
            var parameterTypes = constructor.GetParameters().Select(parameter => parameter.ParameterType).ToArray();
            Assert.DoesNotContain(typeof(Kds.Infrastructure.Persistence.KdsDbContext), parameterTypes);
            Assert.DoesNotContain(typeof(Microsoft.Extensions.Configuration.IConfiguration), parameterTypes);
        }
    }

    [Fact]
    public async Task RealMachine_ZhCn_ProducesValidRiffWave_WithPositiveDuration()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var real = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>());
        var voices = real.GetInstalledVoices();
        if (LocalSapiTtsProvider.SelectVoice(voices, "zh-CN") is null)
        {
            return; // 本机未装中文语音包 → 跳过真机冒烟（假合成器用例已覆盖口径）
        }

        var audio = await real.SynthesizeAsync(new TtsRequest("A05桌，菜品已好", "zh-CN"), CancellationToken.None);

        Assert.Equal("audio/wav", audio.ContentType);
        Assert.Equal("LocalSapi", audio.ProviderName);
        Assert.True(audio.Bytes.Length > 44, $"WAV 过短：{audio.Bytes.Length}");
        Assert.True(WavDuration.HasRiffWaveHeader(audio.Bytes));
        Assert.Equal("fmt ", System.Text.Encoding.ASCII.GetString(audio.Bytes, 12, 4));
        Assert.True(audio.DurationMs > 0, "真机合成时长应 > 0");
        Assert.Equal(WavDuration.ReadDurationMs(audio.Bytes), audio.DurationMs);
    }

    [Fact]
    public async Task RealMachine_EnUs_FollowsExistingVoiceSelectionRule()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var real = new LocalSapiTtsProvider(new ListLogger<LocalSapiTtsProvider>());
        var voices = real.GetInstalledVoices();
        var hasEnglishVoice = LocalSapiTtsProvider.SelectVoice(voices, "en-US") is not null;

        if (hasEnglishVoice)
        {
            var audio = await real.SynthesizeAsync(new TtsRequest("Table A05, order ready", "en-US"), CancellationToken.None);
            Assert.True(WavDuration.HasRiffWaveHeader(audio.Bytes));
            Assert.True(audio.DurationMs > 0);
        }
        else
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                () => real.SynthesizeAsync(new TtsRequest("Table A05, order ready", "en-US"), CancellationToken.None));
            Assert.Equal("TtsVoiceUnavailable:en-US", ex.Message);
        }
    }

    private static LocalSapiTtsProvider Create(ISapiSynthesizer synthesizer, IReadOnlyList<VoiceInstalledVoice>? voices = null)
        => new(new ListLogger<LocalSapiTtsProvider>(), () => synthesizer, () => voices ?? TwoVoices);

    /// <summary>假 SAPI 合成器（含 WAV 流/文件输出）：记录 Rate/Volume/选声/输出调用/播报次数/释放状态。</summary>
    internal sealed class FakeWaveSapiSynthesizer : ISapiSynthesizer
    {
        private readonly ManualResetEventSlim _cancelled = new(false);
        private readonly List<string> _outputCalls = [];
        private readonly object _gate = new();
        private Stream? _waveStream;
        private string? _waveFile;

        public ManualResetEventSlim SpeakStarted { get; } = new(false);

        public byte[] StreamPayload { get; init; } = WavTestSamples.MeasuredSapiWave();

        public byte[] FilePayload { get; init; } = WavTestSamples.MeasuredSapiWave();

        public bool SkipFileWrite { get; init; }

        public Exception? ThrowOnSpeak { get; init; }

        public bool BlockSpeakUntilCancelled { get; init; }

        public int? RateSet { get; private set; }

        public int? VolumeSet { get; private set; }

        public string? SelectedVoice { get; private set; }

        public string? SpokenText { get; private set; }

        public int SpeakCalls { get; private set; }

        public int CancelCalls { get; private set; }

        public bool Disposed { get; private set; }

        public string? WrittenFilePath { get; private set; }

        public IReadOnlyList<string> OutputCalls
        {
            get
            {
                lock (_gate)
                {
                    return _outputCalls.ToArray();
                }
            }
        }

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

        public void SetOutputToWaveStream(Stream output)
        {
            lock (_gate)
            {
                _outputCalls.Add("waveStream");
            }

            _waveStream = output;
            _waveFile = null;
        }

        public void SetOutputToWaveFile(string path)
        {
            lock (_gate)
            {
                _outputCalls.Add("waveFile");
            }

            _waveFile = path;
            _waveStream = null;
        }

        public void SetOutputToNull()
        {
            lock (_gate)
            {
                _outputCalls.Add("null");
            }
        }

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

            if (_waveStream is not null)
            {
                _waveStream.Write(StreamPayload);
                _waveStream.Flush();
            }
            else if (_waveFile is not null && !SkipFileWrite)
            {
                File.WriteAllBytes(_waveFile, FilePayload);
                WrittenFilePath = _waveFile;
            }
        }

        public void SpeakAsyncCancelAll()
        {
            CancelCalls++;
            _cancelled.Set();
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>合成器工厂：记录每次新建的实例（验证 S4「每次调用新建并 Dispose」）。</summary>
    internal sealed class WaveFactory
    {
        private readonly List<FakeWaveSapiSynthesizer> _created = [];

        public Exception? ThrowOnSpeak { get; init; }

        public IReadOnlyList<FakeWaveSapiSynthesizer> All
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
            var synthesizer = new FakeWaveSapiSynthesizer { ThrowOnSpeak = ThrowOnSpeak };
            lock (_created)
            {
                _created.Add(synthesizer);
            }

            return synthesizer;
        }
    }
}
