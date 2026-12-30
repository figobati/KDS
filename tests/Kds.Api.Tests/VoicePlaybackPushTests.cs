namespace Kds.Api.Tests;

using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

/// <summary>
/// <c>VoicePlay</c> 推送契约（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6 S6 / §4.7 / §10 V8）：
/// 真宿主 + 真 SignalR：只到目标屏组（同组外屏 0 条）、载荷 PascalCase 逐字段、在线口径接 TerminalPresenceService。
/// </summary>
public sealed class VoicePlaybackPushTests
{
    [Fact]
    public async Task VoicePlay_push_reaches_only_the_target_screen_group_with_pascal_case_payload()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var target = terminals.Items.Single(item => item.TerminalCode == "SCR-COOK-01");
        var other = terminals.Items.Single(item => item.TerminalCode == "SCR-PREP-01");

        await using var targetClient = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, target.Uid);
        await using var otherClient = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, other.Uid);

        // 在线口径 = TerminalPresenceService（真适配器，不是 Null 兜底）
        var presence = host.Services.GetRequiredService<IVoiceScreenPresence>();
        Assert.IsNotType<NullVoiceScreenPresence>(presence);
        Assert.True(presence.IsOnline(target.Uid));
        Assert.True(presence.IsOnline(other.Uid));
        Assert.False(presence.IsOnline(Guid.NewGuid()));

        var publisher = host.Services.GetRequiredService<IVoicePlayPublisher>();
        Assert.IsNotType<NullVoicePlayPublisher>(publisher);

        var callLogUid = Guid.NewGuid();
        var dto = new VoicePlayDto(
            callLogUid,
            "A05桌，菜品已好",
            "zh-CN",
            $"/api/Terminal/{target.Uid:D}/Voice/Audio/{callLogUid:D}",
            "audio/wav",
            3183,
            88,
            2,
            new DateTimeOffset(2026, 12, 29, 12, 1, 0, TimeSpan.FromHours(8)),
            "Preempt");

        await publisher.PublishAsync(target.Uid, dto);

        var frame = await targetClient.WaitForInvocationAsync("VoicePlay", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);

        using var document = JsonDocument.Parse(frame!);
        Assert.Equal("VoicePlay", document.RootElement.GetProperty("target").GetString());
        var arguments = document.RootElement.GetProperty("arguments");
        Assert.Equal(1, arguments.GetArrayLength());
        var payload = arguments[0];

        // 载荷字段名 PascalCase 逐字（SignalR JSON PropertyNamingPolicy = null）
        var names = payload.EnumerateObject().Select(property => property.Name).ToArray();
        Assert.Equal(
            ["CallLogUid", "Text", "Lang", "AudioUrl", "ContentType", "DurationMs", "Volume", "RepeatCount", "ExpireAt", "ConflictPolicy"],
            names);
        Assert.Equal(callLogUid.ToString(), payload.GetProperty("CallLogUid").GetString());
        Assert.Equal("A05桌，菜品已好", payload.GetProperty("Text").GetString());
        Assert.Equal("zh-CN", payload.GetProperty("Lang").GetString());
        Assert.Equal($"/api/Terminal/{target.Uid:D}/Voice/Audio/{callLogUid:D}", payload.GetProperty("AudioUrl").GetString());
        Assert.Equal("audio/wav", payload.GetProperty("ContentType").GetString());
        Assert.Equal(3183, payload.GetProperty("DurationMs").GetInt32());
        Assert.Equal(88, payload.GetProperty("Volume").GetInt32());
        Assert.Equal(2, payload.GetProperty("RepeatCount").GetInt32());
        Assert.Equal(dto.ExpireAt, payload.GetProperty("ExpireAt").GetDateTimeOffset());
        Assert.Equal("Preempt", payload.GetProperty("ConflictPolicy").GetString());

        // 同组外屏 0 条（不广播其它屏）
        Assert.Null(await otherClient.WaitForInvocationAsync("VoicePlay", TimeSpan.FromMilliseconds(800)));
    }

    [Fact]
    public async Task Host_registers_voice_audio_cache_and_ack_tracker_as_singletons_with_appsettings_defaults()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var cache = host.Services.GetRequiredService<VoiceAudioCache>();
        Assert.Same(cache, host.Services.GetRequiredService<VoiceAudioCache>());
        Assert.Equal(16, cache.MaxEntries);
        Assert.Equal(16777216, cache.MaxBytes);
        Assert.Equal(TimeSpan.FromSeconds(60), cache.Ttl);

        var tracker = host.Services.GetRequiredService<VoiceAckTracker>();
        Assert.Same(tracker, host.Services.GetRequiredService<VoiceAckTracker>());

        var options = host.Services.GetRequiredService<VoiceOptions>();
        Assert.Equal(60, options.AudioTtlSeconds);
        Assert.Equal(16, options.AudioCacheMaxEntries);
        Assert.Equal(16777216, options.AudioCacheMaxBytes);
        Assert.Equal(15, options.ScreenAckTimeoutSeconds);
    }

    [Fact]
    public async Task Host_screen_job_without_synthesizer_provider_marks_failed_no_tts()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var target = terminals.Items.Single(item => item.TerminalCode == "SCR-COOK-01");

        var callLogUid = Guid.NewGuid();
        await using (var db = host.CreateDbContext())
        {
            db.CallLogs.Add(new CallLog
            {
                Uid = callLogUid,
                StoreId = host.Options.StoreId,
                TriggerSource = "Manual",
                RenderedText = "A05桌，菜品已好",
                TemplateKind = "Call",
                Lang = "zh-CN",
                TtsProvider = "Console",
                SpeakResult = "Skipped",
                BusinessDate = new DateOnly(2026, 12, 29),
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var dispatcher = host.Services.GetServices<IHostedService>().OfType<VoiceDispatchService>().Single();
        await dispatcher.ProcessJobAsync(new VoiceJob(
            callLogUid,
            "A05桌，菜品已好",
            "zh-CN",
            100,
            0,
            null,
            1,
            "Console",
            "Screen",
            target.Uid));

        await using (var db = host.CreateDbContext())
        {
            var row = await db.CallLogs.AsNoTracking().SingleAsync(log => log.Uid == callLogUid);
            Assert.Equal(VoiceSpeakResults.Failed, row.SpeakResult);
            Assert.Equal(VoiceErrorMessages.NoTts, row.ErrorMessage);
        }
    }
}
