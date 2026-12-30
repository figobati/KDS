namespace Kds.Infrastructure.Voice;

using Kds.Core.Ports.Voice;
using Kds.Core.Voice;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>自检条目级别（<c>Error</c> / <c>Warn</c> / <c>Info</c>；对齐设计 §3.3 的 <c>Error:</c> / <c>Warn:</c> 前缀）。</summary>
public static class VoiceSelfCheckSeverities
{
    /// <summary>错误（配置非法，例如静音时段整串忽略）。</summary>
    public const string Error = "Error";

    /// <summary>警告（缺语音 / 未实现提供者 / 冷却为 0 等，不阻断启动）。</summary>
    public const string Warn = "Warn";

    /// <summary>提示。</summary>
    public const string Info = "Info";
}

/// <summary>自检条目（<c>Severity</c> + <c>Code</c> + <c>Message</c>）。</summary>
/// <param name="Severity">级别（<see cref="VoiceSelfCheckSeverities"/>）。</param>
/// <param name="Code">稳定码（<c>TtsVoiceUnavailable:{lang}</c> / <c>TTS_PROVIDER_NOT_IMPLEMENTED:{name}</c> / <c>VoiceQuietHoursInvalid</c> / <c>CallCooldownZero</c>）。</param>
/// <param name="Message">人读说明。</param>
public sealed record VoiceSelfCheckItem(string Severity, string Code, string Message);

/// <summary>某一 V1 语言是否有可用语音（自检 <c>LangCoverage[]</c>）。</summary>
/// <param name="Lang">BCP-47 语言（<c>zh-CN</c> / <c>en-US</c> / <c>zh-TW</c>）。</param>
/// <param name="Available">是否有可用的已启用语音（按 <see cref="LocalSapiTtsProvider.SelectVoice"/> 规则：精确 → 前缀）。</param>
/// <param name="VoiceName">选中的语音名；无则 <see langword="null"/>。</param>
public sealed record VoiceLangCoverage(string Lang, bool Available, string? VoiceName);

/// <summary>语音自检结果（设计 <c>docs/Design/voice-call.md</c> §3.3；<c>GET /api/Admin/Voice/SelfCheck</c> 的载荷真值）。</summary>
/// <param name="ActiveProvider"><c>StoreConfig.TtsProvider</c> 配置值（缺省 <c>Console</c>）。</param>
/// <param name="EffectiveProvider">实际会出声的提供者名；<c>Console</c>/<c>Http</c>/<c>CustomWebhook</c>/未注册/未识别 → <c>None</c>（§5.3 第 4 档 <c>NoTts</c>）。</param>
/// <param name="InstalledVoices">已装 SAPI 语音（<c>Name/Culture/Enabled</c>）。</param>
/// <param name="LangCoverage">V1 三语覆盖情况。</param>
/// <param name="QuietHoursValid"><c>StoreConfig.CallQuietHours</c> 是否合法（非法整串忽略，不静音）。</param>
/// <param name="CooldownSeconds"><c>StoreConfig.CallCooldownSeconds</c>（&lt;0 视为 0）。</param>
/// <param name="Items">自检条目（Error/Warn/Info）。</param>
/// <param name="VoiceOutput">门店播报落点模式（已归一化：<c>Screen</c> / <c>Master</c>；设计 voice-screen-playback §4.14）。</param>
/// <param name="VoiceTerminalId">指定播报屏 <c>TerminalConfig.Uid</c>（<see langword="null"/> = 跟随发起屏）。</param>
/// <param name="EffectiveTargetTerminalId">当前生效的播报落点（<c>Screen</c> 模式 = <c>VoiceTerminalId</c>；<c>Master</c> 模式 = <see langword="null"/>）。</param>
public sealed record VoiceSelfCheckResult(
    string ActiveProvider,
    string EffectiveProvider,
    IReadOnlyList<VoiceInstalledVoice> InstalledVoices,
    IReadOnlyList<VoiceLangCoverage> LangCoverage,
    bool QuietHoursValid,
    int CooldownSeconds,
    IReadOnlyList<VoiceSelfCheckItem> Items,
    string VoiceOutput = "Screen",
    Guid? VoiceTerminalId = null,
    Guid? EffectiveTargetTerminalId = null);

