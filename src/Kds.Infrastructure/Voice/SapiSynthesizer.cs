namespace Kds.Infrastructure.Voice;

using System.Runtime.Versioning;
using System.Speech.Synthesis;

/// <summary>
/// SAPI5 合成器的最小抽象（设计 <c>docs/Design/voice-call.md</c> §3.2；voice-screen-playback §4.2 扩展 wave 输出）：
/// <see cref="LocalSapiTtsProvider"/> 只依赖本接口，
/// 单测用内存假实现验证七条口径（夹紧 / 选声 / 纯文本 / ct 取消 / 每次新建并 Dispose）与合成口径（S1–S4 + WAV 头解析），不真的出声。
/// </summary>
internal interface ISapiSynthesizer : IDisposable
{
    /// <summary>SAPI 语速（-10~10）。</summary>
    int Rate { get; set; }

    /// <summary>SAPI 音量（0~100）。</summary>
    int Volume { get; set; }

    /// <summary>选声（按 SAPI 语音名）。</summary>
    /// <param name="name">语音名。</param>
    void SelectVoice(string name);

    /// <summary>同步播报纯文本（返回即念完）。</summary>
    /// <param name="text">纯文本（不拼 SSML）。</param>
    void Speak(string text);

    /// <summary>取消当前异步/同步播报（<c>SpeakAsyncCancelAll</c>）。</summary>
    void SpeakAsyncCancelAll();

    /// <summary>输出目标切到 WAV 流（<c>SpeechSynthesizer.SetOutputToWaveStream</c>；设计 §4.2 实现口径 2）。</summary>
    /// <param name="output">目标流（合成完成时写入完整 RIFF/WAVE）。</param>
    void SetOutputToWaveStream(Stream output);

    /// <summary>输出目标切到 WAV 文件（<c>SpeechSynthesizer.SetOutputToWaveFile</c>；流输出校验失败时的退路）。</summary>
    /// <param name="path">目标文件路径。</param>
    void SetOutputToWaveFile(string path);

    /// <summary>输出目标切回空设备（<c>SpeechSynthesizer.SetOutputToNull</c>；合成结束收尾）。</summary>
    void SetOutputToNull();
}

/// <summary>真实 SAPI5 合成器（<c>System.Speech</c> 10.0.x）：每次播报新建、用完 <see cref="Dispose"/>（§3.2 ⑥）。</summary>
[SupportedOSPlatform("windows")]
internal sealed class SystemSpeechSynthesizer : ISapiSynthesizer
{
    private readonly SpeechSynthesizer _inner = new();

    /// <inheritdoc />
    public int Rate
    {
        get => _inner.Rate;
        set => _inner.Rate = value;
    }

    /// <inheritdoc />
    public int Volume
    {
        get => _inner.Volume;
        set => _inner.Volume = value;
    }

    /// <inheritdoc />
    public void SelectVoice(string name) => _inner.SelectVoice(name);

    /// <inheritdoc />
    public void Speak(string text) => _inner.Speak(text);

    /// <inheritdoc />
    public void SpeakAsyncCancelAll() => _inner.SpeakAsyncCancelAll();

    /// <inheritdoc />
    public void SetOutputToWaveStream(Stream output) => _inner.SetOutputToWaveStream(output);

    /// <inheritdoc />
    public void SetOutputToWaveFile(string path) => _inner.SetOutputToWaveFile(path);

    /// <inheritdoc />
    public void SetOutputToNull() => _inner.SetOutputToNull();

    /// <inheritdoc />
    public void Dispose() => _inner.Dispose();
}
