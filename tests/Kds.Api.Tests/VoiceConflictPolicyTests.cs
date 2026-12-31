namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Ports.Voice;
using Kds.Core.Voice;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 语音播报冲突策略-卡2（设计 <c>docs/Design/voice-playback-conflict-policy.md</c> §4.3 / §4.4 / §4.5 / §10.1 T3 T4）：
/// 管理端窄写 <c>PUT /api/Admin/terminals/{uid}/Voice</c> 的 <c>VoiceConflictPolicy</c> 正/反（B16–B21 / B41）、
/// <c>/Config</c> 尾字段（B22）、<c>AdminTerminalDto</c> 尾字段、派发链路 <c>ResolveConflictPolicy</c>（B14 / B15）。
/// </summary>
public sealed class VoiceConflictPolicyTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string CookScreenCode = "SCR-COOK-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";
    private const string DemoOrder1 = "DEMO-KDS-0001";
    private const string Password = "Passw0rd!2026";

    private static readonly Guid PrepId = SeedIdentifiers.TerminalConfig(PrepScreenCode);
    private static readonly Guid CookId = SeedIdentifiers.TerminalConfig(CookScreenCode);
    private static readonly Guid ExpoId = SeedIdentifiers.TerminalConfig(ExpoScreenCode);

    // ── T3：写端点正/反 ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Both")]
    [InlineData("Interrupt")]
    [InlineData("Queue Preempt")]
    [InlineData("Preempted")]
    [InlineData("")]
    [InlineData("   ")]
    public async Task B16_Put_terminal_voice_invalid_conflict_policy_is_validation_failed(string raw)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var before = await ConfigVersionAsync(host, ExpoId);
        var revisionBefore = host.Services.GetRequiredService<MasterSnapshot>().Revision;

        var (status, body) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            $$"""{"EnableVoice":true,"VoiceConflictPolicy":"{{raw}}"}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("InvalidVoiceConflictPolicy", error.Reason);

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
        Assert.Equal(VoiceConflictPolicies.Queue, row.VoiceConflictPolicy);
        Assert.Equal(before, row.ConfigVersion);
        Assert.Equal(revisionBefore, host.Services.GetRequiredService<MasterSnapshot>().Revision);
    }

    [Fact]
    public async Task B17_Put_terminal_voice_normalizes_conflict_policy_case_and_whitespace()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var before = await ConfigVersionAsync(host, ExpoId);

        var (status, body) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":" preempt "}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal("Preempt", written.Item.VoiceConflictPolicy);
        Assert.Equal(before + 1, written.Item.ConfigVersion);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
            Assert.Equal("Preempt", row.VoiceConflictPolicy);
            Assert.Equal(before + 1, row.ConfigVersion);
        }

        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{ExpoId}/Config");
        Assert.Equal("Preempt", config.VoiceConflictPolicy);

        // 大写回落 Queue
        var (backStatus, backBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":"QUEUE"}""");
        Assert.Equal(HttpStatusCode.OK, backStatus);
        var back = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(backBody);
        Assert.Equal("Queue", back.Item.VoiceConflictPolicy);
        Assert.Equal(before + 2, back.Item.ConfigVersion);
    }

    [Fact]
    public async Task B18_Put_terminal_voice_validation_order_is_EnableVoice_then_repeat_then_policy_then_existence()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var unknown = Guid.NewGuid();

        // ① 缺 EnableVoice（即使策略非法 / 次数越界）→ EnableVoiceRequired
        foreach (var payload in new[]
                 {
                     """{"VoiceConflictPolicy":"Both"}""",
                     """{"EnableVoice":null,"CallRepeatCount":9,"VoiceConflictPolicy":"Both"}""",
                 })
        {
            var (status, body) = await PutJsonAsync(host, $"/api/Admin/terminals/{ExpoId}/Voice", payload);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("EnableVoiceRequired", error.Reason);
        }

        // ② 次数越界先于策略非法 → CallRepeatCountOutOfRange
        var (repeatStatus, repeatBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"CallRepeatCount":9,"VoiceConflictPolicy":"Both"}""");
        Assert.Equal(HttpStatusCode.BadRequest, repeatStatus);
        var repeatError = KdsApiTestHost.Parse<ApiError>(repeatBody);
        Assert.Equal("VALIDATION_FAILED", repeatError.ErrorCode);
        Assert.Equal("CallRepeatCountOutOfRange", repeatError.Reason);

        // ③ 策略非法先于存在性（未知 uid / 软删 uid 都给 InvalidVoiceConflictPolicy）
        var (unknownStatus, unknownBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{unknown}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":"Both"}""");
        Assert.Equal(HttpStatusCode.BadRequest, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("VALIDATION_FAILED", unknownError.ErrorCode);
        Assert.Equal("InvalidVoiceConflictPolicy", unknownError.Reason);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == ExpoId);
            row.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        var (deletedStatus, deletedBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":"Both"}""");
        Assert.Equal(HttpStatusCode.BadRequest, deletedStatus);
        var deletedError = KdsApiTestHost.Parse<ApiError>(deletedBody);
        Assert.Equal("InvalidVoiceConflictPolicy", deletedError.Reason);

        // ④ 输入合法后才判存在性 → TerminalNotFound:{uid}
        var (missingStatus, missingBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{unknown}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":"Preempt"}""");
        Assert.Equal(HttpStatusCode.BadRequest, missingStatus);
        var missingError = KdsApiTestHost.Parse<ApiError>(missingBody);
        Assert.Equal("VALIDATION_FAILED", missingError.ErrorCode);
        Assert.Equal($"TerminalNotFound:{unknown:D}", missingError.Reason);
    }

    [Fact]
    public async Task B19_Put_terminal_voice_conflict_policy_same_value_is_idempotent_no_write_no_bump_no_push()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var (setStatus, setBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":"Preempt"}""");
        Assert.Equal(HttpStatusCode.OK, setStatus);
        var set = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(setBody);
        var version = set.Item.ConfigVersion;

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var revisionAfterSet = snapshot.Revision;
        DateTimeOffset updatedAtAfterSet;
        await using (var db = host.CreateDbContext())
        {
            updatedAtAfterSet = (await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId)).UpdatedAt;
        }

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await Task.Delay(300);

        // 同值（大小写/空白归一化后相同）再 PUT → 幂等：不写库 / 不递增 / 不重载 / 不推送
        var (sameStatus, sameBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":" preempt "}""");
        Assert.Equal(HttpStatusCode.OK, sameStatus);
        var same = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(sameBody);
        Assert.Equal("OK", same.ErrorCode);
        Assert.Equal("Preempt", same.Item.VoiceConflictPolicy);
        Assert.Equal(version, same.Item.ConfigVersion);
        Assert.Equal(revisionAfterSet, snapshot.Revision);
        Assert.Null(await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
            Assert.Equal("Preempt", row.VoiceConflictPolicy);
            Assert.Equal(version, row.ConfigVersion);
            Assert.Equal(updatedAtAfterSet, row.UpdatedAt);
        }
    }

    [Fact]
    public async Task B20_Put_terminal_voice_conflict_policy_change_writes_column_bumps_version_pushes_only_self_and_next_call_carries_it()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var before = await ConfigVersionAsync(host, ExpoId);
        var auditBefore = await CountBusinessOperationLogsAsync(host);
        await UpdateStoreAsync(host, store => store.TtsProvider = "LocalSapi");

        await using var clientA = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, PrepId);
        await using var clientB = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await Task.Delay(300);

        // 只改策略（其余两值显式带当前值，保持业务等价）
        var (status, body) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"CallRepeatCount":1,"VoiceConflictPolicy":"Preempt"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal(ExpoId, written.Item.Uid);
        Assert.Equal("Preempt", written.Item.VoiceConflictPolicy);
        Assert.True(written.Item.EnableVoice);
        Assert.Equal(1, written.Item.CallRepeatCount);
        Assert.Equal(before + 1, written.Item.ConfigVersion);

        // 只推本终端组；载荷含新值
        var frame = await clientB.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using (var doc = JsonDocument.Parse(frame!))
        {
            var payload = doc.RootElement.GetProperty("arguments")[0];
            Assert.Equal(ExpoId, payload.GetProperty("TerminalId").GetGuid());
            Assert.Equal(before + 1, payload.GetProperty("ConfigVersion").GetInt32());
            Assert.Equal("Preempt", payload.GetProperty("VoiceConflictPolicy").GetString());
            Assert.True(payload.GetProperty("EnableVoice").GetBoolean());
            Assert.Equal(1, payload.GetProperty("CallRepeatCount").GetInt32());
        }

        Assert.Null(await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        // 库：新值 + UpdatedAt 秒级 + UpdatedBy=Admin；不写 OperationLog
        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
            Assert.Equal("Preempt", row.VoiceConflictPolicy);
            Assert.Equal(before + 1, row.ConfigVersion);
            Assert.Equal("Admin", row.UpdatedBy);
            Assert.Equal(TimeSpan.Zero, TimeSpan.FromTicks(row.UpdatedAt.Ticks % TimeSpan.TicksPerSecond));
        }

        Assert.Equal(auditBefore, await CountBusinessOperationLogsAsync(host));

        // /Config 与 /Admin/terminals 立即见新值
        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{ExpoId}/Config");
        Assert.Equal("Preempt", config.VoiceConflictPolicy);
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal("Preempt", terminals.Items.Single(x => x.Uid == ExpoId).VoiceConflictPolicy);

        // 下一条 /Call 的 VoiceJob 立即带新策略（不等下次 /Config 拉取）
        var context = await ResolveContextAsync(host, DemoOrder1);
        var (outcome, job) = await CallWithQueueAsync(host, ExpoId, new CallRequest(context.TableId, context.OrderId), At(9, 0, 0));
        Assert.True(outcome.IsSuccess, $"call failed: {outcome.Error?.ErrorCode} {outcome.Error?.Reason}");
        Assert.NotNull(job);
        Assert.Equal("Screen", job!.Output);
        Assert.Equal(ExpoId, job.TargetTerminalId);
        Assert.Equal("Preempt", job.ConflictPolicy);
    }

    [Fact]
    public async Task B21_Full_terminal_put_does_not_reset_VoiceConflictPolicy()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var (narrowStatus, narrowBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":"Preempt"}""");
        Assert.Equal(HttpStatusCode.OK, narrowStatus);
        var narrow = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(narrowBody);
        var version = narrow.Item.ConfigVersion;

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
        Assert.Equal("Preempt", edited.Item.VoiceConflictPolicy);
        Assert.Equal(version + 1, edited.Item.ConfigVersion);

        var frame = await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using (var doc = JsonDocument.Parse(frame!))
        {
            var payload = doc.RootElement.GetProperty("arguments")[0];
            Assert.Equal("Preempt", payload.GetProperty("VoiceConflictPolicy").GetString());
        }

        await using var verify = host.CreateDbContext();
        var row = await verify.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
        Assert.Equal("Preempt", row.VoiceConflictPolicy);
    }

    [Fact]
    public async Task B41_Put_terminal_voice_conflict_policy_enforces_ConfigEdit_session_and_csrf_header()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("owner1", Password, accountType: "Admin", role: "Owner");
        await host.SeedAccountAsync("viewer1", Password, accountType: "Admin", role: "Viewer");

        async Task AssertUnchangedAsync()
        {
            await using var db = host.CreateDbContext();
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
            Assert.Equal("Queue", row.VoiceConflictPolicy);
        }

        // ① 无会话（带 CSRF）→ 401 AUTH_REQUIRED
        using (var anonymous = host.CreateAnonymousClient())
        {
            anonymous.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
            using var response = await anonymous.PutAsync(
                $"/api/Admin/terminals/{ExpoId}/Voice",
                JsonContent.Create(new { EnableVoice = true, VoiceConflictPolicy = "Preempt" }));
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
        }

        await AssertUnchangedAsync();

        // ② Owner 会话但缺 X-Kds-Request: 1 → 403 FORBIDDEN MissingCsrfHeader
        using var ownerNoCsrf = host.CreateAnonymousClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(ownerNoCsrf, "owner1", Password)).Status);
        using (var response = await ownerNoCsrf.PutAsync(
            $"/api/Admin/terminals/{ExpoId}/Voice",
            JsonContent.Create(new { EnableVoice = true, VoiceConflictPolicy = "Preempt" })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingCsrfHeader", error.Reason);
        }

        await AssertUnchangedAsync();

        // ③ Viewer（有 CSRF、无 CONFIG_EDIT）→ 403 FORBIDDEN MissingPermission:CONFIG_EDIT
        using var viewer = host.CreateAnonymousClient();
        viewer.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(viewer, "viewer1", Password)).Status);
        using (var response = await viewer.PutAsync(
            $"/api/Admin/terminals/{ExpoId}/Voice",
            JsonContent.Create(new { EnableVoice = true, VoiceConflictPolicy = "Preempt" })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingPermission:CONFIG_EDIT", error.Reason);
        }

        await AssertUnchangedAsync();

        // ④ Owner 会话 + CSRF（host.Client）→ 放行并落库
        var (status, body) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":"Preempt"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Preempt", KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body).Item.VoiceConflictPolicy);
    }

    // ── T4：读路径 + 派发链路 ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B22_Config_endpoint_exposes_VoiceConflictPolicy_normalized_from_snapshot()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using (var response = await host.Client.GetAsync($"/api/Terminal/{ExpoId}/Config"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"VoiceConflictPolicy\":\"Queue\"", raw, StringComparison.Ordinal);
        }

        // B15：库内脏值（大小写/空白）→ 快照归一化 Preempt → /Config 回显 Preempt
        await UpdateTerminalAsync(host, ExpoId, t => t.VoiceConflictPolicy = " preempt ");
        var preempt = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{ExpoId}/Config");
        Assert.Equal("Preempt", preempt.VoiceConflictPolicy);

        // B15：无法识别的脏值 → 归一化 Queue
        await UpdateTerminalAsync(host, ExpoId, t => t.VoiceConflictPolicy = "Interrupt");
        var dirty = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{ExpoId}/Config");
        Assert.Equal("Queue", dirty.VoiceConflictPolicy);

        // 先写后读不漂移：写端点落规范值 → /Config 原样
        await UpdateTerminalAsync(host, ExpoId, t => t.VoiceConflictPolicy = "Queue");
        var (putStatus, _) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/Voice",
            """{"EnableVoice":true,"VoiceConflictPolicy":"Preempt"}""");
        Assert.Equal(HttpStatusCode.OK, putStatus);
        var afterPut = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{ExpoId}/Config");
        Assert.Equal("Preempt", afterPut.VoiceConflictPolicy);
    }

    [Fact]
    public async Task T4_Admin_terminals_list_exposes_VoiceConflictPolicy_tail_field()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using (var response = await host.Client.GetAsync("/api/Admin/terminals"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"VoiceConflictPolicy\":\"Queue\"", raw, StringComparison.Ordinal);
        }

        var parsed = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal(5, parsed.Total);
        Assert.All(parsed.Items, item => Assert.Equal("Queue", item.VoiceConflictPolicy));

        await UpdateTerminalAsync(host, CookId, t => t.VoiceConflictPolicy = "Preempt");
        var after = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal("Preempt", after.Items.Single(x => x.Uid == CookId).VoiceConflictPolicy);
        Assert.Equal("Queue", after.Items.Single(x => x.Uid == PrepId).VoiceConflictPolicy);
    }

    [Fact]
    public async Task T4_tail_defaults_of_new_contract_fields_are_Queue()
    {
        var dto = new VoicePlayDto(
            Guid.NewGuid(),
            "A05桌，菜品已好",
            "zh-CN",
            "/api/Terminal/3f0a0000-0000-0000-0000-000000000002/Voice/Audio/c0a1e2f3-0000-0000-0000-000000000001",
            "audio/wav",
            3183,
            100,
            2,
            new DateTimeOffset(2026, 12, 29, 12, 1, 0, TimeSpan.FromHours(8)));
        Assert.Equal("Queue", dto.ConflictPolicy);

        var preempt = dto with { ConflictPolicy = "Preempt" };
        Assert.Equal("Preempt", preempt.ConflictPolicy);

        var config = new TerminalConfigResponse("OK", Guid.NewGuid(), 1, true, false, 0);
        Assert.Equal("Queue", config.VoiceConflictPolicy);

        var changed = new ConfigChangedDto(Guid.NewGuid(), 1, false, 0);
        Assert.Equal("Queue", changed.VoiceConflictPolicy);

        var job = new VoiceJob(Guid.NewGuid(), "A05桌，菜品已好", "zh-CN", 100, 0, null, 1, "LocalSapi");
        Assert.Equal("Queue", job.ConflictPolicy);
    }

    [Fact]
    public async Task B14_Master_mode_always_uses_Queue_even_when_screen_policy_is_Preempt()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "LocalSapi";
            store.VoiceOutput = "Master";
        });
        await UpdateTerminalAsync(host, ExpoId, t => t.VoiceConflictPolicy = "Preempt");

        var (outcome, job) = await CallWithQueueAsync(
            host,
            ExpoId,
            new CallRequest(context.TableId, context.OrderId),
            At(9, 0, 0));
        Assert.True(outcome.IsSuccess, $"call failed: {outcome.Error?.ErrorCode} {outcome.Error?.Reason}");
        Assert.NotNull(job);
        Assert.Equal("Master", job!.Output);
        Assert.Null(job.TargetTerminalId);
        Assert.Equal("Queue", job.ConflictPolicy);

        // 纯函数：Master 模式即使配了播报屏也回 Queue
        using var scope = host.Services.CreateScope();
        var service = CreateCallService(host, scope, out _);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var voiceTarget = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.Equal("Master", voiceTarget.Output);
        Assert.Equal("Queue", service.ResolveConflictPolicy(voiceTarget));
    }

    [Fact]
    public async Task B14_B15_ResolveConflictPolicy_matrix_covers_screen_master_invalid_and_dirty_values()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        using var scope = host.Services.CreateScope();
        var service = CreateCallService(host, scope, out _);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();

        // ① Screen 默认（Queue）→ Queue
        await UpdateTerminalAsync(host, ExpoId, t => t.VoiceConflictPolicy = "Queue");
        var screenDefault = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.Equal("Queue", service.ResolveConflictPolicy(screenDefault));

        // ② Screen + 目标屏 Preempt（脏值大小写/空白经快照归一化）→ Preempt
        await UpdateTerminalAsync(host, ExpoId, t => t.VoiceConflictPolicy = " PREEMPT ");
        var screenPreempt = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.Equal("Preempt", service.ResolveConflictPolicy(screenPreempt));

        // ③ Screen + 目标屏无法识别的脏值 → Queue
        await UpdateTerminalAsync(host, ExpoId, t => t.VoiceConflictPolicy = "Interrupt");
        var screenDirty = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.Equal("Queue", service.ResolveConflictPolicy(screenDirty));

        // ④ Screen + 无目标屏（发起屏 null 且未配播报屏）→ IsValid=false → Queue
        var invalid = service.ResolveVoiceTarget(snapshot.Store, initiatorTerminalId: null);
        Assert.False(invalid.IsValid);
        Assert.Equal("Queue", service.ResolveConflictPolicy(invalid));

        // ⑤ Screen + 目标屏不存在 → IsValid=false → Queue
        await UpdateStoreAsync(host, store => store.VoiceTerminalId = Guid.NewGuid());
        var missing = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.False(missing.IsValid);
        Assert.Equal("Queue", service.ResolveConflictPolicy(missing));

        // ⑥ Master → Queue（即使屏策略是 Preempt）
        await UpdateStoreAsync(host, store =>
        {
            store.VoiceOutput = "Master";
            store.VoiceTerminalId = ExpoId;
        });
        await UpdateTerminalAsync(host, ExpoId, t => t.VoiceConflictPolicy = "Preempt");
        var master = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.Equal("Master", master.Output);
        Assert.Equal("Queue", service.ResolveConflictPolicy(master));
    }

    // ── 夹具 ───────────────────────────────────────────────────────────────────────────────────────

    private sealed record CallContext(Guid OrderId, Guid TableId);

    private sealed record LoginAttempt(HttpStatusCode Status, string? Token);

    private static DateTimeOffset At(int hour, int minute, int second)
        => new(2026, 12, 26, hour, minute, second, TimeSpan.FromHours(8));

    private static async Task<CallContext> ResolveContextAsync(KdsApiTestHost host, string posOrderNo)
    {
        await using var db = host.CreateDbContext();
        var order = await db.OrderHeaders.AsNoTracking().SingleAsync(x => x.PosOrderNo == posOrderNo);
        var relation = await db.OrderTableRels.AsNoTracking()
            .SingleAsync(x => x.OrderId == order.OrderId && x.Status == "Active");
        return new CallContext(order.OrderId, relation.TableId);
    }

    private static CallService CreateCallService(KdsApiTestHost host, IServiceScope scope, out VoiceCallQueue queue)
    {
        var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var templates = host.Services.GetRequiredService<VoiceTemplateCache>();
        var registry = host.Services.GetRequiredService<TtsProviderRegistry>();
        var options = host.Services.GetRequiredService<VoiceOptions>();
        queue = new VoiceCallQueue(options, NullLogger<VoiceCallQueue>.Instance);
        return new CallService(
            snapshot,
            db,
            templates,
            registry,
            queue,
            options,
            NullLogger<CallService>.Instance);
    }

    private static async Task<(ApiOutcome<CallResponse> Outcome, VoiceJob? Job)> CallWithQueueAsync(
        KdsApiTestHost host,
        Guid terminalId,
        CallRequest request,
        DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        var service = CreateCallService(host, scope, out var queue);
        var outcome = await service.CallAsync(terminalId, request, now);
        VoiceJob? job = null;
        if (queue.Count > 0)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await foreach (var item in queue.ReadAllAsync(cts.Token))
            {
                job = item;
                break;
            }
        }

        return (outcome, job);
    }

    private static async Task<int> ConfigVersionAsync(KdsApiTestHost host, Guid terminalId)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.Single(x => x.Uid == terminalId).ConfigVersion;
    }

    private static async Task<int> CountBusinessOperationLogsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck");
    }

    private static async Task UpdateStoreAsync(KdsApiTestHost host, Action<StoreConfig> mutate)
    {
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
            mutate(store);
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
    }

    private static async Task UpdateTerminalAsync(KdsApiTestHost host, Guid terminalId, Action<TerminalConfig> mutate)
    {
        await using (var db = host.CreateDbContext())
        {
            var terminal = await db.TerminalConfigs.SingleAsync(x => x.Uid == terminalId);
            mutate(terminal);
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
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

    private static async Task<LoginAttempt> LoginAsync(HttpClient client, string userName, string password)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
        {
            Content = JsonContent.Create(new AuthLoginRequest(userName, password)),
        };
        request.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using var response = await client.SendAsync(request);
        var setCookie = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault() : null;
        return new LoginAttempt(response.StatusCode, setCookie);
    }
}
