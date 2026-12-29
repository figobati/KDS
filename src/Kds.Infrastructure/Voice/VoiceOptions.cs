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

    /// <summary>音频内存缓存 TTL 缺省值（秒；设计 voice-screen-playback §4.15）。</summary>
    public const int DefaultAudioTtlSeconds = 60;

    /// <summary>音频缓存最大条数缺省值。</summary>
    public const int DefaultAudioCacheMaxEntries = 16;

    /// <summary>音频缓存最大字节缺省值（16 MB）。</summary>
    public const int DefaultAudioCacheMaxBytes = 16777216;

    /// <summary>屏端回执超时下限缺省值（秒）。</summary>
    public const int DefaultScreenAckTimeoutSeconds = 15;

    /// <summary>单次播报超时（秒），缺省 10；消费者按至少 1 秒生效。</summary>
    public int SpeakTimeoutSeconds { get; set; } = DefaultSpeakTimeoutSeconds;

    /// <summary>播报队列容量，缺省 64；消费者按至少 1 生效。</summary>
    public int QueueCapacity { get; set; } = DefaultQueueCapacity;

    /// <summary>仅透传给将来的 <c>Http</c>/自定义回调（D3）；<c>LocalSapi</c> 忽略。</summary>
    public string? OutputDevice { get; set; }

    /// <summary>音频内存缓存 TTL（秒），缺省 60；也是 <c>VoicePlay.ExpireAt - CreatedAt</c>。</summary>
    public int AudioTtlSeconds { get; set; } = DefaultAudioTtlSeconds;

    /// <summary>音频缓存最大条数，缺省 16（≥1 生效）。</summary>
    public int AudioCacheMaxEntries { get; set; } = DefaultAudioCacheMaxEntries;

    /// <summary>音频缓存最大字节，缺省 16777216（16 MB）；单条超限拒缓存。</summary>
    public int AudioCacheMaxBytes { get; set; } = DefaultAudioCacheMaxBytes;

    /// <summary>屏端回执超时下限（秒），缺省 15；参与 §4.6 公式（结果夹紧 ≤120）。</summary>
    public int ScreenAckTimeoutSeconds { get; set; } = DefaultScreenAckTimeoutSeconds;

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

        if (int.TryParse(section[nameof(AudioTtlSeconds)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ttl))
        {
            options.AudioTtlSeconds = ttl;
        }

        if (int.TryParse(section[nameof(AudioCacheMaxEntries)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxEntries))
        {
            options.AudioCacheMaxEntries = maxEntries;
        }

        if (int.TryParse(section[nameof(AudioCacheMaxBytes)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxBytes))
        {
            options.AudioCacheMaxBytes = maxBytes;
        }

        if (int.TryParse(section[nameof(ScreenAckTimeoutSeconds)], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ackTimeout))
        {
            options.ScreenAckTimeoutSeconds = ackTimeout;
        }

        return options;
    }
}
