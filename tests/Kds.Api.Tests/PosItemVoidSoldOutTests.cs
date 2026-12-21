namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 入站契约测试：<c>Item.Void</c>（报损）与 <c>Item.SoldOut</c>（沽清状态结果）（<c>POST /api/Pos/Events</c>）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：断言响应体、库表（<c>OrderDetail</c> / <c>SoldOutLog</c> /
/// <c>DishItem</c> / <c>EventLog</c> / <c>OperationLog</c>）、<c>ActiveItems</c> / <c>Poll</c> 投影与幂等重放。
/// </remarks>
public sealed class PosItemVoidSoldOutTests
{
    private const string PosOrderNo = "T20261216009";
    // 夹具时间取当前时刻前 1h：Order.Create 的 OrderCreateTime 必须落在接收时刻 96h 内（补推甄别 E2）。
    private static string Timestamp => DateTimeOffset.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Void_partial_increases_void_qty_keeps_line_on_screen_and_is_idempotent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 3m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        // 模拟当前阶段已划 1 份（CompletedQty=1）：只能报损 1 份
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
            detail.CompletedQty = 1m;
            await db.SaveChangesAsync();
        }

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var eventId = Guid.NewGuid();
        var voidEvent = BuildVoidEvent(eventId, refs, lineNo: 1, voidQty: 1m, reasonCode: 20, remark: "客人说太咸");

        var (status, body) = await PostEventAsync(host, voidEvent.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.Void", response.EventType);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(PosOrderNo, response.PosOrderNo);
        Assert.Equal(1, response.DetailCount);
        Assert.Equal(detailId, Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(3m, detail.Qty);
            Assert.Equal(1m, detail.CompletedQty);
            Assert.Equal(1m, detail.VoidQty);
            Assert.Equal(20, detail.VoidReasonCode);
            Assert.Equal("客人说太咸", detail.VoidRemark);
            Assert.Equal(DateTimeOffset.Parse("2026-12-15T10:45:00+08:00"), detail.VoidAt);
            Assert.Equal("PosEvent:Item.Void", detail.VoidBy);
            Assert.Equal(WorkflowStage.Prep, detail.WorkflowStage);
            Assert.Equal(StageStatus.Waiting, detail.StageStatus);
            Assert.Equal((int)NotifyState.Placed, detail.NotifyState);
            Assert.Equal(2, detail.Version);
            Assert.Equal("PosEvent:Item.Void", detail.UpdatedBy);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Item.Void", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);
            Assert.Null(eventLog.ErrorCode);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("ItemVoid", operation.Action);
            Assert.Equal(detailId, operation.DetailId);
            Assert.Equal(1m, operation.Qty);
            Assert.Equal(2, operation.VersionAt);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏：部分报损 → 行仍在 Prep，行版本推进（CompletedQty=1 / RemainingQty=2）
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = after.Details.SingleOrDefault(item => item.DetailId == detailId);
        Assert.NotNull(row);
        Assert.Equal("Prep", row!.Stage);
        Assert.Equal(1m, row.CompletedQty);
        Assert.Equal(2m, row.RemainingQty);
        Assert.Equal(2, row.Version);
        Assert.False(row.IsSoldOut);

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(poll.UpsertDetails, item => item.DetailId == detailId && item.Version == 2);
        Assert.DoesNotContain(poll.DeletedDetails, id => id == detailId);

        // 同 EventId 重投：原样返回首次结果，不重复累加 VoidQty
        var (replayStatus, replayBody) = await PostEventAsync(host, voidEvent.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(body, replayBody);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(1m, detail.VoidQty);
            Assert.Equal(2, detail.Version);
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        }
    }

    [Fact]
    public async Task Void_full_moves_line_to_void_terminal_and_removes_it_from_the_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        // 整行 2 份均已划单 / 出品（CompletedQty=2）
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
            detail.CompletedQty = 2m;
            await db.SaveChangesAsync();
        }

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.Contains(before.Details, item => item.DetailId == detailId);

        var eventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildVoidEvent(eventId, refs, lineNo: 1, voidQty: 2m, reasonCode: 10, remark: "整份打翻").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(2m, detail.VoidQty);
            Assert.Equal(10, detail.VoidReasonCode);
            Assert.Equal(WorkflowStage.Void, detail.WorkflowStage);
            Assert.Equal(StageStatus.Completed, detail.StageStatus);
            Assert.Equal((int)NotifyState.Voided, detail.NotifyState);
            Assert.Equal(2, detail.Version);
        }

        // 作业屏：全量报损 → 行消失，Poll 增量落 DeletedDetails
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.DoesNotContain(after.Details, item => item.DetailId == detailId);

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(poll.DeletedDetails, id => id == detailId);
        Assert.DoesNotContain(poll.UpsertDetails, item => item.DetailId == detailId);

        // 已全量报损后再报损（新 EventId）→ 越界拒收，VoidQty 不重复累加
        var (secondStatus, secondBody) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), refs, lineNo: 1, voidQty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, secondStatus);
        var error = KdsApiTestHost.Parse<ApiError>(secondBody);
        Assert.Equal("VOID_EXCEEDS_COMPLETED", error.ErrorCode);
        Assert.Contains("Voidable=0", error.Reason, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(2m, detail.VoidQty);
            Assert.Equal(2, detail.Version);
        }
    }

    [Fact]
    public async Task Void_exceeding_completed_is_rejected_without_writes()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        // 未划单（CompletedQty=0）→ 未出品份不可报损
        var eventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildVoidEvent(eventId, refs, lineNo: 1, voidQty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VOID_EXCEEDS_COMPLETED", error.ErrorCode);
        Assert.Contains("Voidable=0", error.Reason, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(0m, detail.VoidQty);
            Assert.Equal(1, detail.Version);
            Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        }

        // 已划 1 份却报损 2 份 → 越界拒收
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
            detail.CompletedQty = 1m;
            await db.SaveChangesAsync();
        }

        var (overStatus, overBody) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), refs, lineNo: 1, voidQty: 2m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, overStatus);
        var overError = KdsApiTestHost.Parse<ApiError>(overBody);
        Assert.Equal("VOID_EXCEEDS_COMPLETED", overError.ErrorCode);
        Assert.Contains("Voidable=1", overError.Reason, StringComparison.Ordinal);

        // 合法 1 份报损后，剩余可报损为 0
        var (okStatus, okBody) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), refs, lineNo: 1, voidQty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(okBody).ErrorCode);

        var (againStatus, againBody) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), refs, lineNo: 1, voidQty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, againStatus);
        Assert.Equal("VOID_EXCEEDS_COMPLETED", KdsApiTestHost.Parse<ApiError>(againBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(1m, detail.VoidQty);
            Assert.Equal(2, detail.Version);
        }
    }

    [Fact]
    public async Task Void_on_cancelled_line_is_rejected_with_detail_cancelled()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 1m, "水煮鱼", "d_waterfish"));
        var cancelledId = created.DetailIds[0];

        // 已退菜行：即使 CompletedQty > 0 也不可报损
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == cancelledId);
            detail.WorkflowStage = WorkflowStage.Cancelled;
            detail.CompletedQty = 1m;
            await db.SaveChangesAsync();
        }

        var (status, body) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), refs, lineNo: 1, voidQty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("DETAIL_CANCELLED", KdsApiTestHost.Parse<ApiError>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == cancelledId);
            Assert.Equal(0m, detail.VoidQty);
            Assert.Equal(1, detail.Version);
        }
    }

    [Fact]
    public async Task Void_schema_is_strict_and_unknown_reason_code_maps_to_99_with_warning()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // Item.Void：缺 VoidQty → 400
        var missingQty = BuildVoidEvent(Guid.NewGuid(), refs, 1, 1m);
        missingQty["Payload"]!.AsObject().Remove("VoidQty");
        await AssertValidationFailedAsync(host, missingQty, "VoidQty");

        // 多余字段 → 400
        var extra = BuildVoidEvent(Guid.NewGuid(), refs, 1, 1m);
        extra["Payload"]!.AsObject()["UnexpectedField"] = "x";
        await AssertValidationFailedAsync(host, extra, "UnexpectedField");

        // VoidQty = 0 → 400（PositiveQty exclusiveMinimum）
        var zeroQty = BuildVoidEvent(Guid.NewGuid(), refs, 1, 0m);
        await AssertValidationFailedAsync(host, zeroQty, "VoidQty");

        // 缺 OccurredAt → 400
        var missingOccurredAt = BuildVoidEvent(Guid.NewGuid(), refs, 1, 1m);
        missingOccurredAt["Payload"]!.AsObject().Remove("OccurredAt");
        await AssertValidationFailedAsync(host, missingOccurredAt, "OccurredAt");

        // 合法但订单不存在 → 404 ORDER_NOT_FOUND
        var (notFoundStatus, notFoundBody) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), refs, 1, 1m, posOrderNo: "T-NOT-EXIST").ToJsonString());
        Assert.Equal(HttpStatusCode.NotFound, notFoundStatus);
        Assert.Equal("ORDER_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(notFoundBody).ErrorCode);

        // 未知 VoidReasonCode → 归 99 其他 + EventLog.ErrorCode 告警（不拒收）
        var created = await CreateOrderAsync(host, refs, Line(1, 1m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
            detail.CompletedQty = 1m;
            await db.SaveChangesAsync();
        }

        var eventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildVoidEvent(eventId, refs, 1, 1m, reasonCode: 15).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(1m, detail.VoidQty);
            Assert.Equal((int)VoidReasonCode.Other, detail.VoidReasonCode);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("UNKNOWN_VOID_REASON", eventLog.ErrorCode);
            Assert.Equal("UnknownVoidReasonCode:15", eventLog.ErrorMessage);
        }
    }

    [Fact]
    public async Task SoldOut_active_updates_dish_log_and_marks_screen_then_ended_clears_and_replay_is_idempotent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 1m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        Guid dishId;
        await using (var db = host.CreateDbContext())
        {
            var dish = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_kungpao");
            dishId = dish.Uid;
            Assert.False(dish.IsSoldOut);
        }

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.False(before.Details.Single(item => item.DetailId == detailId).IsSoldOut);

        var eventId = Guid.NewGuid();
        var activeEvent = BuildSoldOutEvent(
            eventId,
            refs,
            new JsonArray(new JsonObject
            {
                ["Target"] = new JsonObject { ["ItemCode"] = "d_kungpao" },
                ["Status"] = "Active",
                ["SoldOutType"] = "UntilManual",
                ["StartAt"] = "2026-12-15T10:50:00+08:00",
            }),
            remark: "卖完了",
            reasonCode: 10,
            requestedFrom: "Pos",
            approvedBy: "店长");

        var (status, body) = await PostEventAsync(host, activeEvent.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.SoldOut", response.EventType);
        Assert.Equal(Guid.Empty, response.OrderId);
        Assert.Equal(1, response.DetailCount);
        Assert.Equal(dishId, Assert.Single(response.DetailIds));

        var expectedBusinessDate = ExpectedBusinessDate(DateTimeOffset.Now);
        await using (var db = host.CreateDbContext())
        {
            var dish = await db.DishItems.AsNoTracking().SingleAsync(item => item.Uid == dishId);
            Assert.True(dish.IsSoldOut);
            Assert.Equal("PosEvent:Item.SoldOut", dish.UpdatedBy);

            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(item => item.DishItemId == dishId);
            Assert.Equal(dishId, log.DishItemId);
            Assert.Equal("宫保鸡丁", log.DishNameSnapshot);
            Assert.Equal("Active", log.Status);
            Assert.Equal("UntilManual", log.SoldOutType);
            Assert.Equal(DateTimeOffset.Parse("2026-12-15T10:50:00+08:00"), log.StartAt);
            Assert.Null(log.EndAt);
            Assert.Equal(10, log.ReasonCode);
            Assert.Equal("卖完了", log.Remark);
            Assert.Equal("Pos", log.RequestedFrom);
            Assert.Equal("店长", log.ApprovedBy);
            Assert.NotNull(log.ApprovedAt);
            Assert.Equal(expectedBusinessDate, log.BusinessDate);
            Assert.Equal(0m, log.SoldQty);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(logItem => logItem.EventId == eventId);
            Assert.Equal("Item.SoldOut", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(logItem => logItem.ClientEventId == eventId);
            Assert.Equal("ItemSoldOut", operation.Action);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏与内存投影：沽清标记可见（DetailRow.IsSoldOut + 管理端品项）
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.True(after.Details.Single(item => item.DetailId == detailId).IsSoldOut);

        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.True(dishes.Items.Single(item => item.ItemCode == "d_kungpao").IsSoldOut);

        // 同 EventId 重投：原样返回首次结果，不重复写 SoldOutLog
        var (replayStatus, replayBody) = await PostEventAsync(host, activeEvent.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(body, replayBody);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.SoldOutLogs.AsNoTracking().CountAsync(item => item.DishItemId == dishId));
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        }

        // POS 推送恢复（Ended）：清掉沽清标记、SoldOutLog 收口
        var (endedStatus, endedBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                new JsonArray(new JsonObject
                {
                    ["Target"] = new JsonObject { ["ItemCode"] = "d_kungpao" },
                    ["Status"] = "Ended",
                    ["EndReason"] = "Manual",
                    ["EndAt"] = "2026-12-15T11:30:00+08:00",
                })).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, endedStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(endedBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var dish = await db.DishItems.AsNoTracking().SingleAsync(item => item.Uid == dishId);
            Assert.False(dish.IsSoldOut);

            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(item => item.DishItemId == dishId);
            Assert.Equal("Ended", log.Status);
            Assert.Equal(DateTimeOffset.Parse("2026-12-15T11:30:00+08:00"), log.EndAt);
            Assert.Equal("Manual", log.EndReason);
        }

        var released = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.False(released.Details.Single(item => item.DetailId == detailId).IsSoldOut);
        var dishesAfter = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.False(dishesAfter.Items.Single(item => item.ItemCode == "d_kungpao").IsSoldOut);
    }

    [Fact]
    public async Task SoldOut_approves_requested_log_in_place_and_rejected_closes_request_without_duplicates()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        Guid kungpaoId;
        Guid waterfishId;
        string storeId;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
            storeId = store.StoreId;
            kungpaoId = (await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_kungpao")).Uid;
            waterfishId = (await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_waterfish")).Uid;
        }

        // 预置两条 KDS 申请中的沽清记录（Requested）
        var kungpaoRequestUid = Guid.NewGuid();
        var waterfishRequestUid = Guid.NewGuid();
        var requestedAt = DateTimeOffset.Parse("2026-12-15T10:20:00+08:00");
        await using (var db = host.CreateDbContext())
        {
            db.SoldOutLogs.AddRange(
                NewRequestedLog(kungpaoRequestUid, storeId, kungpaoId, "宫保鸡丁", requestedAt),
                NewRequestedLog(waterfishRequestUid, storeId, waterfishId, "水煮鱼", requestedAt));
            await db.SaveChangesAsync();
        }

        // POS 批复 Active → 复用原 Requested 行（不新增行）
        var (approveStatus, approveBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                new JsonArray(new JsonObject
                {
                    ["Target"] = new JsonObject { ["DishItemId"] = kungpaoId.ToString("D") },
                    ["Status"] = "Active",
                    ["SoldOutType"] = "UntilTime",
                    ["EndAt"] = "2026-12-15T14:00:00+08:00",
                }),
                approvedBy: "经理").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, approveStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(approveBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var logs = await db.SoldOutLogs.AsNoTracking().Where(item => item.DishItemId == kungpaoId).ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal(kungpaoRequestUid, log.Uid);
            Assert.Equal("Active", log.Status);
            Assert.Equal("UntilTime", log.SoldOutType);
            Assert.Equal(requestedAt, log.StartAt);
            Assert.Equal(DateTimeOffset.Parse("2026-12-15T14:00:00+08:00"), log.EndAt);
            Assert.Equal("Kds", log.RequestedFrom);
            Assert.Equal("经理", log.ApprovedBy);
            Assert.NotNull(log.ApprovedAt);

            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(item => item.Uid == kungpaoId)).IsSoldOut);
        }

        // POS 否决另一条 Requested → 原行置 Rejected，品项不沽清
        var (rejectStatus, rejectBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                new JsonArray(new JsonObject
                {
                    ["Target"] = new JsonObject { ["ItemCode"] = "d_waterfish" },
                    ["Status"] = "Rejected",
                }),
                remark: "还有库存").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, rejectStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(rejectBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var logs = await db.SoldOutLogs.AsNoTracking().Where(item => item.DishItemId == waterfishId).ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal(waterfishRequestUid, log.Uid);
            Assert.Equal("Rejected", log.Status);
            Assert.NotNull(log.EndAt);
            Assert.Equal("还有库存", log.Remark);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(item => item.Uid == waterfishId)).IsSoldOut);
        }

        // 无既有记录的 Rejected → 新建一条 Rejected 留痕，品项不沽清
        var riceId = await LoadDishIdAsync(host, "d_rice");
        var (newRejectStatus, newRejectBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                new JsonArray(new JsonObject
                {
                    ["Target"] = new JsonObject { ["ItemCode"] = "d_rice" },
                    ["Status"] = "Rejected",
                })).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, newRejectStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(newRejectBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(item => item.DishItemId == riceId);
            Assert.Equal("Rejected", log.Status);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(item => item.Uid == riceId)).IsSoldOut);
        }
    }

    [Fact]
    public async Task SoldOut_schema_is_strict_and_business_rejects_bad_status_or_target_but_supports_type_level()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // Items 空数组 → 400（minItems 1）
        var emptyItems = BuildSoldOutEvent(Guid.NewGuid(), refs, new JsonArray());
        await AssertValidationFailedAsync(host, emptyItems, "Items");

        // 项缺 Status → 400
        var missingStatus = BuildSoldOutEvent(
            Guid.NewGuid(),
            refs,
            new JsonArray(new JsonObject
            {
                ["Target"] = new JsonObject { ["ItemCode"] = "d_kungpao" },
            }));
        await AssertValidationFailedAsync(host, missingStatus, "Status");

        // Payload 多余字段 → 400（严格 schema）
        var extraPayload = BuildSoldOutEvent(
            Guid.NewGuid(),
            refs,
            new JsonArray(new JsonObject
            {
                ["Target"] = new JsonObject { ["ItemCode"] = "d_kungpao" },
                ["Status"] = "Active",
            }));
        extraPayload["Payload"]!.AsObject()["UnexpectedField"] = 1;
        await AssertValidationFailedAsync(host, extraPayload, "UnexpectedField");

        // 项内多余字段 → 400（严格 schema）
        var extraItem = BuildSoldOutEvent(
            Guid.NewGuid(),
            refs,
            new JsonArray(new JsonObject
            {
                ["Target"] = new JsonObject { ["ItemCode"] = "d_kungpao" },
                ["Status"] = "Active",
                ["UnexpectedItemField"] = "x",
            }));
        await AssertValidationFailedAsync(host, extraItem, "UnexpectedItemField");

        // Schema 合法但业务不接受的 Status=Requested（入站只允许 Active/Rejected/Ended）
        var (requestedStatus, requestedBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                new JsonArray(new JsonObject
                {
                    ["Target"] = new JsonObject { ["ItemCode"] = "d_kungpao" },
                    ["Status"] = "Requested",
                })).ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, requestedStatus);
        var requestedError = KdsApiTestHost.Parse<ApiError>(requestedBody);
        Assert.Equal("VALIDATION_FAILED", requestedError.ErrorCode);
        Assert.Contains("UnsupportedStatus:Requested", requestedError.Reason, StringComparison.Ordinal);

        // 未知品项 → 400 TargetNotFound，且不落库
        var (unknownStatus, unknownBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                new JsonArray(new JsonObject
                {
                    ["Target"] = new JsonObject { ["ItemCode"] = "no_such_item" },
                    ["Status"] = "Active",
                })).ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("VALIDATION_FAILED", unknownError.ErrorCode);
        Assert.Contains("TargetNotFound:ItemCode=no_such_item", unknownError.Reason, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.SoldOutLogs.AsNoTracking().CountAsync());
            var dish = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_kungpao");
            Assert.False(dish.IsSoldOut);
        }

        // 品类级沽清（DishTypeId）+ 缺省 SoldOutType（默认 UntilManual）→ 该品类全部品项沽清
        Guid typeId;
        Guid kungpaoUid;
        await using (var db = host.CreateDbContext())
        {
            var kungpao = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_kungpao");
            typeId = kungpao.DishTypeId!.Value;
            kungpaoUid = kungpao.Uid;
        }

        var (typeStatus, typeBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                new JsonArray(new JsonObject
                {
                    ["Target"] = new JsonObject { ["DishTypeId"] = typeId.ToString("D") },
                    ["Status"] = "Active",
                })).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, typeStatus);
        var typeResponse = KdsApiTestHost.Parse<PosEventResponse>(typeBody);
        Assert.Equal("Item.SoldOut", typeResponse.EventType);
        Assert.True(typeResponse.DetailCount >= 1);

        await using (var db = host.CreateDbContext())
        {
            var logs = await db.SoldOutLogs.AsNoTracking().Where(item => item.Status == "Active").ToListAsync();
            Assert.Equal(4, logs.Count);
            Assert.All(logs, log => Assert.Equal("UntilManual", log.SoldOutType));
            Assert.Equal(4, await db.DishItems.AsNoTracking().CountAsync(item => item.DishTypeId == typeId && item.IsSoldOut));
        }

        Assert.Contains(kungpaoUid, typeResponse.DetailIds);
    }

    private static SoldOutLog NewRequestedLog(
        Guid uid,
        string storeId,
        Guid dishItemId,
        string dishName,
        DateTimeOffset requestedAt) => new()
    {
        Uid = uid,
        StoreId = storeId,
        DishItemId = dishItemId,
        DishTypeId = null,
        DishNameSnapshot = dishName,
        SoldOutType = "UntilManual",
        SoldQty = 0m,
        ReasonCode = 10,
        StartAt = requestedAt,
        Status = "Requested",
        RequestedBy = "SCR-PREP-01",
        RequestedFrom = "Kds",
        BusinessDate = ExpectedBusinessDate(DateTimeOffset.Now),
        CreatedAt = requestedAt,
        UpdatedAt = requestedAt,
        IsDeleted = false,
    };

    private static DateOnly ExpectedBusinessDate(DateTimeOffset at)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < 6 ? date.AddDays(-1) : date;
    }

    private static async Task AssertValidationFailedAsync(KdsApiTestHost host, JsonObject evt, string expectedReasonToken)
    {
        var (status, body) = await PostEventAsync(host, evt.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Contains(expectedReasonToken, error.Reason, StringComparison.Ordinal);
    }

    private static async Task<Guid> LoadDishIdAsync(KdsApiTestHost host, string itemCode)
    {
        await using var db = host.CreateDbContext();
        return (await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == itemCode)).Uid;
    }

    private static JsonObject BuildVoidEvent(
        Guid eventId,
        SeedRefs refs,
        int lineNo,
        decimal voidQty,
        int? reasonCode = null,
        string? remark = null,
        string posOrderNo = PosOrderNo,
        string occurredAt = "2026-12-15T10:45:00+08:00")
    {
        var payload = new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["VoidQty"] = voidQty,
            ["OccurredAt"] = occurredAt,
        };

        if (reasonCode is not null)
        {
            payload["VoidReasonCode"] = reasonCode.Value;
        }

        if (remark is not null)
        {
            payload["VoidRemark"] = remark;
        }

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.Void",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = "2026-12-15T10:46:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };
    }

    private static JsonObject BuildSoldOutEvent(
        Guid eventId,
        SeedRefs refs,
        JsonArray items,
        string? remark = null,
        int? reasonCode = null,
        string? requestedFrom = null,
        string? approvedBy = null)
    {
        var payload = new JsonObject { ["Items"] = items };
        if (remark is not null)
        {
            payload["Remark"] = remark;
        }

        if (reasonCode is not null)
        {
            payload["ReasonCode"] = reasonCode.Value;
        }

        if (requestedFrom is not null)
        {
            payload["RequestedFrom"] = requestedFrom;
        }

        if (approvedBy is not null)
        {
            payload["ApprovedBy"] = approvedBy;
        }

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.SoldOut",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = "2026-12-15T10:51:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };
    }

    private static async Task<PosEventResponse> CreateOrderAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        JsonObject line,
        string posOrderNo = PosOrderNo)
    {
        var create = new JsonObject
        {
            ["EventId"] = Guid.NewGuid().ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = Timestamp,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = Timestamp,
                ["IsSharedTable"] = false,
                ["Tables"] = new JsonArray(
                    new JsonObject
                    {
                        ["TableId"] = refs.TableId.ToString("D"),
                        ["TableCode"] = refs.TableCode,
                        ["SortOrder"] = 2,
                        ["AreaName"] = "一楼大厅",
                    }),
                ["Lines"] = new JsonArray(line),
            },
        };

        var (status, body) = await PostEventAsync(host, create.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        return response;
    }

    private static JsonObject Line(int lineNo, decimal qty, string dishName, string? itemCode)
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

        return line;
    }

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
