namespace Kds.Infrastructure.Voice;

using System.Runtime.ExceptionServices;
using System.Speech.Synthesis;
using Kds.Core.Ports.Voice;
using Microsoft.Extensions.Logging;

/// <summary>
/// 本机 SAPI5 TTS 提供者（<c>Name="LocalSapi"</c>，<c>System.Speech</c> 10.0.x，离线出声；设计 <c>docs/Design/voice-call.md</c> §3.2/§3.3）。
/// </summary>
/// <remarks>
/// §3.2 七条口径（均写死进单测）：
/// <list type="number">
/// <item><description>① <c>Rate = clamp(req.Rate, -10, 10)</c>；</description></item>
/// <item><description>② <c>Volume = clamp(req.Volume, 0, 100)</c>；</description></item>
/// <item><description>③ 选声：<c>GetInstalledVoices()</c> 取 <c>Enabled</c> 语音，先 <c>Culture.Name == req.Lang</c> 精确匹配，再按语言前缀（<c>zh-*</c> / <c>en-*</c>）匹配，
/// 都没有 → 抛 <see cref="InvalidOperationException"/>（<c>TtsVoiceUnavailable:{lang}</c>），不静默换音色去念外语；</description></item>
/// <item><description>④ <c>Speak(req.Text)</c> <b>纯文本</b>（不拼 SSML，防注入/转义坑），同步调用包在 <c>Task.Run</c> 里；</description></item>
/// <item><description>⑤ <c>ct</c> 注册 → <c>SpeakAsyncCancelAll()</c>；取消后抛 <see cref="OperationCanceledException"/>（T3）；</description></item>
/// <item><description>⑥ 每次调用<b>新建并 <c>Dispose</c></b> 合成器（SAPI 状态无残留）；</description></item>
/// <item><description>⑦ <c>OutputDevice</c> 忽略并记一次 <c>Information</c>（D3：SAPI5 无按设备播放的公开 API，恒用 Windows 默认播放设备）；</description></item>
/// </list>
/// 非 Windows：<c>OperatingSystem.IsWindows() == false</c> → 抛 <see cref="PlatformNotSupportedException"/>（<c>ErrorMessage=PlatformNotSupported</c>）。
/// 不自带超时（T4：超时由 <c>VoiceDispatchService</c> 的 <c>CancellationTokenSource</c> 控制）。
/// </remarks>
public sealed class LocalSapiTtsProvider : ITtsProvider, ITtsSynthesizer
{
    /// <summary>线上名（与 <c>StoreConfig.TtsProvider</c> 的值逐字相等）。</summary>
    public const string ProviderName = "LocalSapi";

    /// <summary>合成音频 MIME（设计 voice-screen-playback §4.2 实现口径 4：LocalSapi 恒 <c>audio/wav</c>）。</summary>
    public const string AudioContentType = "audio/wav";

    private readonly ILogger<LocalSapiTtsProvider> _logger;
    private readonly Func<ISapiSynthesizer> _createSynthesizer;
    private readonly Func<IReadOnlyList<VoiceInstalledVoice>> _installedVoices;

    /// <summary>构造本机 SAPI 提供者（DI 用；非 Windows 构造也不抛，<see cref="SpeakAsync"/> 才判平台）。</summary>
    /// <param name="logger">日志（OutputDevice 忽略记 Information）。</param>
    public LocalSapiTtsProvider(ILogger<LocalSapiTtsProvider> logger)
        : this(logger, CreateSystemSpeechSynthesizer, ReadSystemInstalledVoices)
    {
    }

