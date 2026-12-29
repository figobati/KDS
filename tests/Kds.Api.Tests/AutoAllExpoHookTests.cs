namespace Kds.Api.Tests;

using System.Reflection;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Reference;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 语音叫号 — 自动叫号钩子 <c>TryAutoAllExpoAsync</c>（设计 <c>docs/Design/voice-call.md</c> §5.2）。
/// </summary>
/// <remarks>
/// 边界用例：B28 触发（TriggerSource=AutoAllExpo / TemplateKind=AllDone / Lang=DefaultLang）/
/// B29 与手动共用冷却 / B30 不重复（再划不触发；新加菜后 &gt;30s 再触发恰 1 行）/
/// B31 五个不触发条件（CallAutoOnAllExpo=0、EnableWorkflowState=false、报损/退菜、撤销、首站即 Expo）/
/// B32 本屏 EnableVoice=false 照常播（自动叫号不看单屏开关）。
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子）；时间用直调 <see cref="LineCommandService.BumpAsync"/>
/// 的固定 <c>now</c> 做确定性冷却边界。
/// </remarks>
public sealed class AutoAllExpoHookTests
{
    private const string CookScreenCode = "SCR-COOK-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";
    private const string DemoOrderNo = "DEMO-KDS-0001";
    private const string OperatorName = "tester";

    // ── 判定口径（纯函数矩阵）────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Qualifies_auto_all_expo_transition_matrix()
    {
        // 行：仅 <Expo → {Expo, Done}
        foreach (var from in new[] { WorkflowStage.Pending, WorkflowStage.Prep, WorkflowStage.Cook })
        {
            Assert.True(CallService.QualifiesAutoAllExpoTransition(from, WorkflowStage.Expo));
            Assert.True(CallService.QualifiesAutoAllExpoTransition(from, WorkflowStage.Done));
            Assert.False(CallService.QualifiesAutoAllExpoTransition(from, WorkflowStage.Cook));
            Assert.False(CallService.QualifiesAutoAllExpoTransition(from, WorkflowStage.Cancelled));
            Assert.False(CallService.QualifiesAutoAllExpoTransition(from, WorkflowStage.Void));
        }

        // 已是 Expo / 终态出发不算「推进」（再划、改 Done、撤销、报损、退菜）
        Assert.False(CallService.QualifiesAutoAllExpoTransition(WorkflowStage.Expo, WorkflowStage.Done));
        Assert.False(CallService.QualifiesAutoAllExpoTransition(WorkflowStage.Expo, WorkflowStage.Expo));
        Assert.False(CallService.QualifiesAutoAllExpoTransition(WorkflowStage.Done, WorkflowStage.Done));
        Assert.False(CallService.QualifiesAutoAllExpoTransition(WorkflowStage.Void, WorkflowStage.Expo));
        Assert.False(CallService.QualifiesAutoAllExpoTransition(WorkflowStage.Cancelled, WorkflowStage.Expo));
    }

    // ── B28 触发 ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B28_auto_all_expo_writes_one_calllog_with_auto_trigger_and_default_lang()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);

        // DefaultLang=en-US（与本屏 CurrentLang=zh-CN 不同）→ 证明 Lang 取 StoreConfig.DefaultLang
        await UpdateStoreAsync(host, store =>
        {
            store.CallAutoOnAllExpo = true;
            store.DefaultLang = "en-US";
        });

        var t0 = TruncateToSeconds(DateTimeOffset.Now);

        // ① 第 1 行（Cook → Expo）：第 2 行仍在 Cook → 有效行不全 ∈ {Expo, Done} → 不写行
        var first = await BumpAsync(host, CookScreenCode, card.Line1Id, "Cook", OperatorName, t0);
        Assert.True(first.IsSuccess);
        Assert.Equal("OK", first.Value!.ErrorCode);
        Assert.Equal("Expo", first.Value.ToStage);
        Assert.Empty(await CallLogsAsync(host));

        // ② 第 2 行（Cook → Expo）：全部到达 → 触发 1 行（本次屏 = Cook 屏）
        var at = t0.AddSeconds(1);
        var second = await BumpAsync(host, CookScreenCode, card.Line2Id, "Cook", OperatorName, at);
        Assert.True(second.IsSuccess);
        Assert.Equal("OK", second.Value!.ErrorCode);
        Assert.Equal("Expo", second.Value.ToStage);

