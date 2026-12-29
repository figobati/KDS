namespace Kds.Infrastructure.Voice;

/// <summary>
/// 屏在线查询端口（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6 S5 / D13）：
/// 唯一在线口径 = <c>TerminalPresenceService.IsOnline</c>（SignalR 连接数 &gt; 0）。
/// </summary>
/// <remarks>
/// 接口放 Infrastructure（实现放 Kds.Api，依赖 <c>TerminalPresenceService</c>），避免 Infrastructure 反向引用 Api。
/// </remarks>
public interface IVoiceScreenPresence
{
    /// <summary>某块屏当前是否在线。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    /// <returns><see langword="true"/> = 至少存在一个 SignalR 连接。</returns>
    bool IsOnline(Guid terminalId);
}

/// <summary>
/// <c>VoicePlay</c> 推送端口（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6 S6 / §4.7）：
/// 只推目标屏组 <c>terminal:{target:uid:N}</c>，不广播其它屏。
/// </summary>
/// <remarks>接口放 Infrastructure（实现放 Kds.Api，依赖 <c>IHubContext&lt;KdsHub&gt;</c>）。</remarks>
public interface IVoicePlayPublisher
{
    /// <summary>把 <c>VoicePlay</c> 推给目标屏组。</summary>
    /// <param name="terminalId">目标屏 <c>Uid</c>。</param>
    /// <param name="dto">载荷（§4.7）。</param>
    /// <param name="cancellationToken">取消令牌（宿主停机）。</param>
    /// <returns>推送完成；失败抛异常（调用方记 <c>ScreenPushFailed</c>）。</returns>
    Task PublishAsync(Guid terminalId, VoicePlayDto dto, CancellationToken cancellationToken = default);
}

/// <summary><c>AddKdsVoice</c> 的兜底在线查询实现（宿主未注册 Api 适配器时：恒离线；正常生产由 Kds.Api 在 AddKdsVoice 前注册真实实现）。</summary>
public sealed class NullVoiceScreenPresence : IVoiceScreenPresence
{
    /// <inheritdoc />
    public bool IsOnline(Guid terminalId) => false;
}

/// <summary><c>AddKdsVoice</c> 的兜底推送实现（宿主未注册 Api 适配器时：空操作）。</summary>
public sealed class NullVoicePlayPublisher : IVoicePlayPublisher
{
    /// <inheritdoc />
    public Task PublishAsync(Guid terminalId, VoicePlayDto dto, CancellationToken cancellationToken = default)
        => Task.CompletedTask;
}
