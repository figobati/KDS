namespace Kds.Infrastructure.Tests.Voice;

using Kds.Infrastructure.Voice;
using Xunit;

/// <summary>
/// <see cref="VoiceAckTracker"/>（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6 / §10 V6）：
/// 可控时钟超时、并发 <c>TryComplete</c> 单次命中、重复 <c>Register</c> 覆盖、跨屏拒绝。
/// </summary>
public sealed class VoiceAckTrackerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 12, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void Register_ThenTryComplete_ReturnsTrueOnce_ThenFalse()
    {
        var clock = new MutableClock(Start);
        var tracker = new VoiceAckTracker(clock);
        var uid = Guid.NewGuid();
        var terminal = Guid.NewGuid();

        var registered = tracker.Register(uid, terminal, Start.AddSeconds(18));
        Assert.Equal(1, tracker.Count);
        Assert.Equal(Start, registered.RegisteredAt);

        Assert.True(tracker.TryComplete(uid, terminal, out var completed));
        Assert.Equal(uid, completed.CallLogUid);
        Assert.Equal(terminal, completed.TerminalId);
        Assert.Equal(Start.AddSeconds(18), completed.Deadline);
        Assert.Equal(0, tracker.Count);

        Assert.False(tracker.TryComplete(uid, terminal, out var second));
        Assert.Null(second);
    }

    [Fact]
    public void TryComplete_CrossScreen_ReturnsFalse_AndKeepsEntry()
    {
        var tracker = new VoiceAckTracker(new MutableClock(Start));
        var uid = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        tracker.Register(uid, owner, Start.AddSeconds(15));

        Assert.False(tracker.TryComplete(uid, other, out var rejected));
        Assert.Null(rejected);
        Assert.Equal(1, tracker.Count);

        Assert.True(tracker.TryComplete(uid, owner, out _));
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void TryComplete_UnknownKey_ReturnsFalse()
    {
        var tracker = new VoiceAckTracker(new MutableClock(Start));

        Assert.False(tracker.TryComplete(Guid.NewGuid(), Guid.NewGuid(), out _));
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void Register_SameKey_OverwritesDeadlineAndTerminal()
    {
        var clock = new MutableClock(Start);
        var tracker = new VoiceAckTracker(clock);
        var uid = Guid.NewGuid();
        var firstTerminal = Guid.NewGuid();
        var secondTerminal = Guid.NewGuid();

        tracker.Register(uid, firstTerminal, Start.AddSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(2));
        tracker.Register(uid, secondTerminal, Start.AddSeconds(30));

        Assert.Equal(1, tracker.Count);
        Assert.False(tracker.TryComplete(uid, firstTerminal, out _)); // 旧屏不再命中
        Assert.Equal(1, tracker.Count);

        Assert.True(tracker.TryComplete(uid, secondTerminal, out var completed));
        Assert.Equal(Start.AddSeconds(30), completed.Deadline);
        Assert.Equal(Start.AddSeconds(2), completed.RegisteredAt);
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void Expire_ReturnsOnlyDueEntries_OrderedByDeadline_AndRemovesThem()
    {
        var clock = new MutableClock(Start);
        var tracker = new VoiceAckTracker(clock);
        var late = Guid.NewGuid();
        var early = Guid.NewGuid();
        var future = Guid.NewGuid();
        var terminal = Guid.NewGuid();

        tracker.Register(late, terminal, Start.AddSeconds(20));
        tracker.Register(early, terminal, Start.AddSeconds(10));
        tracker.Register(future, terminal, Start.AddSeconds(60));

        Assert.Empty(tracker.Expire(Start.AddSeconds(9)));

        var due = tracker.Expire(Start.AddSeconds(20)); // deadline <= now
        Assert.Equal([early, late], due.Select(entry => entry.CallLogUid));
        Assert.Equal(1, tracker.Count);
        Assert.Equal(future, Assert.Single(tracker.Expire(Start.AddSeconds(60))).CallLogUid);
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void Expire_WhenNothingDue_ReturnsEmpty_AndKeepsEntries()
    {
        var tracker = new VoiceAckTracker(new MutableClock(Start));
        tracker.Register(Guid.NewGuid(), Guid.NewGuid(), Start.AddSeconds(15));

        Assert.Empty(tracker.Expire(Start));
        Assert.Equal(1, tracker.Count);
    }

    [Fact]
    public async Task ConcurrentTryComplete_ExactlyOneSucceeds()
    {
        var tracker = new VoiceAckTracker(new MutableClock(Start));
        var uid = Guid.NewGuid();
        var terminal = Guid.NewGuid();
        tracker.Register(uid, terminal, Start.AddSeconds(15));

        var wins = 0;
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 32)
            .Select(index => Task.Run(async () =>
            {
                await startGate.Task.ConfigureAwait(false);
                if (tracker.TryComplete(uid, terminal, out _))
                {
                    Interlocked.Increment(ref wins);
                }
            }))
            .ToArray();

        startGate.SetResult();
        await Task.WhenAll(tasks);

        Assert.Equal(1, wins);
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public void DefaultConstructor_UsesSystemClock()
    {
        var tracker = new VoiceAckTracker();
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        var registered = tracker.Register(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddSeconds(15));
        var after = DateTimeOffset.UtcNow.AddSeconds(1);

        Assert.InRange(registered.RegisteredAt, before, after);
    }
}
