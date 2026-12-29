namespace Kds.Api.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.CrossDay;
using Kds.Api.Health;
using Kds.Api.Maintenance;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 归档/营业日/日志-卡7：跨日扫描/三策略/Close 补齐/List/Resume/清零挂点/Closed 事件拒绝/selfcheck CrossDay。
/// 覆盖设计 <c>docs/Design/archive-businessday-logs.md</c> §9（§9.1–§9.8）与边界用例 B24 / B24b / B25–B32 / B43。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子）；时钟用 <see cref="MutableClock"/> 固定到 2026-12-16 起
/// （营业日固定 2026-12-16 / 17 / 18 / 19，与演示种子互不干扰）。
/// </remarks>
public sealed class CrossDayTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private static readonly DateOnly Day = new(2026, 12, 16);
    private static readonly DateOnly NextDay = new(2026, 12, 17);
    private static readonly DateOnly Day3 = new(2026, 12, 19);
    private static readonly DateOnly Day5 = new(2026, 12, 21);
    private static readonly DateOnly DayPlus2 = new(2026, 12, 18);

    // ── B24：Closed 后再收 StageComplete（StageGuards 守卫 + 终端划单拒绝）──────────────────────

    [Fact]
    public async Task B24_Closed_line_rejects_stage_complete_and_guard_returns_detail_closed()
    {
        // 守卫层（StageGuards.cs:95）：Closed → Reject(DetailClosed, "Closed")
        var decision = StageGuards.CheckStageComplete(WorkflowStage.Closed, Stage.Prep, enableWorkflowState: true);
        Assert.False(decision.IsAllowed);
        Assert.Equal(ErrorCode.DetailClosed, decision.ErrorCode);
        Assert.Equal("Closed", decision.Reason);

        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);

        var seeded = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 2m);
        var (closeStatus, _) = await host.PostAsync(
            "/api/Admin/crossday/close",
            new AdminCrossDayCloseRequest { DetailIds = [seeded.DetailId], ClosedBy = "店长" });
        Assert.Equal(HttpStatusCode.OK, closeStatus);
        await ReloadSnapshotAsync(host);

        // 屏端划单：Closed 行不在快照（B43）→ 拒绝（既有口径 DetailNotFound，不落任何 StageComplete 日志）
        var bump = await BumpAsync(host, seeded.DetailId, At(NextDay, 10, 1));
        Assert.False(bump.IsSuccess);
        Assert.True(
            bump.Error!.ErrorCode is "DETAIL_CLOSED" or "DETAIL_NOT_FOUND",
            $"unexpected error code: {bump.Error.ErrorCode}");

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == seeded.DetailId);
            Assert.Equal(WorkflowStage.Closed, detail.WorkflowStage);
            Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(
                log => log.DetailId == seeded.DetailId && log.Action == "StageComplete" && log.Result == "Success"));
        }

        // 过期快照（行仍在快照内）划单：乐观锁拦（Version 已变）→ 不覆盖 Closed 行
        var staleSeeded = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m);
        await ReloadSnapshotAsync(host);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetLine(staleSeeded.DetailId, out _));
        await using (var db = host.CreateDbContext())
        {
            var row = await db.OrderDetails.SingleAsync(item => item.DetailId == staleSeeded.DetailId);
            row.WorkflowStage = WorkflowStage.Closed;
            row.StageStatus = StageStatus.Completed;
            row.Version += 1;
            await db.SaveChangesAsync();
        }

        var staleBump = await BumpAsync(host, staleSeeded.DetailId, At(NextDay, 10, 2));
        Assert.False(staleBump.IsSuccess);
        Assert.Equal("VERSION_CONFLICT", staleBump.Error!.ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == staleSeeded.DetailId);
            Assert.Equal(WorkflowStage.Closed, detail.WorkflowStage);
        }
    }

    // ── B24b：Closed 后再收 Item.Remove → DETAIL_CLOSED（与 Cancelled / Void 区分）────────────

    [Fact]
    public async Task B24b_Item_remove_on_closed_line_is_rejected_with_detail_closed_and_no_cancelled_qty_change()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);
        var storeId = await ReadStoreIdAsync(host);

        var seeded = await SeedDetailAsync(host, Day, WorkflowStage.Cook, qty: 2m, posOrderNo: "CD-B24B-001");
        var (closeStatus, _) = await host.PostAsync(
            "/api/Admin/crossday/close",
            new AdminCrossDayCloseRequest { DetailIds = [seeded.DetailId], ClosedBy = "店长" });
        Assert.Equal(HttpStatusCode.OK, closeStatus);

        // Closed 后入站 Item.Remove → 409 DETAIL_CLOSED；不累加 CancelledQty；失败落 Error 回执
        var removeEventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildRemoveEvent(removeEventId, storeId, "CD-B24B-001", lineNo: 1, qty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("DETAIL_CLOSED", KdsApiTestHost.Parse<ApiError>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == seeded.DetailId);
            Assert.Equal(WorkflowStage.Closed, detail.WorkflowStage);
            Assert.Equal(2m, detail.CancelledQty);
            Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == removeEventId));
            var errorReceipt = await db.OutboxMessages.AsNoTracking()
                .SingleAsync(row => row.EventType == "Error" && row.Payload.Contains("DETAIL_CLOSED"));
            Assert.Contains("\"DETAIL_CLOSED\"", errorReceipt.Payload, StringComparison.Ordinal);
        }

        // 已退菜 Cancelled 行：Item.Remove 不混报 DETAIL_CLOSED（既有口径 CANCEL_EXCEEDS_REMAINING）
        var cancelled = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B24B-002");
        var (removeOk, _) = await PostEventAsync(
            host,
            BuildRemoveEvent(Guid.NewGuid(), storeId, "CD-B24B-002", lineNo: 1, qty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, removeOk);
        var (removeAgain, removeAgainBody) = await PostEventAsync(
            host,
            BuildRemoveEvent(Guid.NewGuid(), storeId, "CD-B24B-002", lineNo: 1, qty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, removeAgain);
        Assert.Equal("CANCEL_EXCEEDS_REMAINING", KdsApiTestHost.Parse<ApiError>(removeAgainBody).ErrorCode);

        // 已退菜 Cancelled 行：Item.Void → DETAIL_CANCELLED（与 DETAIL_CLOSED 区分）
        var (voidStatus, voidBody) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), storeId, "CD-B24B-002", lineNo: 1, voidQty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, voidStatus);
        Assert.Equal("DETAIL_CANCELLED", KdsApiTestHost.Parse<ApiError>(voidBody).ErrorCode);

        // 已报损整行 Void 行：Item.Remove → DETAIL_CLOSED 之外的既有口径（Void 行按终态剩余 0 处理）
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == cancelled.DetailId);
            Assert.Equal(WorkflowStage.Cancelled, detail.WorkflowStage);
        }
    }

    // ── B24c：Order.Cancel 核对（Closed 行跳过；其余退并清跨日标记）────────────────────────────

    [Fact]
    public async Task Order_cancel_skips_closed_lines_and_clears_crossday_flag_on_cancelled_lines()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);
        var storeId = await ReadStoreIdAsync(host);

        var orderIdSeed = Guid.Empty;
        var closed = await SeedDetailAsync(
            host, Day, WorkflowStage.Cook, qty: 2m, posOrderNo: "CD-CANCEL-001", orderId: null, lineNo: 1);
        orderIdSeed = closed.OrderId;
        var active = await SeedDetailAsync(
            host, Day, WorkflowStage.Prep, qty: 2m, posOrderNo: "CD-CANCEL-001", orderId: orderIdSeed, lineNo: 2);

        var (closeStatus, _) = await host.PostAsync(
            "/api/Admin/crossday/close",
            new AdminCrossDayCloseRequest { DetailIds = [closed.DetailId], ClosedBy = "店长" });
        Assert.Equal(HttpStatusCode.OK, closeStatus);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.OrderDetails.SingleAsync(item => item.DetailId == active.DetailId);
            row.IsCrossDay = true;
            row.CrossDayDays = 2;
            await db.SaveChangesAsync();
        }

        var (cancelStatus, cancelBody) = await PostEventAsync(
            host,
            BuildCancelEvent(Guid.NewGuid(), storeId, "CD-CANCEL-001").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, cancelStatus);
        var response = KdsApiTestHost.Parse<PosEventResponse>(cancelBody);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal([active.DetailId], response.DetailIds);

        await using (var db = host.CreateDbContext())
        {
            var activeAfter = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == active.DetailId);
            Assert.Equal(WorkflowStage.Cancelled, activeAfter.WorkflowStage);
            Assert.False(activeAfter.IsCrossDay);
            Assert.Equal(0, activeAfter.CrossDayDays);

            var closedAfter = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == closed.DetailId);
            Assert.Equal(WorkflowStage.Closed, closedAfter.WorkflowStage);
            Assert.True(closedAfter.IsCrossDay);
            Assert.Equal(1, closedAfter.CrossDayDays);
        }
    }

    // ── B25：挂 1 天 / 3 天 + List 排序 + 实时天数 + SwitchPrompt ─────────────────────────────

    [Fact]
    public async Task B25_MarkOnly_marks_1_and_3_days_and_list_orders_oldest_first_with_realtime_days()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);
        await UpdateStoreAsync(host, store =>
        {
            store.MaintenanceWindowStartMinute = 30;
            store.ArchiveEnabled = false;
        });

        var hung1Day = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B25-A");
        var hung3Days = await SeedDetailAsync(host, Day.AddDays(-2), WorkflowStage.Cook, qty: 1m, posOrderNo: "CD-B25-B");

        // 第 1 次切换（D+1 窗口）→ P0 写标记 + 钩子扫描 MarkOnly
        var maintenance = host.Services.GetRequiredService<MaintenanceHostedService>();
        var tick = await maintenance.EmitOnceAsync(At(NextDay, 6, 30));
        Assert.True(tick.SwitchWritten);
        Assert.Equal(NextDay, tick.EffectiveToday);

        await using (var db = host.CreateDbContext())
        {
            var a = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == hung1Day.DetailId);
            var b = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == hung3Days.DetailId);
            Assert.True(a.IsCrossDay);
            Assert.Equal(1, a.CrossDayDays);
            Assert.True(b.IsCrossDay);
            Assert.Equal(3, b.CrossDayDays);
        }

        // List?mode=Open：按 BusinessDate ASC（挂 3 天在前），CrossDayDays 实时值，SwitchPrompt.Show=true
        var list = await host.GetAsync<AdminCrossDayListResponse>("/api/Admin/CrossDay/List?mode=Open");
        Assert.Equal("OK", list.ErrorCode);
        Assert.Equal("Open", list.Mode);
        Assert.Equal(NextDay, list.BusinessDate);
        Assert.Equal(2, list.OpenCount);
        Assert.Equal(2, list.Total);
        Assert.Equal(hung3Days.DetailId, list.Items[0].DetailId);
        Assert.Equal(3, list.Items[0].CrossDayDays);
        Assert.Equal(Day.AddDays(-2), list.Items[0].BusinessDate);
        Assert.Equal(hung1Day.DetailId, list.Items[1].DetailId);
        Assert.Equal(1, list.Items[1].CrossDayDays);
        Assert.Equal("Prep", list.Items[1].WorkflowStage);
        Assert.Equal("Waiting", list.Items[1].StageStatus);
        Assert.True(list.SwitchPrompt.Show);
        Assert.Equal(2, list.SwitchPrompt.OpenCount);
        Assert.Equal(NextDay, list.SwitchPrompt.BusinessDate);

        // D+3 窗口再扫：天数刷新（A=3, B=5）；List 实时天数按 now 现算
        clock.Now = At(Day3, 10, 0);
        await ShiftSessionAsync(host, At(Day3, 10, 0));
        var scan = await ScanAsync(host, Day3, At(Day3, 10, 0));
        Assert.Equal("MarkOnly", scan.ModeApplied);
        Assert.Equal(2, scan.MarkedCount);
        Assert.Equal(0, scan.AutoClosedCount);

        await using (var db = host.CreateDbContext())
        {
            var a = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == hung1Day.DetailId);
            var b = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == hung3Days.DetailId);
            Assert.Equal(3, a.CrossDayDays);
            Assert.Equal(5, b.CrossDayDays);
        }

        var listDay3 = await host.GetAsync<AdminCrossDayListResponse>("/api/Admin/CrossDay/List?mode=Open");
        Assert.Equal(Day3, listDay3.BusinessDate);
        Assert.Equal(5, listDay3.Items[0].CrossDayDays);
        Assert.Equal(3, listDay3.Items[1].CrossDayDays);
    }

    // ── B26：划单到 Done / POS 退菜到 Cancelled 清零 ──────────────────────────────────────────

    [Fact]
    public async Task B26_Bump_to_done_and_pos_remove_clear_crossday_flags()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);
        var storeId = await ReadStoreIdAsync(host);

        var bumpSeeded = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B26-BUMP");
        var removeSeeded = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 2m, posOrderNo: "CD-B26-REMOVE");

        var scan = await ScanAsync(host, NextDay, At(NextDay, 10, 0));
        Assert.Equal(2, scan.MarkedCount);
        await ReloadSnapshotAsync(host);

        // 跨日行（IsCrossDay=1, CrossDayDays=1）被 Bump 到 Done → 清零
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var composite = snapshot.Terminals.First(item => item.Type == TerminalType.Composite && item.IsEnabled && item.EnableOperate);
        var reachedDone = false;
        for (var i = 0; i < 4 && !reachedDone; i++)
        {
            Assert.True(snapshot.TryGetLine(bumpSeeded.DetailId, out var line));
            var outcome = await BumpAsync(host, bumpSeeded.DetailId, At(NextDay, 10, 1));
            Assert.True(outcome.IsSuccess, $"bump failed: {outcome.Error?.ErrorCode} {outcome.Error?.Reason}");
            reachedDone = outcome.Value!.ToStage == "Done";
        }

        Assert.True(reachedDone, "跨日行应能在 MarkOnly 下正常划到 Done");
        Assert.NotNull(composite);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == bumpSeeded.DetailId);
            Assert.Equal(WorkflowStage.Done, detail.WorkflowStage);
            Assert.False(detail.IsCrossDay);
            Assert.Equal(0, detail.CrossDayDays);
        }

        // POS 退菜到 Cancelled → 清零
        await using (var db = host.CreateDbContext())
        {
            var flagged = await db.OrderDetails.SingleAsync(row => row.DetailId == removeSeeded.DetailId);
            Assert.True(flagged.IsCrossDay);
            Assert.Equal(1, flagged.CrossDayDays);
        }

        var (removeStatus, _) = await PostEventAsync(
            host,
            BuildRemoveEvent(Guid.NewGuid(), storeId, "CD-B26-REMOVE", lineNo: 1, qty: 2m).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, removeStatus);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == removeSeeded.DetailId);
            Assert.Equal(WorkflowStage.Cancelled, detail.WorkflowStage);
            Assert.False(detail.IsCrossDay);
            Assert.Equal(0, detail.CrossDayDays);
        }
    }

    // ── B27：MarkOnly → AutoClose 切换（自动关 + Outbox + 不回活）──────────────────────────────

    [Fact]
    public async Task B27_switch_from_markonly_to_autoclose_closes_reached_threshold_and_does_not_revive()
    {
        var clock = new MutableClock(At(Day, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);

        var seeded = await SeedDetailAsync(host, Day, WorkflowStage.Cook, qty: 2m, posOrderNo: "CD-B27-001");

        // MarkOnly 下挂 2 天（D+1 → 1 天；D+2 → 2 天）
        var first = await ScanAsync(host, NextDay, At(NextDay, 10, 0));
        Assert.Equal(1, first.MarkedCount);
        Assert.Equal(0, first.AutoClosedCount);
        var second = await ScanAsync(host, DayPlus2, At(DayPlus2, 10, 0));
        Assert.Equal(1, second.MarkedCount);
        Assert.Equal(0, second.AutoClosedCount);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == seeded.DetailId);
            Assert.Equal(WorkflowStage.Cook, detail.WorkflowStage);
            Assert.Equal(2, detail.CrossDayDays);
        }

        // 改配置 AutoClose + 阈值 1 → 下一拍自动关
        await UpdateStoreAsync(host, store =>
        {
            store.CrossDayHandleMode = "AutoClose";
            store.CrossDayAutoCloseDays = 1;
        });
        clock.Now = At(DayPlus2, 10, 5);
        var autoScan = await ScanAsync(host, DayPlus2, At(DayPlus2, 10, 5));
        Assert.Equal("AutoClose", autoScan.ModeApplied);
        Assert.Equal(1, autoScan.AutoClosedCount);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == seeded.DetailId);
            Assert.Equal(WorkflowStage.Closed, detail.WorkflowStage);
            Assert.Equal(StageStatus.Completed, detail.StageStatus);
            Assert.Equal("CrossDayAutoClose", detail.ClosedReason);
            Assert.Equal((int)NotifyState.Closed, detail.NotifyState);
            Assert.True(detail.IsCrossDay);
            Assert.Equal(2, detail.CrossDayDays);
            Assert.Equal(2m, detail.CancelledQty);

            var log = await db.OperationLogs.AsNoTracking()
                .SingleAsync(row => row.DetailId == seeded.DetailId && row.Action == "CrossDayClose");
            Assert.Equal("System", log.OperatorName);
            Assert.Equal(WorkflowStage.Cook, log.Stage);
            Assert.Equal(WorkflowStage.Cook, log.FromStage);
            Assert.Equal(WorkflowStage.Closed, log.ToStage);
            Assert.Equal(2m, log.Qty);
            Assert.Equal("CrossDayAutoClose", log.Remark);
            Assert.Equal(Day, log.BusinessDate);

            var outbox = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Item.Cancelled");
            using var payload = JsonDocument.Parse(outbox.Payload);
            Assert.Equal("CrossDayAutoClose", payload.RootElement.GetProperty("Source").GetString());
            Assert.True(payload.RootElement.GetProperty("IsFullCancel").GetBoolean());
            Assert.Equal("跨日未完成自动清理", payload.RootElement.GetProperty("Reason").GetString());
        }

        // 改回 MarkOnly → 已关行不复活（不新增回执、不改状态）
        await UpdateStoreAsync(host, store => store.CrossDayHandleMode = "MarkOnly");
        var backScan = await ScanAsync(host, Day5, At(Day5, 10, 0));
        Assert.Equal("MarkOnly", backScan.ModeApplied);
        Assert.Equal(0, backScan.AutoClosedCount);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == seeded.DetailId);
            Assert.Equal(WorkflowStage.Closed, detail.WorkflowStage);
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.Cancelled"));
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(row => row.Action == "CrossDayClose"));
        }
    }

    // ── B28：AutoClose 阈值边界（0 / 未达 / 达到 / 当日新单）─────────────────────────────────

    [Fact]
    public async Task B28_autoclose_threshold_boundaries()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "AutoClose", autoCloseDays: 0);

        // 阈值 0 → 不自动关（等价 MarkOnly）；selfcheck 报 CrossDayAutoCloseDaysZero
        var zeroSeeded = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B28-ZERO");
        var zeroScan = await ScanAsync(host, NextDay, At(NextDay, 10, 0));
        Assert.Equal("AutoClose", zeroScan.ModeApplied);
        Assert.Equal(1, zeroScan.MarkedCount);
        Assert.Equal(0, zeroScan.AutoClosedCount);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == zeroSeeded.DetailId);
            Assert.Equal(WorkflowStage.Prep, detail.WorkflowStage);
            Assert.Null(detail.ClosedReason);
        }

        var health = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");
        var crossDayCategory = health.Categories.Single(category => category.Category == "CrossDay");
        Assert.Contains(crossDayCategory.Items, item => item.Code == "CrossDayAutoCloseDaysZero" && item.Level == "Info");
        Assert.Contains(crossDayCategory.Items, item => item.Code == "CrossDayOpenItems:1" && item.Level == "Info");

        // 阈值 3：挂 2 天不关；挂 3 天关
        await UpdateStoreAsync(host, store =>
        {
            store.CrossDayHandleMode = "AutoClose";
            store.CrossDayAutoCloseDays = 3;
        });
        var twoDaysSeeded = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B28-TWO");
        var twoDaysScan = await ScanAsync(host, NextDay, At(NextDay, 10, 5));
        Assert.Equal(0, twoDaysScan.AutoClosedCount);

        var threeDaysSeeded = await SeedDetailAsync(host, Day.AddDays(-1), WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B28-THREE");
        await using (var db = host.CreateDbContext())
        {
            // 行已是 CrossDay 标记（昨日挂 2 天）→ 阈值 3 不满足
            var row = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == threeDaysSeeded.DetailId);
            Assert.Equal(WorkflowStage.Prep, row.WorkflowStage);
        }

        // 有效营业日 Day+2：twoDaysSeeded 挂 3 天、threeDaysSeeded 挂 4 天、zeroSeeded 挂 3 天 → 三条都关
        var reachedScan = await ScanAsync(host, Day3, At(Day3, 10, 0));
        Assert.Equal(3, reachedScan.AutoClosedCount);

        await using (var db = host.CreateDbContext())
        {
            var two = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == twoDaysSeeded.DetailId);
            var three = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == threeDaysSeeded.DetailId);
            var zero = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == zeroSeeded.DetailId);
            Assert.Equal(WorkflowStage.Closed, two.WorkflowStage);
            Assert.Equal("CrossDayAutoClose", two.ClosedReason);
            Assert.Equal(WorkflowStage.Closed, three.WorkflowStage);
            Assert.Equal("CrossDayAutoClose", three.ClosedReason);
            Assert.Equal(WorkflowStage.Closed, zero.WorkflowStage);
            Assert.Equal("CrossDayAutoClose", zero.ClosedReason);
        }

        // 新单当天不关（CrossDayDays=0 不满足 >=1）
        await UpdateStoreAsync(host, store => store.CrossDayAutoCloseDays = 1);
        var todaySeeded = await SeedDetailAsync(host, Day3, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B28-TODAY");
        var todayScan = await ScanAsync(host, Day3, At(Day3, 11, 0));
        Assert.Equal(0, todayScan.AutoClosedCount);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == todaySeeded.DetailId);
            Assert.Equal(WorkflowStage.Prep, row.WorkflowStage);
            Assert.False(row.IsCrossDay);
            Assert.Equal(0, row.CrossDayDays);
        }
    }

    // ── B29：Prompt 模式（只标不关；清单即待办；手工关 CrossDayManual；SwitchPrompt 照弹）──────

    [Fact]
    public async Task B29_prompt_mode_marks_only_and_list_is_the_todo_with_manual_close()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "Prompt", autoCloseDays: 1);

        var seeded = await SeedDetailAsync(host, Day, WorkflowStage.Cook, qty: 1m, posOrderNo: "CD-B29-001");
        var scan = await ScanAsync(host, NextDay, At(NextDay, 10, 0));
        Assert.Equal("Prompt", scan.ModeApplied);
        Assert.Equal(1, scan.MarkedCount);
        Assert.Equal(0, scan.AutoClosedCount);

        // 模拟营业日切换标记存在（SwitchPrompt 前提）
        await using (var db = host.CreateDbContext())
        {
            var storeId = await ReadStoreIdAsync(host);
            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                OperatorName = "System",
                Action = "BusinessDaySwitch",
                AfterState = "init:2026-12-17",
                Result = "Success",
                BusinessDate = NextDay,
                OccurredAt = At(NextDay, 6, 30),
                CreatedAt = At(NextDay, 6, 30),
            });
            await db.SaveChangesAsync();
        }

        var openList = await host.GetAsync<AdminCrossDayListResponse>("/api/Admin/CrossDay/List?mode=Open");
        Assert.Equal(1, openList.OpenCount);
        Assert.Equal(0, openList.ClosedCount);
        var openItem = Assert.Single(openList.Items);
        Assert.Equal(seeded.DetailId, openItem.DetailId);
        Assert.Equal(1, openItem.CrossDayDays);
        Assert.True(openList.SwitchPrompt.Show);
        Assert.Equal("Prompt", scan.ModeApplied);

        // 手工关 → ClosedReason=CrossDayManual
        var (closeStatus, closeRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Close",
            new AdminCrossDayCloseRequest { DetailIds = [seeded.DetailId], ClosedBy = "店长" });
        Assert.Equal(HttpStatusCode.OK, closeStatus);
        Assert.Equal(1, KdsApiTestHost.Parse<AdminCrossDayCloseResponse>(closeRaw).ClosedCount);

        var closedList = await host.GetAsync<AdminCrossDayListResponse>("/api/Admin/CrossDay/List?mode=Closed");
        Assert.Equal(0, closedList.OpenCount);
        Assert.Equal(1, closedList.ClosedCount);
        var closedItem = Assert.Single(closedList.Items);
        Assert.Equal(seeded.DetailId, closedItem.DetailId);
        Assert.Equal("Closed", closedItem.WorkflowStage);
        Assert.Equal("Completed", closedItem.StageStatus);
        Assert.Equal("CrossDayManual", closedItem.ClosedReason);
        Assert.Equal("店长", closedItem.ClosedBy);
        Assert.False(closedList.SwitchPrompt.Show);
    }

    // ── B30：手工 Close 字段全（含大小写路由；Reason 入参 HTTP 忽略；幂等）────────────────────

    [Fact]
    public async Task B30_manual_close_fills_all_fields_and_accepts_both_route_casings()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);

        var upper = await SeedDetailAsync(host, Day.AddDays(-1), WorkflowStage.Cook, qty: 3m, posOrderNo: "CD-B30-UPPER");
        var lower = await SeedDetailAsync(host, Day.AddDays(-1), WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B30-LOWER");

        // 大写路由 + 显式 Reason（HTTP 忽略，恒 CrossDayManual）
        var (upperStatus, upperRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Close",
            new AdminCrossDayCloseRequest { DetailIds = [upper.DetailId], ClosedBy = "店长", Reason = "CrossDayAutoClose" });
        Assert.Equal(HttpStatusCode.OK, upperStatus);
        var upperResponse = KdsApiTestHost.Parse<AdminCrossDayCloseResponse>(upperRaw);
        Assert.Equal("OK", upperResponse.ErrorCode);
        Assert.Equal(1, upperResponse.ClosedCount);
        Assert.Equal([upper.DetailId], upperResponse.DetailIds);
        var upperOutboxUid = Assert.Single(upperResponse.OutboxUids);

        // 小写路由（既有 C7 路由大小写不敏感）
        var (lowerStatus, lowerRaw) = await host.PostAsync(
            "/api/Admin/crossday/close",
            new AdminCrossDayCloseRequest { DetailIds = [lower.DetailId], ClosedBy = "主管" });
        Assert.Equal(HttpStatusCode.OK, lowerStatus);
        Assert.Equal(1, KdsApiTestHost.Parse<AdminCrossDayCloseResponse>(lowerRaw).ClosedCount);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == upper.DetailId);
            Assert.Equal(WorkflowStage.Closed, detail.WorkflowStage);
            Assert.Equal(StageStatus.Completed, detail.StageStatus);
            Assert.Equal((int)NotifyState.Closed, detail.NotifyState);
            Assert.Equal(At(NextDay, 10, 0), detail.ClosedAt);
            Assert.Equal("CrossDayManual", detail.ClosedReason);
            Assert.True(detail.IsCrossDay);
            Assert.Equal(2, detail.CrossDayDays);
            Assert.Equal(3m, detail.CancelledQty);
            Assert.Equal("店长", detail.UpdatedBy);

            var log = await db.OperationLogs.AsNoTracking()
                .SingleAsync(row => row.DetailId == upper.DetailId && row.Action == "CrossDayClose");
            Assert.Equal("店长", log.OperatorName);
            Assert.Equal("Success", log.Result);
            Assert.Equal(WorkflowStage.Cook, log.Stage);
            Assert.Equal(WorkflowStage.Cook, log.FromStage);
            Assert.Equal(WorkflowStage.Closed, log.ToStage);
            Assert.Equal(3m, log.Qty);
            Assert.Equal("CrossDayManual", log.Remark);
            Assert.Equal(Day.AddDays(-1), log.BusinessDate);
            Assert.Equal($"CrossDayClose:{upper.DetailId:N}:3:CrossDayManual", log.AfterState);

            var outbox = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.Uid == upperOutboxUid);
            Assert.Equal("Item.Cancelled", outbox.EventType);
            Assert.StartsWith($"Item.Cancelled:{upper.DetailId}:", outbox.IdempotencyKey, StringComparison.Ordinal);
            using var payload = JsonDocument.Parse(outbox.Payload);
            Assert.True(payload.RootElement.GetProperty("IsFullCancel").GetBoolean());
            Assert.Equal("CrossDayAutoClose", payload.RootElement.GetProperty("Source").GetString());
            Assert.Equal("跨日未完成自动清理", payload.RootElement.GetProperty("Reason").GetString());
            Assert.Equal(3m, payload.RootElement.GetProperty("CancelledQty").GetDecimal());
        }

        // 第二次显式调用 → 既有口径 400 DetailNotActive（不重复入队）
        var (againStatus, againRaw) = await host.PostAsync(
            "/api/Admin/crossday/close",
            new AdminCrossDayCloseRequest { DetailIds = [upper.DetailId] });
        Assert.Equal(HttpStatusCode.BadRequest, againStatus);
        Assert.Equal("VALIDATION_FAILED", KdsApiTestHost.Parse<ApiError>(againRaw).ErrorCode);

        // 隐式批量（DetailIds 省略）再清一次 → ClosedCount=0（幂等）
        var (implicitStatus, implicitRaw) = await host.PostAsync(
            "/api/Admin/crossday/close",
            new AdminCrossDayCloseRequest());
        Assert.Equal(HttpStatusCode.OK, implicitStatus);
        Assert.Equal(0, KdsApiTestHost.Parse<AdminCrossDayCloseResponse>(implicitRaw).ClosedCount);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(2, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.Cancelled"));
        }
    }

    // ── B31：Resume 误清兜底（还原 / 回扣 / 无回执 / 屏端恢复 / 二次拒）──────────────────────────

    [Fact]
    public async Task B31_resume_restores_closed_line_without_pos_receipt_and_rejects_second_call()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);

        var seeded = await SeedDetailAsync(
            host,
            Day,
            WorkflowStage.Expo,
            qty: 2m,
            posOrderNo: "CD-B31-001",
            lastFireAt: At(Day, 12, 0));
        var (closeStatus, _) = await host.PostAsync(
            "/api/Admin/crossday/close",
            new AdminCrossDayCloseRequest { DetailIds = [seeded.DetailId], ClosedBy = "店长" });
        Assert.Equal(HttpStatusCode.OK, closeStatus);

        int versionAfterClose;
        int outboxCountAfterClose;
        await using (var db = host.CreateDbContext())
        {
            var row = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == seeded.DetailId);
            versionAfterClose = row.Version;
            Assert.Equal(2m, row.CancelledQty);
            outboxCountAfterClose = await db.OutboxMessages.AsNoTracking().CountAsync();
        }

        var (resumeStatus, resumeRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest { DetailIds = [seeded.DetailId], ResumedBy = "店长" });
        Assert.Equal(HttpStatusCode.OK, resumeStatus);
        var resume = KdsApiTestHost.Parse<AdminCrossDayResumeResponse>(resumeRaw);
        Assert.Equal("OK", resume.ErrorCode);
        Assert.Equal(1, resume.ResumedCount);
        Assert.Equal([seeded.DetailId], resume.ResumedDetailIds);
        var item = Assert.Single(resume.Items);
        Assert.Equal("Expo", item.WorkflowStage);
        Assert.Equal("Waiting", item.StageStatus);
        Assert.False(item.IsCrossDay);
        Assert.Equal(0, item.CrossDayDays);
        Assert.Equal(0m, item.CancelledQty);
        Assert.Equal(2m, item.RemainingQty);
        Assert.Equal(versionAfterClose + 1, item.Version);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == seeded.DetailId);
            Assert.Equal(WorkflowStage.Expo, detail.WorkflowStage);
            Assert.Equal(StageStatus.Waiting, detail.StageStatus);
            Assert.False(detail.IsCrossDay);
            Assert.Equal(0, detail.CrossDayDays);
            Assert.Null(detail.ClosedAt);
            Assert.Null(detail.ClosedReason);
            Assert.Equal(0m, detail.CancelledQty);
            Assert.Equal((int)NotifyState.Fired, detail.NotifyState);
            Assert.Null(detail.StageBeginTime);
            Assert.Null(detail.StageCompleteTime);
            Assert.Null(detail.StageElapsedSeconds);
            Assert.Equal(versionAfterClose + 1, detail.Version);
            Assert.Equal("店长", detail.UpdatedBy);

            var log = await db.OperationLogs.AsNoTracking()
                .SingleAsync(row => row.DetailId == seeded.DetailId && row.Action == "CrossDayResume");
            Assert.Equal("店长", log.OperatorName);
            Assert.Equal(WorkflowStage.Closed, log.Stage);
            Assert.Equal(WorkflowStage.Closed, log.FromStage);
            Assert.Equal(WorkflowStage.Expo, log.ToStage);
            Assert.Equal(2m, log.Qty);
            Assert.Equal(detail.Version, log.VersionAt);
            Assert.Equal("Success", log.Result);
            Assert.Equal($"CrossDayResume:{seeded.DetailId:N}:2:Closed->Expo", log.AfterState);

            // 不发 POS 回执：Outbox 行数不变
            Assert.Equal(outboxCountAfterClose, await db.OutboxMessages.AsNoTracking().CountAsync());
        }

        // 屏端 ActiveItems 下一拍重新出现该行（投影已重载）
        var terminalId = ResolveCompositeTerminalId(host, Stage.Expo);
        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        Assert.Contains(active.Details, row => row.DetailId == seeded.DetailId);

        // 二次调用 → 400 DetailNotClosed:{id}（不二次回扣）
        var (againStatus, againRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest { DetailIds = [seeded.DetailId], ResumedBy = "店长" });
        Assert.Equal(HttpStatusCode.BadRequest, againStatus);
        var againError = KdsApiTestHost.Parse<ApiError>(againRaw);
        Assert.Equal("VALIDATION_FAILED", againError.ErrorCode);
        Assert.Equal($"DetailNotClosed:{seeded.DetailId}", againError.Reason);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == seeded.DetailId);
            Assert.Equal(0m, detail.CancelledQty);
            Assert.Equal(versionAfterClose + 1, detail.Version);
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(row => row.Action == "CrossDayResume"));
        }
    }

    // ── B32：Resume 参数 / 原子 / 404 / 旧数据兜底 / CannotResolveStage ──────────────────────

    [Fact]
    public async Task B32_resume_validates_params_atomically_and_falls_back_to_stage_path()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);

        // 空 DetailIds → 400 DetailIdsRequired
        var (emptyStatus, emptyRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest { DetailIds = [] });
        Assert.Equal(HttpStatusCode.BadRequest, emptyStatus);
        Assert.Equal("DetailIdsRequired", KdsApiTestHost.Parse<ApiError>(emptyRaw).Reason);

        var (missingStatus, missingRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest());
        Assert.Equal(HttpStatusCode.BadRequest, missingStatus);
        Assert.Equal("DetailIdsRequired", KdsApiTestHost.Parse<ApiError>(missingRaw).Reason);

        // >500 → DetailIdsTooMany
        var tooMany = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()).ToList();
        var (tooManyStatus, tooManyRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest { DetailIds = tooMany });
        Assert.Equal(HttpStatusCode.BadRequest, tooManyStatus);
        Assert.Equal("DetailIdsTooMany", KdsApiTestHost.Parse<ApiError>(tooManyRaw).Reason);

        var closed = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B32-CLOSED");
        var prep = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B32-PREP");
        var (closeStatus, _) = await host.PostAsync(
            "/api/Admin/crossday/close",
            new AdminCrossDayCloseRequest { DetailIds = [closed.DetailId], ClosedBy = "店长" });
        Assert.Equal(HttpStatusCode.OK, closeStatus);

        // 不存在的 guid → 404 DETAIL_NOT_FOUND（整批不处理）
        var (notFoundStatus, notFoundRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest { DetailIds = [closed.DetailId, Guid.NewGuid()] });
        Assert.Equal(HttpStatusCode.NotFound, notFoundStatus);
        Assert.Equal("DETAIL_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(notFoundRaw).ErrorCode);

        // 1 条 Prep + 1 条 Closed → 400 DetailNotClosed:{prepId}（整批原子不处理）
        var (mixedStatus, mixedRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest { DetailIds = [closed.DetailId, prep.DetailId] });
        Assert.Equal(HttpStatusCode.BadRequest, mixedStatus);
        Assert.Equal($"DetailNotClosed:{prep.DetailId}", KdsApiTestHost.Parse<ApiError>(mixedRaw).Reason);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == closed.DetailId);
            Assert.Equal(WorkflowStage.Closed, row.WorkflowStage);
            Assert.Equal(1m, row.CancelledQty);
            Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(row => row.Action == "CrossDayResume"));
        }

        // ResumedBy 超长 → 400 ResumedByTooLong
        var (longStatus, longRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest { DetailIds = [closed.DetailId], ResumedBy = new string('张', 65) });
        Assert.Equal(HttpStatusCode.BadRequest, longStatus);
        Assert.Equal("ResumedByTooLong", KdsApiTestHost.Parse<ApiError>(longRaw).Reason);

        // 旧数据（CrossDayClose 无 FromStage/Stage，StagePathSnapshot 首阶段 = Cook）→ 兜底恢复
        var legacy = await SeedDetailAsync(
            host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B32-LEGACY", stagePathSnapshot: "Cook,Expo");
        await using (var db = host.CreateDbContext())
        {
            var storeId = await ReadStoreIdAsync(host);
            var row = await db.OrderDetails.SingleAsync(item => item.DetailId == legacy.DetailId);
            row.WorkflowStage = WorkflowStage.Closed;
            row.StageStatus = StageStatus.Completed;
            row.ClosedAt = At(NextDay, 9, 0);
            row.ClosedReason = "CrossDayAutoClose";
            row.CancelledQty = 1m;
            row.IsCrossDay = true;
            row.CrossDayDays = 1;
            await db.SaveChangesAsync();
            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                OperatorName = "System",
                Action = "CrossDayClose",
                OrderId = legacy.OrderId,
                DetailId = legacy.DetailId,
                Qty = 1m,
                Result = "Success",
                BusinessDate = Day,
                OccurredAt = At(NextDay, 9, 0),
                CreatedAt = At(NextDay, 9, 0),
            });
            await db.SaveChangesAsync();
        }

        var (legacyStatus, legacyRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest { DetailIds = [legacy.DetailId] });
        Assert.Equal(HttpStatusCode.OK, legacyStatus);
        var legacyItem = Assert.Single(KdsApiTestHost.Parse<AdminCrossDayResumeResponse>(legacyRaw).Items);
        Assert.Equal("Cook", legacyItem.WorkflowStage);

        // StagePathSnapshot 空且日志无 FromStage → 400 CannotResolveStage:{id}
        var unresolvable = await SeedDetailAsync(
            host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B32-NOPATH", stagePathSnapshot: string.Empty);
        await using (var db = host.CreateDbContext())
        {
            var storeId = await ReadStoreIdAsync(host);
            var row = await db.OrderDetails.SingleAsync(item => item.DetailId == unresolvable.DetailId);
            row.WorkflowStage = WorkflowStage.Closed;
            row.StageStatus = StageStatus.Completed;
            row.CancelledQty = 1m;
            await db.SaveChangesAsync();
            db.OperationLogs.Add(new OperationLog
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                OperatorName = "System",
                Action = "CrossDayClose",
                OrderId = unresolvable.OrderId,
                DetailId = unresolvable.DetailId,
                Qty = 1m,
                Result = "Success",
                BusinessDate = Day,
                OccurredAt = At(NextDay, 9, 5),
                CreatedAt = At(NextDay, 9, 5),
            });
            await db.SaveChangesAsync();
        }

        var (cannotStatus, cannotRaw) = await host.PostAsync(
            "/api/Admin/CrossDay/Resume",
            new AdminCrossDayResumeRequest { DetailIds = [unresolvable.DetailId] });
        Assert.Equal(HttpStatusCode.BadRequest, cannotStatus);
        Assert.Equal(
            $"CannotResolveStage:{unresolvable.DetailId}",
            KdsApiTestHost.Parse<ApiError>(cannotRaw).Reason);
    }

    // ── B43：Closed 不进屏 + Completed 查表含 TerminalMark=Closed + List Closed 可查 ─────────

    [Fact]
    public async Task B43_closed_line_is_absent_from_screen_listed_in_completed_and_closed_list()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "MarkOnly", autoCloseDays: 1);

        var seeded = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-B43-001");
        var (closeStatus, _) = await host.PostAsync(
            "/api/Admin/crossday/close",
            new AdminCrossDayCloseRequest { DetailIds = [seeded.DetailId], ClosedBy = "店长" });
        Assert.Equal(HttpStatusCode.OK, closeStatus);

        var terminalId = ResolveCompositeTerminalId(host, Stage.Prep);
        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        Assert.DoesNotContain(active.Details, row => row.DetailId == seeded.DetailId);

        var completed = await host.GetAsync<CompletedResponse>(
            $"/api/Terminal/{terminalId}/Completed?businessDate={Day:yyyy-MM-dd}&page=1&pageSize=50");
        Assert.Contains(completed.Items, row =>
            row.DetailId == seeded.DetailId && row.TerminalMark == "Closed");

        var closedList = await host.GetAsync<AdminCrossDayListResponse>("/api/Admin/CrossDay/List?mode=Closed");
        var item = Assert.Single(closedList.Items);
        Assert.Equal(seeded.DetailId, item.DetailId);
        Assert.Equal("Closed", item.WorkflowStage);
        Assert.Equal("Completed", item.StageStatus);
        Assert.Equal("店长", item.ClosedBy);
        Assert.Equal(1, item.CrossDayDays);
    }

    // ── selfcheck CrossDay 类（模式非法 / OpenItems / AutoCloseDaysZero）──────────────────────

    [Fact]
    public async Task SelfCheck_crossday_reports_invalid_mode_and_open_items()
    {
        var clock = new MutableClock(At(NextDay, 10, 0));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        await ResetStoreAsync(host, "Bogus", autoCloseDays: 1);

        var seeded = await SeedDetailAsync(host, Day, WorkflowStage.Prep, qty: 1m, posOrderNo: "CD-SELF-001");
        var scan = await ScanAsync(host, NextDay, At(NextDay, 10, 0));
        Assert.Equal("MarkOnly", scan.ModeApplied);
        Assert.Equal(1, scan.MarkedCount);

        var health = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");

        // 路由自检-卡4+卡7（设计 §8.3 / §8.1）：类别清单 = HealthSelfCheckAggregator.CategoryOrder 全等
        // （固定 8 类：Voice/Archive/Logs/Database/CrossDay/Routing/Printing/I18n）
        Assert.Equal(
            HealthSelfCheckAggregator.CategoryOrder,
            health.Categories.Select(category => category.Category).ToArray());
        var crossDay = health.Categories.Single(category => category.Category == "CrossDay");
        Assert.Contains(crossDay.Items, item => item.Code == "CrossDayModeInvalid" && item.Level == "Warn");
        Assert.Contains(crossDay.Items, item => item.Code == "CrossDayOpenItems:1" && item.Level == "Info");
        Assert.Equal(1, crossDay.Warnings);
        Assert.Equal(0, crossDay.Errors);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == seeded.DetailId);
            Assert.True(detail.IsCrossDay);
            Assert.Equal(1, detail.CrossDayDays);
        }
    }

    // ── 辅助 ──────────────────────────────────────────────────────────────────────────────────

    private static DateTimeOffset At(DateOnly date, int hour, int minute)
        => new(date.Year, date.Month, date.Day, hour, minute, 0, Offset);

    private static async Task ResetStoreAsync(KdsApiTestHost host, string mode, int autoCloseDays)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        store.BusinessDayStartHour = 6;
        store.CrossDayHandleMode = mode;
        store.CrossDayAutoCloseDays = autoCloseDays;
        store.CrossDayPromptOnSwitch = true;
        store.EnableWorkflowState = true;
        store.MaintenanceWindowStartMinute = 30;
        store.ArchiveEnabled = false;
        // 测试跨多日推进时钟：把测试会话有效期/活跃时间拉到覆盖全部用例日期（避免 12h 绝对过期 / 空闲超时）
        var farNow = At(Day5.AddDays(10), 10, 0);
        foreach (var session in await db.UserSessions.ToListAsync())
        {
            session.LastSeenAt = farNow;
            session.ExpiresAt = farNow.AddHours(AuthConstants.AdminSessionAbsoluteHours);
        }

        await db.SaveChangesAsync();
    }

    private static async Task ShiftSessionAsync(KdsApiTestHost host, DateTimeOffset now)
    {
        await using var db = host.CreateDbContext();
        foreach (var session in await db.UserSessions.ToListAsync())
        {
            session.LastSeenAt = now;
            session.ExpiresAt = now.AddHours(12);
        }

        await db.SaveChangesAsync();
    }

    private static async Task UpdateStoreAsync(KdsApiTestHost host, Action<StoreConfig> mutate)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        mutate(store);
        await db.SaveChangesAsync();
    }

    private static async Task<string> ReadStoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return await db.StoreConfigs.AsNoTracking().Select(config => config.StoreId).FirstAsync();
    }

    private static async Task<SeededDetail> SeedDetailAsync(
        KdsApiTestHost host,
        DateOnly businessDate,
        WorkflowStage stage,
        decimal qty,
        string? posOrderNo = null,
        Guid? orderId = null,
        int lineNo = 1,
        DateTimeOffset? lastFireAt = null,
        string stagePathSnapshot = "Prep,Cook,Expo")
    {
        await using var db = host.CreateDbContext();
        var storeId = await db.StoreConfigs.AsNoTracking().Select(config => config.StoreId).FirstAsync();
        var dish = await db.DishItems.AsNoTracking().OrderBy(item => item.Uid).FirstAsync();
        var table = await db.DiningTables.AsNoTracking().OrderBy(row => row.Uid).FirstAsync();
        var createdAt = At(businessDate, 8, 0);

        Guid resolvedOrderId;
        string resolvedPosOrderNo;
        Guid resolvedTableId;
        string resolvedTableCode;
        if (orderId is { } existingOrderId)
        {
            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(row => row.OrderId == existingOrderId);
            var relation = await db.OrderTableRels.AsNoTracking()
                .FirstAsync(row => row.OrderId == existingOrderId && !row.IsDeleted);
            resolvedOrderId = existingOrderId;
            resolvedPosOrderNo = header.PosOrderNo;
            resolvedTableId = relation.TableId;
            resolvedTableCode = relation.TableCodeSnapshot ?? table.TableCode;
        }
        else
        {
            resolvedOrderId = Guid.NewGuid();
            resolvedPosOrderNo = posOrderNo ?? "CD-" + Guid.NewGuid().ToString("N")[..10];
            resolvedTableId = table.Uid;
            resolvedTableCode = table.TableCode;
            db.OrderHeaders.Add(new OrderHeader
            {
                OrderId = resolvedOrderId,
                StoreId = storeId,
                PosOrderNo = resolvedPosOrderNo,
                OrderType = OrderType.DineIn,
                GuestCount = 2,
                TableUids = table.Uid.ToString("D"),
                PosSource = "Tests",
                IsSharedTable = false,
                IsHeld = false,
                OrderCreateTime = createdAt,
                ReceivedAt = createdAt,
                BusinessDate = businessDate,
                OrderStatus = OrderStatus.Normal,
                Version = 1,
                CreatedAt = createdAt,
                CreatedBy = "Tests",
                UpdatedAt = createdAt,
                UpdatedBy = "Tests",
            });
            db.OrderTableRels.Add(new OrderTableRel
            {
                Uid = Guid.NewGuid(),
                OrderId = resolvedOrderId,
                TableId = table.Uid,
                TableCodeSnapshot = table.TableCode,
                SortOrderSnapshot = table.SortOrder,
                AreaNameSnapshot = table.AreaName,
                Status = "Active",
                OpenedAt = createdAt,
                CreatedAt = createdAt,
                CreatedBy = "Tests",
                UpdatedAt = createdAt,
                UpdatedBy = "Tests",
                IsDeleted = false,
            });
        }

        var detailId = Guid.NewGuid();
        db.OrderDetails.Add(new OrderDetail
        {
            DetailId = detailId,
            OrderId = resolvedOrderId,
            TableId = resolvedTableId,
            LineNo = lineNo,
            DishItemId = dish.Uid,
            DishName = dish.ItemName,
            Qty = qty,
            CompletedQty = 0m,
            CancelledQty = 0m,
            QtyStepSnapshot = 1m,
            Unit = "份",
            TableNo = resolvedTableCode,
            TableSortOrder = 1,
            IsGift = false,
            GiftQty = 0m,
            IsCancel = false,
            IsRemind = false,
            IsTimeout = false,
            RemindCount = 0,
            VoidQty = 0m,
            WorkflowStage = stage,
            StageStatus = StageStatus.Waiting,
            StagePathSnapshot = stagePathSnapshot,
            StatusUpdatedAt = createdAt,
            TotalWaitBeginTime = createdAt,
            TotalTimeoutSeconds = 900,
            TotalTimeoutSource = TimeoutSource.Store,
            BusinessDate = businessDate,
            LastFireAt = lastFireAt,
            MealPeriod = MealPeriod.Breakfast,
            IsCrossDay = false,
            CrossDayDays = 0,
            Version = 1,
            CreatedAt = createdAt,
            CreatedBy = "Tests",
            UpdatedAt = createdAt,
            UpdatedBy = "Tests",
            IsDeleted = false,
        });
        await db.SaveChangesAsync();
        return new SeededDetail(resolvedOrderId, detailId, resolvedPosOrderNo, lineNo);
    }

    private static async Task<CrossDayScanResult> ScanAsync(
        KdsApiTestHost host,
        DateOnly effectiveToday,
        DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        var scanner = scope.ServiceProvider.GetRequiredService<CrossDayScanService>();
        return await scanner.ScanAsync(effectiveToday, now);
    }

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        snapshot.Load(await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now));
    }

    private static Guid ResolveCompositeTerminalId(KdsApiTestHost host, Stage stage)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        return snapshot.Terminals
            .First(item => item.Type == TerminalType.Composite && item.IsEnabled && item.EnableOperate && item.SeesStage(stage))
            .Uid;
    }

    private static async Task<ApiOutcome<BumpResponse>> BumpAsync(
        KdsApiTestHost host,
        Guid detailId,
        DateTimeOffset now)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var hasLine = snapshot.TryGetLine(detailId, out var line);
        var terminal = snapshot.Terminals.First(item =>
            item.Type == TerminalType.Composite && item.IsEnabled && item.EnableOperate);
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<LineCommandService>();
        return await service.BumpAsync(
            terminal.Uid,
            new BumpRequest(
                detailId,
                hasLine ? line.Line.WorkflowStage.ToString() : "Prep",
                Qty: null,
                hasLine ? line.Line.Version : 0,
                ClientEventId: null,
                OperatorName: "测试员",
                OccurredAt: null),
            now);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static JsonObject BuildRemoveEvent(
        Guid eventId,
        string storeId,
        string posOrderNo,
        int lineNo,
        decimal qty)
        => new()
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.Remove",
            ["PosSource"] = "Tests",
            ["StoreId"] = storeId,
            ["Timestamp"] = "2026-12-17T10:40:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["LineNo"] = lineNo,
                ["Qty"] = qty,
            },
        };

    private static JsonObject BuildVoidEvent(
        Guid eventId,
        string storeId,
        string posOrderNo,
        int lineNo,
        decimal voidQty)
        => new()
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.Void",
            ["PosSource"] = "Tests",
            ["StoreId"] = storeId,
            ["Timestamp"] = "2026-12-17T10:46:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["LineNo"] = lineNo,
                ["VoidQty"] = voidQty,
                ["OccurredAt"] = "2026-12-17T10:45:00+08:00",
            },
        };

    private static JsonObject BuildCancelEvent(Guid eventId, string storeId, string posOrderNo)
        => new()
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Order.Cancel",
            ["PosSource"] = "Tests",
            ["StoreId"] = storeId,
            ["Timestamp"] = "2026-12-17T10:42:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
            },
        };

    private sealed record SeededDetail(Guid OrderId, Guid DetailId, string PosOrderNo, int LineNo);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone(
            "KdsCrossDayTestFixed",
            Offset,
            "KdsCrossDayTestFixed",
            "KdsCrossDayTestFixed");
    }
}
