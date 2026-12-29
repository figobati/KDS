namespace Kds.Infrastructure.Voice;

using Kds.Core.Ports.Voice;

/// <summary>
/// 音频缓存条目（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6：一次叫号一份音频，键 = <c>CallLogUid</c>）。
/// </summary>
/// <param name="CallLogUid">对应的 <c>CallLog.Uid</c>（<c>VoicePlay</c> 与拉取/回执共用这一个 id，无独立 <c>PlayId</c>）。</param>
/// <param name="TerminalId">归属目标屏（跨屏拉取/回执一律按不存在处理，不泄露）。</param>
/// <param name="Bytes">音频字节（WAV 时为完整 RIFF/WAVE）。</param>
/// <param name="ContentType">MIME（<c>LocalSapi</c> 恒 <c>audio/wav</c>）。</param>
/// <param name="DurationMs">时长（毫秒；0 = 未知）。</param>
/// <param name="CreatedAt">入缓存时刻（Master 时钟）。</param>
/// <param name="ExpireAt">过期时刻（= <see cref="CreatedAt"/> + <c>AudioTtlSeconds</c>；<c>VoicePlay.ExpireAt</c> 同源）。</param>
public sealed record VoiceAudioEntry(
    Guid CallLogUid,
    Guid TerminalId,
    byte[] Bytes,
    string ContentType,
    int DurationMs,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpireAt);

