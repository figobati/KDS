namespace Kds.Infrastructure.Voice;

/// <summary><c>CallLog.SpeakResult</c> 枚举值（PRD 07 §9.15c；只增不改：<c>Skipped</c> / <c>Success</c> / <c>Failed</c>）。</summary>
/// <remarks>
/// 两阶段写口径（设计 <c>docs/Design/voice-call.md</c> §5.4）：<c>Skipped</c> + <c>SkipReason IS NULL</c> = 待播（等 TTS 回填）；
/// 回填终值为 <c>Success</c> 或 <c>Failed</c>；<c>Skipped</c> + 非空 <c>SkipReason</c>（<c>QuietHours</c>/<c>VoiceDisabled</c>/<c>TemplateEmpty</c>/<c>NoTts</c>）永不被回填覆盖。
/// </remarks>
public static class VoiceSpeakResults
{
    /// <summary>跳过 / 待播（初值）。</summary>
    public const string Skipped = "Skipped";

    /// <summary>播报成功（终值）。</summary>
    public const string Success = "Success";

    /// <summary>播报失败（终值）；原因见 <c>CallLog.ErrorMessage</c>。</summary>
    public const string Failed = "Failed";
}

/// <summary><c>CallLog.ErrorMessage</c> 口径值（设计 §6.12；列级 <c>nvarchar(200)</c>，不是 HTTP 码）。</summary>
public static class VoiceErrorMessages
{
    /// <summary>单次播报超过 <c>Kds:Voice:SpeakTimeoutSeconds</c>。</summary>
    public const string Timeout = "Timeout";

    /// <summary><see cref="Kds.Core.Ports.Voice.ITtsProvider.SpeakAsync"/> 返回 <see langword="false"/>。</summary>
    public const string ProviderReturnedFalse = "ProviderReturnedFalse";

    /// <summary>非 Windows 平台（<c>LocalSapi</c> 仅 Windows SAPI5 可用）。</summary>
    public const string PlatformNotSupported = "PlatformNotSupported";

    /// <summary>缺 <c>{lang}</c> 对应的已装语音：<c>TtsVoiceUnavailable:{lang}</c>。</summary>
    public const string VoiceUnavailablePrefix = "TtsVoiceUnavailable:";

    /// <summary>播报/试播失败消息里「提供者未实现」前缀：<c>TtsProviderNotImplemented:{name}</c>（设计 §6.5）。</summary>
    public const string ProviderNotImplementedPrefix = "TtsProviderNotImplemented:";

    /// <summary>自检条目码「提供者未实现」前缀：<c>TTS_PROVIDER_NOT_IMPLEMENTED:{name}</c>（设计 §3.2/§3.3/D15，自检码用全大写）。</summary>
    public const string SelfCheckProviderNotImplementedPrefix = "TTS_PROVIDER_NOT_IMPLEMENTED:";

    /// <summary><c>CallLog.ErrorMessage</c> 列宽上限（字符）。</summary>
    public const int MaxLength = 200;
}
