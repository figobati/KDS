namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Reference;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Kds.Infrastructure.Voice;
using Kds.Workflow.Display;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 语音叫号 — 快照扩展 + <c>CallService</c> 手动叫号 + <c>POST /api/Terminal/{terminalId}/Call</c>
/// （设计 <c>docs/Design/voice-call.md</c> §5.1 / §5.3 / §5.5 / §5.6 / §3.4）。
/// </summary>
/// <remarks>
/// 边界用例：B1 冷却命中不写行 / B2 并发同毫秒恰 1 行 / B3 冷却整点边界（<c>&gt;</c> 严格）/ B4 不跨桌 /
/// B24 Console→NoTts / B25 本屏语音关照写 / B26 叫号关 403 / B27 静音+空模板优先级 / B45 模板热生效 /
/// B47 空 TableNo 快照兜底 / B48 订单不在快照 404。
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子）；时间边界用直调 <see cref="CallService.CallAsync"/> 固定 <c>now</c>。
/// </remarks>
public sealed class CallEndpointTests
{
    private const string ExpoScreenCode = "SCR-EXPO-01";
    private const string DemoOrder1 = "DEMO-KDS-0001";
    private const string DemoOrder2 = "DEMO-KDS-0002";

    // ── 投影扩展（§3.4 / §7.4）────────────────────────────────────────────────────────────────────────

    [Fact]
    public void StoreState_Empty_and_TerminalState_defaults_cover_voice_call_fields()
    {
        var store = StoreState.Empty;
        Assert.Equal("zh-CN", store.DefaultLang);
        Assert.Equal("Console", store.TtsProvider);
        Assert.Equal(100, store.TtsVolume);
        Assert.Equal(0, store.TtsRate);
        Assert.Equal(30, store.CallCooldownSeconds);
        Assert.Null(store.CallQuietHours);
        Assert.False(store.CallAutoOnAllExpo);

        var terminal = new TerminalState(
            Guid.NewGuid(),
            "SCR-X",
            "x",
            TerminalType.Station,
            Stage.Expo,
            default!,
            new HashSet<Guid>(),
            new HashSet<Guid>(),
            new HashSet<string>(),
            default!,
            default!,
            EnableOperate: false,
            IsEnabled: true,
            ConfigVersion: 1,
            DisplayViewMode.TableMode,
            EnableScreenWindowControls: false,
            CardRows: 0);

        Assert.Equal("zh-CN", terminal.CurrentLang);
        Assert.True(terminal.EnableCall);
        Assert.True(terminal.EnableVoice);
        Assert.Equal(1, terminal.CallRepeatCount);
    }

    [Fact]
    public async Task SnapshotLoader_fills_voice_fields_from_store_and_terminal_rows()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = SeedIdentifiers.TerminalConfig(ExpoScreenCode);

        await UpdateStoreAsync(host, store =>
        {
            store.DefaultLang = "en-US";
            store.MainLang = "en-US";
            store.TtsProvider = "LocalSapi";
            store.TtsVolume = 77;
            store.TtsRate = 3;
            store.CallCooldownSeconds = 45;
            store.CallQuietHours = "14:00-17:00";
            store.CallAutoOnAllExpo = true;
        });
        await UpdateTerminalAsync(host, terminalId, terminal =>
        {
            terminal.CurrentLang = "en-US";
            terminal.EnableCall = false;
            terminal.EnableVoice = false;
            terminal.CallRepeatCount = 3;
        });

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();

        // 门店级 +7
        Assert.Equal("en-US", snapshot.Store.DefaultLang);
        Assert.Equal("LocalSapi", snapshot.Store.TtsProvider);
        Assert.Equal(77, snapshot.Store.TtsVolume);
        Assert.Equal(3, snapshot.Store.TtsRate);
        Assert.Equal(45, snapshot.Store.CallCooldownSeconds);
        Assert.Equal("14:00-17:00", snapshot.Store.CallQuietHours);
        Assert.True(snapshot.Store.CallAutoOnAllExpo);

        // 屏级 +4
        Assert.True(snapshot.TryGetTerminal(terminalId, out var terminal));
        Assert.Equal("en-US", terminal.CurrentLang);
        Assert.False(terminal.EnableCall);
        Assert.False(terminal.EnableVoice);
        Assert.Equal(3, terminal.CallRepeatCount);

