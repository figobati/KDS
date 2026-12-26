namespace Kds.Api.Tests;

using System.Globalization;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Reporting;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 报表-卡5：脏日 hook 挂点（设计 <c>docs/Design/reporting.md</c> §4.5）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子）与真服务（<see cref="PosEventService"/> /
/// <see cref="AdminOutboxService"/> / <see cref="LineCommandService"/>），用确定性 <c>now</c> 推真实写事件，
/// 断言 <see cref="ReportDirtyTracker.Drain"/> 收到（或未收到）被改动的历史营业日：
/// B22「迟到改数 → D−1 登记脏日 → 下一拍重算」与 B23「当日 / 未来日不登记」。
/// 固定使用 2026-12-14（D−1）/ 2026-12-15（D）两个营业日，与宿主演示订单（真实今日）互不干扰。
/// </remarks>
public sealed class ReportDirtyHookTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private static readonly DateOnly Today = new(2026, 12, 15);
    private static readonly DateOnly Yesterday = new(2026, 12, 14);
    private const string PrepScreenCode = "SCR-PREP-01";

    // ── B22：PosEventService 5 个写路径 ─────────────────────────────────────────

    [Fact]
    public async Task B22_Pos_write_paths_mark_historical_business_date()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await StoreIdAsync(host);
        var tracker = host.Services.GetRequiredService<ReportDirtyTracker>();
        var now = At(Today, 10, 0);
        const string posOrderNo = "H-B22-POS-001";

        // Order.Create（补推旧营业日：OrderCreateTime 落在 D−1）
        var created = await PostPosAsync(
            host,
            BuildCreateEvent(
                Guid.NewGuid(),
                storeId,
                posOrderNo,
                At(Yesterday, 12, 0),
                now,
                Line(1, 2m, "d_kungpao", "宫保鸡丁", amount: 76m)),
            now);
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        // Order.Update（加菜，新行继承 header.BusinessDate = D−1）
        await PostPosAsync(
            host,
            BuildUpdateEvent(Guid.NewGuid(), storeId, posOrderNo, now, Line(2, 1m, "d_kungpao", "宫保鸡丁")),
            now);
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        // Order.Remind
        await PostPosAsync(host, BuildRemindEvent(Guid.NewGuid(), storeId, posOrderNo, now, lineNo: 1), now);
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        // Item.Rename 不在挂点清单 → 不登记
        await PostPosAsync(host, BuildRenameEvent(Guid.NewGuid(), storeId, posOrderNo, now, lineNo: 1, dishName: "宫保鸡丁(改名)"), now);
        Assert.Empty(tracker.Drain());

        // Item.Remove（退 1 份）
        await PostPosAsync(host, BuildRemoveEvent(Guid.NewGuid(), storeId, posOrderNo, now, lineNo: 1, qty: 1m), now);
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        // Item.Void（POS 报损）：先给 line 1 置 CompletedQty=1（模拟当前阶段已划 1 份）
        var detailId = created.DetailIds[0];
        await ExecAsync(
            host,
            db => db.OrderDetails
                .Where(detail => detail.DetailId == detailId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(detail => detail.CompletedQty, 1m)));
        await PostPosAsync(host, BuildVoidEvent(Guid.NewGuid(), storeId, posOrderNo, now, lineNo: 1, voidQty: 1m), now);
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        // 原有业务落库结果不变（hook 只登记，不改校验 / 状态）
        await using var db = host.CreateDbContext();
        var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(detail => detail.DetailId == detailId);
        Assert.Equal(Yesterday, persisted.BusinessDate);
        Assert.Equal(WorkflowStage.Void, persisted.WorkflowStage);
        Assert.Equal(1m, persisted.CancelledQty);
        Assert.Equal(1m, persisted.VoidQty);
        Assert.Equal(1, persisted.RemindCount);
    }

    // ── B22：AdminOutboxService 管理端报损 / 跨日关闭 ────────────────────────────

    [Fact]
    public async Task B22_Admin_void_and_cross_day_close_mark_historical_business_date()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await StoreIdAsync(host);
        var tracker = host.Services.GetRequiredService<ReportDirtyTracker>();
        var now = At(Today, 10, 0);

        // 管理端报损（POST /api/Admin/voids）
        var first = await PostPosAsync(
            host,
            BuildCreateEvent(
                Guid.NewGuid(),
                storeId,
                "H-B22-ADM-001",
                At(Yesterday, 12, 0),
                now,
                Line(1, 2m, "d_kungpao", "宫保鸡丁", amount: 76m)),
            now);
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());
        var voidDetailId = first.DetailIds[0];
        await ExecAsync(
            host,
            db => db.OrderDetails
                .Where(detail => detail.DetailId == voidDetailId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(detail => detail.CompletedQty, 1m)));

        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<AdminOutboxService>();
            var outcome = await service.VoidAsync(
                new AdminVoidRequest
                {
                    DetailId = voidDetailId,
                    VoidQty = 1m,
                    VoidReasonCode = 10,
                    VoidedBy = "admin",
                },
                now);
            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
        }

        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        // 跨日关闭
        var second = await PostPosAsync(
            host,
            BuildCreateEvent(
                Guid.NewGuid(),
                storeId,
                "H-B22-ADM-002",
                At(Yesterday, 12, 0),
                now,
                Line(1, 2m, "d_kungpao", "宫保鸡丁")),
            now);
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());
        var closeDetailId = second.DetailIds[0];

        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<AdminOutboxService>();
            var outcome = await service.CrossDayCloseAsync(
                new AdminCrossDayCloseRequest { DetailIds = [closeDetailId], ClosedBy = "admin" },
                now);
            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
            Assert.Equal(1, outcome.Value!.ClosedCount);
        }

        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());
    }

    // ── B22：LineCommandService 划单 / 撤销（跨日行）─────────────────────────────

    [Fact]
    public async Task B22_Bump_and_undo_on_cross_day_line_mark_historical_business_date()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await StoreIdAsync(host);
        var tracker = host.Services.GetRequiredService<ReportDirtyTracker>();
        var bumpNow = At(Today, 10, 0);

        var created = await PostPosAsync(
            host,
            BuildCreateEvent(
                Guid.NewGuid(),
                storeId,
                "H-B22-BUMP-001",
                At(Yesterday, 12, 0),
                bumpNow,
                Line(1, 2m, "d_kungpao", "宫保鸡丁")),
            bumpNow);
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        var detailId = created.DetailIds[0];
        var terminalId = await TerminalIdAsync(host, PrepScreenCode);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetLine(detailId, out var lineState));
        Assert.Equal(WorkflowStage.Prep, lineState.Line.WorkflowStage);

        BumpResponse bumped;
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<LineCommandService>();
            var outcome = await service.BumpAsync(
                terminalId,
                new BumpRequest(detailId, "Prep", null, lineState.Line.Version, Guid.NewGuid(), "tester", bumpNow),
                bumpNow);
            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
            bumped = outcome.Value!;
        }

        Assert.Equal("OK", bumped.ErrorCode);
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        var undoNow = At(Today, 10, 1);
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<LineCommandService>();
            var outcome = await service.UndoAsync(
                terminalId,
                new UndoRequest(bumped.OperationUid, bumped.Version, Guid.NewGuid(), "tester", undoNow),
                undoNow);
            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
            Assert.Equal("Prep", outcome.Value!.RestoredStage);
        }

        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());
    }

    // ── B22 ★ 端到端：真实 Item.Remove 事件 → hook 登记 D−1 → 下一拍 T3 重算 L3 ────

    [Fact]
    public async Task B22_ItemRemove_hook_on_previous_day_is_recalculated_by_next_tick()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await StoreIdAsync(host);
        var tracker = host.Services.GetRequiredService<ReportDirtyTracker>();
        var hosted = host.Services.GetRequiredService<ReportAggregationHostedService>();

        var created = await PostPosAsync(
            host,
            BuildCreateEvent(
                Guid.NewGuid(),
                storeId,
                "H-B22-L3-001",
                At(Yesterday, 12, 0),
                At(Today, 7, 0),
                Line(1, 2m, "d_kungpao", "宫保鸡丁", amount: 76m)),
            At(Today, 7, 0));
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        // 第 1 拍：T1 收口 D−1（终值：未退菜）；Order.Create 的脏标已清，不重复重算
        var first = await hosted.EmitOnceAsync(At(Today, 7, 0));
        Assert.Equal(new[] { Yesterday }, first.ClosedDays.ToArray());
        Assert.Empty(first.DirtyDays);

        // 真实 Item.Remove 事件（退 1 份）：hook 在提交后登记 D−1（不手动 Mark / Drain）
        await PostPosAsync(
            host,
            BuildRemoveEvent(Guid.NewGuid(), storeId, "H-B22-L3-001", At(Today, 7, 1), lineNo: 1, qty: 1m),
            At(Today, 7, 1));

        // 第 2 拍：T3 Drain 到 D−1 → 全量重算，L3 退菜列反射新值
        var second = await hosted.EmitOnceAsync(At(Today, 7, 1));
        Assert.Equal(new[] { Yesterday }, second.DirtyDays.ToArray());
        Assert.Empty(tracker.Drain());

        await using var db = host.CreateDbContext();
        var headers = await db.OrderHeaders.AsNoTracking().Where(order => order.OrderId == created.OrderId).ToListAsync();
        Assert.Single(headers);
        var store = await db.DailyStoreStats.AsNoTracking().SingleAsync(row => row.StatDate == Yesterday);
        Assert.Equal(1m, store.CancelledQty);
        Assert.Equal(1, store.CancelledCount);
        Assert.Equal(76m, store.CancelledAmount);
        Assert.Equal(1, store.CancelledAmountCount);
    }

    // ── B23：当日写路径不登记 ───────────────────────────────────────────────────

    [Fact]
    public async Task B23_Same_day_write_paths_do_not_mark_dirty()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await StoreIdAsync(host);
        var tracker = host.Services.GetRequiredService<ReportDirtyTracker>();
        var now = At(Today, 10, 0);
        const string posOrderNo = "H-B23-001";

        var created = await PostPosAsync(
            host,
            BuildCreateEvent(Guid.NewGuid(), storeId, posOrderNo, At(Today, 9, 50), now, Line(1, 3m, "d_kungpao", "宫保鸡丁")),
            now);
        Assert.Empty(tracker.Drain());
        var detail1 = created.DetailIds[0];

        var updated = await PostPosAsync(
            host,
            BuildUpdateEvent(Guid.NewGuid(), storeId, posOrderNo, now, Line(2, 1m, "d_kungpao", "宫保鸡丁")),
            now);
        Assert.Empty(tracker.Drain());
        var detail2 = updated.DetailIds[0];

        await PostPosAsync(host, BuildRenameEvent(Guid.NewGuid(), storeId, posOrderNo, now, lineNo: 1, dishName: "宫保鸡丁(改名)"), now);
        await PostPosAsync(host, BuildRemindEvent(Guid.NewGuid(), storeId, posOrderNo, now, lineNo: 1), now);
        Assert.Empty(tracker.Drain());

        await ExecAsync(
            host,
            db => db.OrderDetails
                .Where(detail => detail.DetailId == detail1)
                .ExecuteUpdateAsync(setters => setters.SetProperty(detail => detail.CompletedQty, 1m)));
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<AdminOutboxService>();
            var outcome = await service.VoidAsync(
                new AdminVoidRequest { DetailId = detail1, VoidQty = 1m, VoidReasonCode = 10, VoidedBy = "admin" },
                now);
            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
        }

        Assert.Empty(tracker.Drain());

        await PostPosAsync(host, BuildRemoveEvent(Guid.NewGuid(), storeId, posOrderNo, now, lineNo: 1, qty: 1m), now);
        Assert.Empty(tracker.Drain());

        var terminalId = await TerminalIdAsync(host, PrepScreenCode);
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetLine(detail2, out var lineState));

        var bumpNow = At(Today, 10, 1);
        BumpResponse bumped;
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<LineCommandService>();
            var outcome = await service.BumpAsync(
                terminalId,
                new BumpRequest(detail2, "Prep", null, lineState.Line.Version, Guid.NewGuid(), "tester", bumpNow),
                bumpNow);
            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
            bumped = outcome.Value!;
        }

        Assert.Empty(tracker.Drain());

        var undoNow = At(Today, 10, 2);
        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<LineCommandService>();
            var outcome = await service.UndoAsync(
                terminalId,
                new UndoRequest(bumped.OperationUid, bumped.Version, Guid.NewGuid(), "tester", undoNow),
                undoNow);
            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
        }

        Assert.Empty(tracker.Drain());

        using (var scope = host.Services.CreateScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<AdminOutboxService>();
            var outcome = await service.CrossDayCloseAsync(
                new AdminCrossDayCloseRequest { DetailIds = [detail1], ClosedBy = "admin" },
                undoNow);
            Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
            Assert.Equal(1, outcome.Value!.ClosedCount);
        }

        Assert.Empty(tracker.Drain());

        await using var db = host.CreateDbContext();
        var details = await db.OrderDetails.AsNoTracking().Where(detail => detail.OrderId == created.OrderId).ToListAsync();
        Assert.All(details, detail => Assert.Equal(Today, detail.BusinessDate));
    }

    // ── B23：today 口径取 StoreConfig.BusinessDayStartHour（不是固定 6）────────────

    [Fact]
    public async Task Hook_today_uses_store_business_day_start_hour()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await StoreIdAsync(host);
        await ExecAsync(
            host,
            db => db.StoreConfigs.ExecuteUpdateAsync(
                setters => setters.SetProperty(config => config.BusinessDayStartHour, 8)));
        var tracker = host.Services.GetRequiredService<ReportDirtyTracker>();
        const string posOrderNo = "H-B22-HOUR-001";

        var created = await PostPosAsync(
            host,
            BuildCreateEvent(
                Guid.NewGuid(),
                storeId,
                posOrderNo,
                At(Yesterday, 12, 0),
                At(Today, 8, 30),
                Line(1, 2m, "d_kungpao", "宫保鸡丁")),
            At(Today, 8, 30));
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        // 07:30（startHour=8 → 当前营业日仍是 D−1）→ 改 D−1 属「当日」，不登记
        await PostPosAsync(host, BuildRemoveEvent(Guid.NewGuid(), storeId, posOrderNo, At(Today, 7, 30), lineNo: 1, qty: 1m), At(Today, 7, 30));
        Assert.Empty(tracker.Drain());

        // 08:00 营业日切到 Today → 再改 D−1（退剩余 1 份）属历史日，登记
        await PostPosAsync(host, BuildRemoveEvent(Guid.NewGuid(), storeId, posOrderNo, At(Today, 8, 0), lineNo: 1, qty: 1m), At(Today, 8, 0));
        Assert.Equal(new[] { Yesterday }, tracker.Drain().ToArray());

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == created.DetailIds[0]);
        Assert.Equal(2m, detail.CancelledQty);
    }

    // ── helpers ────────────────────────────────────────────────────────────────

    private static DateTimeOffset At(DateOnly date, int hour, int minute)
        => new(date.Year, date.Month, date.Day, hour, minute, 0, Offset);

    private static async Task<string> StoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return (await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync()).StoreId;
    }

    private static async Task<Guid> TerminalIdAsync(KdsApiTestHost host, string terminalCode)
    {
        await using var db = host.CreateDbContext();
        return (await db.TerminalConfigs.AsNoTracking().SingleAsync(config => config.TerminalCode == terminalCode)).Uid;
    }

    private static async Task ExecAsync(KdsApiTestHost host, Func<KdsDbContext, Task> action)
    {
        await using var db = host.CreateDbContext();
        await action(db);
    }

    private static async Task<PosEventResponse> PostPosAsync(KdsApiTestHost host, JsonObject envelope, DateTimeOffset now)
    {
        using var scope = host.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<PosEventService>();
        var outcome = await service.HandleAsync(envelope.ToJsonString(), now);
        Assert.True(outcome.IsSuccess, outcome.Error?.ErrorMessage);
        return outcome.Value!;
    }

    private static JsonObject Envelope(
        Guid eventId,
        string storeId,
        string eventType,
        DateTimeOffset timestamp,
        JsonObject payload) => new()
    {
        ["EventId"] = eventId.ToString("D"),
        ["EventType"] = eventType,
        ["PosSource"] = "SelfPos01",
        ["StoreId"] = storeId,
        ["Timestamp"] = Iso(timestamp),
        ["ProtocolVersion"] = "1.0",
        ["Payload"] = payload,
    };

    private static string Iso(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private static JsonObject Line(int lineNo, decimal qty, string itemCode, string dishName, decimal? amount = null)
    {
        var line = new JsonObject
        {
            ["LineNo"] = lineNo,
            ["DishName"] = dishName,
            ["Qty"] = qty,
            ["IsGift"] = false,
            ["GiftQty"] = 0,
            ["ItemCode"] = itemCode,
        };

        if (amount is { } value)
        {
            line["Amount"] = value;
            line["UnitPrice"] = value / qty;
        }

        return line;
    }

    private static JsonObject BuildCreateEvent(
        Guid eventId,
        string storeId,
        string posOrderNo,
        DateTimeOffset orderCreateTime,
        DateTimeOffset now,
        params JsonObject[] lines) => Envelope(
        eventId,
        storeId,
        "Order.Create",
        now,
        new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["OrderType"] = "DineIn",
            ["GuestCount"] = 2,
            ["OrderCreateTime"] = Iso(orderCreateTime),
            ["IsSharedTable"] = false,
            ["Tables"] = new JsonArray(),
            ["Lines"] = new JsonArray(lines),
        });

    private static JsonObject BuildUpdateEvent(
        Guid eventId,
        string storeId,
        string posOrderNo,
        DateTimeOffset now,
        params JsonObject[] lines) => Envelope(
        eventId,
        storeId,
        "Order.Update",
        now,
        new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["Lines"] = new JsonArray(lines),
        });

    private static JsonObject BuildRemoveEvent(
        Guid eventId,
        string storeId,
        string posOrderNo,
        DateTimeOffset now,
        int lineNo,
        decimal qty) => Envelope(
        eventId,
        storeId,
        "Item.Remove",
        now,
        new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["Qty"] = qty,
        });

    private static JsonObject BuildRenameEvent(
        Guid eventId,
        string storeId,
        string posOrderNo,
        DateTimeOffset now,
        int lineNo,
        string dishName) => Envelope(
        eventId,
        storeId,
        "Item.Rename",
        now,
        new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["DishName"] = dishName,
        });

    private static JsonObject BuildRemindEvent(
        Guid eventId,
        string storeId,
        string posOrderNo,
        DateTimeOffset now,
        int? lineNo = null)
    {
        var payload = new JsonObject { ["PosOrderNo"] = posOrderNo };
        if (lineNo is { } no)
        {
            payload["LineNo"] = no;
        }

        return Envelope(eventId, storeId, "Order.Remind", now, payload);
    }

    private static JsonObject BuildVoidEvent(
        Guid eventId,
        string storeId,
        string posOrderNo,
        DateTimeOffset now,
        int lineNo,
        decimal voidQty) => Envelope(
        eventId,
        storeId,
        "Item.Void",
        now,
        new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["VoidQty"] = voidQty,
            ["VoidReasonCode"] = 20,
            ["VoidRemark"] = "客人退菜",
            ["OccurredAt"] = Iso(now),
        });
}
