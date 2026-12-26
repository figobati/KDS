namespace Kds.Api.Contracts;

/// <summary>
/// <c>POST /api/Terminal/{terminalId}/Call</c> 请求（设计 <c>docs/Design/voice-call.md</c> §5.1 请求契约原文）。
/// </summary>
/// <param name="TableId">必填；桌台 <c>Uid</c>（本卡）。</param>
/// <param name="OrderId">必填；订单 <c>Uid</c>。</param>
/// <param name="TableNo">可选（PRD 必填，服务端容忍缺省 → 快照兜底）；用作 <c>TableCodeSnapshot</c> 与 <c>{TableNo}</c>。</param>
/// <param name="OperatorName">可选；落 <c>CallLog.OperatorName</c>。</param>
public sealed record CallRequest(
    Guid TableId,
    Guid OrderId,
    string? TableNo = null,
    string? OperatorName = null);

/// <summary>
/// 叫号响应（设计 §5.1 响应契约原文）：<c>ErrorCode="OK"</c> 叫号已受理（是否出声由后台 TTS 决定，屏端不等）；
/// <c>ErrorCode="CALL_COOLDOWN"</c> 冷却命中（200，<c>Ignored=true</c>，不写 <c>CallLog</c>）。
/// </summary>
/// <param name="ErrorCode">线上错误码（<c>OK</c> / <c>CALL_COOLDOWN</c>）。</param>
/// <param name="Uid"><c>CallLog.Uid</c>（排查用；冷却命中为 <see langword="null"/>）。</param>
/// <param name="CalledAt">叫号时刻（冷却命中为 <see langword="null"/>）。</param>
/// <param name="RenderedText">渲染后播报文本（空模板时 <c>""</c>；冷却命中为 <see langword="null"/>）。</param>
/// <param name="Lang">本次播报语言（发起屏 <c>CurrentLang</c>）。</param>
/// <param name="TemplateKind">模板场景（恒 <c>Call</c>）。</param>
/// <param name="SpeakResult"><c>CallLog.SpeakResult</c> 入队时初值（恒 <c>Skipped</c>；终值在 CallLog 里）。</param>
/// <param name="CooldownSeconds">生效的同桌冷却秒数（<c>max(0, CallCooldownSeconds)</c>）。</param>
/// <param name="CooldownRemainingSeconds">冷却剩余秒数（<c>OK</c> 为 0；冷却命中为 <c>ceil(命中行.CreatedAt + cooldown - now)</c>）。</param>
/// <param name="Ignored">本次是否被忽略（冷却命中 = <see langword="true"/>）。</param>
public sealed record CallResponse(
    string ErrorCode,
    Guid? Uid,
    DateTimeOffset? CalledAt,
    string? RenderedText,
    string Lang,
    string TemplateKind,
    string SpeakResult,
    int CooldownSeconds,
    int CooldownRemainingSeconds,
    bool Ignored);

/// <summary>
/// 离线补发 / 操作提交请求（<c>POST /api/Terminal/{terminalId}/Action</c> 与 <c>/ReportAction</c>，PRD 08 §10.5.3）：
/// <c>Action="CallTable"</c> → 载荷同 <see cref="CallRequest"/>、走同一个 <c>CallService.CallAsync</c>。
/// </summary>
/// <remarks>
/// <c>ClientEventId</c> / <c>OccurredAt</c> 仅按 PRD 请求形状容忍出现，**不落 <c>CallLog</c>**（设计 Q6：不做幂等键，冷却窗口兜底）。
/// </remarks>
public sealed class TerminalActionRequest
{
    /// <summary>动作名（本卡只认 <c>CallTable</c>；其它值 → <c>400 VALIDATION_FAILED</c> <c>Reason=UnsupportedAction</c>）。</summary>
    public string? Action { get; init; }

    /// <summary>桌台 <c>Uid</c>（<c>CallTable</c> 必填）。</summary>
    public Guid TableId { get; init; }

    /// <summary>订单 <c>Uid</c>（<c>CallTable</c> 必填）。</summary>
    public Guid OrderId { get; init; }

    /// <summary>桌台号（可选；缺省走快照兜底）。</summary>
    public string? TableNo { get; init; }

    /// <summary>操作员显示名（可选）。</summary>
    public string? OperatorName { get; init; }

    /// <summary>客户端幂等 ID（容忍出现，不落库）。</summary>
    public Guid? ClientEventId { get; init; }

    /// <summary>命令发生时刻（容忍出现，不落库）。</summary>
    public DateTimeOffset? OccurredAt { get; init; }
}