/// <summary>
/// 屏端播报音频内存缓存（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6）：<b>singleton，纯内存，无 DB 无磁盘</b>。
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><description>键 <c>CallLogUid</c>；同键重复 <see cref="Add"/> 覆盖（不双写）。</description></item>
/// <item><description>容量双限：条数 ≤ <c>AudioCacheMaxEntries</c>（缺省 16）<b>且</b> 字节 ≤ <c>AudioCacheMaxBytes</c>（缺省 16 MB）；
/// 超限先清过期，再按 <c>ExpireAt</c> 最早逐出（FIFO）。</description></item>
/// <item><description>单条上限：<c>Bytes.Length &gt; AudioCacheMaxBytes</c> → 拒缓存（返回 <see langword="null"/>，不逐出既有条目）。</description></item>
/// <item><description><see cref="TryGet"/>：命中且归属屏一致且 <c>now &lt; ExpireAt</c> → 返回；否则 <see langword="null"/>。
/// <b>不消费式删除</b>（TTL 内可重复拉，幂等）。</description></item>
/// </list>
/// 线程安全：所有状态操作在同一把锁内完成（SignalR 推送/HTTP 拉取在不同线程并发）。
/// </remarks>
public sealed class VoiceAudioCache
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Slot> _entries = new();
    private readonly TimeProvider _clock;
    private long _totalBytes;
    private long _sequence;

    /// <summary>构造缓存。</summary>
    /// <param name="options">语音配置（读 <c>AudioTtlSeconds</c> / <c>AudioCacheMaxEntries</c> / <c>AudioCacheMaxBytes</c>）。</param>
    /// <param name="clock">时钟（TTL 判定；<see langword="null"/> → <see cref="TimeProvider.System"/>）。</param>
    public VoiceAudioCache(VoiceOptions options, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _clock = clock ?? TimeProvider.System;
        MaxEntries = Math.Max(1, options.AudioCacheMaxEntries);
        MaxBytes = Math.Max(1, options.AudioCacheMaxBytes);
        Ttl = TimeSpan.FromSeconds(Math.Max(0, options.AudioTtlSeconds));
    }

    /// <summary>生效的最大条数（≥1）。</summary>
    public int MaxEntries { get; }

    /// <summary>生效的最大字节（≥1）。</summary>
    public long MaxBytes { get; }

    /// <summary>生效的 TTL（<c>AudioTtlSeconds</c>）。</summary>
    public TimeSpan Ttl { get; }

    /// <summary>当前条目数。</summary>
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

    /// <summary>当前占用字节（所有条目 <c>Bytes.Length</c> 之和）。</summary>
    public long TotalBytes
    {
        get
        {
            lock (_gate)
            {
                return _totalBytes;
            }
        }
    }

    /// <summary>入缓存（过期时刻 = <see cref="_clock"/> 当前时间 + <see cref="Ttl"/>）。</summary>
    /// <param name="callLogUid">键（<c>CallLog.Uid</c>）。</param>
    /// <param name="terminalId">归属目标屏。</param>
    /// <param name="audio">合成出的音频。</param>
    /// <returns>入缓存后的条目；<see langword="null"/> = 单条超 <see cref="MaxBytes"/> 被拒缓存（不缓存、不逐出既有条目）。</returns>
    public VoiceAudioEntry? Add(Guid callLogUid, Guid terminalId, TtsAudio audio)
        => Add(callLogUid, terminalId, audio, expiresAt: null);

    /// <summary>入缓存（显式过期时刻，单测/调用方指定用）。</summary>
    /// <param name="callLogUid">键（<c>CallLog.Uid</c>）。</param>
    /// <param name="terminalId">归属目标屏。</param>
    /// <param name="audio">合成出的音频。</param>
    /// <param name="expiresAt">过期时刻；<see langword="null"/> = 当前时间 + <see cref="Ttl"/>。</param>
    /// <returns>入缓存后的条目；<see langword="null"/> = 单条超 <see cref="MaxBytes"/> 被拒缓存。</returns>
    public VoiceAudioEntry? Add(Guid callLogUid, Guid terminalId, TtsAudio audio, DateTimeOffset? expiresAt)
    {
        ArgumentNullException.ThrowIfNull(audio);
        var bytes = audio.Bytes ?? [];
        if (bytes.LongLength > MaxBytes)
        {
            // 单条上限：拒缓存（不逐出既有条目，防 500 字长模板把内存打满）
            return null;
        }

        var now = _clock.GetUtcNow();
        var expireAt = expiresAt ?? now + Ttl;
        var entry = new VoiceAudioEntry(
            callLogUid,
            terminalId,
            bytes,
            audio.ContentType,
            audio.DurationMs,
            now,
            expireAt);

        lock (_gate)
        {
            PurgeExpiredLocked(now);

            if (_entries.Remove(callLogUid, out var existing))
            {
                _totalBytes -= existing.Entry.Bytes.LongLength;
            }

            _entries[callLogUid] = new Slot(entry, ++_sequence);
            _totalBytes += entry.Bytes.LongLength;

            // 超限：先已清过期，再按 ExpireAt 最早逐出（FIFO；同刻按入缓存顺序）
            while (_entries.Count > MaxEntries || _totalBytes > MaxBytes)
            {
                Slot? oldest = null;
                foreach (var pair in _entries)
                {
                    if (oldest is null
                        || pair.Value.Entry.ExpireAt < oldest.Entry.ExpireAt
                        || (pair.Value.Entry.ExpireAt == oldest.Entry.ExpireAt && pair.Value.Sequence < oldest.Sequence))
                    {
                        oldest = pair.Value;
                    }
                }

                if (oldest is null)
                {
                    break;
                }

                _entries.Remove(oldest.Entry.CallLogUid);
                _totalBytes -= oldest.Entry.Bytes.LongLength;
            }

            return entry;
        }
    }

    /// <summary>按 <c>CallLogUid</c> + 归属屏取条目（不消费删除；过期/跨屏/未知 → <see langword="null"/>）。</summary>
    /// <param name="callLogUid">键（<c>CallLog.Uid</c>）。</param>
    /// <param name="terminalId">请求方屏 Uid（必须等于条目归属屏）。</param>
    /// <returns>命中的条目；否则 <see langword="null"/>。</returns>
    public VoiceAudioEntry? TryGet(Guid callLogUid, Guid terminalId)
    {
        lock (_gate)
        {
            if (!_entries.TryGetValue(callLogUid, out var slot))
            {
                return null;
            }

            var entry = slot.Entry;
            if (entry.TerminalId != terminalId)
            {
                return null;
            }

            return _clock.GetUtcNow() >= entry.ExpireAt ? null : entry;
        }
    }

    /// <summary>清理当前已过期条目（<c>now &gt;= ExpireAt</c>）。</summary>
    /// <returns>清掉的条数。</returns>
    public int EvictExpired()
    {
        var now = _clock.GetUtcNow();
        lock (_gate)
        {
            return PurgeExpiredLocked(now);
        }
    }

    private int PurgeExpiredLocked(DateTimeOffset now)
    {
        List<Guid>? expired = null;
        foreach (var pair in _entries)
        {
            if (now >= pair.Value.Entry.ExpireAt)
            {
                (expired ??= []).Add(pair.Key);
            }
        }

        if (expired is null)
        {
            return 0;
        }

        foreach (var key in expired)
        {
            _totalBytes -= _entries[key].Entry.Bytes.LongLength;
            _entries.Remove(key);
        }

        return expired.Count;
    }

    private sealed record Slot(VoiceAudioEntry Entry, long Sequence);
}
