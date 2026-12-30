namespace Kds.Infrastructure.Voice;

/// <summary><c>CallLog.SpeakResult</c> 枚举值（PRD 07 §9.15c；只增不改：<c>Skipped</c> / <c>Success</c> / <c>Failed</c>）。</summary>
/// <remarks>
/// 两阶段写口径（设计 <c>docs/Design/voice-call.md</c> §5.4）：<c>Skipped</c> + <c>SkipReason IS NULL</c> = 待播（等 TTS 回填）；
/// 回填终值为 <c>Success</c> 或 <c>Failed</c>；<c>Skipped</c> + 非空 <c>SkipReason</c>（<see cref="VoiceSkipReasons"/>）永不被回填覆盖。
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

/// <summary><c>CallLog.SkipReason</c> 值域（列级 <c>nvarchar(32)</c>；只增不改；设计 voice-screen-playback §4.15）。</summary>
/// <remarks><c>NULL</c> 且 <c>Skipped</c> = 待播；非空值 = 不播报的固定原因。</remarks>
public static class VoiceSkipReasons
{
    /// <summary>命中静音时段（<c>CallQuietHours</c>）。</summary>
    public const string QuietHours = "QuietHours";

    /// <summary>语音开关关闭（<c>Master</c> 模式看发起屏；<c>Screen</c> 模式看目标屏 <c>EnableVoice</c>）。</summary>
    public const string VoiceDisabled = "VoiceDisabled";

    /// <summary>播报模板正文为空。</summary>
    public const string TemplateEmpty = "TemplateEmpty";

    /// <summary>无可用 TTS 提供者（未注册 / 不实现 <c>ITtsSynthesizer</c> / <c>Console</c>）。</summary>
    public const string NoTts = "NoTts";

    /// <summary>播报目标屏无效（<c>Screen</c> 模式下 <c>VoiceTerminalId</c> / 发起屏为 null、不存在或已停用；设计 §4.5 第 3 档 / B4）。</summary>
    public const string VoiceTargetInvalid = "VoiceTargetInvalid";
}

/// <summary><c>CallLog.ErrorMessage</c> 口径值（设计 §6.12；列级 <c>nvarchar(200)</c>，不是 HTTP 码）。</summary>
/// <remarks>
/// 屏侧新增失败码（设计 voice-screen-playback §4.15，列级值）：<c>ScreenOffline</c> / <c>ScreenPushFailed</c> /
/// <c>ScreenAckTimeout</c> / <c>AudioTooLarge</c> / <c>AudioNotFound</c> / <c>AudioFetchFailed</c> /
/// <c>AutoplayBlocked</c> / <c>PlayError</c> / <c>PlayQueueFull</c> / <c>PlayFailed</c>。
/// </remarks>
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

    /// <summary>屏端不在线（推送前 <c>presence.IsOnline==false</c>；设计 §4.6 S5 / B10）。</summary>
    public const string ScreenOffline = "ScreenOffline";

    /// <summary><c>VoicePlay</c> 推送失败（Hub 异常；设计 §4.6 S6）。</summary>
    public const string ScreenPushFailed = "ScreenPushFailed";

    /// <summary>到 <c>AckTimeout</c> 仍未收到屏端回执（设计 §4.6 / B11）。</summary>
    public const string ScreenAckTimeout = "ScreenAckTimeout";

    /// <summary>合成出的音频单条超 <c>AudioCacheMaxBytes</c>（设计 §4.6 S3 / B33）。</summary>
    public const string AudioTooLarge = "AudioTooLarge";

    /// <summary>无可用合成实现（Screen 模式防御分支；正常被 §4.5 第 5 档挡住；同值于 <c>SkipReason=NoTts</c>）。</summary>
    public const string NoTts = "NoTts";

    /// <summary>Screen 任务缺 <c>TargetTerminalId</c>（防御分支；正常被 §4.5 第 3 档 <c>Skipped/VoiceTargetInvalid</c> 挡住）。</summary>
    public const string ScreenTargetMissing = "ScreenTargetMissing";

    /// <summary>屏端被抢占（在播被 Preempt 消息中断，或排队条目被清空；设计 voice-playback-conflict-policy §4.4）。</summary>
    public const string Preempted = "Preempted";

    /// <summary><c>CallLog.ErrorMessage</c> 列宽上限（字符）。</summary>
    public const int MaxLength = 200;
}
