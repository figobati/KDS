namespace Kds.Api.Tests;

using System.Net;
using System.Text;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports.Voice;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 屏端播放端点（设计 <c>docs/Design/voice-screen-playback.md</c> §4.8 / §4.9 / §4.15 / §10 V7）：
/// <c>GET /api/Terminal/{terminalId}/Voice/Audio/{callLogUid}</c> 与 <c>POST /api/Terminal/{terminalId}/Voice/Ack</c>。
/// </summary>
/// <remarks>
/// 真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子）；鉴权链与 <c>PUT …/CardRows</c> 同口径：
/// 快照存在（401 <c>TerminalNotFound</c>）→ 启用（403 <c>TERMINAL_DISABLED</c>）→
/// <c>DeviceKey</c> 已配置才校验 <c>X-Kds-DeviceKey</c>（401 <c>DeviceKeyMismatch</c>）。
/// </remarks>
public sealed class VoicePlaybackEndpointsTests
{
    private const string CookScreenCode = "SCR-COOK-01";
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string DeviceKeyHeaderName = "X-Kds-DeviceKey";

    [Fact]
    public async Task Get_audio_returns_200_wav_bytes_headers_and_is_repeatable_within_ttl()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (targetUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var cache = host.Services.GetRequiredService<VoiceAudioCache>();
        var callLogUid = Guid.NewGuid();
        var wav = SampleWav(96);
        var added = cache.Add(callLogUid, targetUid, new TtsAudio("audio/wav", wav, 1234, "LocalSapi"));
        Assert.NotNull(added);

        using var screen = host.CreateAnonymousClient(); // 无管理端会话、无 X-Kds-Request（屏端真实口径）

        // 不消费删除：TTL 内连续拉两次都是 200 且字节一致
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var response = await GetAudioAsync(screen, targetUid, callLogUid);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("audio/wav", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(wav.Length, response.Content.Headers.ContentLength);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
            Assert.Equal(wav, await response.Content.ReadAsByteArrayAsync());
        }

        Assert.Equal(1, cache.Count);
        Assert.Equal(wav.Length, cache.TotalBytes);
    }

    [Fact]
    public async Task Get_audio_returns_404_voice_audio_not_found_for_unknown_expired_or_other_terminal()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var (bUid, _) = await ResolveTerminalAsync(host, PrepScreenCode);
        var cache = host.Services.GetRequiredService<VoiceAudioCache>();
        using var screen = host.CreateAnonymousClient();

