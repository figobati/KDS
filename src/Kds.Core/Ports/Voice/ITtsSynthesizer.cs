namespace Kds.Core.Ports.Voice;

/// <summary>
/// 合成出的音频（设计 <c>docs/Design/voice-screen-playback.md</c> §4.2：Screen 模式 = Master 合成 → 屏端本地播放）。
/// </summary>
/// <param name="ContentType">MIME：<c>LocalSapi</c> 恒 <c>audio/wav</c>；将来 <c>HttpTts</c> 可为 <c>audio/mpeg</c>。</param>
/// <param name="Bytes">音频字节（WAV 时为完整 RIFF/WAVE）。</param>
/// <param name="DurationMs">时长（毫秒；0 = 未知，回执超时走保底值）。</param>
/// <param name="ProviderName">实际提供者名（线上名，如 <c>LocalSapi</c>）。</param>
public sealed record TtsAudio(string ContentType, byte[] Bytes, int DurationMs, string ProviderName);

/// <summary>
/// 把文本合成为音频字节（不改现有 <see cref="ITtsProvider"/> 的「本机出声」语义；设计 <c>docs/Design/voice-screen-playback.md</c> §4.2）。
/// </summary>
/// <remarks>
/// <para>约定 S1–S5（写死进单测，见 <c>tests/Kds.Infrastructure.Tests/Voice/LocalSapiSynthesizerTests.cs</c>）：</para>
/// <list type="bullet">
/// <item><description><b>S1</b> <see cref="SynthesizeAsync"/> 抛任何异常 → 由调用方记 <c>Failed</c>（本端口只负责抛出）；
/// <paramref name="ct"/> 触发取消 → <see cref="OperationCanceledException"/>（与 <see cref="ITtsProvider.SpeakAsync"/> T1/T3 同口径）。</description></item>
/// <item><description><b>S2</b> 实现<b>不得</b>读 DB/配置；不得改 <see cref="TtsRequest"/>（同 T2）。</description></item>
/// <item><description><b>S3</b> <see cref="TtsRequest.Volume"/> <b>不参与合成</b>（SAPI5 <c>Volume</c> 只作用输出设备，对 wave 流无效）；
/// 音量由屏端播放器施加。<see cref="TtsRequest.Rate"/> 生效（SAPI <c>Rate = clamp(Rate,-10,10)</c>）。</description></item>
/// <item><description><b>S4</b> 选声规则 = 既有 <c>LocalSapiTtsProvider.SelectVoice</c>（精确 → 前缀 → 抛
/// <see cref="InvalidOperationException"/> <c>TtsVoiceUnavailable:{lang}</c>）；每次调用新建并 <c>Dispose</c> 合成器；
/// <c>Speak</c> 同步调用包在 <c>Task.Run</c> 里。</description></item>
/// <item><description><b>S5</b> <c>LocalSapiTtsProvider</c> 同时实现 <see cref="ITtsProvider"/> 与 <see cref="ITtsSynthesizer"/>；
/// <c>ConsoleTtsProvider</c> 不实现本接口；将来 <c>HttpTtsProvider</c> 只实现本接口。</description></item>
/// </list>
/// </remarks>
public interface ITtsSynthesizer
{
    /// <summary>线上名（与 <see cref="ITtsProvider.Name"/> 逐字相等，如 <c>LocalSapi</c>）。</summary>
    string Name { get; }

    /// <summary>合成一次。失败抛异常（调用方记 <c>Failed</c>，口径同 S1）；实现必须尊重 <paramref name="ct"/>。</summary>
    /// <param name="req">播报请求（与 <see cref="ITtsProvider.SpeakAsync"/> 同一个记录类型，只读）。</param>
    /// <param name="ct">取消令牌（调用方超时 / 宿主停机）。</param>
    /// <returns>合成出的音频（字节 + MIME + 时长 + 提供者名）。</returns>
    Task<TtsAudio> SynthesizeAsync(TtsRequest req, CancellationToken ct);
}
