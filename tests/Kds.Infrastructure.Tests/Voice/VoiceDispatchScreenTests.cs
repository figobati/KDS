namespace Kds.Infrastructure.Tests.Voice;

using System.Text.Json;
using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Voice;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// <see cref="VoiceDispatchService"/> Screen 分支（设计 <c>docs/Design/voice-screen-playback.md</c> §4.6 S1–S7 / §4.7 / §10 V6 V8）：
/// 合成（Volume: 0）→ 缓存 → 离线判定 → 只推目标屏组 → 登记回执 → 1 s 扫描超时；Master 分支不回归。
/// </summary>
public sealed class VoiceDispatchScreenTests
{
    [Fact]
    public async Task Screen_Online_SynthesizesCachesPushesToTargetOnly_AndRegistersAck()
    {
        using var db = await CreateDbAsync();
        var clock = new MutableClock(VoiceTestData.Now);
        var synth = new RecordingTtsSynthesizer();
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        var other = Guid.NewGuid();
        presence.SetOnline(target);
        presence.SetOnline(other); // 同组外屏也在线，断言不推它
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], clock, presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));
        var job = VoiceTestData.ScreenJob(uid, target, repeatCount: 2, text: "A05桌，菜品已好", lang: "zh-CN", volume: 88, rate: -3);

        await host.Service.ProcessJobAsync(job);

        // S2：合成一次；Volume 恒 0（不参与合成）；Rate 透传；OutputDevice 置空
        Assert.Equal(1, synth.SynthCount);
        Assert.Equal(0, synth.SpeakCount);
        var request = Assert.Single(synth.Requests);
        Assert.Equal(new TtsRequest("A05桌，菜品已好", "zh-CN", 0, -3, null, uid), request);

        // S4：入缓存（归属屏 = 目标屏；ExpireAt = now + AudioTtlSeconds）
        var cached = host.AudioCache.TryGet(uid, target);
        Assert.NotNull(cached);
        Assert.Equal([0x52, 0x49, 0x46, 0x46, 0x01, 0x02], cached!.Bytes);
        Assert.Equal("audio/wav", cached.ContentType);
        Assert.Equal(3183, cached.DurationMs);
        Assert.Equal(VoiceTestData.Now, cached.CreatedAt);
        Assert.Equal(VoiceTestData.Now.AddSeconds(60), cached.ExpireAt);
        Assert.Null(host.AudioCache.TryGet(uid, other)); // 跨屏 null

        // S5/S6：只推目标屏组（同组外屏 0 条）；载荷 §4.7 逐字段
        var sent = Assert.Single(publisher.Published);
        Assert.Equal(target, sent.TerminalId);
        Assert.DoesNotContain(publisher.Published, item => item.TerminalId == other);
        Assert.Equal(
            new VoicePlayDto(
                uid,
                "A05桌，菜品已好",
                "zh-CN",
                $"/api/Terminal/{target:D}/Voice/Audio/{uid:D}",
                "audio/wav",
                3183,
                88,
                2,
                VoiceTestData.Now.AddSeconds(60)),
            sent.Dto);

        // S7：登记待回执；deadline = now + 18s（max(15, 2 × (4 + 5)) = 18）
        Assert.Equal(1, host.AckTracker.Count);
        Assert.Empty(host.AckTracker.Expire(VoiceTestData.Now.AddSeconds(17)));
        var ack = Assert.Single(host.AckTracker.Expire(VoiceTestData.Now.AddSeconds(18)));
        Assert.Equal(uid, ack.CallLogUid);
        Assert.Equal(target, ack.TerminalId);
        Assert.Equal(VoiceTestData.Now.AddSeconds(18), ack.Deadline);
        Assert.Equal(VoiceTestData.Now, ack.RegisteredAt);

        // 回执到位前：行保持「待播」（Skipped + SkipReason NULL + ErrorMessage NULL）
        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Skipped, row!.SpeakResult);
        Assert.Null(row.SkipReason);
        Assert.Null(row.ErrorMessage);
    }

    [Fact]
    public async Task Screen_RepeatCountAndVolume_AreClampedInDto_AndSynthesizedOnlyOnce()
    {
        using var db = await CreateDbAsync();
        var synth = new RecordingTtsSynthesizer();
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], new MutableClock(VoiceTestData.Now), presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target, repeatCount: 9, volume: 250));

        Assert.Equal(1, synth.SynthCount); // 重复次数语义 = 屏端同一音频重复 N 次，不是合成 N 次
        var dto = Assert.Single(publisher.Published).Dto;
        Assert.Equal(100, dto.Volume);
        Assert.Equal(5, dto.RepeatCount);

        // 负音量与 0 次重复 → 夹紧 0 / 1
        var secondUid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(secondUid));
        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(secondUid, target, repeatCount: 0, volume: -5));
        Assert.Equal(2, synth.SynthCount);
        var second = publisher.Published[1].Dto;
        Assert.Equal(0, second.Volume);
        Assert.Equal(1, second.RepeatCount);
    }

    [Fact]
    public async Task Screen_Offline_MarksFailed_ScreenOffline_DoesNotPush_AndKeepsCacheEntry()
    {
        using var db = await CreateDbAsync();
        var synth = new RecordingTtsSynthesizer();
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid(); // 未登记在线 → IsOnline == false
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], new MutableClock(VoiceTestData.Now), presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target));

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal(VoiceErrorMessages.ScreenOffline, row.ErrorMessage);
        Assert.Equal("LocalSapi", row.TtsProvider);
        Assert.Empty(publisher.Published);
        Assert.Equal(0, host.AckTracker.Count);
        Assert.Equal(1, synth.SynthCount);
        Assert.NotNull(host.AudioCache.TryGet(uid, target)); // S4 在 S5 前（按设计顺序）：已入缓存
    }

    [Fact]
    public async Task Screen_SynthesisTimeout_MarksFailed_Timeout_NoCacheNoPush()
    {
        using var db = await CreateDbAsync();
        var synth = new RecordingTtsSynthesizer("LocalSapi", async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return RecordingTtsSynthesizer.DefaultAudio();
        });
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(
            db,
            new VoiceOptions { SpeakTimeoutSeconds = 1 },
            [synth],
            new MutableClock(VoiceTestData.Now),
            presence,
            publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target));

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal(VoiceErrorMessages.Timeout, row.ErrorMessage);
        Assert.Equal(0, host.AudioCache.Count);
        Assert.Empty(publisher.Published);
        Assert.Equal(0, host.AckTracker.Count);
    }

    [Fact]
    public async Task Screen_SynthesisException_MarksFailed_WithFirstLine()
    {
        using var db = await CreateDbAsync();
        var synth = new RecordingTtsSynthesizer("LocalSapi", (_, _) =>
            Task.FromException<TtsAudio>(new InvalidOperationException("TtsVoiceUnavailable:en-US\n   详细堆栈行（只取首行）")));
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], new MutableClock(VoiceTestData.Now), presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target));

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal("TtsVoiceUnavailable:en-US", row.ErrorMessage);
        Assert.Equal(0, host.AudioCache.Count);
        Assert.Empty(publisher.Published);
        Assert.Equal(0, host.AckTracker.Count);
    }

    [Fact]
    public async Task Screen_AudioTooLarge_MarksFailed_AudioTooLarge_NoCacheNoPush()
    {
        using var db = await CreateDbAsync();
        var synth = new RecordingTtsSynthesizer("LocalSapi", (_, _) =>
            Task.FromResult(RecordingTtsSynthesizer.DefaultAudio(bytes: [1, 2, 3, 4, 5])));
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(
            db,
            new VoiceOptions { AudioCacheMaxBytes = 4 },
            [synth],
            new MutableClock(VoiceTestData.Now),
            presence,
            publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target));

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal(VoiceErrorMessages.AudioTooLarge, row.ErrorMessage);
        Assert.Equal(0, host.AudioCache.Count);
        Assert.Equal(0, host.AudioCache.TotalBytes);
        Assert.Empty(publisher.Published);
        Assert.Equal(0, host.AckTracker.Count);
    }

    [Fact]
    public async Task Screen_ProviderWithoutSynthesizer_MarksFailed_NoTts()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi"); // 只实现 ITtsProvider，不实现 ITtsSynthesizer
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [provider], new MutableClock(VoiceTestData.Now), presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target));

        Assert.Equal(0, provider.CallCount);
        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal(VoiceErrorMessages.NoTts, row.ErrorMessage);
        Assert.Empty(publisher.Published);
        Assert.Equal(0, host.AudioCache.Count);
        Assert.Equal(0, host.AckTracker.Count);
    }

    [Fact]
    public async Task Screen_MissingTarget_MarksFailed_ScreenTargetMissing_WithoutSynthesizing()
    {
        using var db = await CreateDbAsync();
        var synth = new RecordingTtsSynthesizer();
        var publisher = new RecordingVoicePlayPublisher();
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], new MutableClock(VoiceTestData.Now), new FakeVoiceScreenPresence(), publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));
        var job = new VoiceJob(uid, "A05桌，菜品已好", "zh-CN", 100, 0, null, 1, "LocalSapi", "Screen", null);

        await host.Service.ProcessJobAsync(job);

        Assert.Equal(0, synth.SynthCount);
        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal(VoiceErrorMessages.ScreenTargetMissing, row.ErrorMessage);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task Screen_PushFailure_MarksFailed_ScreenPushFailed_AndDoesNotRegisterAck()
    {
        using var db = await CreateDbAsync();
        var synth = new RecordingTtsSynthesizer();
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher { OnPublish = (_, _) => new InvalidOperationException("hub down") };
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], new MutableClock(VoiceTestData.Now), presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target));

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal(VoiceErrorMessages.ScreenPushFailed, row.ErrorMessage);
        Assert.Equal(0, host.AckTracker.Count);
        Assert.NotNull(host.AudioCache.TryGet(uid, target));
        Assert.Contains(host.Log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("VoicePlay 推送失败"));
    }

    [Fact]
    public async Task Screen_UnAcked_ClockAdvancesPastDeadline_BackgroundScanMarksFailed_ScreenAckTimeout()
    {
        using var db = await CreateDbAsync();
        var clock = new MutableClock(VoiceTestData.Now);
        var synth = new RecordingTtsSynthesizer();
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], clock, presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.StartAsync(CancellationToken.None);
        Assert.True(host.Queue.TryEnqueue(VoiceTestData.ScreenJob(uid, target)));
        await VoiceTestWait.UntilAsync(() => Task.FromResult(publisher.Published.Count == 1));
        Assert.Equal(1, host.AckTracker.Count);
        Assert.Equal(VoiceSpeakResults.Skipped, (await db.ReadCallLogAsync(uid))!.SpeakResult);

        // 未 Ack：推进时钟到 deadline（duration 3183ms, repeat 1 → max(15, 9) = 15s）
        clock.Advance(TimeSpan.FromSeconds(15));
        await VoiceTestWait.UntilAsync(
            async () => (await db.ReadCallLogAsync(uid))!.SpeakResult == VoiceSpeakResults.Failed,
            TimeSpan.FromSeconds(6));

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceErrorMessages.ScreenAckTimeout, row!.ErrorMessage);
        Assert.Equal("LocalSapi", row.TtsProvider);
        Assert.Equal(0, host.AckTracker.Count);
        Assert.Contains(host.Log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("屏端回执超时"));
    }

    [Fact]
    public async Task Screen_AckCompletedBeforeDeadline_IsNotTimedOutByScan()
    {
        using var db = await CreateDbAsync();
        var clock = new MutableClock(VoiceTestData.Now);
        var synth = new RecordingTtsSynthesizer();
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], clock, presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target));
        Assert.Equal(1, host.AckTracker.Count);
        Assert.True(host.AckTracker.TryComplete(uid, target, out _));

        clock.Advance(TimeSpan.FromSeconds(120));
        var updated = await host.Service.ScanAckTimeoutsAsync();

        Assert.Equal(0, updated);
        Assert.Equal(0, host.AckTracker.Count);
        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Skipped, row!.SpeakResult);
        Assert.Null(row.ErrorMessage);
    }

    [Fact]
    public async Task Screen_AckTimeoutScan_OnlyTouchesPendingRows_NeverOverwritesFinalOrSkippedReasonRows()
    {
        using var db = await CreateDbAsync();
        var clock = new MutableClock(VoiceTestData.Now);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [], clock);
        var terminal = Guid.NewGuid();
        var success = VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Success, ttsProvider: "LocalSapi");
        var failed = VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Failed, errorMessage: "PlayError", ttsProvider: "LocalSapi");
        var quiet = VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Skipped, skipReason: VoiceSkipReasons.QuietHours, ttsProvider: null);
        var pending = VoiceTestData.CallLog(Guid.NewGuid());
        foreach (var row in new[] { success, failed, quiet, pending })
        {
            await db.AddCallLogAsync(row);
            host.AckTracker.Register(row.Uid, terminal, VoiceTestData.Now.AddSeconds(-1)); // 已到期
        }

        var updated = await host.Service.ScanAckTimeoutsAsync();

        Assert.Equal(1, updated);
        var successAfter = await db.ReadCallLogAsync(success.Uid);
        Assert.Equal(VoiceSpeakResults.Success, successAfter!.SpeakResult);
        Assert.Null(successAfter.ErrorMessage);
        var failedAfter = await db.ReadCallLogAsync(failed.Uid);
        Assert.Equal(VoiceSpeakResults.Failed, failedAfter!.SpeakResult);
        Assert.Equal("PlayError", failedAfter.ErrorMessage);
        var quietAfter = await db.ReadCallLogAsync(quiet.Uid);
        Assert.Equal(VoiceSpeakResults.Skipped, quietAfter!.SpeakResult);
        Assert.Equal(VoiceSkipReasons.QuietHours, quietAfter.SkipReason);
        Assert.Null(quietAfter.ErrorMessage);
        var pendingAfter = await db.ReadCallLogAsync(pending.Uid);
        Assert.Equal(VoiceSpeakResults.Failed, pendingAfter!.SpeakResult);
        Assert.Equal(VoiceErrorMessages.ScreenAckTimeout, pendingAfter.ErrorMessage);
        Assert.Equal("LocalSapi", pendingAfter.TtsProvider); // INSERT 时已填，扫描不回填该列
    }

    [Theory]
    [InlineData(1, 3183, 15)]
    [InlineData(2, 3183, 18)]
    [InlineData(5, 3183, 45)]
    [InlineData(1, 0, 15)]
    [InlineData(2, 0, 30)]
    [InlineData(5, 0, 75)]
    [InlineData(1, -100, 15)]
    [InlineData(1, 1000, 15)]
    [InlineData(2, 1000, 15)]
    [InlineData(3, 1000, 18)]
    [InlineData(2, 2000, 15)]
    [InlineData(2, 2001, 16)]
    [InlineData(5, 60000, 120)]
    public async Task AckTimeout_Formula_MatchesDesign(int repeatCount, int durationMs, int expectedSeconds)
    {
        using var db = await CreateDbAsync();
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions());

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), host.Service.ComputeAckTimeout(repeatCount, durationMs));
    }

    [Fact]
    public async Task AckTimeout_UsesConfiguredFloor_WhenAboveComputedRepeatDuration()
    {
        using var db = await CreateDbAsync();
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions { ScreenAckTimeoutSeconds = 20 });

        Assert.Equal(TimeSpan.FromSeconds(20), host.Service.ComputeAckTimeout(1, 1000));
        Assert.Equal(TimeSpan.FromSeconds(20), host.Service.ComputeAckTimeout(2, 3183)); // max(20, 18)
        Assert.Equal(TimeSpan.FromSeconds(120), host.Service.ComputeAckTimeout(5, 60000)); // 上限 120
    }

    [Fact]
    public async Task MasterMode_DoesNotSynthesizeCacheRegisterOrPublish()
    {
        using var db = await CreateDbAsync();
        var clock = new MutableClock(VoiceTestData.Now);
        var synth = new RecordingTtsSynthesizer(); // 同时实现 ITtsProvider（SpeakAsync 恒 true）
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], clock, presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));
        var job = new VoiceJob(uid, "A05桌，菜品已好", "zh-CN", 100, 0, null, 2, "LocalSapi", "Master", target);

        await host.Service.ProcessJobAsync(job);

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Success, row!.SpeakResult);
        Assert.Null(row.ErrorMessage);
        Assert.Equal(2, synth.SpeakCount); // Master 旧路径：重复次数 = 本机出声次数
        Assert.Equal(0, synth.SynthCount);
        Assert.Equal(0, host.AudioCache.Count);
        Assert.Equal(0, host.AckTracker.Count);
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task Screen_ShutdownDuringSynthesis_LeavesRowPending_NeverRecordsTimeout()
    {
        using var db = await CreateDbAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var synth = new RecordingTtsSynthesizer("LocalSapi", async (_, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            return RecordingTtsSynthesizer.DefaultAudio();
        });
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(
            db,
            new VoiceOptions { SpeakTimeoutSeconds = 10 },
            [synth],
            new MutableClock(VoiceTestData.Now),
            presence,
            publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));
        using var stopping = new CancellationTokenSource();

        var processing = host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target), stopping.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        stopping.Cancel();
        await processing;

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Skipped, row!.SpeakResult);
        Assert.Null(row.SkipReason);
        Assert.Null(row.ErrorMessage);
        Assert.Equal(0, host.AudioCache.Count);
        Assert.Empty(publisher.Published);
        Assert.Equal(0, host.AckTracker.Count);
    }

    [Fact]
    public void VoicePlayDto_SerializesWithPascalCaseFieldNamesExactlyPerDesign()
    {
        var dto = new VoicePlayDto(
            Guid.Parse("c0a1e2f3-0000-0000-0000-000000000001"),
            "A05桌，菜品已好",
            "zh-CN",
            "/api/Terminal/3f0a0000-0000-0000-0000-000000000002/Voice/Audio/c0a1e2f3-0000-0000-0000-000000000001",
            "audio/wav",
            3183,
            100,
            2,
            new DateTimeOffset(2026, 12, 29, 12, 1, 0, TimeSpan.FromHours(8)));

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(dto));
        var names = document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();

        Assert.Equal(
            ["CallLogUid", "Text", "Lang", "AudioUrl", "ContentType", "DurationMs", "Volume", "RepeatCount", "ExpireAt", "ConflictPolicy"],
            names);
        Assert.Equal("audio/wav", document.RootElement.GetProperty("ContentType").GetString());
        Assert.Equal(3183, document.RootElement.GetProperty("DurationMs").GetInt32());
        Assert.Equal(100, document.RootElement.GetProperty("Volume").GetInt32());
        Assert.Equal(2, document.RootElement.GetProperty("RepeatCount").GetInt32());
        Assert.Equal("Queue", document.RootElement.GetProperty("ConflictPolicy").GetString());
    }

    [Fact]
    public async Task Screen_PreemptJob_PublishesVoicePlayDtoWithPreemptConflictPolicy()
    {
        using var db = await CreateDbAsync();
        var synth = new RecordingTtsSynthesizer();
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], new MutableClock(VoiceTestData.Now), presence, publisher);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        // 缺省 Job（ConflictPolicy 未传 = Queue）→ dto Queue
        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target));
        Assert.Equal("Queue", Assert.Single(publisher.Published).Dto.ConflictPolicy);

        // Preempt Job → dto Preempt；其余字段不受影响
        var preemptUid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(preemptUid));
        await host.Service.ProcessJobAsync(
            VoiceTestData.ScreenJob(preemptUid, target, repeatCount: 2, volume: 88) with { ConflictPolicy = "Preempt" });
        var dto = publisher.Published[1].Dto;
        Assert.Equal("Preempt", dto.ConflictPolicy);
        Assert.Equal(2, dto.RepeatCount);
        Assert.Equal(88, dto.Volume);
    }

    [Fact]
    public async Task ScreenOutput_IsCaseInsensitive_AndAnyOtherValueFallsBackToMaster()
    {
        using var db = await CreateDbAsync();
        var synth = new RecordingTtsSynthesizer();
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions(), [synth], new MutableClock(VoiceTestData.Now), presence, publisher);

        Assert.True(VoiceDispatchService.IsScreenOutput("Screen"));
        Assert.True(VoiceDispatchService.IsScreenOutput("screen"));
        Assert.False(VoiceDispatchService.IsScreenOutput("Master"));
        Assert.False(VoiceDispatchService.IsScreenOutput(null));

        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));
        var job = new VoiceJob(uid, "A05桌，菜品已好", "zh-CN", 100, 0, null, 1, "LocalSapi", "screen", target);
        await host.Service.ProcessJobAsync(job);

        Assert.Equal(1, synth.SynthCount);
        Assert.Equal(0, synth.SpeakCount);
        Assert.Single(publisher.Published);
    }

    private static async Task<VoiceTestDb> CreateDbAsync()
    {
        var db = new VoiceTestDb();
        await db.InitializeAsync();
        return db;
    }
}
