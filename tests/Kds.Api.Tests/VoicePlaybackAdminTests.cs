namespace Kds.Api.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Reference;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 语音播报-卡5 管理端窄写端点（设计 <c>docs/Design/voice-screen-playback.md</c> §4.11 / §10 V9）：
/// <c>PUT /api/Admin/terminals/{uid}/Voice</c>、<c>PUT /api/Admin/StoreConfig/Voice</c>、
/// <c>AdminTerminalDto</c> 3 字段、整块 PUT 不重置新列、<c>StoreConfig/Voice</c> 不推 ConfigChanged 且不递增 ConfigVersion。
/// </summary>
public sealed class VoicePlaybackAdminTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string CookScreenCode = "SCR-COOK-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";

    private static readonly Guid PrepId = SeedIdentifiers.TerminalConfig(PrepScreenCode);
    private static readonly Guid CookId = SeedIdentifiers.TerminalConfig(CookScreenCode);
    private static readonly Guid ExpoId = SeedIdentifiers.TerminalConfig(ExpoScreenCode);

    private const string StoreVoicePath = "/api/Admin/StoreConfig/Voice";

    // ── PUT /api/Admin/terminals/{uid}/Voice ───────────────────────────────────────────────────────

    [Fact]
    public async Task Put_terminal_voice_missing_or_null_EnableVoice_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var bv = await ConfigVersionAsync(host, ExpoId);

        foreach (var payload in new[] { "{}", """{"EnableVoice":null}""", """{"CallRepeatCount":2}""" })
        {
            var (status, body) = await PutJsonAsync(host, $"/api/Admin/terminals/{ExpoId}/Voice", payload);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("EnableVoiceRequired", error.Reason);
        }

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
        Assert.True(row.EnableVoice);
        Assert.Equal(1, row.CallRepeatCount);
        Assert.Equal(bv, row.ConfigVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(6)]
    [InlineData(-1)]
    public async Task Put_terminal_voice_repeat_out_of_range_is_validation_failed(int repeat)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (status, body) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            $$"""{"EnableVoice":true,"CallRepeatCount":{{repeat}}}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("CallRepeatCountOutOfRange", error.Reason);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    public async Task Put_terminal_voice_accepts_inclusive_repeat_bounds(int repeat)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (status, body) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            $$"""{"EnableVoice":true,"CallRepeatCount":{{repeat}}}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal(repeat, written.Item.CallRepeatCount);
    }

    [Fact]
    public async Task Put_terminal_voice_unknown_or_soft_deleted_terminal_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var unknown = Guid.NewGuid();
        var (unknownStatus, unknownBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{unknown}/Voice",
            """{"EnableVoice":false}""");
        Assert.Equal(HttpStatusCode.BadRequest, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("VALIDATION_FAILED", unknownError.ErrorCode);
        Assert.Equal($"TerminalNotFound:{unknown:D}", unknownError.Reason);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == ExpoId);
            row.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        var (deletedStatus, deletedBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":false}""");
        Assert.Equal(HttpStatusCode.BadRequest, deletedStatus);
        var deletedError = KdsApiTestHost.Parse<ApiError>(deletedBody);
        Assert.Equal("VALIDATION_FAILED", deletedError.ErrorCode);
        Assert.Equal($"TerminalNotFound:{ExpoId:D}", deletedError.Reason);
    }

    [Fact]
    public async Task Put_terminal_voice_updates_row_bumps_version_and_pushes_only_that_terminal()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var aVersion = await ConfigVersionAsync(host, PrepId);
        var bVersion = await ConfigVersionAsync(host, ExpoId);
        var auditBefore = await CountBusinessOperationLogsAsync(host);

        await using var clientA = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, PrepId);
        await using var clientB = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await Task.Delay(300);

        var (status, body) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":false,"CallRepeatCount":3}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal(ExpoId, written.Item.Uid);
        Assert.False(written.Item.EnableVoice);
        Assert.True(written.Item.EnableCall);
        Assert.Equal(3, written.Item.CallRepeatCount);
        Assert.Equal(bVersion + 1, written.Item.ConfigVersion);

        // 只推 B 组；载荷带 EnableVoice / EnableCall / CallRepeatCount
        var frame = await clientB.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var doc = JsonDocument.Parse(frame!);
        var payload = doc.RootElement.GetProperty("arguments")[0];
        Assert.Equal(ExpoId, payload.GetProperty("TerminalId").GetGuid());
        Assert.Equal(bVersion + 1, payload.GetProperty("ConfigVersion").GetInt32());
        Assert.False(payload.GetProperty("EnableVoice").GetBoolean());
        Assert.True(payload.GetProperty("EnableCall").GetBoolean());
        Assert.Equal(3, payload.GetProperty("CallRepeatCount").GetInt32());
        Assert.Null(await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        // /Config 立即读到新值
        var configB = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{ExpoId}/Config");
        Assert.False(configB.EnableVoice);
        Assert.True(configB.EnableCall);
        Assert.Equal(3, configB.CallRepeatCount);
        Assert.Equal(bVersion + 1, configB.ConfigVersion);

        // 库：只有 B 行变化；UpdatedBy=Admin；时间秒级
        await using var db = host.CreateDbContext();
        var rowA = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == PrepId);
        var rowB = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
        Assert.False(rowB.EnableVoice);
        Assert.Equal(3, rowB.CallRepeatCount);
        Assert.Equal(bVersion + 1, rowB.ConfigVersion);
        Assert.Equal("Admin", rowB.UpdatedBy);
        Assert.Equal(TimeSpan.Zero, TimeSpan.FromTicks(rowB.UpdatedAt.Ticks % TimeSpan.TicksPerSecond));
        Assert.True(rowA.EnableVoice);
        Assert.Equal(aVersion, rowA.ConfigVersion);

        // 不写 OperationLog
        Assert.Equal(auditBefore, await CountBusinessOperationLogsAsync(host));

        // 管理端列表 / DTO 三字段同步
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var itemB = terminals.Items.Single(x => x.Uid == ExpoId);
        Assert.False(itemB.EnableVoice);
        Assert.True(itemB.EnableCall);
        Assert.Equal(3, itemB.CallRepeatCount);
    }

    [Fact]
    public async Task Put_terminal_voice_is_idempotent_and_omitted_repeat_keeps_existing_value()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var bVersion = await ConfigVersionAsync(host, ExpoId);

        var (firstStatus, firstBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":false,"CallRepeatCount":4}""");
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        var first = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(firstBody);
        Assert.Equal(bVersion + 1, first.Item.ConfigVersion);
        Assert.False(first.Item.EnableVoice);
        Assert.Equal(4, first.Item.CallRepeatCount);

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var revisionAfterFirst = snapshot.Revision;
        DateTimeOffset updatedAtAfterFirst;
        await using (var db = host.CreateDbContext())
        {
            updatedAtAfterFirst = (await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId)).UpdatedAt;
        }

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await Task.Delay(300);

        // 省略 CallRepeatCount = 不改；EnableVoice 同值 → 幂等（不写库 / 不递增 / 不重载 / 不推送）
        var (secondStatus, secondBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":false}""");
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var second = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(secondBody);
        Assert.Equal("OK", second.ErrorCode);
        Assert.False(second.Item.EnableVoice);
        Assert.Equal(4, second.Item.CallRepeatCount);
        Assert.Equal(bVersion + 1, second.Item.ConfigVersion);
        Assert.Equal(revisionAfterFirst, snapshot.Revision);
        Assert.Null(await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
            Assert.Equal(bVersion + 1, row.ConfigVersion);
            Assert.Equal(4, row.CallRepeatCount);
            Assert.Equal(updatedAtAfterFirst, row.UpdatedAt);
        }
    }

    [Fact]
    public async Task Put_terminal_voice_only_changes_repeat_when_EnableVoice_same()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var bVersion = await ConfigVersionAsync(host, ExpoId);

        var (status, body) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"CallRepeatCount":2}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.True(written.Item.EnableVoice);
        Assert.Equal(2, written.Item.CallRepeatCount);
        Assert.Equal(bVersion + 1, written.Item.ConfigVersion);
    }

    // ── PUT /api/Admin/StoreConfig/Voice ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Put_store_voice_invalid_or_missing_output_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        foreach (var payload in new[]
                 {
                     "{}",
                     """{"VoiceOutput":null}""",
                     """{"VoiceOutput":""}""",
                     """{"VoiceOutput":"Both"}""",
                     """{"VoiceOutput":"Screen Master"}""",
                 })
        {
            var (status, body) = await PutJsonAsync(host, StoreVoicePath, payload);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("InvalidVoiceOutput", error.Reason);
        }

        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(x => x.Uid).FirstAsync();
        Assert.Equal("Screen", store.VoiceOutput);
        Assert.Null(store.VoiceTerminalId);
    }

    [Fact]
    public async Task Put_store_voice_unknown_or_soft_deleted_terminal_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var unknown = Guid.NewGuid();
        var (unknownStatus, unknownBody) = await PutJsonAsync(
            host,
            StoreVoicePath,
            $$"""{"VoiceOutput":"Screen","VoiceTerminalId":"{{unknown:D}}"}""");
        Assert.Equal(HttpStatusCode.BadRequest, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("VALIDATION_FAILED", unknownError.ErrorCode);
        Assert.Equal("VoiceTerminalNotFound", unknownError.Reason);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == CookId);
            row.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        var (deletedStatus, deletedBody) = await PutJsonAsync(
            host,
            StoreVoicePath,
            $$"""{"VoiceOutput":"Screen","VoiceTerminalId":"{{CookId:D}}"}""");
        Assert.Equal(HttpStatusCode.BadRequest, deletedStatus);
        var deletedError = KdsApiTestHost.Parse<ApiError>(deletedBody);
        Assert.Equal("VALIDATION_FAILED", deletedError.ErrorCode);
        Assert.Equal("VoiceTerminalNotFound", deletedError.Reason);
    }

    [Fact]
    public async Task Put_store_voice_allows_disabled_and_muted_terminal()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == CookId);
            row.IsEnabled = false;
            row.EnableVoice = false;
            await db.SaveChangesAsync();
        }

        var (status, body) = await PutJsonAsync(
            host,
            StoreVoicePath,
            $$"""{"VoiceOutput":"Screen","VoiceTerminalId":"{{CookId:D}}"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminStoreVoiceDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal("Screen", written.Item.VoiceOutput);
        Assert.Equal(CookId, written.Item.VoiceTerminalId);
    }

    [Fact]
    public async Task Put_store_voice_without_store_row_is_StoreConfigNotFound()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            db.StoreConfigs.RemoveRange(db.StoreConfigs);
            await db.SaveChangesAsync();
        }

        var (status, body) = await PutJsonAsync(host, StoreVoicePath, """{"VoiceOutput":"Screen"}""");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("StoreConfigNotFound", error.Reason);
    }

    [Fact]
    public async Task Put_store_voice_updates_dates_reloads_snapshot_without_config_changed_or_version_bump()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var before = await TerminalVersionsAsync(host);
        var auditBefore = await CountBusinessOperationLogsAsync(host);

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await Task.Delay(300);

        var (status, body) = await PutJsonAsync(
            host,
            StoreVoicePath,
            $$"""{"VoiceOutput":"screen","VoiceTerminalId":"{{CookId:D}}"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminStoreVoiceDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal("Screen", written.Item.VoiceOutput);
        Assert.Equal(CookId, written.Item.VoiceTerminalId);

        // 库：两列 + UpdatedAt/UpdatedBy
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.AsNoTracking().OrderBy(x => x.Uid).FirstAsync();
            Assert.Equal("Screen", store.VoiceOutput);
            Assert.Equal(CookId, store.VoiceTerminalId);
            Assert.Equal("Admin", store.UpdatedBy);
            Assert.Equal(TimeSpan.Zero, TimeSpan.FromTicks(store.UpdatedAt.Ticks % TimeSpan.TicksPerSecond));
        }

        // 快照立即重载（/Config 与 /Call 都用新值）
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.Equal("Screen", snapshot.Store.VoiceOutput);
        Assert.Equal(CookId, snapshot.Store.VoiceTerminalId);

        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{ExpoId}/Config");
        Assert.Equal("Screen", config.VoiceOutput);
        Assert.Equal(CookId, config.VoiceTerminalId);

        // /Call 按新落点走
        var context = await ResolveCallContextAsync(host);
        var (callStatus, callBody) = await host.PostAsync(
            $"/api/Terminal/{ExpoId}/Call",
            new { context.TableId, context.OrderId });
        Assert.Equal(HttpStatusCode.OK, callStatus);
        var call = KdsApiTestHost.Parse<CallResponse>(callBody);
        Assert.Equal("Screen", call.VoiceOutput);
        Assert.Equal(CookId, call.PlayTerminalId);

        // 不推 ConfigChanged、不递增任何终端 ConfigVersion、不写 OperationLog
        Assert.Null(await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));
        var after = await TerminalVersionsAsync(host);
        Assert.Equal(before, after);
        Assert.Equal(auditBefore, await CountBusinessOperationLogsAsync(host));

        // 切 Master + 清除播报屏（大小写/空白归一化）
        var (masterStatus, masterBody) = await PutJsonAsync(
            host,
            StoreVoicePath,
            """{"VoiceOutput":"  MASTER ","VoiceTerminalId":null}""");
        Assert.Equal(HttpStatusCode.OK, masterStatus);
        var master = KdsApiTestHost.Parse<AdminWriteResponse<AdminStoreVoiceDto>>(masterBody);
        Assert.Equal("Master", master.Item.VoiceOutput);
        Assert.Null(master.Item.VoiceTerminalId);
        Assert.Equal("Master", snapshot.Store.VoiceOutput);
        Assert.Null(snapshot.Store.VoiceTerminalId);
    }

    [Fact]
    public async Task Put_store_voice_same_value_is_idempotent_no_write_no_reload_no_push()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
            store.VoiceOutput = "Screen";
            store.VoiceTerminalId = CookId;
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var revision = snapshot.Revision;
        DateTimeOffset updatedAt;
        await using (var db = host.CreateDbContext())
        {
            updatedAt = (await db.StoreConfigs.AsNoTracking().OrderBy(x => x.Uid).FirstAsync()).UpdatedAt;
        }

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await Task.Delay(300);

        var (status, body) = await PutJsonAsync(
            host,
            StoreVoicePath,
            $$"""{"VoiceOutput":"  screen  ","VoiceTerminalId":"{{CookId:D}}"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminStoreVoiceDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal("Screen", written.Item.VoiceOutput);
        Assert.Equal(CookId, written.Item.VoiceTerminalId);

        Assert.Equal(revision, snapshot.Revision);
        Assert.Null(await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.AsNoTracking().OrderBy(x => x.Uid).FirstAsync();
            Assert.Equal(updatedAt, store.UpdatedAt);
            Assert.Equal("Screen", store.VoiceOutput);
            Assert.Equal(CookId, store.VoiceTerminalId);
        }
    }

    // ── 整块 PUT /api/Admin/terminals/{uid} 不碰三列 ────────────────────────────────────────────────

    [Fact]
    public async Task Full_terminal_put_does_not_reset_EnableVoice_EnableCall_CallRepeatCount()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var bVersion = await ConfigVersionAsync(host, ExpoId);

        // 窄写端点设置 EnableVoice / CallRepeatCount
        var (narrowStatus, narrowBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":false,"CallRepeatCount":4}""");
        Assert.Equal(HttpStatusCode.OK, narrowStatus);
        var narrow = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(narrowBody);
        Assert.Equal(bVersion + 1, narrow.Item.ConfigVersion);

        // 直写 EnableCall=false（无窄写端点，验证整块 PUT 不触碰）
        await using (var db = host.CreateDbContext())
        {
            var terminalRow = await db.TerminalConfigs.SingleAsync(x => x.Uid == ExpoId);
            terminalRow.EnableCall = false;
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await Task.Delay(300);

        var (editStatus, editBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}",
            $$"""
            {
              "TerminalCode": "{{ExpoScreenCode}}",
              "TerminalName": "传菜屏1-改名",
              "TerminalType": "Station",
              "Role": "Expo",
              "VisibleStages": ["Expo"],
              "EnableOperate": true,
              "IsEnabled": true
            }
            """);

        Assert.Equal(HttpStatusCode.OK, editStatus);
        var edited = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(editBody);
        Assert.Equal("OK", edited.ErrorCode);
        Assert.False(edited.Item.EnableVoice);
        Assert.False(edited.Item.EnableCall);
        Assert.Equal(4, edited.Item.CallRepeatCount);
        Assert.Equal(bVersion + 2, edited.Item.ConfigVersion);

        var frame = await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var doc = JsonDocument.Parse(frame!);
        var payload = doc.RootElement.GetProperty("arguments")[0];
        Assert.False(payload.GetProperty("EnableVoice").GetBoolean());
        Assert.False(payload.GetProperty("EnableCall").GetBoolean());
        Assert.Equal(4, payload.GetProperty("CallRepeatCount").GetInt32());

        await using var verify = host.CreateDbContext();
        var row = await verify.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
        Assert.False(row.EnableVoice);
        Assert.False(row.EnableCall);
        Assert.Equal(4, row.CallRepeatCount);
    }

    // ── AdminTerminalDto 尾部 +3 + 自检端点接线 ─────────────────────────────────────────────────────

    [Fact]
    public async Task Admin_terminals_list_exposes_three_voice_fields_in_PascalCase()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using var response = await host.Client.GetAsync("/api/Admin/terminals");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"EnableVoice\":true", raw, StringComparison.Ordinal);
        Assert.Contains("\"EnableCall\":true", raw, StringComparison.Ordinal);
        Assert.Contains("\"CallRepeatCount\":1", raw, StringComparison.Ordinal);

        var parsed = KdsApiTestHost.Parse<AdminListResponse<AdminTerminalDto>>(raw);
        Assert.Equal(5, parsed.Total);
        Assert.All(parsed.Items, item =>
        {
            Assert.True(item.EnableVoice);
            Assert.True(item.EnableCall);
            Assert.Equal(1, item.CallRepeatCount);
        });
    }

    [Fact]
    public async Task SelfCheck_endpoint_fills_voice_fields_and_reports_target_offline_until_screen_connects()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
            store.VoiceOutput = "Screen";
            store.VoiceTerminalId = CookId;
            await db.SaveChangesAsync();
        }

        var offline = await host.GetAsync<VoiceSelfCheckResult>("/api/Admin/Voice/SelfCheck");
        Assert.Equal("Screen", offline.VoiceOutput);
        Assert.Equal(CookId, offline.VoiceTerminalId);
        Assert.Equal(CookId, offline.EffectiveTargetTerminalId);
        Assert.Contains(offline.Items, item => item.Code == "VOICE_TERMINAL_OFFLINE" && item.Severity == "Info");

        // 真 SignalR 连接后在线口径生效 → Info 项消失
        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, CookId);
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        VoiceSelfCheckResult? online = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            online = await host.GetAsync<VoiceSelfCheckResult>("/api/Admin/Voice/SelfCheck");
            if (!online.Items.Any(item => item.Code == "VOICE_TERMINAL_OFFLINE"))
            {
                break;
            }

            await Task.Delay(100);
        }

        Assert.NotNull(online);
        Assert.DoesNotContain(online!.Items, item => item.Code == "VOICE_TERMINAL_OFFLINE");
    }

    // ── 夹具 ───────────────────────────────────────────────────────────────────────────────────────

    private sealed record CallContext(Guid OrderId, Guid TableId);

    private static async Task<CallContext> ResolveCallContextAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var order = await db.OrderHeaders.AsNoTracking().SingleAsync(x => x.PosOrderNo == "DEMO-KDS-0001");
        var relation = await db.OrderTableRels.AsNoTracking()
            .SingleAsync(x => x.OrderId == order.OrderId && x.Status == "Active");
        return new CallContext(order.OrderId, relation.TableId);
    }

    private static async Task<int> ConfigVersionAsync(KdsApiTestHost host, Guid terminalId)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.Single(x => x.Uid == terminalId).ConfigVersion;
    }

    private static async Task<Dictionary<Guid, int>> TerminalVersionsAsync(KdsApiTestHost host)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.ToDictionary(item => item.Uid, item => item.ConfigVersion);
    }

    private static async Task<int> CountBusinessOperationLogsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck");
    }

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        await using var db = host.CreateDbContext();
        snapshot.Load(await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now));
    }

    private static async Task<(HttpStatusCode Status, string Body)> PutJsonAsync(
        KdsApiTestHost host,
        string path,
        string rawJson)
    {
        using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
        using var response = await host.Client.PutAsync(path, content);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body);
    }
}
