namespace Kds.Infrastructure.Tests.Voice;

using System.Diagnostics;
using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Voice;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// <see cref="VoiceDispatchService"/> 派发队列（设计 §5.4 / B20–B23）：单消费者串行、重复次数、超时、条件 UPDATE 回填、崩溃待播语义。
/// </summary>
public sealed class VoiceDispatchServiceTests
{
    [Fact]
    public async Task B20_TtsThrows_EnqueueReturnsImmediately_CallLogEndsFailed_WithVoiceUnavailableError_AndNextCallStillSucceeds()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi", async (_, callIndex, ct) =>
        {
            if (callIndex == 1)
            {
                await Task.Delay(250, ct);
                throw new InvalidOperationException("TtsVoiceUnavailable:zh-CN\n   详细堆栈行（只取首行）");
            }

            return true;
        });
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions { SpeakTimeoutSeconds = 5 }, [provider]);
        var firstUid = Guid.NewGuid();
        var secondUid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(firstUid));
        await db.AddCallLogAsync(VoiceTestData.CallLog(secondUid));

        await host.Service.StartAsync(CancellationToken.None);

        // 入队立刻返回（API 不等 TTS）
        var stopwatch = Stopwatch.StartNew();
        Assert.True(host.Queue.TryEnqueue(VoiceTestData.Job(firstUid)));
        stopwatch.Stop();
        Assert.True(stopwatch.ElapsedMilliseconds < 200, $"TryEnqueue 耗时 {stopwatch.ElapsedMilliseconds}ms");

        await VoiceTestWait.UntilAsync(async () => (await db.ReadCallLogAsync(firstUid))!.SpeakResult == VoiceSpeakResults.Failed);
        var first = await db.ReadCallLogAsync(firstUid);
        Assert.Equal(VoiceSpeakResults.Failed, first!.SpeakResult);
        Assert.Equal("TtsVoiceUnavailable:zh-CN", first.ErrorMessage);
        Assert.Null(first.SkipReason);
        Assert.Equal("LocalSapi", first.TtsProvider);
        Assert.Contains(host.Log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("播报失败"));

        // 后一条叫号不受影响
        Assert.True(host.Queue.TryEnqueue(VoiceTestData.Job(secondUid, text: "A06桌，菜品已好")));
        await VoiceTestWait.UntilAsync(async () => (await db.ReadCallLogAsync(secondUid))!.SpeakResult == VoiceSpeakResults.Success);

        var second = await db.ReadCallLogAsync(secondUid);
        Assert.Equal(VoiceSpeakResults.Success, second!.SpeakResult);
        Assert.Null(second.ErrorMessage);
        Assert.Equal(2, provider.CallCount);
        Assert.Equal("A06桌，菜品已好", provider.Requests[1].Text);
    }

    [Fact]
    public async Task B21_TtsTimeout_RecordsFailedTimeout_AndQueueProcessesNextJobRightAfterTimeout()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi", async (req, _, ct) =>
        {
            if (req.Text == "slow")
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct); // 远超 1s 超时
            }

            return true;
        });
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions { SpeakTimeoutSeconds = 1 }, [provider]);
        var slowUid = Guid.NewGuid();
        var fastUid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(slowUid, renderedText: "slow"));
        await db.AddCallLogAsync(VoiceTestData.CallLog(fastUid, renderedText: "fast"));

        await host.Service.StartAsync(CancellationToken.None);
        var stopwatch = Stopwatch.StartNew();
        Assert.True(host.Queue.TryEnqueue(VoiceTestData.Job(slowUid, text: "slow")));
        Assert.True(host.Queue.TryEnqueue(VoiceTestData.Job(fastUid, text: "fast")));

        await VoiceTestWait.UntilAsync(
            async () => (await db.ReadCallLogAsync(fastUid))!.SpeakResult == VoiceSpeakResults.Success,
            TimeSpan.FromSeconds(8));
        stopwatch.Stop();

        var slow = await db.ReadCallLogAsync(slowUid);
        var fast = await db.ReadCallLogAsync(fastUid);
        Assert.Equal(VoiceSpeakResults.Failed, slow!.SpeakResult);
        Assert.Equal("Timeout", slow.ErrorMessage);
        Assert.Null(slow.SkipReason);
        Assert.Equal(VoiceSpeakResults.Success, fast!.SpeakResult);
        Assert.Null(fast.ErrorMessage);
        Assert.Equal(2, provider.CallCount);

        // 确实等了约 1s 超时（不是立即失败），且没有阻塞到 provider 的 30s
        Assert.True(stopwatch.Elapsed >= TimeSpan.FromMilliseconds(800), $"耗时过短 {stopwatch.Elapsed}");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(6), $"下一项被阻塞过久：{stopwatch.Elapsed}");
        Assert.Equal(TimeSpan.FromSeconds(1), host.Service.SpeakTimeout);
    }

    [Fact]
    public async Task B22_RepeatCount3_CallsProviderThreeTimes_WithIdenticalRequestFields()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi");
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));
        var job = VoiceTestData.Job(uid, repeatCount: 3, text: "A05桌，菜品已好", lang: "zh-CN", volume: 88, rate: -2, outputDevice: "KitchenSpeaker");

        await host.Service.ProcessJobAsync(job);

        Assert.Equal(3, provider.CallCount);
        Assert.All(provider.Requests, request =>
        {
            Assert.Equal("A05桌，菜品已好", request.Text);
            Assert.Equal("zh-CN", request.Lang);
            Assert.Equal(88, request.Volume);
            Assert.Equal(-2, request.Rate);
            Assert.Equal("KitchenSpeaker", request.OutputDevice);
            Assert.Equal(uid, request.CallLogUid);
        });

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Success, row!.SpeakResult);
        Assert.Null(row.ErrorMessage);
        Assert.Null(row.SkipReason);
        Assert.Equal("LocalSapi", row.TtsProvider);
    }

    [Fact]
    public async Task B22_RepeatCount3_StopsAtFirstFalse_CalledTwice_Failed_ProviderReturnedFalse()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi", (_, callIndex, _) => Task.FromResult(callIndex != 2));
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.Job(uid, repeatCount: 3));

        Assert.Equal(2, provider.CallCount); // 第 2 次返回 false 即停，不念第 3 次
        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal("ProviderReturnedFalse", row.ErrorMessage);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-3, 1)]
    [InlineData(1, 1)]
    [InlineData(5, 5)]
    [InlineData(9, 5)]
    public async Task RepeatCount_IsClampedTo1Through5(int repeatCount, int expectedCalls)
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi");
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.Job(uid, repeatCount: repeatCount));

        Assert.Equal(expectedCalls, provider.CallCount);
        Assert.Equal(VoiceSpeakResults.Success, (await db.ReadCallLogAsync(uid))!.SpeakResult);
    }

    [Fact]
    public async Task B23_CrashBeforeWriteBack_RowStaysPending_AndRestartDoesNotReplay()
    {
        using var db = await CreateDbAsync();
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        // 第一段进程：入队后「崩溃退出」——从未启动消费者，也不回填
        var crashedProvider = new RecordingTtsProvider("LocalSapi");
        var first = VoiceDispatcherHost.Create(db, providers: [crashedProvider]);
        Assert.True(first.Queue.TryEnqueue(VoiceTestData.Job(uid)));
        await first.DisposeAsync();

        var pending = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Skipped, pending!.SpeakResult);
        Assert.Null(pending.SkipReason);
        Assert.Null(pending.ErrorMessage);
        Assert.Equal("LocalSapi", pending.TtsProvider);
        Assert.Equal(0, crashedProvider.CallCount);

        // 「重启」：新进程新内存队列（为空）→ 不补播；旧待播行原样保留（管理端按 Skipped + SkipReason NULL 识别为待播）
        var restartedProvider = new RecordingTtsProvider("LocalSapi");
        await using var second = VoiceDispatcherHost.Create(db, providers: [restartedProvider]);
        await second.Service.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        await second.Service.StopAsync(CancellationToken.None);

        var afterRestart = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Skipped, afterRestart!.SpeakResult);
        Assert.Null(afterRestart.SkipReason);
        Assert.Null(afterRestart.ErrorMessage);
        Assert.Equal("LocalSapi", afterRestart.TtsProvider);
        Assert.Equal(0, restartedProvider.CallCount);
    }

    [Fact]
    public async Task ConditionalWriteBack_OnlyTouchesPendingRows_NeverOverwritesSkipReasonOrFinalRows()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi");
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);

        var guarded = new[]
        {
            VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Skipped, skipReason: "QuietHours", ttsProvider: null),
            VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Skipped, skipReason: "NoTts", ttsProvider: "Console"),
            VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Skipped, skipReason: "VoiceDisabled", ttsProvider: null),
            VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Skipped, skipReason: "TemplateEmpty", ttsProvider: null),
            VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Success, ttsProvider: "LocalSapi"),
            VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Failed, errorMessage: "Timeout", ttsProvider: "LocalSapi"),
        };
        var pending = VoiceTestData.CallLog(Guid.NewGuid());
        foreach (var row in guarded.Append(pending))
        {
            await db.AddCallLogAsync(row);
        }

        foreach (var row in guarded)
        {
            await host.Service.ProcessJobAsync(VoiceTestData.Job(row.Uid));
        }

        foreach (var before in guarded)
        {
            var after = await db.ReadCallLogAsync(before.Uid);
            Assert.Equal(before.SpeakResult, after!.SpeakResult);
            Assert.Equal(before.SkipReason, after.SkipReason);
            Assert.Equal(before.ErrorMessage, after.ErrorMessage);
            Assert.Equal(before.TtsProvider, after.TtsProvider);
        }

        // 6 条非待播行都未命中条件 → 各记一条 Warning（不重试、不抛出）
        Assert.Equal(6, host.Log.Entries.Count(entry => entry.Level == LogLevel.Warning && entry.Message.Contains("非待播行或不存在")));

        // 同类任务下，真正的待播行照常回填
        await host.Service.ProcessJobAsync(VoiceTestData.Job(pending.Uid));
        var pendingAfter = await db.ReadCallLogAsync(pending.Uid);
        Assert.Equal(VoiceSpeakResults.Success, pendingAfter!.SpeakResult);
        Assert.Null(pendingAfter.ErrorMessage);
        Assert.Equal("LocalSapi", pendingAfter.TtsProvider);
        Assert.Equal(7, provider.CallCount);
    }

    [Fact]
    public async Task ConditionalWriteBack_FailedNeverOverwritesAlreadySuccessRow()
    {
        using var db = await CreateDbAsync();
        var provider = RecordingTtsProvider.Returning("LocalSapi", false);
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);
        var row = VoiceTestData.CallLog(Guid.NewGuid(), VoiceSpeakResults.Success);
        await db.AddCallLogAsync(row);

        await host.Service.ProcessJobAsync(VoiceTestData.Job(row.Uid));

        var after = await db.ReadCallLogAsync(row.Uid);
        Assert.Equal(VoiceSpeakResults.Success, after!.SpeakResult);
        Assert.Null(after.ErrorMessage);
        Assert.Equal("LocalSapi", after.TtsProvider);
    }

    [Fact]
    public async Task ProviderThrowing_OnSecondAttempt_StopsImmediately_ErrorMessageFirstLine()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi", (_, callIndex, _) =>
            callIndex == 1 ? Task.FromResult(true) : Task.FromException<bool>(new InvalidOperationException("Boom: audio device lost\nstack")));
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.Job(uid, repeatCount: 3));

        Assert.Equal(2, provider.CallCount);
        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal("Boom: audio device lost", row.ErrorMessage);
    }

    [Fact]
    public async Task ExceptionMessage_IsTruncatedTo200Chars()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi", (req, _, _) =>
            Task.FromException<bool>(new InvalidOperationException(new string('x', 500))));
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.Job(uid));

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal(200, row.ErrorMessage!.Length);
        Assert.Equal(new string('x', 200), row.ErrorMessage);
    }

    [Fact]
    public async Task UnregisteredProvider_MarksFailed_TtsProviderNotImplemented_WithoutCallingAnyProvider()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi");
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.Job(uid, providerName: "Http"));

        Assert.Equal(0, provider.CallCount);
        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal("TtsProviderNotImplemented:Http", row.ErrorMessage);
        Assert.Equal("Http", row.TtsProvider);
    }

    [Fact]
    public async Task MissingCallLogRow_DoesNotThrow_LogsWarning()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi");
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);

        await host.Service.ProcessJobAsync(VoiceTestData.Job(Guid.NewGuid()));

        Assert.Equal(1, provider.CallCount);
        Assert.Contains(host.Log.Entries, entry => entry.Level == LogLevel.Warning && entry.Message.Contains("非待播行或不存在"));
    }

    [Fact]
    public async Task SingleConsumer_ProcessesQueuedJobsSerially_InEnqueueOrder()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi", async (_, _, ct) =>
        {
            await Task.Delay(25, ct);
            return true;
        });
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);
        var uids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var uid in uids)
        {
            await db.AddCallLogAsync(VoiceTestData.CallLog(uid));
        }

        await host.Service.StartAsync(CancellationToken.None);
        for (var index = 0; index < uids.Length; index++)
        {
            Assert.True(host.Queue.TryEnqueue(VoiceTestData.Job(uids[index], text: $"第{index}句")));
        }

        await VoiceTestWait.UntilAsync(async () => (await db.ReadCallLogAsync(uids[^1]))!.SpeakResult == VoiceSpeakResults.Success);
        await VoiceTestWait.UntilAsync(async () => (await db.ReadCallLogAsync(uids[0]))!.SpeakResult == VoiceSpeakResults.Success);

        Assert.Equal(4, provider.CallCount);
        Assert.Equal(["第0句", "第1句", "第2句", "第3句"], provider.Requests.Select(request => request.Text));
        Assert.Equal(1, provider.MaxConcurrentCalls); // 串行：不会两段语音叠音
    }

    [Fact]
    public async Task HostShutdown_DuringSpeech_LeavesRowPending_NeverRecordsTimeout()
    {
        using var db = await CreateDbAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new RecordingTtsProvider("LocalSapi", async (_, _, ct) =>
        {
            entered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            return true;
        });
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions { SpeakTimeoutSeconds = 10 }, [provider]);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.StartAsync(CancellationToken.None);
        Assert.True(host.Queue.TryEnqueue(VoiceTestData.Job(uid)));
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await host.Service.StopAsync(CancellationToken.None);

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Skipped, row!.SpeakResult);
        Assert.Null(row.SkipReason);
        Assert.Null(row.ErrorMessage);
        Assert.Equal(1, provider.CallCount);
    }

    [Fact]
    public async Task T1_ProviderReturningFalse_IsFailed_WithProviderReturnedFalse()
    {
        using var db = await CreateDbAsync();
        var provider = RecordingTtsProvider.Returning("LocalSapi", false);
        await using var host = VoiceDispatcherHost.Create(db, providers: [provider]);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.Job(uid));

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.Equal(VoiceErrorMessages.ProviderReturnedFalse, row.ErrorMessage);
    }

    [Theory]
    [InlineData("TtsVoiceUnavailable:zh-CN", "TtsVoiceUnavailable:zh-CN")]
    [InlineData("首行\r\n第二行", "首行")]
    [InlineData("  前后空白  \n下一行", "前后空白")]
    [InlineData("\n只有第二行有内容", "只有第二行有内容")]
    [InlineData("", "UnknownError")]
    [InlineData("   ", "UnknownError")]
    [InlineData("\n\n", "UnknownError")]
    public void FirstLine_TakesFirstNonBlankLine_OrUnknownError(string message, string expected)
    {
        Assert.Equal(expected, VoiceDispatchService.FirstLine(message));
    }

    [Fact]
    public void Truncate_CapsAt200_AndLeavesShorterUntouched()
    {
        Assert.Equal("short", VoiceDispatchService.Truncate("short", VoiceErrorMessages.MaxLength));
        Assert.Equal(200, VoiceDispatchService.Truncate(new string('y', 300), VoiceErrorMessages.MaxLength).Length);
        Assert.Equal(VoiceErrorMessages.MaxLength, 200);
    }

    [Fact]
    public async Task ProcessJobAsync_NullJob_ThrowsArgumentNullException()
    {
        using var db = await CreateDbAsync();
        await using var host = VoiceDispatcherHost.Create(db);

        await Assert.ThrowsAsync<ArgumentNullException>(() => host.Service.ProcessJobAsync(null!));
    }

    [Fact]
    public async Task TtsRequest_PassedToProvider_KeepsJobFields_AndCallerTokenIsLinkedToStoppingToken()
    {
        using var db = await CreateDbAsync();
        var provider = new RecordingTtsProvider("LocalSapi", (_, _, ct) =>
        {
            Assert.False(ct.IsCancellationRequested);
            return Task.FromResult(true);
        });
        await using var host = VoiceDispatcherHost.Create(db, new VoiceOptions { SpeakTimeoutSeconds = 7 }, [provider]);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid));

        await host.Service.ProcessJobAsync(VoiceTestData.Job(uid, text: "A05桌，菜品已好"));

        var request = Assert.Single(provider.Requests);
        Assert.Equal(new TtsRequest("A05桌，菜品已好", "zh-CN", 100, 0, null, uid), request);
    }

    // ── T5：BuildVoicePlayDto 带 ConflictPolicy（设计 voice-playback-conflict-policy §4.3 / §10.1 T5）──

    [Fact]
    public void T5_BuildVoicePlayDto_PreemptJob_CarriesPreemptPolicy_AndMissingDefaultsToQueue()
    {
        var uid = Guid.NewGuid();
        var target = Guid.NewGuid();
        var entry = new VoiceAudioEntry(
            uid,
            target,
            [0x52, 0x49, 0x46, 0x46],
            "audio/wav",
            3183,
            VoiceTestData.Now,
            VoiceTestData.Now.AddSeconds(60));

        // Preempt → dto Preempt（尾字段）
        var preempt = VoiceDispatchService.BuildVoicePlayDto(
            VoiceTestData.ScreenJob(uid, target, repeatCount: 2) with { ConflictPolicy = "Preempt" },
            target,
            entry);
        Assert.Equal("Preempt", preempt.ConflictPolicy);
        Assert.Equal(2, preempt.RepeatCount);

        // 缺省（不传）→ Queue
        var defaulted = VoiceDispatchService.BuildVoicePlayDto(
            VoiceTestData.ScreenJob(uid, target, repeatCount: 2),
            target,
            entry);
        Assert.Equal("Queue", defaulted.ConflictPolicy);

        // 脏值归一化：大小写/空白 → Preempt；无法识别 → Queue
        Assert.Equal(
            "Preempt",
            VoiceDispatchService.BuildVoicePlayDto(
                VoiceTestData.ScreenJob(uid, target) with { ConflictPolicy = " preempt " },
                target,
                entry).ConflictPolicy);
        Assert.Equal(
            "Queue",
            VoiceDispatchService.BuildVoicePlayDto(
                VoiceTestData.ScreenJob(uid, target) with { ConflictPolicy = "Interrupt" },
                target,
                entry).ConflictPolicy);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(5, 5)]
    [InlineData(9, 5)]
    [InlineData(-3, 1)]
    public void T5_BuildVoicePlayDto_RepeatCountClamp_IsUnaffectedByConflictPolicy(int repeatCount, int expectedRepeat)
    {
        var uid = Guid.NewGuid();
        var target = Guid.NewGuid();
        var entry = new VoiceAudioEntry(
            uid,
            target,
            [0x52, 0x49, 0x46, 0x46],
            "audio/wav",
            3183,
            VoiceTestData.Now,
            VoiceTestData.Now.AddSeconds(60));

        var dto = VoiceDispatchService.BuildVoicePlayDto(
            VoiceTestData.ScreenJob(uid, target, repeatCount: repeatCount) with { ConflictPolicy = "Preempt" },
            target,
            entry);

        Assert.Equal(expectedRepeat, dto.RepeatCount);
        Assert.Equal("Preempt", dto.ConflictPolicy);
    }

    private static async Task<VoiceTestDb> CreateDbAsync()
    {
        var db = new VoiceTestDb();
        await db.InitializeAsync();
        return db;
    }
}
