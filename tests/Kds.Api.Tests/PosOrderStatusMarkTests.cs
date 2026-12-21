namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 入站「状态标记」类事件契约测试（<c>POST /api/Pos/Events</c> · <c>Order.Remind</c> / <c>Order.Rush</c> /
/// <c>Order.Hold</c> / <c>Order.Release</c> / <c>Item.Notify</c>）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：每条用例先发真实 <c>Order.Create</c> 建单，
/// 再发目标事件，断言响应体、库表与 <c>ActiveItems</c> / <c>Poll</c> 投影（不只 mock 自证）。
/// </remarks>
public sealed class PosOrderStatusMarkTests
{
    private const string PosOrderNo = "T20261215003";

    /// <summary>
    /// 相对时间线锚点：补推甄别 E2 要求 <c>Order.Create</c> 的 <c>OrderCreateTime</c> 落在接收时刻 96h 内，
    /// 故把原固定时间线（2026-12-15T10:30 起）整体平移到「类初始化时刻前 60 分钟」为 10:30 锚点：
    /// <see cref="At"/> 的 10:30 = 前 60 分钟、10:35 = 前 55 分钟 …… 10:55 = 前 35 分钟（全部早于当前时刻且相对差不变）。
    /// </summary>
    private static readonly DateTimeOffset TimelineOrigin = new(
        DateTimeOffset.Now.Year,
        DateTimeOffset.Now.Month,
        DateTimeOffset.Now.Day,
        DateTimeOffset.Now.Hour,
        DateTimeOffset.Now.Minute,
        DateTimeOffset.Now.Second,
        DateTimeOffset.Now.Offset);

