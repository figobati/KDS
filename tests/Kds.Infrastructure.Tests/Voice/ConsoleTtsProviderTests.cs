namespace Kds.Infrastructure.Tests.Voice;

using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Voice;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// <see cref="ConsoleTtsProvider"/>（设计 §3.2 / T3 / T5 / B24）：只写日志不出声，不报错。
/// </summary>
public sealed class ConsoleTtsProviderTests
{
    [Fact]
    public void Name_IsConsole()
    {
        var provider = new ConsoleTtsProvider(new ListLogger<ConsoleTtsProvider>());

        Assert.Equal("Console", provider.Name);
        Assert.Equal(ConsoleTtsProvider.ProviderName, provider.Name);
    }

    [Fact]
    public async Task T5_Speak_WritesExactlyOneInformationLog_WithLangVolumeRateTextAndCallLogUid_AndReturnsTrue()
    {
        var logger = new ListLogger<ConsoleTtsProvider>();
        var provider = new ConsoleTtsProvider(logger);
        var callLogUid = Guid.NewGuid();

        var result = await provider.SpeakAsync(
            new TtsRequest("A05桌，菜品已好", "zh-CN", 80, -2, "KitchenSpeaker", callLogUid),
            CancellationToken.None);

        Assert.True(result);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("[TTS/Console]", entry.Message);
        Assert.Contains("lang=zh-CN", entry.Message);
        Assert.Contains("volume=80", entry.Message);
        Assert.Contains("rate=-2", entry.Message);
        Assert.Contains("text=A05桌，菜品已好", entry.Message);
        Assert.Contains($"callLogUid={callLogUid}", entry.Message);
    }

    [Fact]
    public async Task B24_DefaultPath_NeverThrows_AndLogsVerbatimText_NoSsmlProcessing()
    {
        var logger = new ListLogger<ConsoleTtsProvider>();
        var provider = new ConsoleTtsProvider(logger);
        const string text = "<speak version=\"1.0\">{TableNo} & 特辣 </speak>";

        var result = await provider.SpeakAsync(new TtsRequest(text, "zh-CN"), CancellationToken.None);

        Assert.True(result);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains(text, entry.Message);
        Assert.DoesNotContain(logger.Entries, item => item.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task T3_CancelledToken_ReturnsFalse_WithoutWritingAnyLog()
    {
        var logger = new ListLogger<ConsoleTtsProvider>();
        var provider = new ConsoleTtsProvider(logger);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await provider.SpeakAsync(new TtsRequest("A05桌，菜品已好", "zh-CN"), cts.Token);

        Assert.False(result);
        Assert.Empty(logger.Entries);
    }

    [Fact]
    public async Task Speak_NullRequest_ThrowsArgumentNullException()
    {
        var provider = new ConsoleTtsProvider(new ListLogger<ConsoleTtsProvider>());

        await Assert.ThrowsAsync<ArgumentNullException>(() => provider.SpeakAsync(null!, CancellationToken.None));
    }
}
