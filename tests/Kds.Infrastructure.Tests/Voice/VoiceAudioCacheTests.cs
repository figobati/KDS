namespace Kds.Infrastructure.Tests.Voice;

using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Voice;
using Xunit;

/// <summary>
/// <see cref="VoiceAudioCache"/>（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6 / §10 V6）：
/// TTL 过期、条数/字节逐出、跨屏 <c>TryGet</c> 返回 null、单条超限拒缓存、不消费删除。
/// </summary>
public sealed class VoiceAudioCacheTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 12, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void Add_ThenTryGet_ReturnsEntry_AndDoesNotConsume()
    {
        var clock = new MutableClock(Start);
        var cache = new VoiceAudioCache(new VoiceOptions(), clock);
        var uid = Guid.NewGuid();
        var terminal = Guid.NewGuid();

        var added = cache.Add(uid, terminal, Audio(10));

        Assert.NotNull(added);
        Assert.Equal(uid, added!.CallLogUid);
        Assert.Equal(terminal, added.TerminalId);
        Assert.Equal(10, added.Bytes.Length);
        Assert.Equal("audio/wav", added.ContentType);
        Assert.Equal(3183, added.DurationMs);
        Assert.Equal(Start, added.CreatedAt);
        Assert.Equal(Start.AddSeconds(60), added.ExpireAt);
        Assert.Equal(1, cache.Count);
        Assert.Equal(10, cache.TotalBytes);

        var first = cache.TryGet(uid, terminal);
        var second = cache.TryGet(uid, terminal);
        Assert.Same(added, first);
        Assert.Same(added, second); // 不消费删除（TTL 内可重复拉，幂等）
        Assert.Equal(1, cache.Count);
        Assert.Equal(10, cache.TotalBytes);
    }

    [Fact]
    public void TryGet_CrossScreen_ReturnsNull_AndKeepsEntryForOwningScreen()
    {
        var cache = new VoiceAudioCache(new VoiceOptions(), new MutableClock(Start));
        var uid = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        cache.Add(uid, owner, Audio(8));

        Assert.Null(cache.TryGet(uid, other));
        Assert.NotNull(cache.TryGet(uid, owner));
        Assert.Equal(1, cache.Count);
        Assert.Equal(8, cache.TotalBytes);
    }

    [Fact]
    public void TryGet_UnknownKey_ReturnsNull()
    {
        var cache = new VoiceAudioCache(new VoiceOptions(), new MutableClock(Start));

        Assert.Null(cache.TryGet(Guid.NewGuid(), Guid.NewGuid()));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void TryGet_WhenTtlElapsed_ReturnsNull_AndEvictExpiredRemovesIt()
    {
        var clock = new MutableClock(Start);
        var cache = new VoiceAudioCache(new VoiceOptions(), clock);
        var uid = Guid.NewGuid();
        var terminal = Guid.NewGuid();
        cache.Add(uid, terminal, Audio(10));

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.NotNull(cache.TryGet(uid, terminal));

        // now == ExpireAt：已过期（要求 now < ExpireAt）
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(cache.TryGet(uid, terminal));
        Assert.Equal(1, cache.EvictExpired());
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.TotalBytes);
        Assert.Equal(0, cache.EvictExpired());
    }

    [Fact]
    public void Add_EntryCountOverflow_EvictsEarliestExpireAtFirst()
    {
        var clock = new MutableClock(Start);
        var cache = new VoiceAudioCache(new VoiceOptions { AudioCacheMaxEntries = 2 }, clock);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var terminal = Guid.NewGuid();

        cache.Add(first, terminal, Audio(3));
        clock.Advance(TimeSpan.FromSeconds(1));
        cache.Add(second, terminal, Audio(4));
        clock.Advance(TimeSpan.FromSeconds(1));
        var added = cache.Add(third, terminal, Audio(5));

        Assert.NotNull(added);
        Assert.Equal(2, cache.Count);
        Assert.Null(cache.TryGet(first, terminal));
        Assert.NotNull(cache.TryGet(second, terminal));
        Assert.NotNull(cache.TryGet(third, terminal));
        Assert.Equal(9, cache.TotalBytes);
    }

    [Fact]
    public void Add_ByteOverflow_EvictsEarliestExpireAtUntilWithinLimit()
    {
        var clock = new MutableClock(Start);
        var cache = new VoiceAudioCache(new VoiceOptions { AudioCacheMaxBytes = 10 }, clock);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var third = Guid.NewGuid();
        var terminal = Guid.NewGuid();

        cache.Add(first, terminal, Audio(6));
        clock.Advance(TimeSpan.FromSeconds(1));
        cache.Add(second, terminal, Audio(4));
        Assert.Equal(10, cache.TotalBytes);
        Assert.Equal(2, cache.Count);

        clock.Advance(TimeSpan.FromSeconds(1));
        var added = cache.Add(third, terminal, Audio(3));

        Assert.NotNull(added);
        Assert.Equal(2, cache.Count);
        Assert.Equal(7, cache.TotalBytes); // 6 + 4 + 3 = 13 > 10 → 逐出最早到期的 first(6) → 7
        Assert.Null(cache.TryGet(first, terminal));
        Assert.NotNull(cache.TryGet(second, terminal));
        Assert.NotNull(cache.TryGet(third, terminal));
    }

    [Fact]
    public void Add_ExpiredEntries_DoNotCountAgainstCapacity()
    {
        var clock = new MutableClock(Start);
        var cache = new VoiceAudioCache(new VoiceOptions { AudioCacheMaxEntries = 1, AudioTtlSeconds = 10 }, clock);
        var expired = Guid.NewGuid();
        var live = Guid.NewGuid();
        var terminal = Guid.NewGuid();

        cache.Add(expired, terminal, Audio(4));
        clock.Advance(TimeSpan.FromSeconds(11)); // expired 已过期
        var added = cache.Add(live, terminal, Audio(5));

        Assert.NotNull(added);
        Assert.Equal(1, cache.Count);
        Assert.Equal(5, cache.TotalBytes);
        Assert.Null(cache.TryGet(expired, terminal));
        Assert.NotNull(cache.TryGet(live, terminal));
    }

    [Fact]
    public void Add_SingleEntryLargerThanMaxBytes_IsRejected_WithoutEvictingExisting()
    {
        var cache = new VoiceAudioCache(new VoiceOptions { AudioCacheMaxBytes = 10 }, new MutableClock(Start));
        var terminal = Guid.NewGuid();
        var existing = Guid.NewGuid();
        cache.Add(existing, terminal, Audio(5));

        var rejected = cache.Add(Guid.NewGuid(), terminal, Audio(11));

        Assert.Null(rejected);
        Assert.Equal(1, cache.Count);
        Assert.Equal(5, cache.TotalBytes);
        Assert.NotNull(cache.TryGet(existing, terminal));
    }

    [Fact]
    public void Add_SameCallLogUid_OverwritesEntry()
    {
        var cache = new VoiceAudioCache(new VoiceOptions(), new MutableClock(Start));
        var uid = Guid.NewGuid();
        var terminal = Guid.NewGuid();
        cache.Add(uid, terminal, Audio(4));

        var replacement = cache.Add(uid, terminal, Audio(7));

        Assert.NotNull(replacement);
        Assert.Equal(1, cache.Count);
        Assert.Equal(7, cache.TotalBytes);
        Assert.Same(replacement, cache.TryGet(uid, terminal));
    }

    [Fact]
    public void Add_ExplicitExpiresAt_OverridesTtl()
    {
        var clock = new MutableClock(Start);
        var cache = new VoiceAudioCache(new VoiceOptions(), clock);
        var uid = Guid.NewGuid();
        var terminal = Guid.NewGuid();

        var added = cache.Add(uid, terminal, Audio(4), Start.AddSeconds(5));

        Assert.NotNull(added);
        Assert.Equal(Start.AddSeconds(5), added!.ExpireAt);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.NotNull(cache.TryGet(uid, terminal));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(cache.TryGet(uid, terminal));
    }

    [Fact]
    public void Options_ClampMaxEntriesAndBytesToAtLeastOne()
    {
        var cache = new VoiceAudioCache(
            new VoiceOptions { AudioCacheMaxEntries = 0, AudioCacheMaxBytes = -5, AudioTtlSeconds = -1 },
            new MutableClock(Start));

        Assert.Equal(1, cache.MaxEntries);
        Assert.Equal(1, cache.MaxBytes);
        Assert.Equal(TimeSpan.Zero, cache.Ttl);
    }

    [Fact]
    public void Defaults_Are16Entries_16Mb_60Seconds()
    {
        var cache = new VoiceAudioCache(new VoiceOptions(), new MutableClock(Start));

        Assert.Equal(16, cache.MaxEntries);
        Assert.Equal(16777216, cache.MaxBytes);
        Assert.Equal(TimeSpan.FromSeconds(60), cache.Ttl);
    }

    private static TtsAudio Audio(int size, int durationMs = 3183, string contentType = "audio/wav")
        => new(contentType, Enumerable.Range(0, size).Select(i => (byte)(i % 251)).ToArray(), durationMs, "LocalSapi");
}
