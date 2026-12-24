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
/// 入站「通用通知」事件契约测试（<c>POST /api/Pos/Events</c> · <c>Item.Notice</c> / <c>Order.Notice</c>）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：先发真实 <c>Order.Create</c> 建单，再发通知事件，
/// 断言响应体、库表、ActiveItems / Poll 投影，以及硬约束（不动计时 / NotifyState / WorkflowStage / CompletedQty / VoidQty）。
/// </remarks>
public sealed class PosNoticeTests
{
    private const string PosOrderNo = "T20261216009";

    /// <summary>相对时间线锚点：<c>Order.Create</c> 的 <c>OrderCreateTime</c> 必须落在接收时刻 96h 内（补推甄别 E2）。</summary>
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
    public async Task Item_notice_records_notice_and_leaves_state_and_timers_untouched()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 3m, "拍黄瓜", "d_cucumber"));
        var detailIds = created.DetailIds;

        OrderDetailBefore before;
        await using (var db = host.CreateDbContext())
        {
            var first = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailIds[0]);
            before = OrderDetailBefore.Capture(first);
        }

        var screenBefore = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");

        var eventId = Guid.NewGuid();
        var notice = BuildItemNoticeEvent(eventId, refs, lineNo: 1, noticeName: "先上凉菜", occurredAt: At(10, 35));
        var (status, body) = await PostEventAsync(host, notice.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.Notice", response.EventType);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(1, response.DetailCount);
        Assert.Equal(detailIds[0], Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var details = await db.OrderDetails
                .AsNoTracking()
                .Where(item => item.OrderId == created.OrderId)
                .OrderBy(item => item.LineNo)
                .ToListAsync();
            Assert.Equal(2, details.Count);

            // 落通知记录（原样 NoticeName + 发生时刻）
            Assert.Equal("先上凉菜", details[0].NoticeName);
            Assert.Equal(At(10, 35), Iso(details[0].NoticeAt!.Value));
            Assert.Equal("PosEvent:Item.Notice", details[0].UpdatedBy);
            Assert.Equal(before.Version + 1, details[0].Version);

            // 硬约束：不动计时 / NotifyState / WorkflowStage / CompletedQty / VoidQty
            Assert.Equal(before.NotifyState, details[0].NotifyState);
            Assert.Equal(before.NotifyFlags, details[0].NotifyFlags);
            Assert.Equal(before.FirstFireAt, details[0].FirstFireAt);
            Assert.Equal(before.LastFireAt, details[0].LastFireAt);
            Assert.Equal(before.HoldCount, details[0].HoldCount);
            Assert.Equal(before.HoldAccumSeconds, details[0].HoldAccumSeconds);
            Assert.Equal(before.WorkflowStage, details[0].WorkflowStage);
            Assert.Equal(before.StageStatus, details[0].StageStatus);
            Assert.Equal(before.CompletedQty, details[0].CompletedQty);
            Assert.Equal(before.CancelledQty, details[0].CancelledQty);
            Assert.Equal(before.VoidQty, details[0].VoidQty);
            Assert.Equal(before.IsHold, details[0].IsHold);
            Assert.Equal(before.IsRemind, details[0].IsRemind);
            Assert.Equal(before.IsRush, details[0].IsRush);

            // 另一行完全不受影响
            Assert.Null(details[1].NoticeName);
            Assert.Null(details[1].NoticeAt);
            Assert.Equal(1, details[1].Version);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Item.Notice", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);
            Assert.Null(eventLog.ErrorCode);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("ItemNotice", operation.Action);
            Assert.Equal(detailIds[0], operation.DetailId);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏：菜品行显示单品通知名（Poll 增量同步）
        var screenAfter = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = screenAfter.Details.Single(item => item.DetailId == detailIds[0]);
        Assert.Equal("先上凉菜", row.NoticeName);
        Assert.Null(row.OrderNoticeName);
        var other = screenAfter.Details.Single(item => item.DetailId == detailIds[1]);
        Assert.Null(other.NoticeName);

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={screenBefore.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(poll.UpsertDetails, item => item.DetailId == detailIds[0] && item.NoticeName == "先上凉菜");
    }

    [Fact]
    public async Task Order_notice_records_whole_table_notice_for_all_lines()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 3m, "拍黄瓜", "d_cucumber"));
        var detailIds = created.DetailIds;

        var screenBefore = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var eventId = Guid.NewGuid();
        var notice = BuildOrderNoticeEvent(eventId, refs, noticeName: "客人赶时间，整桌快上", occurredAt: At(10, 36));
        var (status, body) = await PostEventAsync(host, notice.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Notice", response.EventType);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(2, response.DetailCount);
        Assert.Equal(detailIds.OrderBy(id => id), response.DetailIds.OrderBy(id => id));

        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(item => item.OrderId == created.OrderId);
            Assert.Equal("客人赶时间，整桌快上", header.NoticeName);
            Assert.Equal(At(10, 36), Iso(header.NoticeAt!.Value));
            Assert.Equal("PosEvent:Order.Notice", header.UpdatedBy);
            Assert.Equal(2, header.Version);

            // 明细行一行不动（整桌通知只挂订单头）
            var details = await db.OrderDetails
                .AsNoTracking()
                .Where(item => item.OrderId == created.OrderId)
                .OrderBy(item => item.LineNo)
                .ToListAsync();
            Assert.All(details, detail =>
            {
                Assert.Null(detail.NoticeName);
                Assert.Equal(1, detail.Version);
                Assert.Equal((int)NotifyState.Placed, detail.NotifyState);
                Assert.Equal(WorkflowStage.Prep, detail.WorkflowStage);
                Assert.Equal(0m, detail.CompletedQty);
                Assert.Equal(0m, detail.VoidQty);
            });

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Notice", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderNotice", operation.Action);
            Assert.Null(operation.DetailId);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏：订单卡（每行带整桌通知名）
        var screenAfter = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        foreach (var detailId in detailIds)
        {
            var row = screenAfter.Details.SingleOrDefault(item => item.DetailId == detailId);
            Assert.NotNull(row);
            Assert.Equal("客人赶时间，整桌快上", row!.OrderNoticeName);
            Assert.Null(row.NoticeName);
        }

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={screenBefore.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(
            poll.UpsertDetails,
            item => item.DetailId == detailIds[0] && item.OrderNoticeName == "客人赶时间，整桌快上");
        Assert.Contains(
            poll.UpsertDetails,
            item => item.DetailId == detailIds[1] && item.OrderNoticeName == "客人赶时间，整桌快上");
    }

    [Fact]
    public async Task Notice_replay_with_same_event_id_is_idempotent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));

        var itemEventId = Guid.NewGuid();
        var itemNotice = BuildItemNoticeEvent(itemEventId, refs, lineNo: 1, noticeName: "不要辣", occurredAt: At(10, 35));
        var (status1, body1) = await PostEventAsync(host, itemNotice.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status1);
        var (status2, body2) = await PostEventAsync(host, itemNotice.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status2);
        Assert.Equal(body1, body2);

        var orderEventId = Guid.NewGuid();
        var orderNotice = BuildOrderNoticeEvent(orderEventId, refs, noticeName: "整桌先上", occurredAt: At(10, 36));
        var (orderStatus1, orderBody1) = await PostEventAsync(host, orderNotice.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, orderStatus1);
        var (orderStatus2, orderBody2) = await PostEventAsync(host, orderNotice.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, orderStatus2);
        Assert.Equal(orderBody1, orderBody2);

        await using (var db = host.CreateDbContext())
        {
            // 同 EventId 只落一条事件日志 / 一条操作日志，业务只生效一次（Version 不二次递增）
            Assert.Equal(1, await db.EventLogs.CountAsync(log => log.EventId == itemEventId));
            Assert.Equal(1, await db.OperationLogs.CountAsync(log => log.ClientEventId == itemEventId));
            Assert.Equal(1, await db.EventLogs.CountAsync(log => log.EventId == orderEventId));
            Assert.Equal(1, await db.OperationLogs.CountAsync(log => log.ClientEventId == orderEventId));

            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == created.DetailIds[0]);
            Assert.Equal("不要辣", detail.NoticeName);
            Assert.Equal(2, detail.Version);

            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(item => item.OrderId == created.OrderId);
            Assert.Equal("整桌先上", header.NoticeName);
            Assert.Equal(2, header.Version);
        }
    }

    [Fact]
    public async Task Notice_name_with_arbitrary_chinese_and_symbols_round_trips_verbatim()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 3m, "拍黄瓜", "d_cucumber"));

        // 任意中文 + 符号（含 HTML 尖括号 / 引号 / 全角 / 百分号 / 反斜杠），不解析、不映射、不白名单丢弃
        const string itemName = "请先做（微辣）— 不要葱/蒜 \"少油\" <b>&%$#@!*";
        const string orderName = "【生日桌】蛋糕最后上 ~ ^_^ \\ 100%";

        var itemEventId = Guid.NewGuid();
        var (itemStatus, itemBody) = await PostEventAsync(
            host,
            BuildItemNoticeEvent(itemEventId, refs, lineNo: 1, noticeName: itemName, occurredAt: At(10, 37)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, itemStatus);
        Assert.Equal("Item.Notice", KdsApiTestHost.Parse<PosEventResponse>(itemBody).EventType);

        var orderEventId = Guid.NewGuid();
        var (orderStatus, orderBody) = await PostEventAsync(
            host,
            BuildOrderNoticeEvent(orderEventId, refs, noticeName: orderName, occurredAt: At(10, 38)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, orderStatus);
        Assert.Equal("Order.Notice", KdsApiTestHost.Parse<PosEventResponse>(orderBody).EventType);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == created.DetailIds[0]);
            Assert.Equal(itemName, detail.NoticeName);

            var other = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == created.DetailIds[1]);
            Assert.Null(other.NoticeName);

            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(item => item.OrderId == created.OrderId);
            Assert.Equal(orderName, header.NoticeName);
        }

        // 屏上原样下发（逐字符相等，未被转义/截断/改写）
        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = screen.Details.Single(item => item.DetailId == created.DetailIds[0]);
        Assert.Equal(itemName, row.NoticeName);
        Assert.Equal(orderName, row.OrderNoticeName);
    }

    [Fact]
    public async Task Notice_validates_strictly_and_reports_missing_order_or_detail()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));

        // 缺 NoticeName / 缺 OccurredAt
        var missingName = BuildItemNoticeEvent(Guid.NewGuid(), refs, lineNo: 1, noticeName: "x", occurredAt: At(10, 35));
        missingName["Payload"]!.AsObject().Remove("NoticeName");
        await AssertValidationFailedAsync(host, missingName, "NoticeName");

        var missingOccurredAt = BuildOrderNoticeEvent(Guid.NewGuid(), refs, noticeName: "x", occurredAt: At(10, 35));
        missingOccurredAt["Payload"]!.AsObject().Remove("OccurredAt");
        await AssertValidationFailedAsync(host, missingOccurredAt, "OccurredAt");

        // 多余字段（入站严格）
        var extraItem = BuildItemNoticeEvent(Guid.NewGuid(), refs, lineNo: 1, noticeName: "x", occurredAt: At(10, 35));
        extraItem["Payload"]!.AsObject()["UnexpectedField"] = true;
        await AssertValidationFailedAsync(host, extraItem, "UnexpectedField");

        var extraOrder = BuildOrderNoticeEvent(Guid.NewGuid(), refs, noticeName: "x", occurredAt: At(10, 35));
        extraOrder["Payload"]!.AsObject()["UnexpectedField"] = true;
        await AssertValidationFailedAsync(host, extraOrder, "UnexpectedField");

        // NoticeName 空串 / 超 200 字符
        var emptyName = BuildOrderNoticeEvent(Guid.NewGuid(), refs, noticeName: string.Empty, occurredAt: At(10, 35));
        await AssertValidationFailedAsync(host, emptyName, "NoticeName");

        var tooLong = BuildOrderNoticeEvent(
            Guid.NewGuid(),
            refs,
            noticeName: new string('长', 201),
            occurredAt: At(10, 35));
        await AssertValidationFailedAsync(host, tooLong, "NoticeName");

        // 订单不存在 → 404 ORDER_NOT_FOUND（两个事件同口径）
        foreach (var evt in new[]
                 {
                     BuildItemNoticeEvent(
                         Guid.NewGuid(), refs, lineNo: 1, noticeName: "x", occurredAt: At(10, 35), posOrderNo: "T-NOT-EXIST"),
                     BuildOrderNoticeEvent(
                         Guid.NewGuid(), refs, noticeName: "x", occurredAt: At(10, 35), posOrderNo: "T-NOT-EXIST"),
                 })
        {
            var (status, body) = await PostEventAsync(host, evt.ToJsonString());
            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal("ORDER_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(body).ErrorCode);
        }

        // Item.Notice 行号不存在 → 404 DETAIL_NOT_FOUND
        var missingLine = BuildItemNoticeEvent(
            Guid.NewGuid(), refs, lineNo: 99, noticeName: "x", occurredAt: At(10, 35));
        var (lineStatus, lineBody) = await PostEventAsync(host, missingLine.ToJsonString());
        Assert.Equal(HttpStatusCode.NotFound, lineStatus);
        Assert.Equal("DETAIL_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(lineBody).ErrorCode);

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.OrderId == created.OrderId);
        Assert.Null(detail.NoticeName);
        Assert.Equal(1, detail.Version);
    }

    [Fact]
    public async Task Latest_notice_wins_by_occurred_at_and_older_notice_is_recorded_but_not_applied()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));

        // 单品：先 10:40「第一次」，再 10:41「第二次」→ 显示第二次
        var first = await PostEventAsync(
            host,
            BuildItemNoticeEvent(Guid.NewGuid(), refs, lineNo: 1, noticeName: "第一次", occurredAt: At(10, 40)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, first.Status);

        var secondEventId = Guid.NewGuid();
        var second = await PostEventAsync(
            host,
            BuildItemNoticeEvent(secondEventId, refs, lineNo: 1, noticeName: "第二次", occurredAt: At(10, 41)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, second.Status);

        // 迟到的旧事件（10:39）：受理留档（200 Processed）但不覆盖最新
        var staleEventId = Guid.NewGuid();
        var stale = await PostEventAsync(
            host,
            BuildItemNoticeEvent(staleEventId, refs, lineNo: 1, noticeName: "旧通知", occurredAt: At(10, 39)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, stale.Status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(stale.Body).ErrorCode);

        // 整桌：同口径
        var orderFirst = await PostEventAsync(
            host,
            BuildOrderNoticeEvent(Guid.NewGuid(), refs, noticeName: "整桌通知A", occurredAt: At(10, 42)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, orderFirst.Status);
        var orderStale = await PostEventAsync(
            host,
            BuildOrderNoticeEvent(Guid.NewGuid(), refs, noticeName: "整桌旧通知", occurredAt: At(10, 41)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, orderStale.Status);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == created.DetailIds[0]);
            Assert.Equal("第二次", detail.NoticeName);
            Assert.Equal(At(10, 41), Iso(detail.NoticeAt!.Value));
            Assert.Equal(3, detail.Version); // 首发 1 → 两次生效各 +1；迟到的旧事件不改版本

            var staleLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == staleEventId);
            Assert.Equal("Processed", staleLog.ProcessStatus);

            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(item => item.OrderId == created.OrderId);
            Assert.Equal("整桌通知A", header.NoticeName);
            Assert.Equal(At(10, 42), Iso(header.NoticeAt!.Value));
        }

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = screen.Details.Single(item => item.DetailId == created.DetailIds[0]);
        Assert.Equal("第二次", row.NoticeName);
        Assert.Equal("整桌通知A", row.OrderNoticeName);
    }

    [Fact]
    public async Task Notice_on_closed_order_is_recorded_but_hidden_from_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));

        var notice = await PostEventAsync(
            host,
            BuildItemNoticeEvent(Guid.NewGuid(), refs, lineNo: 1, noticeName: "先上", occurredAt: At(10, 35)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, notice.Status);

        // 整单取消（订单关闭，行落 Cancelled 终态）
        var cancel = await PostEventAsync(
            host,
            BuildEnvelope(Guid.NewGuid(), refs, "Order.Cancel", At(10, 36), new JsonObject { ["PosOrderNo"] = PosOrderNo }).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, cancel.Status);

        // 关闭后仍可受理通知（留库），但作业屏不显示（整单已无可显示行）
        var afterClose = await PostEventAsync(
            host,
            BuildOrderNoticeEvent(Guid.NewGuid(), refs, noticeName: "关单后通知", occurredAt: At(10, 37)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, afterClose.Status);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.DoesNotContain(screen.Details, item => item.DetailId == created.DetailIds[0]);
        Assert.DoesNotContain(screen.Details, item => item.OrderNoticeName == "关单后通知");

        await using var db = host.CreateDbContext();
        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(item => item.OrderId == created.OrderId);
        Assert.Equal(OrderStatus.AllCancelled, header.OrderStatus);
        Assert.Equal("关单后通知", header.NoticeName);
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

    private static JsonObject BuildItemNoticeEvent(
        Guid eventId,
        SeedRefs refs,
        int lineNo,
        string noticeName,
        string occurredAt,
        string posOrderNo = PosOrderNo)
        => BuildEnvelope(
            eventId,
            refs,
            "Item.Notice",
            occurredAt,
            new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["LineNo"] = lineNo,
                ["NoticeName"] = noticeName,
                ["OccurredAt"] = occurredAt,
            });

    private static JsonObject BuildOrderNoticeEvent(
        Guid eventId,
        SeedRefs refs,
        string noticeName,
        string occurredAt,
        string posOrderNo = PosOrderNo)
        => BuildEnvelope(
            eventId,
            refs,
            "Order.Notice",
            occurredAt,
            new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["NoticeName"] = noticeName,
                ["OccurredAt"] = occurredAt,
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

    /// <summary>通知到达前抓一份明细硬约束字段快照，用于断言「不动计时 / NotifyState / WorkflowStage / 数量」。</summary>
    private sealed record OrderDetailBefore(
        int NotifyState,
        int NotifyFlags,
        DateTimeOffset? FirstFireAt,
        DateTimeOffset? LastFireAt,
        int HoldCount,
        int HoldAccumSeconds,
        WorkflowStage WorkflowStage,
        StageStatus StageStatus,
        decimal CompletedQty,
        decimal CancelledQty,
        decimal VoidQty,
        bool IsHold,
        bool IsRemind,
        bool IsRush,
        int Version)
    {
        public static OrderDetailBefore Capture(Kds.Infrastructure.Persistence.Entities.OrderDetail detail) => new(
            detail.NotifyState,
            detail.NotifyFlags,
            detail.FirstFireAt,
            detail.LastFireAt,
            detail.HoldCount,
            detail.HoldAccumSeconds,
            detail.WorkflowStage,
            detail.StageStatus,
            detail.CompletedQty,
            detail.CancelledQty,
            detail.VoidQty,
            detail.IsHold,
            detail.IsRemind,
            detail.IsRush,
            detail.Version);
    }
}
