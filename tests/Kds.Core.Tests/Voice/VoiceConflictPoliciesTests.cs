using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceConflictPolicies"/>：<c>TerminalConfig.VoiceConflictPolicy</c> 值域与归一化
/// （设计 <c>docs/Design/voice-playback-conflict-policy.md</c> §4.2 / §4.2 P1–P3 / §7 B15）。
/// </summary>
public sealed class VoiceConflictPoliciesTests
{
    [Theory]
    [InlineData("Queue", "Queue")]
    [InlineData("queue", "Queue")]
    [InlineData("QUEUE", "Queue")]
    [InlineData(" Queue ", "Queue")]
    [InlineData("Preempt", "Preempt")]
    [InlineData("preempt", "Preempt")]
    [InlineData("PREEMPT", "Preempt")]
    [InlineData(" preempt ", "Preempt")]
    public void Normalize_valid_values_are_case_insensitive_and_trimmed(string raw, string expected)
    {
        Assert.Equal(expected, VoiceConflictPolicies.Normalize(raw));
        Assert.True(VoiceConflictPolicies.IsValid(raw));
    }

    [Theory]
    [InlineData("Interrupt")]
    [InlineData("interrupt")]
    [InlineData("Both")]
    [InlineData("Queuex")]
    [InlineData("Preempt1")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Normalize_invalid_values_fall_back_to_Queue(string? raw)
    {
        Assert.Equal(VoiceConflictPolicies.Queue, VoiceConflictPolicies.Normalize(raw));
        Assert.False(VoiceConflictPolicies.IsValid(raw));
    }

    [Fact]
    public void Constants_match_design_wire_values()
    {
        // P3：常量值大小写写死 Queue / Preempt
        Assert.Equal("Queue", VoiceConflictPolicies.Queue);
        Assert.Equal("Preempt", VoiceConflictPolicies.Preempt);
    }

    [Fact]
    public void Normalize_is_idempotent_for_valid_outputs()
    {
        // P1：Normalize 是唯一读取口径，归一化结果再归一化不变
        foreach (var raw in new[] { "Queue", "queue", " Preempt ", "PREEMPT", "Interrupt", "", null })
        {
            var once = VoiceConflictPolicies.Normalize(raw);
            Assert.Equal(once, VoiceConflictPolicies.Normalize(once));
            Assert.True(VoiceConflictPolicies.IsValid(once));
        }
    }
}