        var rows = await CallLogsAsync(host);
        var row = Assert.Single(rows);
        Assert.Equal(CallService.TriggerAutoAllExpo, row.TriggerSource);
        Assert.Equal("AutoAllExpo", row.TriggerSource);
        Assert.Equal(CallService.TemplateAllDone, row.TemplateKind);
        Assert.Equal("AllDone", row.TemplateKind);
        Assert.Equal("en-US", row.Lang);
        Assert.Equal(SeedIdentifiers.TerminalConfig(CookScreenCode), row.TerminalId);
        Assert.Equal(OperatorName, row.OperatorName);
        Assert.Equal(card.OrderId, row.OrderId);
        Assert.Equal(card.TableId, row.TableId);
        Assert.Equal(card.TableCode, row.TableCodeSnapshot);
        Assert.Equal($"Table {card.TableCode}, all dishes are served", row.RenderedText);
        Assert.Equal("Console", row.TtsProvider);
        Assert.Equal("NoTts", row.SkipReason);
        Assert.Equal("Skipped", row.SpeakResult);
        Assert.Null(row.ErrorMessage);
        Assert.Equal(at, row.CreatedAt);
    }

    // ── B29 自动叫号与手动共用冷却 ───────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B29_auto_call_shares_cooldown_with_manual_call()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);
        await UpdateStoreAsync(host, store => store.CallAutoOnAllExpo = true);

        var t0 = TruncateToSeconds(DateTimeOffset.Now);
        await BumpToExpoAsync(host, CookScreenCode, card.Line1Id, t0);
        await BumpToExpoAsync(host, CookScreenCode, card.Line2Id, t0);

        var autoRows = await CallLogsAsync(host);
        var autoRow = Assert.Single(autoRows);
        Assert.Equal("AutoAllExpo", autoRow.TriggerSource);

        // 自动叫号后 10s（< 30s 冷却）本屏手动点【叫号】→ CALL_COOLDOWN，不写行
        var manual = await CallServiceAsync(
            host,
            SeedIdentifiers.TerminalConfig(CookScreenCode),
            new CallRequest(card.TableId, card.OrderId, card.TableCode, OperatorName),
            t0.AddSeconds(10));

        Assert.True(manual.IsSuccess);
        Assert.Equal("CALL_COOLDOWN", manual.Value!.ErrorCode);
        Assert.True(manual.Value.Ignored);
        Assert.Equal(30, manual.Value.CooldownSeconds);
        Assert.Equal(20, manual.Value.CooldownRemainingSeconds);
        Assert.Single(await CallLogsAsync(host));

        // 整 30s 边界（严格大于）：冷却已过 → 手动叫号写第 2 行（TriggerSource=Manual）
        var manualAfter = await CallServiceAsync(
            host,
            SeedIdentifiers.TerminalConfig(CookScreenCode),
            new CallRequest(card.TableId, card.OrderId, card.TableCode, OperatorName),
            t0.AddSeconds(30));
        Assert.True(manualAfter.IsSuccess);
        Assert.Equal("OK", manualAfter.Value!.ErrorCode);

        var rows = await CallLogsAsync(host);
        Assert.Equal(2, rows.Count);
        Assert.Equal("Manual", rows[1].TriggerSource);
    }

    // ── B30 不重复 ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B30_auto_all_expo_does_not_repeat_until_new_dish_completes_after_cooldown()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);
        await UpdateStoreAsync(host, store => store.CallAutoOnAllExpo = true);

        var t0 = TruncateToSeconds(DateTimeOffset.Now);
        await BumpToExpoAsync(host, CookScreenCode, card.Line1Id, t0);
        await BumpToExpoAsync(host, CookScreenCode, card.Line2Id, t0);
        Assert.Single(await CallLogsAsync(host));

        // 同一卡再划：已经是 Expo → 只剩 Expo→Done（fromStage=Expo 不在 {Pending,Prep,Cook}）→ 不触发
        var done = await BumpAsync(host, ExpoScreenCode, card.Line2Id, "Expo", OperatorName, t0.AddSeconds(5));
        Assert.True(done.IsSuccess);
        Assert.Equal("OK", done.Value!.ErrorCode);
        Assert.Equal("Done", done.Value.ToStage);
        Assert.Single(await CallLogsAsync(host));

        // 新加菜（LineNo=3，Cook）→ 全部再到达 Expo（>30s 后）→ 再触发恰 1 行
        var addedId = await AddDishLineAsync(host, card.Line1Id, lineNo: 3, WorkflowStage.Cook);
        var later = t0.AddSeconds(31);
        var bumpAdded = await BumpAsync(host, CookScreenCode, addedId, "Cook", OperatorName, later);
        Assert.True(bumpAdded.IsSuccess);
        Assert.Equal("OK", bumpAdded.Value!.ErrorCode);
        Assert.Equal("Expo", bumpAdded.Value.ToStage);

        var rows = await CallLogsAsync(host);
        Assert.Equal(2, rows.Count);
        Assert.Equal("AutoAllExpo", rows[1].TriggerSource);
        Assert.Equal(later, rows[1].CreatedAt);

        // 冷却窗口内（新行到 Expo 后 10s）再全部到达也不重复：新加菜后 10s 再补一行 → 冷却命中丢弃
        var added2Id = await AddDishLineAsync(host, card.Line1Id, lineNo: 4, WorkflowStage.Cook);
        var bumpAdded2 = await BumpAsync(host, CookScreenCode, added2Id, "Cook", OperatorName, later.AddSeconds(10));
        Assert.True(bumpAdded2.IsSuccess);
        Assert.Equal("OK", bumpAdded2.Value!.ErrorCode);
        Assert.Equal(2, (await CallLogsAsync(host)).Count);
    }

    // ── B31 五个不触发条件 ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task B31a_CallAutoOnAllExpo_off_does_not_write_calllog()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.False(snapshot.Store.CallAutoOnAllExpo);

        var t0 = TruncateToSeconds(DateTimeOffset.Now);
        var first = await BumpAsync(host, CookScreenCode, card.Line1Id, "Cook", OperatorName, t0);
        var second = await BumpAsync(host, CookScreenCode, card.Line2Id, "Cook", OperatorName, t0);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Equal("Expo", second.Value!.ToStage);
        Assert.Empty(await CallLogsAsync(host));
    }

    [Fact]
    public async Task B31b_EnableWorkflowState_false_two_state_bump_does_not_write_calllog()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);
        await UpdateStoreAsync(host, store =>
        {
            store.CallAutoOnAllExpo = true;
            store.EnableWorkflowState = false;
        });

        var t0 = TruncateToSeconds(DateTimeOffset.Now);

        // 二态（下一站直接落 Done：fromStage=Cook → toStage=Done，满足跃迁口径）但流转总开关关 → 不触发
        var first = await BumpAsync(host, CookScreenCode, card.Line1Id, stage: null, OperatorName, t0);
        Assert.True(first.IsSuccess);
        Assert.Equal("OK", first.Value!.ErrorCode);
        Assert.Equal("Done", first.Value.ToStage);
        var second = await BumpAsync(host, CookScreenCode, card.Line2Id, stage: null, OperatorName, t0);
        Assert.True(second.IsSuccess);
        Assert.Equal("OK", second.Value!.ErrorCode);
        Assert.Equal("Done", second.Value.ToStage);

        Assert.Empty(await CallLogsAsync(host));
    }

    [Fact]
    public async Task B31c_void_or_cancel_does_not_count_as_advance_to_expo()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);
        await UpdateStoreAsync(host, store => store.CallAutoOnAllExpo = true);

        var t0 = TruncateToSeconds(DateTimeOffset.Now);
        // 第 1 行到 Expo；第 2 行仍 Cook
        await BumpToExpoAsync(host, CookScreenCode, card.Line1Id, t0);

        // 报损（Void）：第 2 行退出有效行 → 有效行只剩 Expo 的第 1 行（全部 ∈ {Expo, Done}）
        await SetLineStageAsync(host, card.Line2Id, WorkflowStage.Void);
        var afterVoid = await AutoHookAsync(host, card, WorkflowStage.Cook, WorkflowStage.Void, t0.AddSeconds(40));
        Assert.False(afterVoid.Triggered);
        Assert.False(afterVoid.DroppedByCooldown);
        Assert.Empty(await CallLogsAsync(host));

        // 退菜（Cancelled）：同上
        await SetLineStageAsync(host, card.Line2Id, WorkflowStage.Cancelled);
        var afterCancel = await AutoHookAsync(host, card, WorkflowStage.Cook, WorkflowStage.Cancelled, t0.AddSeconds(41));
        Assert.False(afterCancel.Triggered);
        Assert.Empty(await CallLogsAsync(host));

        // 对照：若「本次推进」是合法跃迁（Cook → Expo）且有效行全部到齐，则会写入（证明上面不是因状态不满足而不写）
        var positive = await AutoHookAsync(host, card, WorkflowStage.Cook, WorkflowStage.Expo, t0.AddSeconds(42));
        Assert.True(positive.Triggered);
        Assert.Single(await CallLogsAsync(host));
    }

    [Fact]
    public async Task B31d_undo_does_not_trigger_auto_all_expo()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);
        await UpdateStoreAsync(host, store => store.CallAutoOnAllExpo = true);

        var t0 = TruncateToSeconds(DateTimeOffset.Now);
        await BumpToExpoAsync(host, CookScreenCode, card.Line1Id, t0);
        var second = await BumpAsync(host, CookScreenCode, card.Line2Id, "Cook", OperatorName, t0);
        Assert.True(second.IsSuccess);
        var operationUid = second.Value!.OperationUid;
        Assert.Single(await CallLogsAsync(host));

        // 撤销刚完成的第 2 行划单（60s 后，已过冷却窗口）→ 恢复 Cook；撤销路径不调钩子 → 不新增 CallLog
        var version = LineVersion(host, card.Line2Id);
        var undone = await UndoAsync(
            host,
            SeedIdentifiers.TerminalConfig(CookScreenCode),
            new UndoRequest(operationUid, version, null, OperatorName, null),
            t0.AddSeconds(60));

        Assert.True(undone.IsSuccess);
        Assert.Equal("OK", undone.Value!.ErrorCode);
        Assert.Equal("Cook", undone.Value.RestoredStage);
        Assert.Single(await CallLogsAsync(host));
    }

    [Fact]
    public async Task B31e_lines_already_at_expo_on_creation_do_not_trigger()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);
        await UpdateStoreAsync(host, store => store.CallAutoOnAllExpo = true);

        // 订单创建即首站 Expo（无划单发生）→ 创建路径不调钩子 → 不写行
        await SetLineStageAsync(host, card.Line1Id, WorkflowStage.Expo);
        await SetLineStageAsync(host, card.Line2Id, WorkflowStage.Expo);
        Assert.Empty(await CallLogsAsync(host));

        // 即便显式以 Expo → Done 调钩子（fromStage=Expo 不在 {Pending, Prep, Cook}）→ 不触发
        var t0 = TruncateToSeconds(DateTimeOffset.Now);
        var outcome = await AutoHookAsync(host, card, WorkflowStage.Expo, WorkflowStage.Done, t0);
        Assert.False(outcome.Triggered);
        Assert.False(outcome.DroppedByCooldown);
        Assert.Empty(await CallLogsAsync(host));
    }

    // ── B32 Screen 模式：自动叫号看目标屏 EnableVoice；Master 模式不看任何屏（旧 Q3）─────────────────

    [Fact]
    public async Task B32_screen_mode_auto_call_checks_target_screen_EnableVoice()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);
        var cookId = SeedIdentifiers.TerminalConfig(CookScreenCode);

        await UpdateStoreAsync(host, store =>
        {
            store.CallAutoOnAllExpo = true;
            store.TtsProvider = "LocalSapi";
            store.VoiceOutput = "Screen";
        });
        await UpdateTerminalAsync(host, cookId, terminal => terminal.EnableVoice = false);

        var t0 = TruncateToSeconds(DateTimeOffset.Now);
        await BumpToExpoAsync(host, CookScreenCode, card.Line1Id, t0);
        await BumpToExpoAsync(host, CookScreenCode, card.Line2Id, t0);

        var autoRows = await CallLogsAsync(host);
        var autoRow = Assert.Single(autoRows);
        Assert.Equal("AutoAllExpo", autoRow.TriggerSource);
        Assert.Equal("VoiceDisabled", autoRow.SkipReason); // Screen 模式看目标屏（= 最后推进屏）EnableVoice
        Assert.Equal((Guid?)cookId, autoRow.PlayTerminalId);
        Assert.Null(autoRow.TtsProvider);
        Assert.NotNull(autoRow.RenderedText);
        Assert.EndsWith("桌，菜品已全部上齐", autoRow.RenderedText);

        // 回归：同一个 EnableVoice=false 的屏，**手动**叫号也走 VoiceDisabled（Screen 模式目标屏 = 发起屏）
        var manual = await CallServiceAsync(
            host,
            cookId,
            new CallRequest(card.TableId, card.OrderId, card.TableCode, OperatorName),
            t0.AddSeconds(60));
        Assert.True(manual.IsSuccess);
        Assert.Equal("OK", manual.Value!.ErrorCode);

        var rows = await CallLogsAsync(host);
        Assert.Equal(2, rows.Count);
        Assert.Equal("Manual", rows[1].TriggerSource);
        Assert.Equal("VoiceDisabled", rows[1].SkipReason);
        Assert.Equal((Guid?)cookId, rows[1].PlayTerminalId);
    }

    [Fact]
    public async Task B32b_master_mode_auto_call_ignores_any_screen_EnableVoice()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);
        var cookId = SeedIdentifiers.TerminalConfig(CookScreenCode);

        await UpdateStoreAsync(host, store =>
        {
            store.CallAutoOnAllExpo = true;
            store.TtsProvider = "LocalSapi";
            store.VoiceOutput = "Master";
        });
        await UpdateTerminalAsync(host, cookId, terminal => terminal.EnableVoice = false);

        var t0 = TruncateToSeconds(DateTimeOffset.Now);
        await BumpToExpoAsync(host, CookScreenCode, card.Line1Id, t0);
        await BumpToExpoAsync(host, CookScreenCode, card.Line2Id, t0);

        var autoRow = Assert.Single(await CallLogsAsync(host));
        Assert.Equal("AutoAllExpo", autoRow.TriggerSource);
        Assert.Equal("LocalSapi", autoRow.TtsProvider);
        Assert.Null(autoRow.SkipReason); // Master 模式自动叫号不看任何屏 EnableVoice（旧 Q3 保留）
        Assert.Null(autoRow.PlayTerminalId);
        Assert.NotNull(autoRow.RenderedText);
        Assert.Contains(autoRow.SpeakResult, new[] { "Skipped", "Success", "Failed" });
    }

    // ── 钩子异常隔离：绝不影响划单返回 ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Auto_hook_exception_is_swallowed_and_bump_still_succeeds()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var card = await ResolveCardAsync(host);
        await UpdateStoreAsync(host, store => store.CallAutoOnAllExpo = true);

        var t0 = TruncateToSeconds(DateTimeOffset.Now);
        await BumpToExpoAsync(host, CookScreenCode, card.Line1Id, t0);

        // 把 CallLog 表拆掉：钩子走到冷却 seek / INSERT 必然抛异常（SQLite: no such table: CallLog）
        await using (var db = host.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE CallLog");
        }

        var bump = await BumpAsync(host, CookScreenCode, card.Line2Id, "Cook", OperatorName, t0.AddSeconds(1));

        // 划单照常返回 200 OK + 落库（钩子异常只记 Warning）
        Assert.True(bump.IsSuccess);
        Assert.Equal("OK", bump.Value!.ErrorCode);
        Assert.Equal("Expo", bump.Value.ToStage);
        Assert.True(bump.Value.Advances);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(x => x.DetailId == card.Line2Id);
            Assert.Equal(WorkflowStage.Expo, persisted.WorkflowStage);
        }
    }

    // ── 夹具 ─────────────────────────────────────────────────────────────────────────────────────────

    private readonly record struct Card(
        Guid OrderId,
        Guid TableId,
        string TableCode,
        Guid Line1Id,
        Guid Line2Id);

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
        => new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

    private static async Task<Card> ResolveCardAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var order = await db.OrderHeaders.AsNoTracking().SingleAsync(x => x.PosOrderNo == DemoOrderNo);
        var relation = await db.OrderTableRels.AsNoTracking()
            .SingleAsync(x => x.OrderId == order.OrderId && x.Status == "Active");
        var lines = await db.OrderDetails.AsNoTracking()
            .Where(x => x.OrderId == order.OrderId)
            .OrderBy(x => x.LineNo)
            .ToListAsync();

        Assert.Equal(2, lines.Count);
        return new Card(
            order.OrderId,
            relation.TableId,
            relation.TableCodeSnapshot ?? string.Empty,
            lines[0].DetailId,
            lines[1].DetailId);
    }

    private static int LineVersion(KdsApiTestHost host, Guid detailId)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetLine(detailId, out var line));
        return line.Line.Version;
    }

    private static async Task<ApiOutcome<BumpResponse>> BumpAsync(
        KdsApiTestHost host,
        string screenCode,
        Guid detailId,
        string? stage,
        string? operatorName,
        DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<LineCommandService>();
        var version = LineVersion(host, detailId);
        return await service.BumpAsync(
            SeedIdentifiers.TerminalConfig(screenCode),
            new BumpRequest(detailId, stage, Qty: null, version, ClientEventId: null, operatorName, OccurredAt: null),
            now);
    }

    private static async Task BumpToExpoAsync(KdsApiTestHost host, string screenCode, Guid detailId, DateTimeOffset now)
    {
        var outcome = await BumpAsync(host, screenCode, detailId, "Cook", OperatorName, now);
        Assert.True(outcome.IsSuccess, $"bump failed: {outcome.Error?.ErrorCode} {outcome.Error?.Reason}");
        Assert.Equal("OK", outcome.Value!.ErrorCode);
        Assert.Equal("Expo", outcome.Value.ToStage);
    }

    private static async Task<ApiOutcome<UndoResponse>> UndoAsync(
        KdsApiTestHost host,
        Guid terminalId,
        UndoRequest request,
        DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<LineCommandService>();
        return await service.UndoAsync(terminalId, request, now);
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

    private static async Task<AutoAllExpoOutcome> AutoHookAsync(
        KdsApiTestHost host,
        Card card,
        WorkflowStage fromStage,
        WorkflowStage toStage,
        DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<CallService>();
        return await service.TryAutoAllExpoAsync(
            card.OrderId,
            card.TableId,
            fromStage,
            toStage,
            SeedIdentifiers.TerminalConfig(CookScreenCode),
            OperatorName,
            now);
    }

    private static async Task<List<CallLog>> CallLogsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var rows = await db.CallLogs.AsNoTracking().ToListAsync();
        return [.. rows.OrderBy(x => x.CreatedAt)];
    }

    private static async Task SetLineStageAsync(KdsApiTestHost host, Guid detailId, WorkflowStage stage)
    {
        await using (var db = host.CreateDbContext())
        {
            var line = await db.OrderDetails.SingleAsync(x => x.DetailId == detailId);
            line.WorkflowStage = stage;
            line.StageStatus = StageStatus.Waiting;
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
    }

    private static async Task<Guid> AddDishLineAsync(
        KdsApiTestHost host,
        Guid templateDetailId,
        int lineNo,
        WorkflowStage stage)
    {
        var detailId = Guid.NewGuid();
        await using (var db = host.CreateDbContext())
        {
            var template = await db.OrderDetails.AsNoTracking().SingleAsync(x => x.DetailId == templateDetailId);
            var copy = new OrderDetail();
            foreach (var property in typeof(OrderDetail).GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.CanRead && property.CanWrite)
                {
                    property.SetValue(copy, property.GetValue(template));
                }
            }

            copy.DetailId = detailId;
            copy.LineNo = lineNo;
            copy.WorkflowStage = stage;
            copy.StageStatus = StageStatus.Waiting;
            copy.CompletedQty = 0m;
            copy.Version = 1;
            copy.IsAdded = true;
            copy.IsDeleted = false;
            db.OrderDetails.Add(copy);
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
        return detailId;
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
}
