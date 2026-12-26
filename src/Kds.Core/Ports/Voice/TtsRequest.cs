namespace Kds.Core.Ports.Voice;

/// <summary>
/// 一次 TTS 播报请求（设计 <c>docs/Design/voice-call.md</c> §3.1；字段与 PRD 草稿同名同默认值，只增 <see cref="CallLogUid"/> 便于日志串联）。
/// </summary>
/// <param name="Text">渲染后的播报文本（非空；空模板不会走到这里）。</param>
/// <param name="Lang">BCP-47；手动叫号取发起屏 <c>TerminalConfig.CurrentLang</c>，自动叫号取 <c>StoreConfig.DefaultLang</c>。</param>
/// <param name="Volume">0~100，越界由实现夹紧（默认 100）。</param>
/// <param name="Rate">-10~10，越界由实现夹紧（SAPI 原生就是这个区间；默认 0）。</param>
/// <param name="OutputDevice">提示性字段（D3）：<c>LocalSapi</c> 恒用 Windows 默认播放设备。</param>
/// <param name="CallLogUid">仅用于日志关联，不落库。</param>
public sealed record TtsRequest(
    string Text,
    string Lang,
    int Volume = 100,
    int Rate = 0,
    string? OutputDevice = null,
    Guid? CallLogUid = null);
