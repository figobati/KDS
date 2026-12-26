namespace Kds.Infrastructure.Voice;

using Kds.Core.Ports.Voice;
using Microsoft.Extensions.Logging;

/// <summary>
/// 控制台 TTS 提供者（<c>Name="Console"</c>，门店默认，设计 <c>docs/Design/voice-call.md</c> §3.2）：
/// <b>只写日志不出声</b>，保证「默认装完能跑通、不报错」。
/// </summary>
/// <remarks>
/// T5：<see cref="SpeakAsync"/> 只写一次 <c>LogInformation("[TTS/Console] …")</c>（含 <c>lang/volume/rate/text/callLogUid</c>）并返回 <see langword="true"/>；
/// 正常叫号链路不会调到它（<c>Console</c> 在派发前已被判成 <c>Skipped/NoTts</c>，见设计 §5.3），仅管理端试播（<c>Preview(Speak=true)</c>）会直接调用。
/// T3：<paramref name="ct"/> 已取消 → 直接返回 <see langword="false"/>（不出声、不记日志）。
/// </remarks>
public sealed class ConsoleTtsProvider : ITtsProvider
{
    /// <summary>线上名（与 <c>StoreConfig.TtsProvider</c> 缺省值逐字相等）。</summary>
    public const string ProviderName = "Console";

    private readonly ILogger<ConsoleTtsProvider> _logger;

    /// <summary>构造控制台提供者。</summary>
    /// <param name="logger">日志（T5 的唯一输出面）。</param>
    public ConsoleTtsProvider(ILogger<ConsoleTtsProvider> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public string Name => ProviderName;

    /// <inheritdoc />
    public Task<bool> SpeakAsync(TtsRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);

        if (ct.IsCancellationRequested)
        {
            return Task.FromResult(false);
        }

        _logger.LogInformation(
            "[TTS/Console] lang={Lang} volume={Volume} rate={Rate} text={Text} callLogUid={CallLogUid}",
            req.Lang,
            req.Volume,
            req.Rate,
            req.Text,
            req.CallLogUid);
        return Task.FromResult(true);
    }
}
