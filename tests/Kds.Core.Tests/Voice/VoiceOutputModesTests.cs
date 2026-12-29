using Kds.Core.Voice;
using Xunit;

namespace Kds.Core.Tests.Voice;

/// <summary>
/// <see cref="VoiceOutputModes"/>：<c>StoreConfig.VoiceOutput</c> 归一化（设计 <c>docs/Design/voice-screen-playback.md</c>
/// §4.1 ④ / §7 B38）：去空白 + 忽略大小写只认 <c>Screen</c>/<c>Master</c>，其它值按 <c>Screen</c> 跑。
/// </summary>
public sealed class VoiceOutputModesTests
{
    [Theory]
    [InlineData("Screen", "Screen")]
    [InlineData("screen", "Screen")]
    [InlineData("SCREEN", "Screen")]
    [InlineData(" Screen ", "Screen")]
    [InlineData("Master", "Master")]
    [InlineData("master", "Master")]
    [InlineData("MASTER", "Master")]
    [InlineData(" master ", "Master")]
    public void Normalize_valid_values_are_case_insensitive_and_trimmed(string raw, string expected)
    {
        Assert.Equal(expected, VoiceOutputModes.Normalize(raw));
        Assert.True(VoiceOutputModes.IsValid(raw));
    }

    [Theory]
    [InlineData("both")]
    [InlineData("Both")]
    [InlineData("speaker")]
    [InlineData("Screenx")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Normalize_invalid_values_fall_back_to_Screen(string? raw)
    {
        Assert.Equal(VoiceOutputModes.Screen, VoiceOutputModes.Normalize(raw));
        Assert.False(VoiceOutputModes.IsValid(raw));
    }

    [Fact]
    public void Constants_match_design_wire_values()
    {
        Assert.Equal("Screen", VoiceOutputModes.Screen);
        Assert.Equal("Master", VoiceOutputModes.Master);
    }
}