    private static string At(int hour, int minute) =>
        TimelineOrigin
            .AddMinutes(((hour - 10) * 60) + (minute - 30) - 60)
            .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Remind_marks_all_non_terminal_lines_and_is_visible_on_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 3m, "拍黄瓜", "d_cucumber"));
        var detailIds = created.DetailIds;

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var eventId = Guid.NewGuid();
        var remind = BuildRemindEvent(eventId, refs);

        var (status, body) = await PostEventAsync(host, remind.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Remind", response.EventType);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(2, response.DetailCount);
        Assert.Equal(detailIds.OrderBy(id => id), response.DetailIds.OrderBy(id => id));

        await using (var db = host.CreateDbContext())
        {
            var details = await db.OrderDetails
                .AsNoTracking()
                .Where(item => item.OrderId == created.OrderId)
                .OrderBy(item => item.LineNo)
                .ToListAsync();
            Assert.Equal(2, details.Count);
            Assert.All(details, detail =>
            {
                Assert.True(detail.IsRemind);
                Assert.Equal(1, detail.RemindCount);
                Assert.Equal((int)NotifyFlags.Remind, detail.NotifyFlags & (int)NotifyFlags.Remind);
                Assert.NotNull(detail.RemindAt);
                Assert.Equal("PosEvent:Order.Remind", detail.RemindBy);
                Assert.Equal(2, detail.Version);
                Assert.Equal("PosEvent:Order.Remind", detail.UpdatedBy);
            });

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Remind", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);
            Assert.Null(eventLog.ErrorCode);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderRemind", operation.Action);
            Assert.Null(operation.DetailId);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏：催菜徽标可见
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        foreach (var detailId in detailIds)
        {
            var row = after.Details.SingleOrDefault(item => item.DetailId == detailId);
            Assert.NotNull(row);
            Assert.True(row!.IsRemind);
        }

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(poll.UpsertDetails, item => item.DetailId == detailIds[0] && item.IsRemind);
        Assert.Contains(poll.UpsertDetails, item => item.DetailId == detailIds[1] && item.IsRemind);
    }

    [Fact]
    public async Task Remind_with_line_and_count_only_touches_that_line_and_accumulates_count()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 3m, "拍黄瓜", "d_cucumber"));

        var eventId = Guid.NewGuid();
        var remind = BuildRemindEvent(eventId, refs, lineNo: 1, count: 3);
        var (status, body) = await PostEventAsync(host, remind.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(1, response.DetailCount);
        Assert.Equal(created.DetailIds[0], Assert.Single(response.DetailIds));

        await using var db = host.CreateDbContext();
        var details = await db.OrderDetails
            .AsNoTracking()
            .Where(item => item.OrderId == created.OrderId)
            .OrderBy(item => item.LineNo)
            .ToListAsync();
        Assert.True(details[0].IsRemind);
        Assert.Equal(3, details[0].RemindCount);
        Assert.False(details[1].IsRemind);
        Assert.Equal(0, details[1].RemindCount);
        Assert.Equal(1, details[1].Version);
    }

    [Fact]
    public async Task Rush_marks_lines_and_is_visible_on_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 3m, "拍黄瓜", "d_cucumber"));
        var detailIds = created.DetailIds;

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var eventId = Guid.NewGuid();
        var rush = BuildRushEvent(eventId, refs);

        var (status, body) = await PostEventAsync(host, rush.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Rush", response.EventType);
        Assert.Equal(2, response.DetailCount);

        await using (var db = host.CreateDbContext())
        {
            var details = await db.OrderDetails
                .AsNoTracking()
                .Where(item => item.OrderId == created.OrderId)
                .OrderBy(item => item.LineNo)
                .ToListAsync();
            Assert.All(details, detail =>
            {
                Assert.True(detail.IsRush);
                Assert.Equal((int)NotifyFlags.Rush, detail.NotifyFlags & (int)NotifyFlags.Rush);
                Assert.Equal(2, detail.Version);
                Assert.Equal("PosEvent:Order.Rush", detail.UpdatedBy);
            });

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Rush", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderRush", operation.Action);
            Assert.Equal("Success", operation.Result);
        }

        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        foreach (var detailId in detailIds)
        {
            var row = after.Details.SingleOrDefault(item => item.DetailId == detailId);
            Assert.NotNull(row);
            Assert.True(row!.IsRush);
        }

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(poll.UpsertDetails, item => item.DetailId == detailIds[0] && item.IsRush);
    }

    [Fact]
    public async Task Hold_fans_out_to_all_non_terminal_lines_and_freezes_elapsed_time()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 3m, "拍黄瓜", "d_cucumber"),
            Line(3, 1m, "番茄蛋汤", "d_kungpao"));
        var detailIds = created.DetailIds;

        // 第 3 行整行退菜 → 终态：等叫不得改写终态明细
        var remove = BuildRemoveEvent(Guid.NewGuid(), refs, lineNo: 3, qty: 1m);
        var (removeStatus, _) = await PostEventAsync(host, remove.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, removeStatus);

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var heldAt = At(10, 35);
        var eventId = Guid.NewGuid();
        var hold = BuildHoldEvent(eventId, refs, occurredAt: heldAt, reason: "客人未到");

        var (status, body) = await PostEventAsync(host, hold.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Hold", response.EventType);
        Assert.Equal(2, response.DetailCount);
        Assert.Equal(new[] { detailIds[0], detailIds[1] }.OrderBy(id => id), response.DetailIds.OrderBy(id => id));

        await using (var db = host.CreateDbContext())
        {
            var details = await db.OrderDetails
                .AsNoTracking()
                .Where(item => item.OrderId == created.OrderId)
                .OrderBy(item => item.LineNo)
                .ToListAsync();
            Assert.Equal(3, details.Count);

            Assert.Equal((int)NotifyState.Held, details[0].NotifyState);
            Assert.True(details[0].IsHold);
            Assert.Equal(1, details[0].HoldCount);
            Assert.Equal((int)NotifyState.Held, details[1].NotifyState);
            Assert.True(details[1].IsHold);
            Assert.Equal(1, details[1].HoldCount);
            Assert.Equal(
                DateTimeOffset.Parse(heldAt, CultureInfo.InvariantCulture),
                details[0].StatusUpdatedAt);

            // 终态行不动
            Assert.Equal(WorkflowStage.Cancelled, details[2].WorkflowStage);
            Assert.False(details[2].IsHold);
            Assert.Equal((int)NotifyState.Placed, details[2].NotifyState);
            Assert.Equal(0, details[2].HoldCount);

            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(item => item.OrderId == created.OrderId);
            Assert.True(header.IsHeld);
            Assert.Equal(2, header.Version);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Hold", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderHold", operation.Action);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏：等叫标记可见且已用时长归 0（不是冻结旧值）
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        foreach (var detailId in new[] { detailIds[0], detailIds[1] })
        {
            var row = after.Details.SingleOrDefault(item => item.DetailId == detailId);
            Assert.NotNull(row);
            Assert.True(row!.IsHold);
            Assert.Equal(0, row.WaitSeconds);
        }

        Assert.DoesNotContain(after.Details, item => item.DetailId == detailIds[2]);

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(poll.UpsertDetails, item => item.DetailId == detailIds[0] && item.IsHold && item.WaitSeconds == 0);
    }

    [Fact]
    public async Task Repeated_hold_does_not_increment_hold_count()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        var first = BuildHoldEvent(Guid.NewGuid(), refs, occurredAt: At(10, 35));
        var (firstStatus, _) = await PostEventAsync(host, first.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        var second = BuildHoldEvent(Guid.NewGuid(), refs, occurredAt: At(10, 40));
        var (secondStatus, secondBody) = await PostEventAsync(host, second.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(secondBody).ErrorCode);

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
        Assert.Equal((int)NotifyState.Held, detail.NotifyState);
        Assert.True(detail.IsHold);
        Assert.Equal(1, detail.HoldCount);
        Assert.Equal(3, detail.Version);
        Assert.Equal(
            DateTimeOffset.Parse(At(10, 40), CultureInfo.InvariantCulture),
            detail.StatusUpdatedAt);
    }

    [Fact]
    public async Task Release_after_hold_resets_timer_and_is_visible_on_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        var (holdStatus, _) = await PostEventAsync(
            host,
            BuildHoldEvent(Guid.NewGuid(), refs, occurredAt: At(10, 35)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, holdStatus);

        // OccurredAt 取当前时刻（截断到秒），验证起菜后计时从该点重新开始
        var now = DateTimeOffset.Now;
        var releaseAt = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, now.Offset);
        var eventId = Guid.NewGuid();
        var release = BuildReleaseEvent(eventId, refs, occurredAt: Iso(releaseAt));

        var (status, body) = await PostEventAsync(host, release.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Release", response.EventType);
        Assert.Equal(detailId, Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal((int)NotifyState.Fired, detail.NotifyState);
            Assert.False(detail.IsHold);
            Assert.True(detail.IsFire);
            Assert.Equal(1, detail.HoldCount);
            Assert.Equal(releaseAt, detail.LastFireAt);
            Assert.Equal(3, detail.Version);
            Assert.Equal("PosEvent:Order.Release", detail.UpdatedBy);

            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(item => item.OrderId == created.OrderId);
            Assert.False(header.IsHeld);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Release", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderRelease", operation.Action);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏：等叫标记清除，等待时长从最新起菜时刻重新计算（≈0，不是从点菜起的 13 小时）
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = after.Details.SingleOrDefault(item => item.DetailId == detailId);
        Assert.NotNull(row);
        Assert.False(row!.IsHold);
        Assert.InRange(row.WaitSeconds, 0, 60);
    }

    [Fact]
    public async Task Hold_and_release_override_each_other_by_occurred_at()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        // 先到 Hold(T2=10:45)
        var (holdStatus, _) = await PostEventAsync(
            host,
            BuildHoldEvent(Guid.NewGuid(), refs, occurredAt: At(10, 45)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, holdStatus);

        // 后到 Release 但 OccurredAt 更早（T1=10:40 < 10:45）→ 旧事件不覆盖新状态
        var staleEventId = Guid.NewGuid();
        var staleRelease = BuildReleaseEvent(staleEventId, refs, occurredAt: At(10, 40));
        var (staleStatus, staleBody) = await PostEventAsync(host, staleRelease.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, staleStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(staleBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal((int)NotifyState.Held, detail.NotifyState);
            Assert.True(detail.IsHold);
            Assert.Equal(1, detail.HoldCount);
            Assert.Equal(
                DateTimeOffset.Parse(At(10, 30), CultureInfo.InvariantCulture),
                detail.LastFireAt);

            // 过期事件仍受理并留档（可重放排查），但不改业务状态
            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == staleEventId);
            Assert.Equal("OrderRelease", operation.Action);
            Assert.Equal("Success", operation.Result);
        }

        // 再来 Release(T3=10:50 > 10:45) → 起菜生效
        var releaseEventId = Guid.NewGuid();
        var (releaseStatus, _) = await PostEventAsync(
            host,
            BuildReleaseEvent(releaseEventId, refs, occurredAt: At(10, 50)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, releaseStatus);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal((int)NotifyState.Fired, detail.NotifyState);
            Assert.False(detail.IsHold);
            Assert.Equal(
                DateTimeOffset.Parse(At(10, 50), CultureInfo.InvariantCulture),
                detail.LastFireAt);
        }

        // 后到 Hold 但 OccurredAt 更早（10:45 < 10:50）→ 旧 Hold 被忽略，不累加 HoldCount
        var staleHoldEventId = Guid.NewGuid();
        var (staleHoldStatus, _) = await PostEventAsync(
            host,
            BuildHoldEvent(staleHoldEventId, refs, occurredAt: At(10, 45)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, staleHoldStatus);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal((int)NotifyState.Fired, detail.NotifyState);
            Assert.False(detail.IsHold);
            Assert.Equal(1, detail.HoldCount);
            Assert.Equal(3, detail.Version);
        }

        // 新 Hold(T4=10:55 > 10:50) → 再次等叫生效，HoldCount 从非等叫进入等叫 +1
        var (newHoldStatus, _) = await PostEventAsync(
            host,
            BuildHoldEvent(Guid.NewGuid(), refs, occurredAt: At(10, 55)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, newHoldStatus);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal((int)NotifyState.Held, detail.NotifyState);
            Assert.True(detail.IsHold);
            Assert.Equal(2, detail.HoldCount);
        }
    }

    [Fact]
    public async Task Item_notify_walks_the_state_chain_and_is_visible_on_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 3m, "拍黄瓜", "d_cucumber"));
        var detailIds = created.DetailIds;

        // 10 → 20（起菜）+ NotifyFlags=Remind
        var (firedStatus, firedBody) = await PostEventAsync(
            host,
            BuildNotifyEvent(
                Guid.NewGuid(),
                refs,
                lineNo: 1,
                notifyState: (int)NotifyState.Fired,
                occurredAt: At(10, 35),
                flags: (int)NotifyFlags.Remind).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firedStatus);
        var firedResponse = KdsApiTestHost.Parse<PosEventResponse>(firedBody);
        Assert.Equal("OK", firedResponse.ErrorCode);
        Assert.Equal("Item.Notify", firedResponse.EventType);
        Assert.Equal(detailIds[0], Assert.Single(firedResponse.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var details = await db.OrderDetails
                .AsNoTracking()
                .Where(item => item.OrderId == created.OrderId)
                .OrderBy(item => item.LineNo)
                .ToListAsync();
            Assert.Equal((int)NotifyState.Fired, details[0].NotifyState);
            Assert.True(details[0].IsFire);
            Assert.False(details[0].IsHold);
            Assert.True(details[0].IsRemind);
            Assert.Equal((int)NotifyFlags.Remind, details[0].NotifyFlags);
            Assert.Equal(
                DateTimeOffset.Parse(At(10, 35), CultureInfo.InvariantCulture),
                details[0].LastFireAt);
            Assert.Equal(2, details[0].Version);

            // 单菜级：第 2 行不动
            Assert.Equal((int)NotifyState.Placed, details[1].NotifyState);
            Assert.Equal(1, details[1].Version);
        }

        // 20 → 30（等叫）：HoldCount=1，屏幕等叫可见
        var (heldStatus, _) = await PostEventAsync(
            host,
            BuildNotifyEvent(
                Guid.NewGuid(),
                refs,
                lineNo: 1,
                notifyState: (int)NotifyState.Held,
                occurredAt: At(10, 40)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, heldStatus);

        var screenHeld = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var heldRow = screenHeld.Details.SingleOrDefault(item => item.DetailId == detailIds[0]);
        Assert.NotNull(heldRow);
        Assert.True(heldRow!.IsHold);
        Assert.True(heldRow.IsRemind);
        Assert.Equal(0, heldRow.WaitSeconds);

        // 30 → 20（再次起菜，允许的回退）：计时归零重算
        var (refireStatus, _) = await PostEventAsync(
            host,
            BuildNotifyEvent(
                Guid.NewGuid(),
                refs,
                lineNo: 1,
                notifyState: (int)NotifyState.Fired,
                occurredAt: At(10, 45)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, refireStatus);

        // 20 → 40（出品）：定格 ProducedSeconds = 10:50 − 10:45 = 300 秒
        var producedEventId = Guid.NewGuid();
        var (producedStatus, _) = await PostEventAsync(
            host,
            BuildNotifyEvent(
                producedEventId,
                refs,
                lineNo: 1,
                notifyState: (int)NotifyState.Produced,
                occurredAt: At(10, 50)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, producedStatus);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailIds[0]);
            Assert.Equal((int)NotifyState.Produced, detail.NotifyState);
            Assert.False(detail.IsHold);
            Assert.Equal(1, detail.HoldCount);
            Assert.Equal(
                DateTimeOffset.Parse(At(10, 45), CultureInfo.InvariantCulture),
                detail.LastFireAt);
            Assert.Equal(
                DateTimeOffset.Parse(At(10, 50), CultureInfo.InvariantCulture),
                detail.ProducedAt);
            Assert.Equal(300, detail.ProducedSeconds);
            Assert.Equal("PosEvent:Item.Notify", detail.UpdatedBy);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == producedEventId);
            Assert.Equal("Item.Notify", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);
            Assert.Null(eventLog.ErrorCode);
        }
    }

    [Fact]
    public async Task Unknown_notify_state_is_ignored_with_warning_and_not_rejected()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        var eventId = Guid.NewGuid();
        var notify = BuildNotifyEvent(
            eventId,
            refs,
            lineNo: 1,
            notifyState: 77,
            occurredAt: At(10, 35),
            remark: "POS 新状态预留值");
        var (status, body) = await PostEventAsync(host, notify.ToJsonString());

        // 不拒收：200 + OK
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.Notify", response.EventType);
        Assert.Equal(detailId, Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            // 明细状态不变
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal((int)NotifyState.Placed, detail.NotifyState);
            Assert.False(detail.IsHold);
            Assert.Equal(0, detail.HoldCount);
            Assert.Equal(1, detail.Version);

            // 告警落档：EventLog 受理成功 + 告警码 UNKNOWN_NOTIFY_STATE
            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Item.Notify", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);
            Assert.Equal("UNKNOWN_NOTIFY_STATE", eventLog.ErrorCode);
            Assert.Contains("77", eventLog.ErrorMessage, StringComparison.Ordinal);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("ItemNotify", operation.Action);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏投影不变
        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = screen.Details.SingleOrDefault(item => item.DetailId == detailId);
        Assert.NotNull(row);
        Assert.False(row!.IsHold);
    }

    [Fact]
    public async Task Five_events_validate_strictly_and_report_missing_order()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));

        // 严格模式：五个变体都拒收多余字段
        var extraRemind = BuildRemindEvent(Guid.NewGuid(), refs);
        extraRemind["Payload"]!.AsObject()["UnexpectedField"] = true;
        await AssertValidationFailedAsync(host, extraRemind, "UnexpectedField");

        var extraRush = BuildRushEvent(Guid.NewGuid(), refs);
        extraRush["Payload"]!.AsObject()["UnexpectedField"] = true;
        await AssertValidationFailedAsync(host, extraRush, "UnexpectedField");

        var extraHold = BuildHoldEvent(Guid.NewGuid(), refs, occurredAt: At(10, 35));
        extraHold["Payload"]!.AsObject()["UnexpectedField"] = true;
        await AssertValidationFailedAsync(host, extraHold, "UnexpectedField");

        var extraRelease = BuildReleaseEvent(Guid.NewGuid(), refs, occurredAt: At(10, 35));
        extraRelease["Payload"]!.AsObject()["UnexpectedField"] = true;
        await AssertValidationFailedAsync(host, extraRelease, "UnexpectedField");

        var extraNotify = BuildNotifyEvent(
            Guid.NewGuid(),
            refs,
            lineNo: 1,
            notifyState: 30,
            occurredAt: At(10, 35));
        extraNotify["Payload"]!.AsObject()["UnexpectedField"] = true;
        await AssertValidationFailedAsync(host, extraNotify, "UnexpectedField");

        // 必填缺失：Item.Notify 缺 OccurredAt、NotifyState 为负
        var missingOccurredAt = BuildNotifyEvent(
            Guid.NewGuid(),
            refs,
            lineNo: 1,
            notifyState: 30,
            occurredAt: At(10, 35));
        missingOccurredAt["Payload"]!.AsObject().Remove("OccurredAt");
        await AssertValidationFailedAsync(host, missingOccurredAt, "OccurredAt");

        var negativeState = BuildNotifyEvent(
            Guid.NewGuid(),
            refs,
            lineNo: 1,
            notifyState: -1,
            occurredAt: At(10, 35));
        await AssertValidationFailedAsync(host, negativeState, "NotifyState");

        // 订单不存在 → 404 ORDER_NOT_FOUND（五个事件同口径）
        var notFoundEvents = new[]
        {
            BuildRemindEvent(Guid.NewGuid(), refs, posOrderNo: "T-NOT-EXIST"),
            BuildRushEvent(Guid.NewGuid(), refs, posOrderNo: "T-NOT-EXIST"),
            BuildHoldEvent(Guid.NewGuid(), refs, occurredAt: At(10, 35), posOrderNo: "T-NOT-EXIST"),
            BuildReleaseEvent(Guid.NewGuid(), refs, occurredAt: At(10, 35), posOrderNo: "T-NOT-EXIST"),
            BuildNotifyEvent(
                Guid.NewGuid(),
                refs,
                lineNo: 1,
                notifyState: 20,
                occurredAt: At(10, 35),
                posOrderNo: "T-NOT-EXIST"),
        };
        foreach (var evt in notFoundEvents)
        {
            var (status, body) = await PostEventAsync(host, evt.ToJsonString());
            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal("ORDER_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(body).ErrorCode);
        }
    }

    private static async Task AssertValidationFailedAsync(KdsApiTestHost host, JsonObject evt, string expectedReasonToken)
    {
        var (status, body) = await PostEventAsync(host, evt.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Contains(expectedReasonToken, error.Reason, StringComparison.Ordinal);
    }

    private static async Task<PosEventResponse> CreateOrderAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        params JsonObject[] lines)
    {
        var create = new JsonObject
        {
            ["EventId"] = Guid.NewGuid().ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = At(10, 30),
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = PosOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = At(10, 30),
                ["IsSharedTable"] = false,
                ["Tables"] = new JsonArray(
                    new JsonObject
                    {
                        ["TableId"] = refs.TableId.ToString("D"),
                        ["TableCode"] = refs.TableCode,
                        ["SortOrder"] = 2,
                        ["AreaName"] = "一楼大厅",
                    }),
                ["Lines"] = new JsonArray(lines),
            },
        };

        var (status, body) = await PostEventAsync(host, create.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        return response;
    }

    private static JsonObject Line(
        int lineNo,
        decimal qty,
        string dishName,
        string? itemCode,
        string? spec = null)
    {
        var line = new JsonObject
        {
            ["LineNo"] = lineNo,
            ["DishName"] = dishName,
            ["Qty"] = qty,
            ["IsGift"] = false,
            ["GiftQty"] = 0,
        };

        if (itemCode is not null)
        {
            line["ItemCode"] = itemCode;
        }

        if (spec is not null)
        {
            line["Spec"] = spec;
        }

        return line;
    }

    private static JsonObject BuildEnvelope(Guid eventId, SeedRefs refs, string eventType, string timestamp, JsonObject payload) => new()
    {
        ["EventId"] = eventId.ToString("D"),
        ["EventType"] = eventType,
        ["PosSource"] = "SelfPos01",
        ["StoreId"] = refs.StoreId,
        ["Timestamp"] = timestamp,
        ["ProtocolVersion"] = "1.0",
        ["Payload"] = payload,
    };

    private static JsonObject BuildRemindEvent(
        Guid eventId,
        SeedRefs refs,
        int? lineNo = null,
        int? count = null,
        string posOrderNo = PosOrderNo,
        string? timestamp = null)
    {
        var payload = new JsonObject { ["PosOrderNo"] = posOrderNo };
        if (lineNo is { } no)
        {
            payload["LineNo"] = no;
        }

        if (count is { } c)
        {
            payload["Count"] = c;
        }

        return BuildEnvelope(eventId, refs, "Order.Remind", timestamp ?? At(10, 35), payload);
    }

    private static JsonObject BuildRushEvent(
        Guid eventId,
        SeedRefs refs,
        int? lineNo = null,
        string posOrderNo = PosOrderNo,
        string? timestamp = null)
    {
        var payload = new JsonObject { ["PosOrderNo"] = posOrderNo };
        if (lineNo is { } no)
        {
            payload["LineNo"] = no;
        }

        return BuildEnvelope(eventId, refs, "Order.Rush", timestamp ?? At(10, 36), payload);
    }

    private static JsonObject BuildHoldEvent(
        Guid eventId,
        SeedRefs refs,
        string? occurredAt = null,
        string? reason = null,
        string posOrderNo = PosOrderNo,
        string? timestamp = null)
    {
        var payload = new JsonObject { ["PosOrderNo"] = posOrderNo };
        if (occurredAt is not null)
        {
            payload["OccurredAt"] = occurredAt;
        }

        if (reason is not null)
        {
            payload["Reason"] = reason;
        }

        return BuildEnvelope(eventId, refs, "Order.Hold", timestamp ?? At(10, 35), payload);
    }

    private static JsonObject BuildReleaseEvent(
        Guid eventId,
        SeedRefs refs,
        string? occurredAt = null,
        string posOrderNo = PosOrderNo,
        string? timestamp = null)
    {
        var payload = new JsonObject { ["PosOrderNo"] = posOrderNo };
        if (occurredAt is not null)
        {
            payload["OccurredAt"] = occurredAt;
        }

        return BuildEnvelope(eventId, refs, "Order.Release", timestamp ?? At(10, 35), payload);
    }

    private static JsonObject BuildNotifyEvent(
        Guid eventId,
        SeedRefs refs,
        int lineNo,
        int notifyState,
        string occurredAt,
        int? flags = null,
        string? remark = null,
        string posOrderNo = PosOrderNo,
        string? timestamp = null)
    {
        var payload = new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["NotifyState"] = notifyState,
            ["OccurredAt"] = occurredAt,
        };

        if (flags is { } f)
        {
            payload["NotifyFlags"] = f;
        }

        if (remark is not null)
        {
            payload["Remark"] = remark;
        }

        return BuildEnvelope(eventId, refs, "Item.Notify", timestamp ?? At(10, 35), payload);
    }

    private static JsonObject BuildRemoveEvent(
        Guid eventId,
        SeedRefs refs,
        int lineNo,
        decimal qty,
        string posOrderNo = PosOrderNo)
        => BuildEnvelope(
            eventId,
            refs,
            "Item.Remove",
            At(10, 32),
            new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["LineNo"] = lineNo,
                ["Qty"] = qty,
            });

    private static string Iso(DateTimeOffset value)
        => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

    private static async Task<SeedRefs> LoadRefsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
        var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003");
        var terminal = await db.TerminalConfigs.AsNoTracking().SingleAsync(item => item.TerminalCode == "SCR-PREP-01");

        return new SeedRefs(store.StoreId, table.Uid, table.TableCode, terminal.Uid);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode, Guid PrepTerminalId);
}