    /// <summary>单测用：注入假合成器与假已装语音清单。</summary>
    /// <param name="logger">日志。</param>
    /// <param name="createSynthesizer">合成器工厂（每次播报调一次）。</param>
    /// <param name="installedVoices">已装语音来源。</param>
    internal LocalSapiTtsProvider(
        ILogger<LocalSapiTtsProvider> logger,
        Func<ISapiSynthesizer> createSynthesizer,
        Func<IReadOnlyList<VoiceInstalledVoice>> installedVoices)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _createSynthesizer = createSynthesizer ?? throw new ArgumentNullException(nameof(createSynthesizer));
        _installedVoices = installedVoices ?? throw new ArgumentNullException(nameof(installedVoices));
    }

    /// <inheritdoc />
    public string Name => ProviderName;

    /// <summary>读已装 SAPI 语音（自检 <c>InstalledVoices[]</c>；非 Windows 或枚举失败 → 空表，不抛）。</summary>
    /// <returns>已装语音（含 <c>Enabled</c> 标记）。</returns>
    public IReadOnlyList<VoiceInstalledVoice> GetInstalledVoices()
    {
        try
        {
            return _installedVoices() ?? [];
        }
        catch (Exception)
        {
            // 自检/播报都不因枚举失败而崩：空表 → 自检给 TtsVoiceUnavailable:{lang}，播报给 TtsVoiceUnavailable:{lang}
            return [];
        }
    }

    /// <summary>语速夹紧（SAPI 原生区间 -10~10）。</summary>
    /// <param name="rate">原始语速。</param>
    /// <returns>夹紧后的语速。</returns>
    public static int ClampRate(int rate) => Math.Clamp(rate, -10, 10);

    /// <summary>音量夹紧（SAPI 原生区间 0~100）。</summary>
    /// <param name="volume">原始音量。</param>
    /// <returns>夹紧后的音量。</returns>
    public static int ClampVolume(int volume) => Math.Clamp(volume, 0, 100);

    /// <summary>
    /// 选声规则（§3.2 ③ / §3.3）：只看 <c>Enabled</c> 语音；先 <c>Culture == lang</c> 精确匹配，
    /// 再按语言前缀（<c>zh-*</c> / <c>en-*</c>）匹配；都没有 → <see langword="null"/>（调用方抛 <c>TtsVoiceUnavailable:{lang}</c>）。
    /// 同档多个命中取枚举顺序第一个。
    /// </summary>
    /// <param name="voices">已装语音清单。</param>
    /// <param name="lang">BCP-47 语言（如 <c>zh-CN</c>）。</param>
    /// <returns>选中的语音；无可用语音返回 <see langword="null"/>。</returns>
    public static VoiceInstalledVoice? SelectVoice(IEnumerable<VoiceInstalledVoice>? voices, string? lang)
    {
        if (voices is null || string.IsNullOrWhiteSpace(lang))
        {
            return null;
        }

        var enabled = new List<VoiceInstalledVoice>();
        foreach (var voice in voices)
        {
            if (voice is not null && voice.Enabled && !string.IsNullOrWhiteSpace(voice.Culture))
            {
                enabled.Add(voice);
            }
        }

        // ① 精确匹配 Culture.Name == lang
        foreach (var voice in enabled)
        {
            if (string.Equals(voice.Culture, lang, StringComparison.OrdinalIgnoreCase))
            {
                return voice;
            }
        }

        // ② 语言前缀匹配（zh-TW 无专音色时可用 zh-CN 音色；en-GB → en-US 同理）
        var prefix = PrimaryLanguage(lang);
        if (prefix.Length == 0)
        {
            return null;
        }

        foreach (var voice in enabled)
        {
            if (string.Equals(voice.Culture, prefix, StringComparison.OrdinalIgnoreCase)
                || voice.Culture.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase))
            {
                return voice;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<bool> SpeakAsync(TtsRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(VoiceErrorMessages.PlatformNotSupported);
        }

        ct.ThrowIfCancellationRequested();

        // ③ 选声：精确 → 前缀 → 抛 TtsVoiceUnavailable:{lang}（不静默换音色念外语）
        var voice = SelectVoice(GetInstalledVoices(), req.Lang)
            ?? throw new InvalidOperationException(VoiceErrorMessages.VoiceUnavailablePrefix + req.Lang);

        // ⑦ OutputDevice 忽略并记一次 Information（D3）
        if (!string.IsNullOrWhiteSpace(req.OutputDevice))
        {
            _logger.LogInformation(
                "[TTS/LocalSapi] OutputDeviceIgnored={OutputDevice} callLogUid={CallLogUid}（SAPI5 无按设备播放 API，恒用 Windows 默认播放设备）",
                req.OutputDevice,
                req.CallLogUid);
        }

        // ⑥ 每次调用新建并 Dispose 合成器
        using var synthesizer = _createSynthesizer();
        synthesizer.Rate = ClampRate(req.Rate);       // ①
        synthesizer.Volume = ClampVolume(req.Volume); // ②
        synthesizer.SelectVoice(voice.Name);          // ③

        // ⑤ ct 注册 → SpeakAsyncCancelAll（回调内吞掉已释放/非法状态，绝不从 Cancel() 抛出）
        using var registration = ct.Register(
            static state =>
            {
                try
                {
                    ((ISapiSynthesizer)state!).SpeakAsyncCancelAll();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            },
            synthesizer);

        // ④ 纯文本 Speak（不拼 SSML），同步调用包在 Task.Run；取消后抛 OperationCanceledException（T3）
        await Task.Run(
            () =>
            {
                ct.ThrowIfCancellationRequested();
                synthesizer.Speak(req.Text);
                ct.ThrowIfCancellationRequested();
            },
            CancellationToken.None).ConfigureAwait(false);

        return true;
    }

    /// <inheritdoc />
    /// <remarks>
    /// 设计 <c>docs/Design/voice-screen-playback.md</c> §4.2 实现口径 1–4 + S1–S4：
    /// 选声沿用 <see cref="SelectVoice"/>（精确 → 前缀 → <c>TtsVoiceUnavailable:{lang}</c>）→ <c>Rate = ClampRate(req.Rate)</c> →
    /// <b>不设 Volume</b>（S3：SAPI5 <c>Volume</c> 对 wave 流无效）→ <c>SetOutputToWaveStream</c> → <c>Speak</c> → <c>SetOutputToNull</c>；
    /// 校验 RIFF/WAVE 头失败 → 退 <c>SetOutputToWaveFile(%TEMP%\kds-voice-{guid}.wav)</c> 读回并在 <c>finally</c> 删文件。
    /// 异常原样抛出（S1：调用方记 <c>Failed</c>）；<paramref name="ct"/> 取消 → <see cref="OperationCanceledException"/>。
    /// </remarks>
    public async Task<TtsAudio> SynthesizeAsync(TtsRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);

        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(VoiceErrorMessages.PlatformNotSupported);
        }

        ct.ThrowIfCancellationRequested();

        // S4：选声规则与 SpeakAsync 完全一致（精确 → 前缀 → 抛 TtsVoiceUnavailable:{lang}）
        var voice = SelectVoice(GetInstalledVoices(), req.Lang)
            ?? throw new InvalidOperationException(VoiceErrorMessages.VoiceUnavailablePrefix + req.Lang);

        // S4：每次调用新建并 Dispose 合成器
        using var synthesizer = _createSynthesizer();
        synthesizer.Rate = ClampRate(req.Rate); // S3：Rate 生效（夹紧 -10~10）
        // S3：不设 Volume —— SAPI5 的 Volume 只作用输出设备，对 wave 流无效；音量由屏端播放器施加
        synthesizer.SelectVoice(voice.Name);

        // ct 注册 → SpeakAsyncCancelAll（回调内吞掉已释放/非法状态，绝不从 Cancel() 抛出）
        using var registration = ct.Register(
            static state =>
            {
                try
                {
                    ((ISapiSynthesizer)state!).SpeakAsyncCancelAll();
                }
                catch (ObjectDisposedException)
                {
                }
                catch (InvalidOperationException)
                {
                }
            },
            synthesizer);

        // S4：Speak 同步调用包在 Task.Run；内部 ct 检查 → OperationCanceledException
        var bytes = await Task.Run(
            () => SynthesizeWave(synthesizer, req.Text, ct),
            CancellationToken.None).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();

        // 实现口径 3：按 chunk 遍历解析时长（fmt 18 字节），解析失败 → 0
        var durationMs = WavDuration.ReadDurationMs(bytes);
        return new TtsAudio(AudioContentType, bytes, durationMs, ProviderName);
    }

    private static byte[] SynthesizeWave(ISapiSynthesizer synthesizer, string text, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using (var stream = new MemoryStream())
        {
            synthesizer.SetOutputToWaveStream(stream);
            SpeakPlainText(synthesizer, text);
            ct.ThrowIfCancellationRequested();

            var streamBytes = stream.ToArray();
            if (WavDuration.HasRiffWaveHeader(streamBytes))
            {
                return streamBytes;
            }

            // 校验失败 → 退文件输出（两者实测产出逐字节一致，此退路仅防未来 .NET/OS 行为变化）
        }

        ct.ThrowIfCancellationRequested();
        return SynthesizeWaveViaTempFile(synthesizer, text, ct);
    }

    private static byte[] SynthesizeWaveViaTempFile(ISapiSynthesizer synthesizer, string text, CancellationToken ct)
    {
        var path = Path.Combine(Path.GetTempPath(), $"kds-voice-{Guid.NewGuid()}.wav");
        try
        {
            synthesizer.SetOutputToWaveFile(path);
            SpeakPlainText(synthesizer, text);
            ct.ThrowIfCancellationRequested();
            return File.ReadAllBytes(path);
        }
        finally
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
                // 临时文件清理失败不影响结果
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void SpeakPlainText(ISapiSynthesizer synthesizer, string text)
    {
        Exception? speakError = null;
        try
        {
            synthesizer.Speak(text);
        }
        catch (Exception ex)
        {
            speakError = ex;
        }

        try
        {
            synthesizer.SetOutputToNull();
        }
        catch (Exception) when (speakError is not null)
        {
            // Speak 已失败：保留原始异常，不被收尾失败掩盖
        }

        if (speakError is not null)
        {
            ExceptionDispatchInfo.Capture(speakError).Throw();
        }
    }

    private static string PrimaryLanguage(string lang)
    {
        var trimmed = lang.Trim();
        var dash = trimmed.IndexOf('-');
        return dash < 0 ? trimmed : trimmed[..dash];
    }

    private static ISapiSynthesizer CreateSystemSpeechSynthesizer()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException(VoiceErrorMessages.PlatformNotSupported);
        }

        return new SystemSpeechSynthesizer();
    }

    private static IReadOnlyList<VoiceInstalledVoice> ReadSystemInstalledVoices()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        try
        {
            var list = new List<VoiceInstalledVoice>();
            using var synthesizer = new SpeechSynthesizer();
            foreach (var installed in synthesizer.GetInstalledVoices())
            {
                list.Add(new VoiceInstalledVoice(installed.VoiceInfo.Name, installed.VoiceInfo.Culture.Name, installed.Enabled));
            }

            return list;
        }
        catch (Exception)
        {
            // 枚举失败（无声卡 / SAPI 不可用）→ 空表：自检给 TtsVoiceUnavailable:{lang} 告警，播报同口径失败
            return [];
        }
    }
}