/// <summary>
/// 语音自检服务（设计 <c>docs/Design/voice-call.md</c> §3.3）：读 <c>StoreConfig</c> 的语音相关配置 + 注册表 + 已装 SAPI 语音，
/// 给出可诊断的 <see cref="VoiceSelfCheckResult"/>（<b>不阻断启动</b>，任何缺失只进 <c>Items</c> 的 Warn/Error）。
/// </summary>
/// <remarks>
/// 条目口径：<br/>
/// · 已装语音缺 <c>zh-CN/en-US/zh-TW</c> → <c>Warn: TtsVoiceUnavailable:{lang}</c>；<br/>
/// · <c>TtsProvider</c> 未注册（<c>Http</c>/<c>CustomWebhook</c>/未识别值）→ <c>Warn: TTS_PROVIDER_NOT_IMPLEMENTED:{name}</c>；<br/>
/// · <c>Console</c> 已注册但不出声 → <c>EffectiveProvider=None</c>，<b>不告警</b>（默认配置本就如此）；<br/>
/// · <c>CallQuietHours</c> 非法 → <c>Error: VoiceQuietHoursInvalid</c>；<br/>
/// · <c>CallCooldownSeconds=0</c> → <c>Warn: CallCooldownZero</c>（离线重放可能重复播报，§5.1）。
/// </remarks>
public sealed class VoiceSelfCheckService
{
    /// <summary>V1 支持语言（= 语言包三语；覆盖检查按此顺序）。</summary>
    public static readonly IReadOnlyList<string> CoverageLangs = ["zh-CN", "en-US", "zh-TW"];

    /// <summary>无 <c>StoreConfig</c> 行时的冷却缺省值（秒，= PRD 缺省 30）。</summary>
    public const int DefaultCooldownSeconds = 30;

    private readonly KdsDbContext _db;
    private readonly TtsProviderRegistry _registry;
    private readonly Func<IReadOnlyList<VoiceInstalledVoice>> _installedVoices;
    private readonly IVoiceScreenPresence? _presence;
    private readonly ILogger<VoiceSelfCheckService> _logger;

    /// <summary>构造自检服务（DI 用；scoped，依赖 scoped 的 <see cref="KdsDbContext"/>）。</summary>
    /// <param name="db">门店运行库上下文。</param>
    /// <param name="registry">TTS 提供者注册表。</param>
    /// <param name="sapi"><c>LocalSapi</c> 提供者（读已装语音清单）。</param>
    /// <param name="logger">日志。</param>
    /// <param name="presence">屏在线查询端口（<see langword="null"/> = 不发离线运行态提示；生产 DI 注入 <c>TerminalPresenceService</c> 适配器）。</param>
    public VoiceSelfCheckService(
        KdsDbContext db,
        TtsProviderRegistry registry,
        LocalSapiTtsProvider sapi,
        ILogger<VoiceSelfCheckService> logger,
        IVoiceScreenPresence? presence = null)
        : this(
            db,
            registry,
            (sapi ?? throw new ArgumentNullException(nameof(sapi))).GetInstalledVoices,
            logger,
            presence)
    {
    }

