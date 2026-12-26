namespace Kds.Infrastructure.Voice;

using System.Globalization;
using Microsoft.Extensions.Configuration;

/// <summary>
/// 语音主机级配置（<c>appsettings.json</c> 的 <c>Kds:Voice</c> 节，设计 <c>docs/Design/voice-call.md</c> §3.4；不加列）。
/// </summary>
/// <remarks>
/// 门店级 / 屏幕级配置（<c>StoreConfig.TtsProvider/TtsVolume/TtsRate/CallCooldownSeconds/CallQuietHours/CallAutoOnAllExpo</c>、
/// <c>TerminalConfig.EnableCall/EnableVoice/CurrentLang/CallRepeatCount</c>）均已存在，不在本类。
/// </remarks>
public sealed class VoiceOptions
{
    /// <summary>配置节路径。</summary>
    public const string SectionName = "Kds:Voice";

    /// <summary>单次播报超时缺省值（秒）。</summary>
    public const int DefaultSpeakTimeoutSeconds = 10;

    /// <summary>播报队列容量缺省值。</summary>
    public const int DefaultQueueCapacity = 64;

    /// <summary>单次播报超时（秒），缺省 10；消费者按至少 1 秒生效。</summary>
    public int SpeakTimeoutSeconds { get; set; } = DefaultSpeakTimeoutSeconds;

    /// <summary>播报队列容量，缺省 64；消费者按至少 1 生效。</summary>
    public int QueueCapacity { get; set; } = DefaultQueueCapacity;

    /// <summary>仅透传给将来的 <c>Http</c>/自定义回调（D3）；<c>LocalSapi</c> 忽略。</summary>
    public string? OutputDevice { get; set; }

    /// <summary>从宿主配置读 <c>Kds:Voice</c> 节；缺失/非法值保持缺省（不抛）。</summary>
    /// <param name="configuration">宿主配置（可为 <see langword="null"/> → 全部缺省）。</param>
    /// <returns>选项实例。</returns>
    public static VoiceOptions FromConfiguration(IConfiguration? configuration)
    {
        var options = new VoiceOptions();
        var section = configuration?.GetSection(SectionName);
        if (section is null)
        {
            return options;
        }

        if (int.TryParse(section[nameof(SpeakTimeoutSeconds)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var timeout))
        {
            options.SpeakTimeoutSeconds = timeout;
        }

        if (int.TryParse(section[nameof(QueueCapacity)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var capacity))
        {
            options.QueueCapacity = capacity;
        }

        var device = section[nameof(OutputDevice)];
        options.OutputDevice = string.IsNullOrWhiteSpace(device) ? null : device;
        return options;
    }
}