        // 0 额外查询：LoadAsync 只读既有的 StoreConfig / TerminalConfig 行
        await using var db = host.CreateDbContext();
        var storeRow = await db.StoreConfigs.AsNoTracking().FirstAsync();
        Assert.Equal("LocalSapi", storeRow.TtsProvider);
        Assert.Equal(45, storeRow.CallCooldownSeconds);
    }

    // ── /Call 端点契约 ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B47_Call_without_table_no_uses_snapshot_table_code_and_renders_dish_names()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);
        await UpdateVoiceTemplateAsync(host, "Call", "zh-CN", template => template.Body = "{TableNo}桌，{DishNames}已好");

        // 请求不带 TableNo → 快照兜底 ka001；模板用 {DishNames} → Q2 一次点查
        var (status, body) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Call",
            new { context.OrderId, context.TableId });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<CallResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.NotNull(response.Uid);
        Assert.NotNull(response.CalledAt);
        Assert.Equal("ka001桌，宫保鸡丁、水煮鱼已好", response.RenderedText);
        Assert.Equal("zh-CN", response.Lang);
        Assert.Equal("Call", response.TemplateKind);
        Assert.Equal("Skipped", response.SpeakResult);
        Assert.Equal(30, response.CooldownSeconds);
        Assert.Equal(0, response.CooldownRemainingSeconds);
        Assert.False(response.Ignored);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync();
        Assert.Equal(response.Uid!.Value, row.Uid);
        Assert.Equal("ka001桌，宫保鸡丁、水煮鱼已好", row.RenderedText);
        Assert.Equal("ka001", row.TableCodeSnapshot);
        Assert.Equal("Manual", row.TriggerSource);
        Assert.Equal("Call", row.TemplateKind);
        Assert.Equal("zh-CN", row.Lang);
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Equal("NoTts", row.SkipReason);
        Assert.Equal("Console", row.TtsProvider);
        Assert.Null(row.ErrorMessage);
        Assert.Equal((Guid?)context.TerminalId, row.TerminalId);
        Assert.Equal((Guid?)context.OrderId, row.OrderId);
        Assert.Equal((Guid?)context.TableId, row.TableId);
    }

    [Fact]
    public async Task Call_renders_Q1_and_Q2_variables_from_order_table_and_dishes()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);
        await UpdateVoiceTemplateAsync(host, "Call", "zh-CN", template =>
            template.Body = "{TableName}|{TableNos}|{GuestCount}|{TableNo}|{DishCount}");

        var outcome = await CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), At(9, 0, 0));

        Assert.True(outcome.IsSuccess);
        // Q1：桌台名（LocalizedText 按播报语言解析）/ 联台桌号 / 就餐人数；Q2：去重后菜品数
        Assert.Equal("A 区 1 号桌|ka001|2|ka001|2", outcome.Value!.RenderedText);
    }

    [Fact]
    public async Task B48_Order_not_in_snapshot_returns_404_and_table_not_in_order_returns_400()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);

        // 订单不在快照（不存在 / 已完结）→ 404 ORDER_NOT_FOUND
        var (missingStatus, missingBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Call",
            new { TableId = context.TableId, OrderId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.NotFound, missingStatus);
        var missing = KdsApiTestHost.Parse<ApiError>(missingBody);
        Assert.Equal("ORDER_NOT_FOUND", missing.ErrorCode);

        // 订单存在但 TableId 不在其 Active 关联里（另一张桌 ka003）→ 400 VALIDATION_FAILED TableNotInOrder
        Guid otherTableId;
        await using (var db = host.CreateDbContext())
        {
            var table = await db.DiningTables.AsNoTracking().SingleAsync(x => x.TableCode == "ka003");
            otherTableId = table.Uid;
        }

        var (wrongTableStatus, wrongTableBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Call",
            new { TableId = otherTableId, OrderId = context.OrderId });
        Assert.Equal(HttpStatusCode.BadRequest, wrongTableStatus);
        var wrongTable = KdsApiTestHost.Parse<ApiError>(wrongTableBody);
        Assert.Equal("VALIDATION_FAILED", wrongTable.ErrorCode);
        Assert.Equal("TableNotInOrder", wrongTable.Reason);

        // 必填缺失：TableId / OrderId == Empty → 400（Reason=MissingTableId / MissingOrderId）
        var (noTableStatus, noTableBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Call",
            new { OrderId = context.OrderId });
        Assert.Equal(HttpStatusCode.BadRequest, noTableStatus);
        Assert.Equal("MissingTableId", KdsApiTestHost.Parse<ApiError>(noTableBody).Reason);

        var (noOrderStatus, noOrderBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Call",
            new { TableId = context.TableId });
        Assert.Equal(HttpStatusCode.BadRequest, noOrderStatus);
        Assert.Equal("MissingOrderId", KdsApiTestHost.Parse<ApiError>(noOrderBody).Reason);

        await using var verify = host.CreateDbContext();
        Assert.Equal(0, await verify.CallLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Terminal_checks_return_401_unknown_403_disabled_and_403_EnableCallDisabled()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);

        // 终端不存在 → 401 UNAUTHORIZED (Reason=TerminalNotFound)
        var (unknownStatus, unknownBody) = await host.PostAsync(
            $"/api/Terminal/{Guid.NewGuid()}/Call",
            new { context.TableId, context.OrderId });
        Assert.Equal(HttpStatusCode.Unauthorized, unknownStatus);
        var unknown = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("UNAUTHORIZED", unknown.ErrorCode);
        Assert.Equal("TerminalNotFound", unknown.Reason);

        // B26：本屏叫号关 → 403 TERMINAL_NOT_ALLOWED (Reason=EnableCallDisabled)
        await UpdateTerminalAsync(host, context.TerminalId, terminal => terminal.EnableCall = false);
        var (callDisabledStatus, callDisabledBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Call",
            new { context.TableId, context.OrderId });
        Assert.Equal(HttpStatusCode.Forbidden, callDisabledStatus);
        var callDisabled = KdsApiTestHost.Parse<ApiError>(callDisabledBody);
        Assert.Equal("TERMINAL_NOT_ALLOWED", callDisabled.ErrorCode);
        Assert.Equal("EnableCallDisabled", callDisabled.Reason);

        // 终端停用 → 403 TERMINAL_DISABLED
        await UpdateTerminalAsync(host, context.TerminalId, terminal =>
        {
            terminal.EnableCall = true;
            terminal.IsEnabled = false;
        });
        var (disabledStatus, disabledBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Call",
            new { context.TableId, context.OrderId });
        Assert.Equal(HttpStatusCode.Forbidden, disabledStatus);
        Assert.Equal("TERMINAL_DISABLED", KdsApiTestHost.Parse<ApiError>(disabledBody).ErrorCode);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.CallLogs.AsNoTracking().CountAsync());
    }

    // ── 跳过原因优先级（§5.3）────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B24_Console_provider_skips_as_NoTts_with_rendered_text_and_keeps_Console()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);

        // 种子默认 TtsProvider=Console
        var outcome = await CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), At(9, 0, 0));

        Assert.True(outcome.IsSuccess);
        Assert.Equal("OK", outcome.Value!.ErrorCode);
        Assert.Equal("ka001桌，菜品已好", outcome.Value.RenderedText);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Equal("NoTts", row.SkipReason);
        Assert.Equal("Console", row.TtsProvider);
        Assert.Equal("ka001桌，菜品已好", row.RenderedText);
        Assert.Null(row.ErrorMessage);
    }

    [Fact]
    public async Task B25_EnableVoice_false_skips_as_VoiceDisabled_but_still_writes_calllog()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);
        await UpdateStoreAsync(host, store => store.TtsProvider = "LocalSapi");
        await UpdateTerminalAsync(host, context.TerminalId, terminal => terminal.EnableVoice = false);

        var outcome = await CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), At(9, 0, 0));

        Assert.True(outcome.IsSuccess);
        Assert.Equal("OK", outcome.Value!.ErrorCode);
        Assert.Equal("ka001桌，菜品已好", outcome.Value.RenderedText);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Equal("VoiceDisabled", row.SkipReason);
        Assert.Null(row.TtsProvider);
        Assert.Equal("ka001桌，菜品已好", row.RenderedText);
    }

    [Fact]
    public async Task B27_Empty_template_wins_over_quiet_hours()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);

        // 静音时段命中（本地 15:00 ∈ [14:00, 17:00)）+ 门店 Call/zh-CN 启用行为空正文
        await UpdateStoreAsync(host, store => store.CallQuietHours = "14:00-17:00");
        await UpdateVoiceTemplateAsync(host, "Call", "zh-CN", template =>
        {
            template.IsEnabled = true;
            template.Body = string.Empty;
        });

        var now = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.FromHours(8));
        var outcome = await CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), now);

        Assert.True(outcome.IsSuccess);
        Assert.Equal("OK", outcome.Value!.ErrorCode);
        Assert.Equal(string.Empty, outcome.Value.RenderedText);
        Assert.False(outcome.Value.Ignored);

        // 优先级 1 空模板 > 优先级 2 静音时段
        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Equal("TemplateEmpty", row.SkipReason);
        Assert.Null(row.RenderedText);
        Assert.Null(row.TtsProvider);
    }

    [Fact]
    public async Task QuietHours_hit_skips_as_QuietHours_with_rendered_text_and_takes_cooldown()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);
        await UpdateStoreAsync(host, store => store.CallQuietHours = "14:00-17:00");

        // 17:00:00 不静音（[start, end) 左闭右开）；16:59:59 静音
        var quiet = await CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), At(16, 59, 59));
        Assert.True(quiet.IsSuccess);
        Assert.Equal("OK", quiet.Value!.ErrorCode);

        // 静音行也计入冷却：同窗口内再点 → CALL_COOLDOWN（不写行）
        var again = await CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), At(17, 0, 0));
        Assert.True(again.IsSuccess);
        Assert.Equal("CALL_COOLDOWN", again.Value!.ErrorCode);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync();
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Equal("QuietHours", row.SkipReason);
        Assert.Null(row.TtsProvider);
        Assert.Equal("ka001桌，菜品已好", row.RenderedText);
    }

    [Fact]
    public async Task LocalSapi_provider_records_pending_row_with_null_skip_reason()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);
        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "LocalSapi";
            store.TtsVolume = 55;
            store.TtsRate = -2;
        });
        await UpdateTerminalAsync(host, context.TerminalId, terminal => terminal.CallRepeatCount = 3);

        var outcome = await CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), At(9, 0, 0));

        Assert.True(outcome.IsSuccess);
        Assert.Equal("OK", outcome.Value!.ErrorCode);
        Assert.Equal("ka001桌，菜品已好", outcome.Value.RenderedText);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync();
        Assert.Equal("LocalSapi", row.TtsProvider);
        Assert.Null(row.SkipReason);
        Assert.Null(row.ErrorMessage);
        Assert.Equal("ka001桌，菜品已好", row.RenderedText);
        // 待播初值 Skipped；后台派发（VoiceDispatchService）可能已回填 Success/Failed（本机语音包决定），不得被跳过原因覆盖
        Assert.Contains(row.SpeakResult, new[] { "Skipped", "Success", "Failed" });
    }

    // ── 冷却与并发（§5.5）────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B1_Cooldown_hit_returns_CALL_COOLDOWN_and_writes_no_row()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);
        var request = new CallRequest(context.TableId, context.OrderId);

        var first = await CallServiceAsync(host, context.TerminalId, request, At(9, 0, 0));
        Assert.True(first.IsSuccess);
        Assert.Equal("OK", first.Value!.ErrorCode);

        var second = await CallServiceAsync(host, context.TerminalId, request, At(9, 0, 9));
        Assert.True(second.IsSuccess);
        var cooled = second.Value!;
        Assert.Equal("CALL_COOLDOWN", cooled.ErrorCode);
        Assert.True(cooled.Ignored);
        Assert.Null(cooled.Uid);
        Assert.Null(cooled.CalledAt);
        Assert.Null(cooled.RenderedText);
        Assert.Equal("zh-CN", cooled.Lang);
        Assert.Equal("Call", cooled.TemplateKind);
        Assert.Equal("Skipped", cooled.SpeakResult);
        Assert.Equal(30, cooled.CooldownSeconds);
        Assert.Equal(21, cooled.CooldownRemainingSeconds);

        await using var db = host.CreateDbContext();
        Assert.Equal(1, await db.CallLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task B3_Cooldown_boundary_is_strictly_greater_than()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);
        var request = new CallRequest(context.TableId, context.OrderId);

        var first = await CallServiceAsync(host, context.TerminalId, request, At(9, 0, 0));
        Assert.Equal("OK", first.Value!.ErrorCode);

        // 整 30 秒：CreatedAt > now-30s 为假（09:00:00 不大于 09:00:00）→ 冷却已过，新行
        var boundary = await CallServiceAsync(host, context.TerminalId, request, At(9, 0, 30));
        Assert.Equal("OK", boundary.Value!.ErrorCode);
        Assert.False(boundary.Value.Ignored);
        Assert.NotEqual(first.Value.Uid, boundary.Value.Uid);

        await using var db = host.CreateDbContext();
        Assert.Equal(2, await db.CallLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task B4_Cooldown_does_not_cross_tables()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var first = await ResolveContextAsync(host);
        var second = await ResolveContextAsync(host, DemoOrder2);

        var callA = await CallServiceAsync(host, first.TerminalId, new CallRequest(first.TableId, first.OrderId), At(9, 0, 0));
        Assert.Equal("OK", callA.Value!.ErrorCode);

        // 另一桌（ka002）5 秒后叫号 → 正常受理（冷却按 TableId 维度）
        var callB = await CallServiceAsync(host, first.TerminalId, new CallRequest(second.TableId, second.OrderId), At(9, 0, 5));
        Assert.Equal("OK", callB.Value!.ErrorCode);
        Assert.False(callB.Value.Ignored);
        Assert.Equal("ka002桌，菜品已好", callB.Value.RenderedText);

        await using var db = host.CreateDbContext();
        Assert.Equal(2, await db.CallLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task B2_Concurrent_same_table_calls_write_exactly_one_row()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);
        var now = At(9, 0, 0);

        var calls = new[]
        {
            CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), now),
            CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), now),
            CallServiceAsync(host, context.TerminalId, new CallRequest(context.TableId, context.OrderId), now),
        };

        var outcomes = await Task.WhenAll(calls);
        Assert.All(outcomes, outcome => Assert.True(outcome.IsSuccess));

        var codes = outcomes.Select(outcome => outcome.Value!.ErrorCode).OrderBy(code => code, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "CALL_COOLDOWN", "CALL_COOLDOWN", "OK" }, codes);

        await using var db = host.CreateDbContext();
        Assert.Equal(1, await db.CallLogs.AsNoTracking().CountAsync());
    }

    // ── 模板热生效（B45）────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B45_Template_change_takes_effect_immediately_after_invalidate()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);
        var request = new CallRequest(context.TableId, context.OrderId);

        var before = await CallServiceAsync(host, context.TerminalId, request, At(9, 0, 0));
        Assert.Equal("ka001桌，菜品已好", before.Value!.RenderedText);

        // 模拟 PUT 保存模板：直写库 + 缓存失效 → 下次叫号立即用新正文
        await UpdateVoiceTemplateAsync(host, "Call", "zh-CN", template => template.Body = "{TableNo}桌，{DishNames}已好");
        var after = await CallServiceAsync(host, context.TerminalId, request, At(9, 1, 0));
        Assert.Equal("ka001桌，宫保鸡丁、水煮鱼已好", after.Value!.RenderedText);

        // 未失效（未调 Invalidate，30s TTL 内的镜像场景）：仍读缓存正文 → 证明生效路径就是 Invalidate
        await using (var db = host.CreateDbContext())
        {
            var template = await db.VoiceTemplates.SingleAsync(x => x.TemplateKind == "Call" && x.Lang == "zh-CN");
            template.Body = "未失效的旧缓存{TableNo}";
            await db.SaveChangesAsync();
        }

        var cached = await CallServiceAsync(host, context.TerminalId, request, At(9, 2, 0));
        Assert.Equal("ka001桌，宫保鸡丁、水煮鱼已好", cached.Value!.RenderedText);
    }

    // ── 离线补发 Action="CallTable"（§5.1）──────────────────────────────────────────────────────────

    [Fact]
    public async Task Action_CallTable_and_ReportAction_route_through_the_same_CallAsync()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);

        var (actionStatus, actionBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Action",
            new
            {
                Action = "CallTable",
                context.TableId,
                context.OrderId,
                TableNo = "A05",
                OperatorName = "张三",
                ClientEventId = Guid.NewGuid(),
            });
        Assert.Equal(HttpStatusCode.OK, actionStatus);
        var actionResponse = KdsApiTestHost.Parse<CallResponse>(actionBody);
        Assert.Equal("OK", actionResponse.ErrorCode);
        Assert.Equal("A05桌，菜品已好", actionResponse.RenderedText);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.CallLogs.AsNoTracking().SingleAsync();
            Assert.Equal(actionResponse.Uid!.Value, row.Uid);
            Assert.Equal("A05", row.TableCodeSnapshot);
            Assert.Equal("张三", row.OperatorName);
            Assert.Equal("Manual", row.TriggerSource);
            Assert.Equal("NoTts", row.SkipReason);
        }

        // /ReportAction 同语义别名；同桌 30s 内 → 冷却命中，不写行
        var (reportStatus, reportBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/ReportAction",
            new { Action = "CallTable", context.TableId, context.OrderId, TableNo = "A05" });
        Assert.Equal(HttpStatusCode.OK, reportStatus);
        Assert.Equal("CALL_COOLDOWN", KdsApiTestHost.Parse<CallResponse>(reportBody).ErrorCode);

        // 非 CallTable 动作 → 400 VALIDATION_FAILED（本卡只落 CallTable 离线补发）
        var (unsupportedStatus, unsupportedBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Action",
            new { Action = "StageComplete", context.TableId, context.OrderId });
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedStatus);
        var unsupported = KdsApiTestHost.Parse<ApiError>(unsupportedBody);
        Assert.Equal("VALIDATION_FAILED", unsupported.ErrorCode);
        Assert.Equal("UnsupportedAction:StageComplete", unsupported.Reason);

        await using var verify = host.CreateDbContext();
        Assert.Equal(1, await verify.CallLogs.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task Action_CallTable_still_runs_terminal_and_request_validations()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host);

        var (status, body) = await host.PostAsync(
            $"/api/Terminal/{Guid.NewGuid()}/Action",
            new { Action = "CallTable", context.TableId, context.OrderId });
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("TerminalNotFound", KdsApiTestHost.Parse<ApiError>(body).Reason);

        var (missingStatus, missingBody) = await host.PostAsync(
            $"/api/Terminal/{context.TerminalId}/Action",
            new { Action = "CallTable", OrderId = context.OrderId });
        Assert.Equal(HttpStatusCode.BadRequest, missingStatus);
        Assert.Equal("MissingTableId", KdsApiTestHost.Parse<ApiError>(missingBody).Reason);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.CallLogs.AsNoTracking().CountAsync());
    }

    // ── 夹具 ─────────────────────────────────────────────────────────────────────────────────────────

    private readonly record struct CallContext(Guid TerminalId, Guid OrderId, Guid TableId, string TableCode);

    private static DateTimeOffset At(int hour, int minute, int second)
        => new(2026, 12, 26, hour, minute, second, TimeSpan.FromHours(8));

    private static async Task<CallContext> ResolveContextAsync(KdsApiTestHost host, string posOrderNo = DemoOrder1)
    {
        await using var db = host.CreateDbContext();
        var order = await db.OrderHeaders.AsNoTracking().SingleAsync(x => x.PosOrderNo == posOrderNo);
        var relation = await db.OrderTableRels.AsNoTracking().SingleAsync(x => x.OrderId == order.OrderId && x.Status == "Active");
        return new CallContext(
            SeedIdentifiers.TerminalConfig(ExpoScreenCode),
            order.OrderId,
            relation.TableId,
            relation.TableCodeSnapshot ?? string.Empty);
    }

    private static async Task<ApiOutcome<CallResponse>> CallServiceAsync(
        KdsApiTestHost host,
        Guid terminalId,
        CallRequest request,
        DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<CallService>();
        return await service.CallAsync(terminalId, request, now);
    }

    private static async Task UpdateStoreAsync(KdsApiTestHost host, Action<StoreConfig> mutate)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
        mutate(store);
        await db.SaveChangesAsync();
        await ReloadSnapshotAsync(host);
    }

    private static async Task UpdateTerminalAsync(KdsApiTestHost host, Guid terminalId, Action<TerminalConfig> mutate)
    {
        await using var db = host.CreateDbContext();
        var terminal = await db.TerminalConfigs.SingleAsync(x => x.Uid == terminalId);
        mutate(terminal);
        await db.SaveChangesAsync();
        await ReloadSnapshotAsync(host);
    }

    private static async Task UpdateVoiceTemplateAsync(
        KdsApiTestHost host,
        string kind,
        string lang,
        Action<VoiceTemplate> mutate)
    {
        await using (var db = host.CreateDbContext())
        {
            var template = await db.VoiceTemplates.SingleAsync(x => x.TemplateKind == kind && x.Lang == lang);
            mutate(template);
            await db.SaveChangesAsync();
        }

        // 模拟模板保存后的缓存失效（设计 §6.10：保存即失效）
        host.Services.GetRequiredService<VoiceTemplateCache>().Invalidate();
    }

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        await using var db = host.CreateDbContext();
        snapshot.Load(await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now));
    }
}
