namespace Kds.Infrastructure.Tests.Voice;

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Kds.Infrastructure.Voice;
using Xunit;

/// <summary>
/// 语音-美团 TTS 接入卡（t_ae0b8bc7）：Screen 模式派发链路——<see cref="TtsProviderRegistry"/> 收录仅实现
/// <see cref="Kds.Core.Ports.Voice.ITtsSynthesizer"/> 的 <see cref="MeituanTtsProvider"/>（不经 <c>ITtsProvider</c>），
/// 派发走合成器 → 缓存 → 推送目标屏；JSON 错误体按失败记 <c>ErrorMessage</c>。
/// </summary>
public sealed class MeituanTtsDispatchTests
{
    [Fact]
    public async Task Screen_dispatch_resolves_Meituan_synthesizer_caches_wav_and_pushes_to_target()
    {
        using var db = await CreateDbAsync();
        var wav = WavTestSamples.BuildWave(byteRate: 32000, dataSize: 32000, fmtChunkSize: 16, sampleRate: 16000);
        var handler = StubHttpMessageHandler.FromResponder(_ =>
        {
            var content = new ByteArrayContent(wav);
            content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var meituan = new MeituanTtsProvider(
            new MeituanTtsOptions { Secret = "kds-test-secret" },
            new ListLogger<MeituanTtsProvider>(),
            handler);
        var registry = new TtsProviderRegistry([new RecordingTtsProvider("Console")], [meituan]);
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(
            db,
            new VoiceOptions(),
            providers: null,
            clock: new MutableClock(VoiceTestData.Now),
            presence: presence,
            publisher: publisher,
            registry: registry);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid, ttsProvider: "Meituan"));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target, providerName: "Meituan"));

        // 合成一次（经注册表的合成器索引找到 Meituan，而不是 ITtsProvider）
        Assert.Equal(1, handler.CallCount);
        var cached = host.AudioCache.TryGet(uid, target);
        Assert.NotNull(cached);
        Assert.Equal(wav, cached!.Bytes);
        Assert.Equal("audio/wav", cached.ContentType);
        Assert.Equal(1000, cached.DurationMs);

        // 推目标屏，载荷内容类型 audio/wav
        var sent = Assert.Single(publisher.Published);
        Assert.Equal(target, sent.TerminalId);
        Assert.Equal("audio/wav", sent.Dto.ContentType);

        // 行保持待播，等屏端回执
        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Skipped, row!.SpeakResult);
        Assert.Null(row.SkipReason);
        Assert.Equal("Meituan", row.TtsProvider);
    }

    [Fact]
    public async Task Screen_dispatch_json_error_from_Meituan_marks_Failed_with_first_line_ErrorMessage()
    {
        using var db = await CreateDbAsync();
        var handler = StubHttpMessageHandler.FromResponder(_ =>
        {
            var content = new StringContent("{\"code\":1001,\"msg\":\"invalid sign\"}", Encoding.UTF8);
            content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json; charset=utf-8");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var meituan = new MeituanTtsProvider(
            new MeituanTtsOptions { Secret = "kds-test-secret" },
            new ListLogger<MeituanTtsProvider>(),
            handler);
        var registry = new TtsProviderRegistry([new RecordingTtsProvider("Console")], [meituan]);
        var presence = new FakeVoiceScreenPresence();
        var publisher = new RecordingVoicePlayPublisher();
        var target = Guid.NewGuid();
        presence.SetOnline(target);
        await using var host = VoiceDispatcherHost.Create(
            db,
            new VoiceOptions(),
            providers: null,
            clock: new MutableClock(VoiceTestData.Now),
            presence: presence,
            publisher: publisher,
            registry: registry);
        var uid = Guid.NewGuid();
        await db.AddCallLogAsync(VoiceTestData.CallLog(uid, ttsProvider: "Meituan"));

        await host.Service.ProcessJobAsync(VoiceTestData.ScreenJob(uid, target, providerName: "Meituan"));

        var row = await db.ReadCallLogAsync(uid);
        Assert.Equal(VoiceSpeakResults.Failed, row!.SpeakResult);
        Assert.StartsWith("MeituanTtsError:", row.ErrorMessage);
        Assert.Contains("invalid sign", row.ErrorMessage);
        Assert.True(row.ErrorMessage!.Length <= VoiceErrorMessages.MaxLength);
        Assert.Empty(publisher.Published);
        Assert.Equal(0, host.AudioCache.Count);
        Assert.Equal(1, handler.CallCount);
    }

    private static async Task<VoiceTestDb> CreateDbAsync()
    {
        var db = new VoiceTestDb();
        await db.InitializeAsync();
        return db;
    }
}
