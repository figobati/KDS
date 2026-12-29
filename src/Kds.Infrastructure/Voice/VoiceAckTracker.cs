namespace Kds.Infrastructure.Voice;

/// <summary>
/// 待回执条目（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6：推完 <c>VoicePlay</c> 登记，等屏端 HTTP 回执或超时扫描）。
/// </summary>
/// <param name="CallLogUid">键（<c>CallLog.Uid</c>）。</param>
/// <param name="TerminalId">目标屏（跨屏回执一律拒绝）。</param>
/// <param name="Deadline">回执截止时刻（<c>now + min(120, max(ScreenAckTimeoutSeconds, RepeatCount × (ceil(DurationMs/1000)+5)))</c>）。</param>
/// <param name="RegisteredAt">登记时刻（Master 时钟）。</param>
public sealed record VoiceAckEntry(
    Guid CallLogUid,
    Guid TerminalId,
    DateTimeOffset Deadline,
    DateTimeOffset RegisteredAt);

/// <summary>
/// 屏端回执跟踪器（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6）：<b>singleton，内存</b>，注入 <see cref="TimeProvider"/>。
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description><see cref="Register"/>：登记待回执（同键重复登记 = 覆盖，不双写）。</description></item>
/// <item><description><see cref="TryComplete"/>：命中且归属屏一致 → 移除并返回 <see langword="true"/>；否则 <see langword="false"/>
/// （超时/已终值/别屏/未知）。并发调用下同一键只会有一次 <see langword="true"/>。</description></item>
/// <item><description><see cref="Expire"/>：返回 <c>Deadline &lt;= now</c> 的条目并移除（按 <c>Deadline</c> 升序）。</description></item>
/// </list>
/// 线程安全：所有状态操作在同一把锁内完成。
/// </remarks>
public sealed class VoiceAckTracker
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, VoiceAckEntry> _entries = new();
    private readonly TimeProvider _clock;

    /// <summary>构造跟踪器。</summary>
    /// <param name="clock">时钟（登记时刻来源；<see langword="null"/> → <see cref="TimeProvider.System"/>）。</param>
    public VoiceAckTracker(TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>当前待回执条数。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>登记一条待回执（同 <paramref name="callLogUid"/> 重复登记 = 覆盖）。</summary>
    /// <param name="callLogUid">键（<c>CallLog.Uid</c>）。</param>
    /// <param name="terminalId">目标屏 Uid。</param>
    /// <param name="deadline">回执截止时刻。</param>
    /// <returns>登记后的条目。</returns>
    public VoiceAckEntry Register(Guid callLogUid, Guid terminalId, DateTimeOffset deadline)
    {
        var entry = new VoiceAckEntry(callLogUid, terminalId, deadline, _clock.GetUtcNow());
        lock (_gate)
        {
            _entries[callLogUid] = entry;
        }

        return entry;
    }

    /// <summary>完成一条待回执（命中且归属屏一致 → 移除并返回 <see langword="true"/>）。</summary>
    /// <param name="callLogUid">键（<c>CallLog.Uid</c>）。</param>
    /// <param name="terminalId">回执方屏 Uid（必须等于登记时的目标屏）。</param>
    /// <param name="entry">命中的条目；未命中为 <see langword="null"/>。</param>
    /// <returns><see langword="true"/> = 命中并移除；<see langword="false"/> = 未知 / 别屏 / 已被并发完成。</returns>
    public bool TryComplete(Guid callLogUid, Guid terminalId, out VoiceAckEntry entry)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(callLogUid, out var found) && found.TerminalId == terminalId)
            {
                _entries.Remove(callLogUid);
                entry = found;
                return true;
            }
        }

        entry = null!;
        return false;
    }

    /// <summary>取到期（<c>Deadline &lt;= now</c>）条目并移除。</summary>
    /// <param name="now">当前时刻（Master 时钟）。</param>
    /// <returns>到期待回执条目（按 <c>Deadline</c> 升序）。</returns>
    public IReadOnlyList<VoiceAckEntry> Expire(DateTimeOffset now)
    {
        List<VoiceAckEntry>? expired = null;
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
            {
                if (entry.Deadline <= now)
                {
                    (expired ??= []).Add(entry);
                }
            }

            if (expired is not null)
            {
                foreach (var entry in expired)
                {
                    _entries.Remove(entry.CallLogUid);
                }
            }
        }

        return expired is null
            ? []
            : expired.OrderBy(entry => entry.Deadline).ThenBy(entry => entry.RegisteredAt).ToArray();
    }
}
