namespace Kds.Api.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports.Voice;
using Kds.Core.Reference;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Kds.Infrastructure.Voice;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 语音播报-卡5（设计 <c>docs/Design/voice-screen-playback.md</c> §4.3–§4.5、§4.10）：
/// 落点判定 <see cref="CallService.ResolveVoiceTarget"/>、跳过原因 6 档优先级、
/// <c>PlayTerminalId</c> / <c>VoiceJob.Output+TargetTerminalId</c>、自动叫号落点、
/// <c>/Call</c> 响应 2 字段、<c>/Config</c> 6 字段、<c>ConfigChanged</c> 3 字段。
/// </summary>
public sealed class VoicePlaybackRoutingTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string CookScreenCode = "SCR-COOK-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";
    private const string DemoOrder1 = "DEMO-KDS-0001";
    private const string DemoOrder2 = "DEMO-KDS-0002";

    private static readonly Guid PrepId = SeedIdentifiers.TerminalConfig(PrepScreenCode);
    private static readonly Guid CookId = SeedIdentifiers.TerminalConfig(CookScreenCode);
    private static readonly Guid ExpoId = SeedIdentifiers.TerminalConfig(ExpoScreenCode);

    // ── ResolveVoiceTarget 纯函数矩阵（B1–B6 / B28 / B29 输入）──────────────────────────────────────

    [Fact]
    public async Task ResolveVoiceTarget_matrix_covers_screen_master_invalid_and_disabled()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<CallService>();
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();

        // ① Screen 默认未配播报屏：跟随发起屏（有效）
        var r1 = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.Equal("Screen", r1.Output);
        Assert.True(r1.IsValid);
        Assert.Equal(ExpoId, r1.TargetTerminalId);

        // ② Screen + 发起屏为 null 且未配播报屏 → Invalid
        var r2 = service.ResolveVoiceTarget(snapshot.Store, initiatorTerminalId: null);
        Assert.Equal("Screen", r2.Output);
        Assert.False(r2.IsValid);
        Assert.Null(r2.TargetTerminalId);

        // ③ Screen + VoiceTerminalId 已配（有效启用屏）→ 用它（不看发起屏）
        await UpdateStoreAsync(host, store => store.VoiceTerminalId = CookId);
        var r3 = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.Equal("Screen", r3.Output);
        Assert.True(r3.IsValid);
        Assert.Equal(CookId, r3.TargetTerminalId);

        // ④ 快照无此屏（未知 guid）→ Invalid
        await UpdateStoreAsync(host, store => store.VoiceTerminalId = Guid.NewGuid());
        var r4 = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.False(r4.IsValid);
        Assert.Null(r4.TargetTerminalId);

        // ⑤ 指向已停用屏（IsEnabled=false）→ Invalid
        await UpdateStoreAsync(host, store => store.VoiceTerminalId = CookId);
        await UpdateTerminalAsync(host, CookId, t => t.IsEnabled = false);
        var r5 = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.False(r5.IsValid);
        Assert.Null(r5.TargetTerminalId);

        // ⑥ 指向已软删屏（快照不含 IsDeleted=true）→ Invalid
        await UpdateTerminalAsync(host, CookId, t =>
        {
            t.IsEnabled = true;
            t.IsDeleted = true;
        });
        var r6 = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.False(r6.IsValid);
        Assert.Null(r6.TargetTerminalId);

        // ⑦ Master 模式 → {Master, null}，即使配了 VoiceTerminalId 也忽略
        await UpdateStoreAsync(host, store =>
        {
            store.VoiceOutput = "Master";
            store.VoiceTerminalId = PrepId;
        });
        var r7 = service.ResolveVoiceTarget(snapshot.Store, ExpoId);
        Assert.Equal("Master", r7.Output);
        Assert.True(r7.IsValid);
        Assert.Null(r7.TargetTerminalId);
    }

    // ── B1 手动叫号：默认落点 = 发起屏 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task B1_screen_default_routes_manual_call_to_initiating_screen_and_fills_job()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await UpdateStoreAsync(host, store => store.TtsProvider = "LocalSapi");
        await UpdateTerminalAsync(host, ExpoId, t => t.CallRepeatCount = 3);

        var (response, row, job) = await CallAsync(
            host,
            ExpoId,
            new CallRequest(context.TableId, context.OrderId),
            At(9, 0, 0));

        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Screen", response.VoiceOutput);
        Assert.Equal(ExpoId, response.PlayTerminalId);
        Assert.Equal((Guid?)ExpoId, row.TerminalId);
        Assert.Equal((Guid?)ExpoId, row.PlayTerminalId);
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Null(row.SkipReason);
        Assert.Null(row.ErrorMessage);

        Assert.NotNull(job);
        Assert.Equal("Screen", job!.Output);
        Assert.Equal(ExpoId, job.TargetTerminalId);
        Assert.Equal(3, job.RepeatCount); // Screen 模式取目标屏 CallRepeatCount
    }

    // ── B2 指定播报屏优先，且不受目标屏 EnableCall=false 影响 ───────────────────────────────────────

    [Fact]
    public async Task B2_configured_voice_terminal_wins_even_when_it_cannot_initiate_calls()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "LocalSapi";
            store.VoiceTerminalId = CookId;
        });
        await UpdateTerminalAsync(host, CookId, t =>
        {
            t.EnableCall = false;
            t.EnableVoice = true;
            t.CallRepeatCount = 2;
        });

        var (response, row, job) = await CallAsync(
            host,
            ExpoId,
            new CallRequest(context.TableId, context.OrderId),
            At(9, 0, 0));

        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Screen", response.VoiceOutput);
        Assert.Equal(CookId, response.PlayTerminalId);
        Assert.Equal((Guid?)ExpoId, row.TerminalId);
        Assert.Equal((Guid?)CookId, row.PlayTerminalId);
        Assert.Null(row.SkipReason);

        Assert.NotNull(job);
        Assert.Equal("Screen", job!.Output);
        Assert.Equal(CookId, job.TargetTerminalId);
        Assert.Equal(2, job.RepeatCount);
    }

    // ── B3 目标屏静音 → VoiceDisabled，PlayTerminalId 仍填目标屏 ─────────────────────────────────────

    [Fact]
    public async Task B3_target_screen_muted_skips_VoiceDisabled_but_keeps_PlayTerminalId()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "LocalSapi";
            store.VoiceTerminalId = CookId;
        });
        await UpdateTerminalAsync(host, CookId, t => t.EnableVoice = false);

        var (response, row, job) = await CallAsync(
            host,
            ExpoId,
            new CallRequest(context.TableId, context.OrderId),
            At(9, 0, 0));

        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Screen", response.VoiceOutput);
        Assert.Equal(CookId, response.PlayTerminalId);
        Assert.Equal("ka001桌，菜品已好", response.RenderedText);
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Equal("VoiceDisabled", row.SkipReason);
        Assert.Equal((Guid?)CookId, row.PlayTerminalId);
        Assert.Null(row.ErrorMessage);
        Assert.Null(job); // 不合成不推：未入队
    }

    // ── B4 播报屏无效（未知 / 软删 / 停用）→ VoiceTargetInvalid，优先于 VoiceDisabled ──────────────

    [Theory]
    [InlineData("unknown")]
    [InlineData("disabled")]
    [InlineData("soft-deleted")]
    public async Task B4_invalid_target_skips_VoiceTargetInvalid_with_null_PlayTerminalId(string invalidKind)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        Guid targetId = Guid.NewGuid();
        switch (invalidKind)
        {
            case "disabled":
                targetId = CookId;
                break;
            case "soft-deleted":
                targetId = CookId;
                break;
        }

        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "LocalSapi";
            store.VoiceTerminalId = targetId;
        });
        if (invalidKind == "disabled")
        {
            await UpdateTerminalAsync(host, CookId, t => t.IsEnabled = false);
        }
        else if (invalidKind == "soft-deleted")
        {
            await UpdateTerminalAsync(host, CookId, t => t.IsDeleted = true);
        }

        // 发起屏也静音：VoiceTargetInvalid 排在 VoiceDisabled 之前，仍应报 VoiceTargetInvalid
        await UpdateTerminalAsync(host, ExpoId, t => t.EnableVoice = false);

        var (response, row, job) = await CallAsync(
            host,
            ExpoId,
            new CallRequest(context.TableId, context.OrderId),
            At(9, 0, 0));

        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Screen", response.VoiceOutput);
        Assert.Null(response.PlayTerminalId);
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Equal("VoiceTargetInvalid", row.SkipReason);
        Assert.Null(row.PlayTerminalId);
        Assert.Null(row.ErrorMessage);
        Assert.NotNull(row.RenderedText);
        Assert.Null(job);
    }

    // ── B5 自动叫号：落点 = VoiceTerminalId ?? 最后推进屏，Screen 看目标屏 ───────────────────────────

    [Fact]
    public async Task B5_auto_call_routes_to_configured_voice_terminal_without_duplicate_fields()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await MarkAllLinesExpoAsync(host, context.OrderId, context.TableId);
        await UpdateStoreAsync(host, store =>
        {
            store.CallAutoOnAllExpo = true;
            store.TtsProvider = "LocalSapi";
            store.DefaultLang = "en-US";
            store.VoiceTerminalId = ExpoId;
        });
        await UpdateTerminalAsync(host, ExpoId, t => t.CallRepeatCount = 4);
        await UpdateTerminalAsync(host, CookId, t => t.EnableVoice = false); // 最后推进屏静音不影响落点

        var (outcome, job) = await AutoCallAsync(
            host,
            context.OrderId,
            context.TableId,
            CookId,
            At(9, 0, 0));

        Assert.True(outcome.Triggered);
        Assert.Null(outcome.SkipReason);
        Assert.True(outcome.Enqueued);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == outcome.CallLogUid);
        Assert.Equal("AutoAllExpo", row.TriggerSource);
        Assert.Equal("AllDone", row.TemplateKind);
        Assert.Equal((Guid?)CookId, row.TerminalId);
        Assert.Equal((Guid?)ExpoId, row.PlayTerminalId);
        Assert.Equal("en-US", row.Lang);
        Assert.Equal("Table ka001, all dishes are served", row.RenderedText);
        Assert.Null(row.SkipReason);

        Assert.NotNull(job);
        Assert.Equal("Screen", job!.Output);
        Assert.Equal(ExpoId, job.TargetTerminalId);
        Assert.Equal(4, job.RepeatCount); // Screen 取目标屏 CallRepeatCount
    }

    [Fact]
    public async Task B6_auto_call_target_falls_back_to_last_advancing_screen_and_checks_its_EnableVoice()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await MarkAllLinesExpoAsync(host, context.OrderId, context.TableId);
        await UpdateStoreAsync(host, store =>
        {
            store.CallAutoOnAllExpo = true;
            store.TtsProvider = "LocalSapi";
            store.VoiceTerminalId = null;
        });
        await UpdateTerminalAsync(host, CookId, t => t.EnableVoice = false);

        var (outcome, job) = await AutoCallAsync(
            host,
            context.OrderId,
            context.TableId,
            CookId,
            At(9, 0, 0));

        Assert.True(outcome.Triggered);
        Assert.Equal("VoiceDisabled", outcome.SkipReason);
        Assert.False(outcome.Enqueued);
        Assert.Null(job);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == outcome.CallLogUid);
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Equal("VoiceDisabled", row.SkipReason);
        Assert.Equal((Guid?)CookId, row.TerminalId);
        Assert.Equal((Guid?)CookId, row.PlayTerminalId);
    }

    [Fact]
    public async Task B6b_auto_call_without_target_when_no_voice_terminal_and_no_advancing_screen_is_invalid()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await MarkAllLinesExpoAsync(host, context.OrderId, context.TableId);
        await UpdateStoreAsync(host, store =>
        {
            store.CallAutoOnAllExpo = true;
            store.TtsProvider = "LocalSapi";
            store.VoiceTerminalId = null;
        });

        var (outcome, job) = await AutoCallAsync(
            host,
            context.OrderId,
            context.TableId,
            terminalId: null,
            At(9, 0, 0));

        Assert.True(outcome.Triggered);
        Assert.Equal("VoiceTargetInvalid", outcome.SkipReason);
        Assert.False(outcome.Enqueued);
        Assert.Null(job);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == outcome.CallLogUid);
        Assert.Equal("VoiceTargetInvalid", row.SkipReason);
        Assert.Null(row.PlayTerminalId);
        Assert.Null(row.TerminalId);
    }

    // ── B28 Master 兼容模式 ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B28_master_mode_manual_uses_initiator_EnableVoice_and_null_PlayTerminalId()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "LocalSapi";
            store.VoiceOutput = "Master";
            store.VoiceTerminalId = CookId; // Master 模式忽略
        });
        await UpdateTerminalAsync(host, ExpoId, t =>
        {
            t.EnableVoice = false;
            t.CallRepeatCount = 2;
        });

        // 手动 + 发起屏 EnableVoice=false → VoiceDisabled，PlayTerminalId=null
        var muted = await CallAsync(
            host,
            ExpoId,
            new CallRequest(context.TableId, context.OrderId),
            At(9, 0, 0));
        Assert.Equal("Master", muted.Response.VoiceOutput);
        Assert.Null(muted.Response.PlayTerminalId);
        Assert.Equal("VoiceDisabled", muted.Row.SkipReason);
        Assert.Null(muted.Row.PlayTerminalId);
        Assert.Null(muted.Job);

        // 发起屏 EnableVoice=true → 旧路径待播入队（Master 输出，无目标屏，重复次数取发起屏）
        await UpdateTerminalAsync(host, ExpoId, t => t.EnableVoice = true);
        var ok = await CallAsync(
            host,
            ExpoId,
            new CallRequest(context.TableId, context.OrderId),
            At(9, 1, 0));
        Assert.Equal("Master", ok.Response.VoiceOutput);
        Assert.Null(ok.Response.PlayTerminalId);
        Assert.Null(ok.Row.SkipReason);
        Assert.Null(ok.Row.PlayTerminalId);
        Assert.Equal((Guid?)ExpoId, ok.Row.TerminalId);
        Assert.NotNull(ok.Job);
        Assert.Equal("Master", ok.Job!.Output);
        Assert.Null(ok.Job.TargetTerminalId);
        Assert.Equal(2, ok.Job.RepeatCount);
    }

    [Fact]
    public async Task B28b_master_mode_auto_call_ignores_every_screen_EnableVoice()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await MarkAllLinesExpoAsync(host, context.OrderId, context.TableId);
        await UpdateStoreAsync(host, store =>
        {
            store.CallAutoOnAllExpo = true;
            store.TtsProvider = "LocalSapi";
            store.VoiceOutput = "Master";
            store.VoiceTerminalId = ExpoId;
        });
        await UpdateTerminalAsync(host, CookId, t => t.EnableVoice = false);
        await UpdateTerminalAsync(host, ExpoId, t => t.EnableVoice = false);

        var (outcome, job) = await AutoCallAsync(
            host,
            context.OrderId,
            context.TableId,
            CookId,
            At(9, 0, 0));

        Assert.True(outcome.Triggered);
        Assert.Null(outcome.SkipReason); // Master 模式自动叫号不看任何屏 EnableVoice
        Assert.True(outcome.Enqueued);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == outcome.CallLogUid);
        Assert.Null(row.SkipReason);
        Assert.Null(row.PlayTerminalId);
        Assert.NotNull(job);
        Assert.Equal("Master", job!.Output);
        Assert.Null(job.TargetTerminalId);
    }

    // ── B29 离线补发 CallTable 同一落点规则 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task B29_offline_CallTable_action_shares_target_routing_and_response_fields()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "LocalSapi";
            store.VoiceTerminalId = CookId;
        });

        var (status, body) = await host.PostAsync(
            $"/api/Terminal/{ExpoId}/Action",
            new { Action = "CallTable", TableNo = "A05", context.TableId, context.OrderId });
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<CallResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Screen", response.VoiceOutput);
        Assert.Equal(CookId, response.PlayTerminalId);
        Assert.Equal("A05桌，菜品已好", response.RenderedText);

        await using var db = host.CreateDbContext();
        var row = await db.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == response.Uid);
        Assert.Equal((Guid?)ExpoId, row.TerminalId);
        Assert.Equal((Guid?)CookId, row.PlayTerminalId);
        Assert.Null(row.SkipReason);
    }

    // ── ResolveSkipReason 6 档优先级（含 VoiceTargetInvalid 排位）─────────────────────────────────

    [Fact]
    public async Task ResolveSkipReason_priority_matrix_follows_six_tiers()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        var quietNow = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.FromHours(8));
        var normalNow = At(9, 0, 0);

        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "Console";
            store.CallCooldownSeconds = 0; // 本矩阵只验证优先级，避免冷却干扰
            store.CallQuietHours = "14:00-17:00";
        });
        await UpdateVoiceTemplateAsync(host, "Call", "zh-CN", t => t.Body = string.Empty);
        await UpdateTerminalAsync(host, ExpoId, t => t.EnableVoice = false);

        // 1 档 TemplateEmpty：同时命中静音时段 / 无目标 / 发起屏静音 / Console → TemplateEmpty
        var t1 = await CallAsync(host, ExpoId, new CallRequest(context.TableId, context.OrderId), quietNow);
        Assert.Equal("TemplateEmpty", t1.Row.SkipReason);
        Assert.Null(t1.Row.PlayTerminalId);

        // 恢复模板正文 → 2 档 QuietHours 命中（仍无目标 + 静音 + Console）
        await UpdateVoiceTemplateAsync(host, "Call", "zh-CN", t => t.Body = "{TableNo}桌，菜品已好");
        var t2 = await CallAsync(host, ExpoId, new CallRequest(context.TableId, context.OrderId), quietNow);
        Assert.Equal("QuietHours", t2.Row.SkipReason);
        Assert.Null(t2.Row.PlayTerminalId);

        // 3 档 VoiceTargetInvalid（VoiceTerminalId 指向未知屏）排在 VoiceDisabled 前（发起屏也静音）
        await UpdateStoreAsync(host, store =>
        {
            store.CallQuietHours = null;
            store.VoiceTerminalId = Guid.NewGuid();
        });
        var t3 = await CallAsync(host, ExpoId, new CallRequest(context.TableId, context.OrderId), normalNow);
        Assert.Equal("VoiceTargetInvalid", t3.Row.SkipReason);
        Assert.Null(t3.Row.PlayTerminalId);

        // 4 档 VoiceDisabled（目标屏有效但 EnableVoice=false）排在 NoTts（Console）前
        await UpdateStoreAsync(host, store => store.VoiceTerminalId = CookId);
        await UpdateTerminalAsync(host, CookId, t => t.EnableVoice = false);
        var t4 = await CallAsync(host, ExpoId, new CallRequest(context.TableId, context.OrderId), normalNow);
        Assert.Equal("VoiceDisabled", t4.Row.SkipReason);
        Assert.Equal((Guid?)CookId, t4.Row.PlayTerminalId);
        Assert.Null(t4.Row.TtsProvider);

        // 5 档 NoTts（目标屏 EnableVoice=true 但 Console 不可派发）
        await UpdateTerminalAsync(host, CookId, t => t.EnableVoice = true);
        var t5 = await CallAsync(host, ExpoId, new CallRequest(context.TableId, context.OrderId), normalNow);
        Assert.Equal("NoTts", t5.Row.SkipReason);
        Assert.Equal("Console", t5.Row.TtsProvider);
        Assert.Equal((Guid?)CookId, t5.Row.PlayTerminalId);

        // 6 档 待播入队（LocalSapi 已注册且实现 ITtsSynthesizer）
        await UpdateStoreAsync(host, store => store.TtsProvider = "LocalSapi");
        var t6 = await CallAsync(host, ExpoId, new CallRequest(context.TableId, context.OrderId), normalNow);
        Assert.Null(t6.Row.SkipReason);
        Assert.Equal((Guid?)CookId, t6.Row.PlayTerminalId);
        Assert.NotNull(t6.Job);
    }

    [Fact]
    public async Task ResolveSkipReason_screen_mode_provider_without_ITtsSynthesizer_is_NoTts_but_Master_is_not()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "LocalSapi";
            store.CallCooldownSeconds = 0;
        });
        var registryWithoutSynthesizer = new TtsProviderRegistry([new SpeakOnlyTtsProvider("LocalSapi")]);

        // Screen 模式：已注册但不是 ITtsSynthesizer → NoTts（providerColumn 记配置原值）
        var screen = await CallAsync(
            host,
            ExpoId,
            new CallRequest(context.TableId, context.OrderId),
            At(9, 0, 0),
            registryWithoutSynthesizer);
        Assert.Equal("NoTts", screen.Row.SkipReason);
        Assert.Equal("LocalSapi", screen.Row.TtsProvider);
        Assert.Equal((Guid?)ExpoId, screen.Row.PlayTerminalId);
        Assert.Null(screen.Job);

        // Master 模式：只看 ITtsProvider（旧口径），不要求 ITtsSynthesizer → 待播入队
        await UpdateStoreAsync(host, store => store.VoiceOutput = "Master");
        var master = await CallAsync(
            host,
            ExpoId,
            new CallRequest(context.TableId, context.OrderId),
            At(9, 1, 0),
            registryWithoutSynthesizer);
        Assert.Null(master.Row.SkipReason);
        Assert.Null(master.Row.PlayTerminalId);
        Assert.NotNull(master.Job);
        Assert.Equal("Master", master.Job!.Output);
    }

    [Fact]
    public async Task ResolveSkipReason_Meituan_synthesizer_only_routes_in_Screen_and_is_NoTts_in_Master()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "Meituan";
            store.CallCooldownSeconds = 0;
        });

        // Screen（默认）：第 5 档只查 ITtsSynthesizer → Meituan 已注册合成器（仅合成，无 ITtsProvider）→ 待播入队
        var screen = await CallAsync(host, ExpoId, new CallRequest(context.TableId, context.OrderId), At(9, 2, 0));
        Assert.Null(screen.Row.SkipReason);
        Assert.Equal("Meituan", screen.Row.TtsProvider);
        Assert.Equal((Guid?)ExpoId, screen.Row.PlayTerminalId);
        Assert.NotNull(screen.Job);
        Assert.Equal("Meituan", screen.Job!.ProviderName);
        Assert.Equal("Screen", screen.Job.Output);
        Assert.Equal((Guid?)ExpoId, screen.Job.TargetTerminalId);

        // Master：只看 ITtsProvider（Meituan 不实现）→ NoTts（providerColumn 记配置原值）
        await UpdateStoreAsync(host, store => store.VoiceOutput = "Master");
        var master = await CallAsync(host, ExpoId, new CallRequest(context.TableId, context.OrderId), At(9, 3, 0));
        Assert.Equal("NoTts", master.Row.SkipReason);
        Assert.Equal("Meituan", master.Row.TtsProvider);
        Assert.Null(master.Job);
    }

    // ── /Call 响应契约：VoiceOutput / PlayTerminalId（含冷却命中）────────────────────────────────────

    [Fact]
    public async Task Call_endpoint_response_exposes_VoiceOutput_and_PlayTerminalId_in_PascalCase_including_cooldown()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var context = await ResolveContextAsync(host, DemoOrder1);
        await UpdateStoreAsync(host, store =>
        {
            store.TtsProvider = "LocalSapi";
            store.VoiceTerminalId = CookId;
        });

        var (firstStatus, firstBody) = await host.PostAsync(
            $"/api/Terminal/{ExpoId}/Call",
            new { context.TableId, context.OrderId });
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        using (var doc = JsonDocument.Parse(firstBody))
        {
            Assert.Equal("OK", doc.RootElement.GetProperty("ErrorCode").GetString());
            Assert.Equal("Screen", doc.RootElement.GetProperty("VoiceOutput").GetString());
            Assert.Equal(CookId, doc.RootElement.GetProperty("PlayTerminalId").GetGuid());
        }

        // 冷却命中：仍带 VoiceOutput，PlayTerminalId=null
        await Task.Delay(10);
        var (secondStatus, secondBody) = await host.PostAsync(
            $"/api/Terminal/{ExpoId}/Call",
            new { context.TableId, context.OrderId });
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var cooled = KdsApiTestHost.Parse<CallResponse>(secondBody);
        Assert.Equal("CALL_COOLDOWN", cooled.ErrorCode);
        Assert.Equal("Screen", cooled.VoiceOutput);
        Assert.Null(cooled.PlayTerminalId);
        Assert.True(cooled.Ignored);
        using var doc2 = JsonDocument.Parse(secondBody);
        Assert.Equal("Screen", doc2.RootElement.GetProperty("VoiceOutput").GetString());
        Assert.Equal(JsonValueKind.Null, doc2.RootElement.GetProperty("PlayTerminalId").ValueKind);
    }

    [Fact]
    public void CallResponse_default_VoiceOutput_is_Master_for_backward_compatibility()
    {
        var legacy = new CallResponse("OK", null, null, null, "zh-CN", "Call", "Skipped", 30, 0, false);
        Assert.Equal("Master", legacy.VoiceOutput);
        Assert.Null(legacy.PlayTerminalId);
    }

    // ── /Config 6 字段 + ConfigChanged 3 字段 ───────────────────────────────────────────────────────

    [Fact]
    public async Task Config_endpoint_exposes_six_voice_fields_from_snapshot_in_PascalCase()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await UpdateTerminalAsync(host, ExpoId, t =>
        {
            t.EnableCall = false;
            t.EnableVoice = false;
            t.CurrentLang = "en-US";
            t.CallRepeatCount = 4;
        });
        await UpdateStoreAsync(host, store =>
        {
            store.VoiceOutput = "Master";
            store.VoiceTerminalId = CookId;
        });

        using var response = await host.Client.GetAsync($"/api/Terminal/{ExpoId}/Config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Contains("\"EnableCall\":false", raw, StringComparison.Ordinal);
        Assert.Contains("\"EnableVoice\":false", raw, StringComparison.Ordinal);
        Assert.Contains("\"CurrentLang\":\"en-US\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"CallRepeatCount\":4", raw, StringComparison.Ordinal);
        Assert.Contains("\"VoiceOutput\":\"Master\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"VoiceTerminalId\":\"" + CookId.ToString("D") + "\"", raw, StringComparison.OrdinalIgnoreCase);

        var typed = KdsApiTestHost.Parse<TerminalConfigResponse>(raw);
        Assert.False(typed.EnableCall);
        Assert.False(typed.EnableVoice);
        Assert.Equal("en-US", typed.CurrentLang);
        Assert.Equal(4, typed.CallRepeatCount);
        Assert.Equal("Master", typed.VoiceOutput);
        Assert.Equal(CookId, typed.VoiceTerminalId);
    }

    [Fact]
    public async Task ConfigChanged_payload_carries_EnableVoice_EnableCall_CallRepeatCount()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await UpdateTerminalAsync(host, ExpoId, t =>
        {
            t.EnableVoice = false;
            t.EnableCall = false;
            t.CallRepeatCount = 5;
        });

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await Task.Delay(300);

        var (status, body) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}/WindowControls",
            """{"EnableScreenWindowControls":true}""");
        Assert.Equal(HttpStatusCode.OK, status);

        var frame = await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var document = JsonDocument.Parse(frame!);
        var payload = document.RootElement.GetProperty("arguments")[0];
        Assert.Equal(ExpoId, payload.GetProperty("TerminalId").GetGuid());
        Assert.False(payload.GetProperty("EnableVoice").GetBoolean());
        Assert.False(payload.GetProperty("EnableCall").GetBoolean());
        Assert.Equal(5, payload.GetProperty("CallRepeatCount").GetInt32());
    }

    [Fact]
    public void TerminalConfigResponse_and_ConfigChangedDto_tail_defaults_match_contract()
    {
        var config = new TerminalConfigResponse("OK", Guid.NewGuid(), 1, true, false, 0);
        Assert.True(config.EnableCall);
        Assert.True(config.EnableVoice);
        Assert.Equal("zh-CN", config.CurrentLang);
        Assert.Equal(1, config.CallRepeatCount);
        Assert.Equal("Screen", config.VoiceOutput);
        Assert.Null(config.VoiceTerminalId);

        var changed = new ConfigChangedDto(Guid.NewGuid(), 1, false, 0);
        Assert.True(changed.EnableVoice);
        Assert.True(changed.EnableCall);
        Assert.Equal(1, changed.CallRepeatCount);
    }

    // ── 夹具 ───────────────────────────────────────────────────────────────────────────────────────

    private sealed record CallContext(Guid OrderId, Guid TableId);

    private sealed class SpeakOnlyTtsProvider(string name) : ITtsProvider
    {
        public string Name { get; } = name;

        public Task<bool> SpeakAsync(TtsRequest req, CancellationToken ct) => Task.FromResult(true);
    }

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

    private static async Task<(CallResponse Response, CallLog Row, VoiceJob? Job)> CallAsync(
        KdsApiTestHost host,
        Guid terminalId,
        CallRequest request,
        DateTimeOffset now,
        TtsProviderRegistry? registry = null)
    {
        var (outcome, job) = await CallWithQueueAsync(host, terminalId, request, now, registry);
        Assert.True(outcome.IsSuccess, $"call failed: {outcome.Error?.ErrorCode} {outcome.Error?.Reason}");
        var response = outcome.Value!;
        CallLog? row = null;
        if (response.Uid is { } uid)
        {
            await using var db = host.CreateDbContext();
            row = await db.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == uid);
        }

        return (response, row!, job);
    }

    private static async Task<(ApiOutcome<CallResponse> Outcome, VoiceJob? Job)> CallWithQueueAsync(
        KdsApiTestHost host,
        Guid terminalId,
        CallRequest request,
        DateTimeOffset now,
        TtsProviderRegistry? registryOverride = null)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var templates = host.Services.GetRequiredService<VoiceTemplateCache>();
        var registry = registryOverride ?? host.Services.GetRequiredService<TtsProviderRegistry>();
        var options = host.Services.GetRequiredService<VoiceOptions>();
        var queue = new VoiceCallQueue(options, NullLogger<VoiceCallQueue>.Instance);
        var service = new CallService(
            snapshot,
            db,
            templates,
            registry,
            queue,
            options,
            NullLogger<CallService>.Instance);

        var outcome = await service.CallAsync(terminalId, request, now);
        var job = await TryReadJobAsync(queue);
        return (outcome, job);
    }

    private static async Task<(AutoAllExpoOutcome Outcome, VoiceJob? Job)> AutoCallAsync(
        KdsApiTestHost host,
        Guid orderId,
        Guid tableId,
        Guid? terminalId,
        DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var templates = host.Services.GetRequiredService<VoiceTemplateCache>();
        var registry = host.Services.GetRequiredService<TtsProviderRegistry>();
        var options = host.Services.GetRequiredService<VoiceOptions>();
        var queue = new VoiceCallQueue(options, NullLogger<VoiceCallQueue>.Instance);
        var service = new CallService(
            snapshot,
            db,
            templates,
            registry,
            queue,
            options,
            NullLogger<CallService>.Instance);

        var outcome = await service.TryAutoAllExpoAsync(
            orderId,
            tableId,
            WorkflowStage.Cook,
            WorkflowStage.Expo,
            terminalId,
            operatorName: "tester",
            now: now);
        var job = await TryReadJobAsync(queue);
        return (outcome, job);
    }

    private static async Task<VoiceJob?> TryReadJobAsync(VoiceCallQueue queue)
    {
        if (queue.Count <= 0)
        {
            return null;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await foreach (var job in queue.ReadAllAsync(cts.Token))
        {
            return job;
        }

        return null;
    }

    private static async Task MarkAllLinesExpoAsync(KdsApiTestHost host, Guid orderId, Guid tableId)
    {
        await using (var db = host.CreateDbContext())
        {
            var lines = await db.OrderDetails
                .Where(x => x.OrderId == orderId && x.TableId == tableId && !x.IsDeleted)
                .ToListAsync();
            foreach (var line in lines)
            {
                line.WorkflowStage = WorkflowStage.Expo;
                line.StageStatus = StageStatus.Waiting;
            }

            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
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

        host.Services.GetRequiredService<VoiceTemplateCache>().Invalidate();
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