        // ① 未知 id → 404 VOICE_AUDIO_NOT_FOUND（失败信封 JSON）
        using (var unknown = await GetAudioAsync(screen, aUid, Guid.NewGuid()))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal("application/json", unknown.Content.Headers.ContentType?.MediaType);
            var error = KdsApiTestHost.Parse<ApiError>(await unknown.Content.ReadAsStringAsync());
            Assert.Equal("VOICE_AUDIO_NOT_FOUND", error.ErrorCode);
            Assert.Equal("音频不存在或已过期", error.ErrorMessage);
            Assert.Null(error.Reason);
        }

        // ② TTL 过期（ExpireAt <= now）→ 404 VOICE_AUDIO_NOT_FOUND
        var expiredUid = Guid.NewGuid();
        cache.Add(expiredUid, aUid, new TtsAudio("audio/wav", SampleWav(32), 100, "LocalSapi"), DateTimeOffset.UtcNow.AddSeconds(-1));
        using (var expired = await GetAudioAsync(screen, aUid, expiredUid))
        {
            Assert.Equal(HttpStatusCode.NotFound, expired.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await expired.Content.ReadAsStringAsync());
            Assert.Equal("VOICE_AUDIO_NOT_FOUND", error.ErrorCode);
        }

        // ③ 别屏（条目归属 A，用 B 的路径拉）→ 同样 404，不泄露；条目不消费，A 仍能拉到
        var crossUid = Guid.NewGuid();
        var wav = SampleWav(48);
        cache.Add(crossUid, aUid, new TtsAudio("audio/wav", wav, 100, "LocalSapi"));
        using (var cross = await GetAudioAsync(screen, bUid, crossUid))
        {
            Assert.Equal(HttpStatusCode.NotFound, cross.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await cross.Content.ReadAsStringAsync());
            Assert.Equal("VOICE_AUDIO_NOT_FOUND", error.ErrorCode);
            Assert.DoesNotContain("RIFF", await cross.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using (var own = await GetAudioAsync(screen, aUid, crossUid))
        {
            Assert.Equal(HttpStatusCode.OK, own.StatusCode);
            Assert.Equal(wav, await own.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task Get_audio_auth_chain_matches_card_rows_chain()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var (bUid, _) = await ResolveTerminalAsync(host, PrepScreenCode);
        var cache = host.Services.GetRequiredService<VoiceAudioCache>();
        var callLogUid = Guid.NewGuid();
        var wav = SampleWav(64);
        cache.Add(callLogUid, aUid, new TtsAudio("audio/wav", wav, 100, "LocalSapi"));
        using var screen = host.CreateAnonymousClient();

        // 快照不存在 → 401 UNAUTHORIZED Reason=TerminalNotFound
        using (var unknown = await GetAudioAsync(screen, Guid.NewGuid(), callLogUid))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await unknown.Content.ReadAsStringAsync());
            Assert.Equal("UNAUTHORIZED", error.ErrorCode);
            Assert.Equal("TerminalNotFound", error.Reason);
        }

        // DeviceKey 已配置：缺失 / 错值 / 空白 / 大小写不等（Ordinal）→ 401 DeviceKeyMismatch，不返回字节
        await SetDeviceKeyAndReloadAsync(host, aUid, "k3y");
        foreach (var header in new string?[] { null, "k3X", "   ", "K3Y" })
        {
            using var denied = await GetAudioAsync(screen, aUid, callLogUid, header);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            var raw = await denied.Content.ReadAsStringAsync();
            var error = KdsApiTestHost.Parse<ApiError>(raw);
            Assert.Equal("UNAUTHORIZED", error.ErrorCode);
            Assert.Equal("DeviceKeyMismatch", error.Reason);
            Assert.DoesNotContain("RIFF", raw, StringComparison.Ordinal);
            Assert.NotEqual("audio/wav", denied.Content.Headers.ContentType?.MediaType);
        }

        // 正确头 → 200 字节
        using (var ok = await GetAudioAsync(screen, aUid, callLogUid, "k3y"))
        {
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal("audio/wav", ok.Content.Headers.ContentType?.MediaType);
            Assert.Equal(wav, await ok.Content.ReadAsByteArrayAsync());
        }

        // DeviceKey 为空白（视为未配置）→ 不带头放行（与 KdsHubAccess / CardRows 同口径）
        await SetDeviceKeyAndReloadAsync(host, aUid, "   ");
        using (var anonymous = await GetAudioAsync(screen, aUid, callLogUid))
        {
            Assert.Equal(HttpStatusCode.OK, anonymous.StatusCode);
            Assert.Equal(wav, await anonymous.Content.ReadAsByteArrayAsync());
        }

        // 停用终端（即使 deviceKey 正确）→ 403 TERMINAL_DISABLED，Reason=null（顺序：启用先于 deviceKey）
        await SetDeviceKeyAndReloadAsync(host, aUid, "k3y");
        using (var disable = await host.Client.DeleteAsync($"/api/Admin/terminals/{aUid}"))
        {
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        }

        using (var disabled = await GetAudioAsync(screen, aUid, callLogUid, "k3y"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, disabled.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await disabled.Content.ReadAsStringAsync());
            Assert.Equal("TERMINAL_DISABLED", error.ErrorCode);
            Assert.Null(error.Reason);
        }

        // 软删（不在快照）→ 401 TerminalNotFound
        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == bUid);
            row.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
        using (var deleted = await GetAudioAsync(screen, bUid, callLogUid))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, deleted.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await deleted.Content.ReadAsStringAsync());
            Assert.Equal("UNAUTHORIZED", error.ErrorCode);
            Assert.Equal("TerminalNotFound", error.Reason);
        }
    }

    [Fact]
    public async Task Ack_played_completes_pending_ack_and_conditionally_updates_row_to_success()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (targetUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var callLogUid = Guid.NewGuid();
        await SeedCallLogAsync(host, callLogUid, targetUid);
        var tracker = host.Services.GetRequiredService<VoiceAckTracker>();
        tracker.Register(callLogUid, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        using var screen = host.CreateAnonymousClient();

        var (status, raw) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{callLogUid}}","Result":"Played"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("\"ErrorCode\":\"OK\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"Item\":{\"Accepted\":true}", raw, StringComparison.Ordinal);
        var parsed = KdsApiTestHost.Parse<VoiceAckResponse>(raw);
        Assert.Equal("OK", parsed.ErrorCode);
        Assert.True(parsed.Item.Accepted);
        Assert.Equal(0, tracker.Count);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == callLogUid);
        Assert.Equal(VoiceSpeakResults.Success, row.SpeakResult);
        Assert.Null(row.ErrorMessage);
    }

    [Fact]
    public async Task Ack_failed_writes_failed_with_error_and_defaults_blank_error_to_play_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (targetUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var tracker = host.Services.GetRequiredService<VoiceAckTracker>();
        using var screen = host.CreateAnonymousClient();

        // ① 带 Error → ErrorMessage 原值
        var withError = Guid.NewGuid();
        await SeedCallLogAsync(host, withError, targetUid);
        tracker.Register(withError, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        var (status1, raw1) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{withError}}","Result":"Failed","Error":"PlayError"}""");
        Assert.Equal(HttpStatusCode.OK, status1);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(raw1).Item.Accepted);
        await AssertCallLogAsync(host, withError, VoiceSpeakResults.Failed, "PlayError");

        // ② Error 缺省 → PlayFailed
        var noError = Guid.NewGuid();
        await SeedCallLogAsync(host, noError, targetUid);
        tracker.Register(noError, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        var (status2, raw2) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{noError}}","Result":"Failed"}""");
        Assert.Equal(HttpStatusCode.OK, status2);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(raw2).Item.Accepted);
        await AssertCallLogAsync(host, noError, VoiceSpeakResults.Failed, "PlayFailed");

        // ③ Error 空白 → PlayFailed
        var blankError = Guid.NewGuid();
        await SeedCallLogAsync(host, blankError, targetUid);
        tracker.Register(blankError, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        var (status3, raw3) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{blankError}}","Result":"Failed","Error":"   "}""");
        Assert.Equal(HttpStatusCode.OK, status3);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(raw3).Item.Accepted);
        await AssertCallLogAsync(host, blankError, VoiceSpeakResults.Failed, "PlayFailed");

        // ④ Result=Failed 且 Error 恰好 200 字符 → 通过校验并原样落库（不截断）
        var exact200 = new string('x', 200);
        var exactUid = Guid.NewGuid();
        await SeedCallLogAsync(host, exactUid, targetUid);
        tracker.Register(exactUid, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        var (status4, raw4) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{exactUid}}","Result":"Failed","Error":"{{exact200}}"}""");
        Assert.Equal(HttpStatusCode.OK, status4);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(raw4).Item.Accepted);
        await AssertCallLogAsync(host, exactUid, VoiceSpeakResults.Failed, exact200);
    }

    [Fact]
    public async Task Ack_duplicate_late_or_cross_screen_is_accepted_false_and_never_overwrites_terminal_rows()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (targetUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var (otherUid, _) = await ResolveTerminalAsync(host, PrepScreenCode);
        var tracker = host.Services.GetRequiredService<VoiceAckTracker>();
        using var screen = host.CreateAnonymousClient();

        // B22 重复回执：第 1 次 Accepted=true（行变 Success），第 2 次 200 Accepted=false，行不被覆盖
        var duplicateUid = Guid.NewGuid();
        await SeedCallLogAsync(host, duplicateUid, targetUid);
        tracker.Register(duplicateUid, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));

        var (firstStatus, firstRaw) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{duplicateUid}}","Result":"Played"}""");
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(firstRaw).Item.Accepted);
        await AssertCallLogAsync(host, duplicateUid, VoiceSpeakResults.Success, null);

        var (secondStatus, secondRaw) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{duplicateUid}}","Result":"Played"}""");
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.False(KdsApiTestHost.Parse<VoiceAckResponse>(secondRaw).Item.Accepted);

        // 重复回执即使改成 Failed 也不得覆盖已 Success 的行
        var (thirdStatus, thirdRaw) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{duplicateUid}}","Result":"Failed","Error":"PlayError"}""");
        Assert.Equal(HttpStatusCode.OK, thirdStatus);
        Assert.False(KdsApiTestHost.Parse<VoiceAckResponse>(thirdRaw).Item.Accepted);
        await AssertCallLogAsync(host, duplicateUid, VoiceSpeakResults.Success, null);

        // B23 回执迟到：超时已判 Failed/ScreenAckTimeout → 迟到 Played 不命中，仍 Failed/ScreenAckTimeout
        var lateUid = Guid.NewGuid();
        await SeedCallLogAsync(host, lateUid, targetUid, VoiceSpeakResults.Failed, errorMessage: "ScreenAckTimeout");
        var (lateStatus, lateRaw) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{lateUid}}","Result":"Played"}""");
        Assert.Equal(HttpStatusCode.OK, lateStatus);
        Assert.False(KdsApiTestHost.Parse<VoiceAckResponse>(lateRaw).Item.Accepted);
        await AssertCallLogAsync(host, lateUid, VoiceSpeakResults.Failed, "ScreenAckTimeout");

        // 别屏回执：pending 登记在 target 上，other 屏来回执 → Accepted=false、行不变、pending 仍在
        var crossUid = Guid.NewGuid();
        await SeedCallLogAsync(host, crossUid, targetUid);
        tracker.Register(crossUid, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        var (crossStatus, crossRaw) = await PostAckJsonAsync(
            screen,
            otherUid,
            $$"""{"CallLogUid":"{{crossUid}}","Result":"Played"}""");
        Assert.Equal(HttpStatusCode.OK, crossStatus);
        Assert.False(KdsApiTestHost.Parse<VoiceAckResponse>(crossRaw).Item.Accepted);
        await AssertCallLogAsync(host, crossUid, VoiceSpeakResults.Skipped, null);
        Assert.Equal(1, tracker.Count);

        // 目标屏随后回执仍可成功（别屏的 false 不消费 pending）
        var (ownStatus, ownRaw) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{crossUid}}","Result":"Played"}""");
        Assert.Equal(HttpStatusCode.OK, ownStatus);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(ownRaw).Item.Accepted);
        await AssertCallLogAsync(host, crossUid, VoiceSpeakResults.Success, null);

        // 条件 UPDATE 的 WHERE 兜底：pending 命中但行已是终值 → 不覆盖任何列，Accepted=false（未落库）
        var terminalUid = Guid.NewGuid();
        await SeedCallLogAsync(host, terminalUid, targetUid, VoiceSpeakResults.Success, errorMessage: "KeepMe");
        tracker.Register(terminalUid, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        var (guardStatus, guardRaw) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{terminalUid}}","Result":"Failed","Error":"PlayError"}""");
        Assert.Equal(HttpStatusCode.OK, guardStatus);
        Assert.False(KdsApiTestHost.Parse<VoiceAckResponse>(guardRaw).Item.Accepted);
        await AssertCallLogAsync(host, terminalUid, VoiceSpeakResults.Success, "KeepMe");
        Assert.Equal(0, tracker.Count);
    }

    [Fact]
    public async Task T6_Ack_failed_preempted_writes_failed_preempted_and_late_or_terminal_acks_never_overwrite()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (targetUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var tracker = host.Services.GetRequiredService<VoiceAckTracker>();
        using var screen = host.CreateAnonymousClient();

        // B11：Ack {Result:Failed, Error:"Preempted"} → 行 Failed/Preempted，Accepted=true
        var preemptedUid = Guid.NewGuid();
        await SeedCallLogAsync(host, preemptedUid, targetUid);
        tracker.Register(preemptedUid, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        var (status1, raw1) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{preemptedUid}}","Result":"Failed","Error":"Preempted"}""");
        Assert.Equal(HttpStatusCode.OK, status1);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(raw1).Item.Accepted);
        await AssertCallLogAsync(host, preemptedUid, VoiceSpeakResults.Failed, "Preempted");
        Assert.Equal(0, tracker.Count);

        // B13：Preempted 终值行不再被任何迟到 Ack 覆盖（Played / Failed / Failed+Preempted 都 Accepted=false）
        foreach (var late in new[]
                 {
                     $$"""{"CallLogUid":"{{preemptedUid}}","Result":"Played"}""",
                     $$"""{"CallLogUid":"{{preemptedUid}}","Result":"Failed","Error":"PlayError"}""",
                     $$"""{"CallLogUid":"{{preemptedUid}}","Result":"Failed","Error":"Preempted"}""",
                 })
        {
            var (lateStatus, lateRaw) = await PostAckJsonAsync(screen, targetUid, late);
            Assert.Equal(HttpStatusCode.OK, lateStatus);
            Assert.False(KdsApiTestHost.Parse<VoiceAckResponse>(lateRaw).Item.Accepted);
            await AssertCallLogAsync(host, preemptedUid, VoiceSpeakResults.Failed, "Preempted");
        }

        // B12：Preempted 回执迟到（行已被 ScreenAckTimeout 判终值）→ Accepted=false 且不改终值
        var timedOutUid = Guid.NewGuid();
        await SeedCallLogAsync(host, timedOutUid, targetUid, VoiceSpeakResults.Failed, errorMessage: "ScreenAckTimeout");
        tracker.Register(timedOutUid, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        var (status2, raw2) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{timedOutUid}}","Result":"Failed","Error":"Preempted"}""");
        Assert.Equal(HttpStatusCode.OK, status2);
        Assert.False(KdsApiTestHost.Parse<VoiceAckResponse>(raw2).Item.Accepted);
        await AssertCallLogAsync(host, timedOutUid, VoiceSpeakResults.Failed, "ScreenAckTimeout");
    }

    [Fact]
    public async Task Ack_validation_failures_return_400_validation_failed_with_reason_and_no_side_effects()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (targetUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var tracker = host.Services.GetRequiredService<VoiceAckTracker>();
        var pendingUid = Guid.NewGuid();
        await SeedCallLogAsync(host, pendingUid, targetUid);
        tracker.Register(pendingUid, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));
        using var screen = host.CreateAnonymousClient();

        // MissingCallLogUid：缺字段 / null / 空 guid；且先于其它字段校验（缺 Uid 时即使 Result 非法也报 MissingCallLogUid）
        var missingPayloads = new[]
        {
            """{"Result":"Played"}""",
            """{"CallLogUid":null,"Result":"Played"}""",
            $$"""{"CallLogUid":"{{Guid.Empty}}","Result":"Played"}""",
            """{"Result":"ok"}""",
        };
        foreach (var payload in missingPayloads)
        {
            var (status, raw) = await PostAckJsonAsync(screen, targetUid, payload);

            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(raw);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("MissingCallLogUid", error.Reason);
        }

        // InvalidAckResult：非 Played/Failed（含大小写不等 / 空串 / 缺字段）→ 先于 AckErrorTooLong
        var tooLong = new string('x', 201);
        var invalidResultPayloads = new[]
        {
            $$"""{"CallLogUid":"{{pendingUid}}"}""",
            $$"""{"CallLogUid":"{{pendingUid}}","Result":null}""",
            $$"""{"CallLogUid":"{{pendingUid}}","Result":""}""",
            $$"""{"CallLogUid":"{{pendingUid}}","Result":"ok"}""",
            $$"""{"CallLogUid":"{{pendingUid}}","Result":"played"}""",
            $$"""{"CallLogUid":"{{pendingUid}}","Result":"PLAYED"}""",
            $$"""{"CallLogUid":"{{pendingUid}}","Result":"ok","Error":"{{tooLong}}"}""",
        };
        foreach (var payload in invalidResultPayloads)
        {
            var (status, raw) = await PostAckJsonAsync(screen, targetUid, payload);

            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(raw);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("InvalidAckResult", error.Reason);
        }

        // AckErrorTooLong：Error 长 201 → 400；且不写库、不消费 pending
        var (tooLongStatus, tooLongRaw) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{pendingUid}}","Result":"Failed","Error":"{{tooLong}}"}""");
        Assert.Equal(HttpStatusCode.BadRequest, tooLongStatus);
        var tooLongError = KdsApiTestHost.Parse<ApiError>(tooLongRaw);
        Assert.Equal("VALIDATION_FAILED", tooLongError.ErrorCode);
        Assert.Equal("AckErrorTooLong", tooLongError.Reason);

        await AssertCallLogAsync(host, pendingUid, VoiceSpeakResults.Skipped, null);
        Assert.Equal(1, tracker.Count);

        // 校验失败后 pending 仍在：正常回执仍可成功
        var (okStatus, okRaw) = await PostAckJsonAsync(
            screen,
            targetUid,
            $$"""{"CallLogUid":"{{pendingUid}}","Result":"Played"}""");
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(okRaw).Item.Accepted);
        await AssertCallLogAsync(host, pendingUid, VoiceSpeakResults.Success, null);
    }

    [Fact]
    public async Task Ack_auth_chain_matches_card_rows_chain()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var (bUid, _) = await ResolveTerminalAsync(host, PrepScreenCode);
        var tracker = host.Services.GetRequiredService<VoiceAckTracker>();
        var pendingUid = Guid.NewGuid();
        await SeedCallLogAsync(host, pendingUid, aUid);
        tracker.Register(pendingUid, aUid, DateTimeOffset.UtcNow.AddSeconds(30));
        using var screen = host.CreateAnonymousClient();

        // 快照不存在 → 401 TerminalNotFound；鉴权先于入参校验（body 缺 CallLogUid 也先 401）
        var (unknownStatus, unknownRaw) = await PostAckJsonAsync(screen, Guid.NewGuid(), """{"Result":"Played"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownRaw);
        Assert.Equal("UNAUTHORIZED", unknownError.ErrorCode);
        Assert.Equal("TerminalNotFound", unknownError.Reason);

        // DeviceKey 已配置：缺失 / 错值 / 大小写不等 → 401 DeviceKeyMismatch（鉴权先于校验：body 非法也 401）
        await SetDeviceKeyAndReloadAsync(host, aUid, "k3y");
        foreach (var header in new string?[] { null, "k3X", "K3Y", "   " })
        {
            var (deniedStatus, deniedRaw) = await PostAckJsonAsync(
                screen,
                aUid,
                $$"""{"CallLogUid":"{{pendingUid}}","Result":"Played"}""",
                header);

            Assert.Equal(HttpStatusCode.Unauthorized, deniedStatus);
            var error = KdsApiTestHost.Parse<ApiError>(deniedRaw);
            Assert.Equal("UNAUTHORIZED", error.ErrorCode);
            Assert.Equal("DeviceKeyMismatch", error.Reason);
        }

        var (deniedBadBody, deniedBadBodyRaw) = await PostAckJsonAsync(screen, aUid, """{"Result":"ok"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, deniedBadBody);
        Assert.Equal("DeviceKeyMismatch", KdsApiTestHost.Parse<ApiError>(deniedBadBodyRaw).Reason);

        // 拒绝时无副作用
        await AssertCallLogAsync(host, pendingUid, VoiceSpeakResults.Skipped, null);
        Assert.Equal(1, tracker.Count);

        // 正确头 → 200 Accepted=true
        var (okStatus, okRaw) = await PostAckJsonAsync(
            screen,
            aUid,
            $$"""{"CallLogUid":"{{pendingUid}}","Result":"Played"}""",
            "k3y");
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(okRaw).Item.Accepted);
        await AssertCallLogAsync(host, pendingUid, VoiceSpeakResults.Success, null);

        // 停用终端（即使 deviceKey 正确）→ 403 TERMINAL_DISABLED，Reason=null（顺序：启用先于 deviceKey）
        using (var disable = await host.Client.DeleteAsync($"/api/Admin/terminals/{aUid}"))
        {
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        }

        var (disabledStatus, disabledRaw) = await PostAckJsonAsync(
            screen,
            aUid,
            $$"""{"CallLogUid":"{{Guid.NewGuid()}}","Result":"Played"}""",
            "k3y");
        Assert.Equal(HttpStatusCode.Forbidden, disabledStatus);
        var disabledError = KdsApiTestHost.Parse<ApiError>(disabledRaw);
        Assert.Equal("TERMINAL_DISABLED", disabledError.ErrorCode);
        Assert.Null(disabledError.Reason);

        // DeviceKey 为空白（视为未配置）→ 不带头放行
        var bPendingUid = Guid.NewGuid();
        await SeedCallLogAsync(host, bPendingUid, bUid);
        tracker.Register(bPendingUid, bUid, DateTimeOffset.UtcNow.AddSeconds(30));
        await SetDeviceKeyAndReloadAsync(host, bUid, "   ");
        var (anonStatus, anonRaw) = await PostAckJsonAsync(
            screen,
            bUid,
            $$"""{"CallLogUid":"{{bPendingUid}}","Result":"Played"}""");
        Assert.Equal(HttpStatusCode.OK, anonStatus);
        Assert.True(KdsApiTestHost.Parse<VoiceAckResponse>(anonRaw).Item.Accepted);
        await AssertCallLogAsync(host, bPendingUid, VoiceSpeakResults.Success, null);
    }

    [Fact]
    public async Task Ack_accepts_admin_session_client_and_pascal_case_payload_fields()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (targetUid, _) = await ResolveTerminalAsync(host, CookScreenCode);
        var tracker = host.Services.GetRequiredService<VoiceAckTracker>();
        var callLogUid = Guid.NewGuid();
        await SeedCallLogAsync(host, callLogUid, targetUid);
        tracker.Register(callLogUid, targetUid, DateTimeOffset.UtcNow.AddSeconds(30));

        // 宿主客户端（带管理端会话 + X-Kds-Request）走同一端点也能成功（端点不要求会话、也不拒绝会话）
        var (status, raw) = await PostAckJsonAsync(
            host.Client,
            targetUid,
            $$"""{"CallLogUid":"{{callLogUid}}","Result":"Played"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("\"Item\":{\"Accepted\":true}", raw, StringComparison.Ordinal);
        var parsed = KdsApiTestHost.Parse<VoiceAckResponse>(raw);
        Assert.Equal("OK", parsed.ErrorCode);
        Assert.True(parsed.Item.Accepted);
        await AssertCallLogAsync(host, callLogUid, VoiceSpeakResults.Success, null);
    }

    [Fact]
    public void Voice_audio_not_found_error_code_metadata_maps_to_404()
    {
        Assert.Equal("VOICE_AUDIO_NOT_FOUND", ErrorCode.VoiceAudioNotFound.ToWireName());
        Assert.Equal(404, ErrorCodeHttpStatus.Map("VOICE_AUDIO_NOT_FOUND"));
        Assert.Equal("音频不存在或已过期", ErrorCodeText.Describe(ErrorCode.VoiceAudioNotFound));
        Assert.NotEqual(nameof(ErrorCode.VoiceAudioNotFound), ErrorCodeText.Describe(ErrorCode.VoiceAudioNotFound));

        var error = ApiError.From(ErrorCode.VoiceAudioNotFound);
        Assert.Equal("VOICE_AUDIO_NOT_FOUND", error.ErrorCode);
        Assert.Equal("音频不存在或已过期", error.ErrorMessage);
        Assert.Equal(404, error.HttpStatus);

        // 只增不改：既有 404 组与相邻码不变
        Assert.Equal(404, ErrorCodeHttpStatus.Map("ORDER_NOT_FOUND"));
        Assert.Equal(404, ErrorCodeHttpStatus.Map("SOLD_OUT_NOT_FOUND"));
        Assert.Equal(409, ErrorCodeHttpStatus.Map("VOICE_TEMPLATE_NO_PREVIOUS"));
    }

    // ── 夹具 ────────────────────────────────────────────────────────────────────────────────

    private static async Task<(Guid Uid, AdminTerminalDto Dto)> ResolveTerminalAsync(KdsApiTestHost host, string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var item = terminals.Items.Single(x => x.TerminalCode == terminalCode);
        return (item.Uid, item);
    }

    private static async Task<HttpResponseMessage> GetAudioAsync(
        HttpClient client,
        Guid terminalId,
        Guid callLogUid,
        string? deviceKeyHeader = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/Terminal/{terminalId}/Voice/Audio/{callLogUid}");
        if (deviceKeyHeader is not null)
        {
            request.Headers.TryAddWithoutValidation(DeviceKeyHeaderName, deviceKeyHeader);
        }

        return await client.SendAsync(request);
    }

    private static async Task<(HttpStatusCode Status, string Raw)> PostAckJsonAsync(
        HttpClient client,
        Guid terminalId,
        string rawJson,
        string? deviceKeyHeader = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/Terminal/{terminalId}/Voice/Ack")
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json"),
        };
        if (deviceKeyHeader is not null)
        {
            request.Headers.TryAddWithoutValidation(DeviceKeyHeaderName, deviceKeyHeader);
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task SeedCallLogAsync(
        KdsApiTestHost host,
        Guid callLogUid,
        Guid terminalId,
        string speakResult = VoiceSpeakResults.Skipped,
        string? skipReason = null,
        string? errorMessage = null)
    {
        await using var db = host.CreateDbContext();
        db.CallLogs.Add(new CallLog
        {
            Uid = callLogUid,
            StoreId = host.Options.StoreId,
            OrderId = Guid.NewGuid(),
            TableId = Guid.NewGuid(),
            TableCodeSnapshot = "A05",
            TerminalId = terminalId,
            PlayTerminalId = terminalId,
            OperatorName = "测试",
            TriggerSource = "Manual",
            RenderedText = "A05桌，菜品已好",
            TemplateKind = "Call",
            Lang = "zh-CN",
            TtsProvider = "LocalSapi",
            SpeakResult = speakResult,
            SkipReason = skipReason,
            ErrorMessage = errorMessage,
            BusinessDate = new DateOnly(2026, 12, 29),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task AssertCallLogAsync(
        KdsApiTestHost host,
        Guid callLogUid,
        string expectedSpeakResult,
        string? expectedErrorMessage)
    {
        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == callLogUid);
        Assert.Equal(expectedSpeakResult, row.SpeakResult);
        Assert.Equal(expectedErrorMessage, row.ErrorMessage);
        Assert.Null(row.SkipReason);
    }

    private static async Task SetDeviceKeyAndReloadAsync(KdsApiTestHost host, Guid terminalId, string? deviceKey)
    {
        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == terminalId);
            row.DeviceKey = deviceKey;
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
    }

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var journal = host.Services.GetRequiredService<RevisionJournal>();
        await using var db = host.CreateDbContext();
        var data = await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now);
        snapshot.Load(data);
        journal.Reset(snapshot.Revision);
    }

    /// <summary>造一段最小 RIFF/WAVE 字节（44 字节头 + <paramref name="dataBytes"/> 字节 data）。</summary>
    private static byte[] SampleWav(int dataBytes)
    {
        var bytes = new byte[44 + dataBytes];
        Encoding.ASCII.GetBytes("RIFF").CopyTo(bytes, 0);
        BitConverter.GetBytes(36 + dataBytes).CopyTo(bytes, 4);
        Encoding.ASCII.GetBytes("WAVEfmt ").CopyTo(bytes, 8);
        BitConverter.GetBytes(16).CopyTo(bytes, 16);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 20);
        BitConverter.GetBytes((short)1).CopyTo(bytes, 22);
        BitConverter.GetBytes(8000).CopyTo(bytes, 24);
        BitConverter.GetBytes(16000).CopyTo(bytes, 28);
        BitConverter.GetBytes((short)2).CopyTo(bytes, 32);
        BitConverter.GetBytes((short)16).CopyTo(bytes, 34);
        Encoding.ASCII.GetBytes("data").CopyTo(bytes, 36);
        BitConverter.GetBytes(dataBytes).CopyTo(bytes, 40);
        for (var i = 0; i < dataBytes; i++)
        {
            bytes[44 + i] = (byte)(i % 251);
        }

        return bytes;
    }
}
