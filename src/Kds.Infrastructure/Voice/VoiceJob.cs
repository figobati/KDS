namespace Kds.Infrastructure.Voice;

/// <summary>
/// 派发队列任务（设计 <c>docs/Design/voice-call.md</c> §5.4）：<c>CallService</c> 在 <c>CallLog</c> 行插入（待播）后入队，
/// <see cref="VoiceDispatchService"/> 单消费者按 <see cref="ProviderName"/> 找实现并播报。
/// </summary>
/// <param name="CallLogUid">对应的 <c>CallLog.Uid</c>（回填条件 UPDATE 的主键）。</param>
/// <param name="Text">渲染后的播报文本。</param>
/// <param name="Lang">BCP-47 播报语言。</param>
/// <param name="Volume">0~100（实现夹紧）。</param>
/// <param name="Rate">-10~10（实现夹紧）。</param>
/// <param name="OutputDevice">提示性字段（D3；透传给 <see cref="Kds.Core.Ports.Voice.TtsRequest.OutputDevice"/>）。</param>
/// <param name="RepeatCount">重复播报次数（派发时夹紧 1~5）。</param>
/// <param name="ProviderName">线上名（<c>TtsProviderRegistry</c> 按 OrdinalIgnoreCase 查找）。</param>
/// <param name="Output">播报落点模式：<c>"Screen"</c>（作业屏本地播放）/ <c>"Master"</c>（Master 本机音箱，缺省 = 旧行为；设计 voice-screen-playback §4.6）。</param>
/// <param name="TargetTerminalId"><c>Screen</c> 模式必填 = 目标屏 <c>Uid</c>；<c>Master</c> 模式 <see langword="null"/>。</param>
/// <param name="ConflictPolicy">播报冲突策略：<c>"Queue"</c>（排队，缺省 = 现状）/ <c>"Preempt"</c>（抢占打断）；<c>Screen</c> 模式 = 目标屏 <c>VoiceConflictPolicy</c>（归一化值），<c>Master</c> 模式恒 <c>"Queue"</c>（设计 voice-playback-conflict-policy §4.3）。</param>
public sealed record VoiceJob(
    Guid CallLogUid,
    string Text,
    string Lang,
    int Volume,
    int Rate,
    string? OutputDevice,
    int RepeatCount,
    string ProviderName,
    string Output = "Master",
    Guid? TargetTerminalId = null,
    string ConflictPolicy = "Queue");
