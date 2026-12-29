namespace Kds.Api.Realtime;

using Kds.Infrastructure.Voice;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// <see cref="IVoiceScreenPresence"/> 的 Master 实现（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6 S5 / D13）：
/// 唯一在线口径 = <see cref="TerminalPresenceService.IsOnline"/>（SignalR 连接数 &gt; 0）。
/// </summary>
internal sealed class HubVoiceScreenPresence(TerminalPresenceService presence) : IVoiceScreenPresence
{
    /// <inheritdoc />
    public bool IsOnline(Guid terminalId) => presence.IsOnline(terminalId);
}

/// <summary>
/// <see cref="IVoicePlayPublisher"/> 的 Master 实现（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6 S6 / §4.7）：
/// 只推目标屏组 <see cref="KdsHub.GroupFor"/>，方法名 <c>VoicePlay</c>，不广播其它屏。
/// </summary>
internal sealed class HubVoicePlayPublisher(IHubContext<KdsHub> hub) : IVoicePlayPublisher
{
    /// <summary>Hub 推送方法名（PRD 08 §10.5 第 12 个方法）。</summary>
    public const string MethodName = "VoicePlay";

    /// <inheritdoc />
    public Task PublishAsync(Guid terminalId, VoicePlayDto dto, CancellationToken cancellationToken = default)
        => hub.Clients.Group(KdsHub.GroupFor(terminalId)).SendAsync(MethodName, dto, cancellationToken);
}