    /// <summary>单测用：注入假已装语音来源。</summary>
    /// <param name="db">门店运行库上下文。</param>
    /// <param name="registry">TTS 提供者注册表。</param>
    /// <param name="installedVoices">已装语音来源。</param>
    /// <param name="logger">日志。</param>
    /// <param name="presence">屏在线查询端口（可空）。</param>
    internal VoiceSelfCheckService(
        KdsDbContext db,
        TtsProviderRegistry registry,
        Func<IReadOnlyList<VoiceInstalledVoice>> installedVoices,
        ILogger<VoiceSelfCheckService> logger,
        IVoiceScreenPresence? presence = null)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _installedVoices = installedVoices ?? throw new ArgumentNullException(nameof(installedVoices));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _presence = presence;
    }

    /// <summary>执行自检。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>自检结果。</returns>
    public async Task<VoiceSelfCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var store = await _db.StoreConfigs
            .AsNoTracking()
            .OrderBy(config => config.Uid)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var activeProvider = string.IsNullOrWhiteSpace(store?.TtsProvider)
            ? ConsoleTtsProvider.ProviderName
            : store!.TtsProvider;

        var cooldownSeconds = store is null ? DefaultCooldownSeconds : Math.Max(0, store.CallCooldownSeconds);
        var quietHoursSpec = store?.CallQuietHours;
        var quietHoursValid = QuietHours.IsValid(quietHoursSpec);

        IReadOnlyList<VoiceInstalledVoice> voices;
        try
        {
            voices = _installedVoices() ?? [];
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[TTS/SelfCheck] 枚举已装语音失败，按空表继续");
            voices = [];
        }

        var items = new List<VoiceSelfCheckItem>();

        // 语言覆盖（精确 → 前缀；缺语音给 Warn: TtsVoiceUnavailable:{lang}）
        var coverage = new List<VoiceLangCoverage>(CoverageLangs.Count);
        foreach (var lang in CoverageLangs)
        {
            var voice = LocalSapiTtsProvider.SelectVoice(voices, lang);
            coverage.Add(new VoiceLangCoverage(lang, voice is not null, voice?.Name));
            if (voice is null)
            {
                items.Add(new VoiceSelfCheckItem(
                    VoiceSelfCheckSeverities.Warn,
                    VoiceErrorMessages.VoiceUnavailablePrefix + lang,
                    $"未找到可用的 {lang} SAPI 语音：LocalSapi 播报该语言会失败（TtsVoiceUnavailable:{lang}）；请按设计 §3.3 安装 Windows 语音包"));
            }
        }

        // 播报落点（设计 voice-screen-playback §4.14）：VoiceOutput 已归一化（脏值按 Screen 跑）
        var voiceOutput = VoiceOutputModes.Normalize(store?.VoiceOutput);

        // EffectiveProvider：按落点模式判定实际会出声的实现——
        // Screen 模式要 ITtsSynthesizer（Console 只记日志 / 仅出声实现 → None）；Master 模式要 ITtsProvider 可派发实现
        // （Meituan 等仅合成实现 → None = Master 模式 NoTts）；两路都没注册 → Warn TTS_PROVIDER_NOT_IMPLEMENTED
        string effectiveProvider;
        var found = _registry.Find(activeProvider);
        var synthesizer = _registry.FindSynthesizer(activeProvider);
        if (found is null && synthesizer is null)
        {
            effectiveProvider = TtsProviderRegistry.NoneProvider;
            items.Add(new VoiceSelfCheckItem(
                VoiceSelfCheckSeverities.Warn,
                VoiceErrorMessages.SelfCheckProviderNotImplementedPrefix + activeProvider,
                $"TtsProvider={activeProvider} 没有已注册实现：叫号按 Skipped/NoTts 处理（Http/CustomWebhook 为预留）"));
        }
        else if (voiceOutput == VoiceOutputModes.Screen)
        {
            effectiveProvider = synthesizer?.Name ?? TtsProviderRegistry.NoneProvider;
        }
        else
        {
            effectiveProvider = found is not null && _registry.IsDispatchable(activeProvider)
                ? found.Name
                : TtsProviderRegistry.NoneProvider;
        }

        if (!quietHoursValid)
        {
            items.Add(new VoiceSelfCheckItem(
                VoiceSelfCheckSeverities.Error,
                "VoiceQuietHoursInvalid",
                $"CallQuietHours 非法（整串忽略，不静音）：{quietHoursSpec}"));
        }

        if (cooldownSeconds == 0)
        {
            items.Add(new VoiceSelfCheckItem(
                VoiceSelfCheckSeverities.Warn,
                "CallCooldownZero",
                "CallCooldownSeconds=0：同桌不冷却，连点 / 离线重放可能重复播报"));
        }

        // 生效落点 = Screen 模式取 VoiceTerminalId，Master 模式恒 null（VoiceTerminalId 被忽略；voiceOutput 见上）
        var voiceTerminalId = store?.VoiceTerminalId;
        var effectiveTargetTerminalId = voiceOutput == VoiceOutputModes.Master ? null : voiceTerminalId;

        // ① VoiceOutput 脏值 → Error VOICE_OUTPUT_INVALID（原值保留在库，运行时已按 Screen 归一化）
        if (store is not null && !VoiceOutputModes.IsValid(store.VoiceOutput))
        {
            items.Add(new VoiceSelfCheckItem(
                VoiceSelfCheckSeverities.Error,
                "VOICE_OUTPUT_INVALID",
                $"StoreConfig.VoiceOutput 取值非法（已按 Screen 运行）：{store.VoiceOutput}"));
        }

        // ②–⑤ 指定播报屏体检（VoiceTerminalId 非空时）：不存在/软删 → NOT_FOUND；停用 → DISABLED；
        // 静音 → MUTED；离线 → Info（在线唯一口径 = presence.IsOnline）
        if (voiceTerminalId is { } targetTerminalId)
        {
            var targetTerminal = await _db.TerminalConfigs
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Uid == targetTerminalId && !x.IsDeleted, cancellationToken)
                .ConfigureAwait(false);
            if (targetTerminal is null)
            {
                items.Add(new VoiceSelfCheckItem(
                    VoiceSelfCheckSeverities.Warn,
                    "VOICE_TERMINAL_NOT_FOUND",
                    $"VoiceTerminalId 指向的屏不存在或已软删：{targetTerminalId:D}（Screen 模式叫号将 Skipped/VoiceTargetInvalid）"));
            }
            else
            {
                if (!targetTerminal.IsEnabled)
                {
                    items.Add(new VoiceSelfCheckItem(
                        VoiceSelfCheckSeverities.Warn,
                        "VOICE_TERMINAL_DISABLED",
                        $"指定播报屏已停用：{targetTerminal.TerminalCode}（{targetTerminalId:D}）"));
                }

                if (!targetTerminal.EnableVoice)
                {
                    items.Add(new VoiceSelfCheckItem(
                        VoiceSelfCheckSeverities.Warn,
                        "VOICE_TERMINAL_MUTED",
                        $"指定播报屏已静音（EnableVoice=false）：{targetTerminal.TerminalCode}（{targetTerminalId:D}）；Screen 模式叫号将 Skipped/VoiceDisabled"));
                }

                if (_presence is not null && !_presence.IsOnline(targetTerminalId))
                {
                    items.Add(new VoiceSelfCheckItem(
                        VoiceSelfCheckSeverities.Info,
                        "VOICE_TERMINAL_OFFLINE",
                        $"指定播报屏当前离线：{targetTerminal.TerminalCode}（{targetTerminalId:D}）"));
                }
            }
        }

        // ⑥ Screen 模式要求已注册实现 ITtsSynthesizer（Console 已在既有规则里 EffectiveProvider=None，不重复告警；
        // Meituan 等仅合成实现 synthesizer 非空 → 不告警）
        if (voiceOutput == VoiceOutputModes.Screen
            && found is not null
            && !string.Equals(found.Name, ConsoleTtsProvider.ProviderName, StringComparison.OrdinalIgnoreCase)
            && synthesizer is null)
        {
            items.Add(new VoiceSelfCheckItem(
                VoiceSelfCheckSeverities.Warn,
                "VOICE_SYNTH_NOT_SUPPORTED:" + activeProvider,
                $"TtsProvider={activeProvider} 已注册但未实现 ITtsSynthesizer：Screen 模式叫号将 Skipped/NoTts"));
        }

        // ⑦ 语音冲突策略（设计 voice-playback-conflict-policy §4.7）：1 次只读查询取所有未软删终端，
        // 脏值（不在 {Queue, Preempt}）每终端 1 条 Warn（读取时已按 Queue 归一化；库内原值不改写）
        var conflictPolicyTerminals = await _db.TerminalConfigs
            .AsNoTracking()
            .Where(x => !x.IsDeleted)
            .Select(x => new { x.TerminalCode, x.VoiceConflictPolicy })
            .OrderBy(x => x.TerminalCode)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var terminal in conflictPolicyTerminals)
        {
            if (!VoiceConflictPolicies.IsValid(terminal.VoiceConflictPolicy))
            {
                items.Add(new VoiceSelfCheckItem(
                    VoiceSelfCheckSeverities.Warn,
                    "VOICE_CONFLICT_POLICY_INVALID",
                    $"终端 {terminal.TerminalCode} 的 VoiceConflictPolicy 取值非法（已按 Queue 运行）：{terminal.VoiceConflictPolicy}"));
            }
        }

        return new VoiceSelfCheckResult(
            activeProvider,
            effectiveProvider,
            voices,
            coverage,
            quietHoursValid,
            cooldownSeconds,
            items,
            voiceOutput,
            voiceTerminalId,
            effectiveTargetTerminalId);
    }
}
