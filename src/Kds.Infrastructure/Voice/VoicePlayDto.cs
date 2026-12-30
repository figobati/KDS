namespace Kds.Infrastructure.Voice;

/// <summary>
/// Hub 推送契约 <c>VoicePlay</c>（Master → 终端；设计 <c>docs/Design/voice-screen-playback.md</c> §4.7）。
/// </summary>
/// <remarks>
/// 只推目标屏组 <c>terminal:{target:uid:N}</c>（复用 <c>KdsHub.GroupFor</c>；不广播其它屏）。
/// 载荷字段名 PascalCase（SignalR JSON 契约 <c>PropertyNamingPolicy = null</c>）：<c>CallLogUid</c> / <c>Text</c> / <c>Lang</c> /
/// <c>AudioUrl</c> / <c>ContentType</c> / <c>DurationMs</c> / <c>Volume</c> / <c>RepeatCount</c> / <c>ExpireAt</c> / <c>ConflictPolicy</c>。
/// 屏端可忽略 <see cref="ExpireAt"/> 直接拉取（以拉取 404 为准）；<see cref="AudioUrl"/> 为站内绝对路径（页面与 Master 同源）。
/// <para><see cref="ConflictPolicy"/>：屏端播放判定依据（<c>"Queue"</c> / <c>"Preempt"</c>，缺省/未知 → 按 Queue 处理；设计 voice-playback-conflict-policy §4.3）。</para>
/// </remarks>
public sealed record VoicePlayDto(
    Guid CallLogUid,
    string Text,
    string Lang,
    string AudioUrl,
    string ContentType,
    int DurationMs,
    int Volume,
    int RepeatCount,
    DateTimeOffset ExpireAt,
    string ConflictPolicy = "Queue");
