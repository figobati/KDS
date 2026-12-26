namespace Kds.Core.Ports.Voice;

/// <summary>
/// TTS 提供者端口（设计 <c>docs/Design/voice-call.md</c> §3.1）。<see cref="Name"/> 必须与 <c>StoreConfig.TtsProvider</c> 的值逐字相等
/// （<c>Console</c> / <c>LocalSapi</c>；预留 <c>Http</c> / <c>CustomWebhook</c>）。
/// </summary>
/// <remarks>
/// <para>约定 T1–T5（写死进单测，见 <c>tests/Kds.Infrastructure.Tests/Voice/TtsContractTests.cs</c>）：</para>
/// <list type="bullet">
/// <item><description><b>T1</b> <see cref="SpeakAsync"/> 返回 <see langword="false"/> 或抛任何异常 → 都视为 <c>Failed</c>；
/// <c>ErrorMessage</c> = 异常 <c>Message</c> 首行（截断 200 字）或 <c>"ProviderReturnedFalse"</c>。</description></item>
/// <item><description><b>T2</b> 实现<b>不得</b>修改 <see cref="TtsRequest"/>、不得再读 DB/配置（配置由调用方在构造 <see cref="TtsRequest"/> 时填好）。</description></item>
/// <item><description><b>T3</b> 实现必须响应 <c>ct</c>：取消后尽快返回（<c>LocalSapi</c> 调 <c>SpeakAsyncCancelAll()</c>），返回 <see langword="false"/> 或抛 <see cref="OperationCanceledException"/>。</description></item>
/// <item><description><b>T4</b> 超时由调用方（<c>VoiceDispatchService</c>）用 <c>CancellationTokenSource(SpeakTimeoutSeconds)</c> 控制，实现<b>不自带超时</b>。</description></item>
/// <item><description><b>T5</b> <c>ConsoleTtsProvider.SpeakAsync</c> 只写一次 <c>ILogger.LogInformation("[TTS/Console] …")</c> 并返回 <see langword="true"/>；
/// 正常叫号链路不会调到它（<c>Console</c> 在派发前已被判成 <c>Skipped/NoTts</c>）。</description></item>
/// </list>
/// </remarks>
public interface ITtsProvider
{
    /// <summary>线上名：<c>Console</c> / <c>LocalSapi</c>（预留：<c>Http</c> / <c>CustomWebhook</c>）。</summary>
    string Name { get; }

    /// <summary>播报一次。<see langword="true"/> = 已出声；<see langword="false"/> 或抛异常 = 未出声（调用方记 <c>Failed</c>）。实现必须尊重 <paramref name="ct"/>。</summary>
    /// <param name="req">播报请求。</param>
    /// <param name="ct">取消令牌（调用方超时 / 宿主停机）。</param>
    /// <returns>是否已出声。</returns>
    Task<bool> SpeakAsync(TtsRequest req, CancellationToken ct);
}
