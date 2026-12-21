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
/// 入站「减/改」类事件契约测试（<c>POST /api/Pos/Events</c> · <c>Order.Cancel</c> / <c>Item.Remove</c> / <c>Item.Rename</c>）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：每条用例先发真实 <c>Order.Create</c> 建单，
/// 再发目标事件，断言响应体、库表与 <c>ActiveItems</c> / <c>Poll</c> 投影（不只 mock 自证）。
/// </remarks>
public sealed class PosOrderCancelRemoveRenameTests
{
    private const string PosOrderNo = "T20261215002";

    [Fact]
    public async Task Partial_remove_increases_cancelled_qty_and_reduces_remaining_on_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 3m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var eventId = Guid.NewGuid();
        var remove = BuildRemoveEvent(eventId, refs, lineNo: 1, qty: 2m, reason: "客人不要了");

        var (status, body) = await PostEventAsync(host, remove.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.Remove", response.EventType);
        Assert.Equal(PosOrderNo, response.PosOrderNo);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(1, response.DetailCount);
        Assert.Equal(detailId, Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(3m, detail.Qty);
            Assert.Equal(2m, detail.CancelledQty);
            Assert.Equal(0m, detail.CompletedQty);
            Assert.False(detail.IsCancel);
            Assert.Equal(WorkflowStage.Prep, detail.WorkflowStage);
            Assert.Equal(StageStatus.Waiting, detail.StageStatus);
            Assert.Equal("客人不要了", detail.CancelReason);
            Assert.Equal("PosEvent:Item.Remove", detail.CancelBy);
            Assert.NotNull(detail.CancelAt);
            Assert.Equal(2, detail.Version);
            Assert.Equal("PosEvent:Item.Remove", detail.UpdatedBy);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Item.Remove", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("ItemRemove", operation.Action);
            Assert.Equal(detailId, operation.DetailId);
            Assert.Equal(2m, operation.Qty);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏：行仍在 Prep，剩余份数减少
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = after.Details.SingleOrDefault(item => item.DetailId == detailId);
        Assert.NotNull(row);
        Assert.Equal("Prep", row!.Stage);
        Assert.Equal(3m, row.Qty);
        Assert.Equal(2m, row.CancelledQty);
        Assert.Equal(1m, row.RemainingQty);

        // Poll 增量：同一行 upsert（CancelledQty 已变）
        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(
            poll.UpsertDetails,
            item => item.DetailId == detailId && item.CancelledQty == 2m && item.RemainingQty == 1m);
        Assert.DoesNotContain(poll.DeletedDetails, id => id == detailId);
    }

    [Fact]
    public async Task Full_remove_cancels_the_line_and_it_disappears_from_the_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var remove = BuildRemoveEvent(Guid.NewGuid(), refs, lineNo: 1, qty: 2m, reason: "整行不要了");

        var (status, body) = await PostEventAsync(host, remove.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(detailId, Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(2m, detail.CancelledQty);
            Assert.True(detail.IsCancel);
            Assert.Equal(WorkflowStage.Cancelled, detail.WorkflowStage);
            Assert.Equal(StageStatus.Completed, detail.StageStatus);
            Assert.Equal(2, detail.Version);
        }

        // 作业屏：整行退 → 行消失
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.DoesNotContain(after.Details, item => item.DetailId == detailId);

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(poll.DeletedDetails, id => id == detailId);
        Assert.DoesNotContain(poll.UpsertDetails, item => item.DetailId == detailId);
    }

    [Fact]
    public async Task Remove_beyond_remaining_is_rejected_with_cancel_exceeds_remaining()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        // 模拟该行已有一份出品（CompletedQty=1）：只能退剩下 1 份，退 2 份 → 越界拒收
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
            detail.CompletedQty = 1m;
            await db.SaveChangesAsync();
        }

        var eventId = Guid.NewGuid();
        var remove = BuildRemoveEvent(eventId, refs, lineNo: 1, qty: 2m);
        var (status, body) = await PostEventAsync(host, remove.ToJsonString());

        Assert.Equal(HttpStatusCode.Conflict, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("CANCEL_EXCEEDS_REMAINING", error.ErrorCode);
        Assert.Contains("Remaining=1", error.Reason, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(0m, detail.CancelledQty);
            Assert.Equal(1m, detail.Version);
            Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        }

        // 有出品时退掉剩余 1 份：CancelledQty 累加，行落 Done（退完且已有出品 → Done）
        var okRemove = BuildRemoveEvent(Guid.NewGuid(), refs, lineNo: 1, qty: 1m);
        var (okStatus, okBody) = await PostEventAsync(host, okRemove.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(okBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(1m, detail.CancelledQty);
            Assert.Equal(1m, detail.CompletedQty);
            Assert.Equal(WorkflowStage.Done, detail.WorkflowStage);
        }
    }

    [Fact]
    public async Task Removing_an_already_cancelled_line_is_rejected()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        var (firstStatus, _) = await PostEventAsync(host, BuildRemoveEvent(Guid.NewGuid(), refs, 1, 2m).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        // 新 EventId 再退 → 剩余为 0 → 409 CANCEL_EXCEEDS_REMAINING（不重复扣减）
        var (secondStatus, secondBody) = await PostEventAsync(
            host,
            BuildRemoveEvent(Guid.NewGuid(), refs, 1, 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, secondStatus);
        var error = KdsApiTestHost.Parse<ApiError>(secondBody);
        Assert.Equal("CANCEL_EXCEEDS_REMAINING", error.ErrorCode);

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
        Assert.Equal(2m, detail.CancelledQty);
        Assert.Equal(2, detail.Version);
    }

    [Fact]
    public async Task Rename_updates_dish_name_in_db_and_on_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "临时菜A", "d_kungpao"));
        var detailId = created.DetailIds[0];

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var eventId = Guid.NewGuid();
        var rename = BuildRenameEvent(eventId, refs, lineNo: 1, dishName: "临时菜B-改名后");

        var (status, body) = await PostEventAsync(host, rename.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.Rename", response.EventType);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(detailId, Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal("临时菜B-改名后", detail.DishName);
            Assert.Equal(2, detail.Version);
            Assert.Equal("PosEvent:Item.Rename", detail.UpdatedBy);
            Assert.Equal(WorkflowStage.Prep, detail.WorkflowStage);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Item.Rename", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("ItemRename", operation.Action);
            Assert.Equal(detailId, operation.DetailId);
        }

        // 作业屏显示新名
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = after.Details.SingleOrDefault(item => item.DetailId == detailId);
        Assert.NotNull(row);
        Assert.Equal("临时菜B-改名后", row!.DishName);

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(poll.UpsertDetails, item => item.DetailId == detailId && item.DishName == "临时菜B-改名后");
    }

    [Fact]
    public async Task Rename_on_a_terminal_line_is_rejected()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 1m, "临时菜A", "d_kungpao"));
        var detailId = created.DetailIds[0];

        var (removeStatus, _) = await PostEventAsync(host, BuildRemoveEvent(Guid.NewGuid(), refs, 1, 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, removeStatus);

        var eventId = Guid.NewGuid();
        var rename = BuildRenameEvent(eventId, refs, lineNo: 1, dishName: "不该生效");
        var (status, body) = await PostEventAsync(host, rename.ToJsonString());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Contains("DetailNotActive", error.Reason, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
        Assert.Equal("临时菜A", detail.DishName);
        Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
    }

    [Fact]
    public async Task Order_cancel_cancels_all_lines_and_clears_active_items()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 3m, "拍黄瓜", "d_cucumber", spec: "大份"));
        var detailIds = created.DetailIds;

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.All(detailIds, id => Assert.Contains(before.Details, item => item.DetailId == id));

        var eventId = Guid.NewGuid();
        var cancel = BuildCancelEvent(eventId, refs, reason: "客人走了");
        var (status, body) = await PostEventAsync(host, cancel.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Cancel", response.EventType);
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
                Assert.Equal(WorkflowStage.Cancelled, detail.WorkflowStage);
                Assert.Equal(StageStatus.Completed, detail.StageStatus);
                Assert.Equal(detail.Qty, detail.CancelledQty);
                Assert.True(detail.IsCancel);
                Assert.Equal("客人走了", detail.CancelReason);
                Assert.Equal("PosEvent:Order.Cancel", detail.CancelBy);
                Assert.NotNull(detail.CancelAt);
                Assert.Equal(2, detail.Version);
            });

            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == created.OrderId);
            Assert.Equal(OrderStatus.AllCancelled, header.OrderStatus);
            Assert.Equal(2, header.Version);

            var relation = await db.OrderTableRels.AsNoTracking().SingleAsync(item => item.OrderId == created.OrderId);
            Assert.Equal("Closed", relation.Status);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Cancel", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderCancel", operation.Action);
            Assert.Equal(2m, operation.Qty);
        }

        // 作业屏：整单取消 → 所有行消失
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.All(detailIds, id => Assert.DoesNotContain(after.Details, item => item.DetailId == id));

        // Poll 增量：两条明细都落 DeletedDetails
        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.All(detailIds, id => Assert.Contains(poll.DeletedDetails, deleted => deleted == id));
        Assert.DoesNotContain(poll.UpsertDetails, item => detailIds.Contains(item.DetailId));
    }

    [Fact]
    public async Task Duplicate_event_id_applies_once_and_returns_the_first_result()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 3m, "宫保鸡丁", "d_kungpao"));
        var detailId = created.DetailIds[0];

        // 退菜幂等：同 EventId 重投 → 同响应体、只扣一次
        var removeEventId = Guid.NewGuid();
        var removeJson = BuildRemoveEvent(removeEventId, refs, 1, 1m, reason: "退一份").ToJsonString();
        var (firstStatus, firstBody) = await PostEventAsync(host, removeJson);
        var (secondStatus, secondBody) = await PostEventAsync(host, removeJson);
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.Equal(firstBody, secondBody);

        // 改名幂等
        var renameEventId = Guid.NewGuid();
        var renameJson = BuildRenameEvent(renameEventId, refs, 1, "新名字").ToJsonString();
        var (renameFirstStatus, renameFirstBody) = await PostEventAsync(host, renameJson);
        var (renameSecondStatus, renameSecondBody) = await PostEventAsync(host, renameJson);
        Assert.Equal(HttpStatusCode.OK, renameFirstStatus);
        Assert.Equal(HttpStatusCode.OK, renameSecondStatus);
        Assert.Equal(renameFirstBody, renameSecondBody);

        // 整单取消幂等
        var cancelEventId = Guid.NewGuid();
        var cancelJson = BuildCancelEvent(cancelEventId, refs).ToJsonString();
        var (cancelFirstStatus, cancelFirstBody) = await PostEventAsync(host, cancelJson);
        var (cancelSecondStatus, cancelSecondBody) = await PostEventAsync(host, cancelJson);
        Assert.Equal(HttpStatusCode.OK, cancelFirstStatus);
        Assert.Equal(HttpStatusCode.OK, cancelSecondStatus);
        Assert.Equal(cancelFirstBody, cancelSecondBody);

        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
        Assert.Equal(3m, detail.CancelledQty);
        Assert.True(detail.IsCancel);
        Assert.Equal(WorkflowStage.Cancelled, detail.WorkflowStage);
        Assert.Equal("新名字", detail.DishName);
        // 原始 1 + 退菜 1 + 改名 1 + 取消 1 = 4（重投不加版本）
        Assert.Equal(4, detail.Version);

        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == created.OrderId);
        Assert.Equal(OrderStatus.AllCancelled, header.OrderStatus);
        Assert.Equal(2, header.Version);

        Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == removeEventId));
        Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == renameEventId));
        Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == cancelEventId));
        Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == removeEventId));
        Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == renameEventId));
        Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == cancelEventId));
    }

    [Fact]
    public async Task Three_event_schemas_are_strict_and_unknown_order_is_not_found()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // Item.Remove：缺 Qty → 400；Paylod 多余字段 → 400
        var missingQty = BuildRemoveEvent(Guid.NewGuid(), refs, 1, 1m);
        missingQty["Payload"]!.AsObject().Remove("Qty");
        await AssertValidationFailedAsync(host, missingQty, "Qty");

        var extraRemove = BuildRemoveEvent(Guid.NewGuid(), refs, 1, 1m);
        extraRemove["Payload"]!.AsObject()["UnexpectedField"] = "x";
        await AssertValidationFailedAsync(host, extraRemove, "UnexpectedField");

        // Item.Rename：DishName 空串 → 400（minLength 1）；多余字段 → 400
        var emptyName = BuildRenameEvent(Guid.NewGuid(), refs, 1, "x");
        emptyName["Payload"]!.AsObject()["DishName"] = string.Empty;
        await AssertValidationFailedAsync(host, emptyName, "DishName");

        var extraRename = BuildRenameEvent(Guid.NewGuid(), refs, 1, "新名");
        extraRename["Payload"]!.AsObject()["UnexpectedField"] = 1;
        await AssertValidationFailedAsync(host, extraRename, "UnexpectedField");

        // Order.Cancel：缺 PosOrderNo → 400；多余字段 → 400
        var missingOrderNo = BuildCancelEvent(Guid.NewGuid(), refs);
        missingOrderNo["Payload"]!.AsObject().Remove("PosOrderNo");
        await AssertValidationFailedAsync(host, missingOrderNo, "PosOrderNo");

        var extraCancel = BuildCancelEvent(Guid.NewGuid(), refs);
        extraCancel["Payload"]!.AsObject()["UnexpectedField"] = true;
        await AssertValidationFailedAsync(host, extraCancel, "UnexpectedField");

        // 合法但订单不存在 → 404 ORDER_NOT_FOUND（三种事件同口径）
        var (removeStatus, removeBody) = await PostEventAsync(
            host,
            BuildRemoveEvent(Guid.NewGuid(), refs, 1, 1m, posOrderNo: "T-NOT-EXIST").ToJsonString());
        Assert.Equal(HttpStatusCode.NotFound, removeStatus);
        Assert.Equal("ORDER_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(removeBody).ErrorCode);

        var (renameStatus, renameBody) = await PostEventAsync(
            host,
            BuildRenameEvent(Guid.NewGuid(), refs, 1, "新名", posOrderNo: "T-NOT-EXIST").ToJsonString());
        Assert.Equal(HttpStatusCode.NotFound, renameStatus);
        Assert.Equal("ORDER_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(renameBody).ErrorCode);

        var (cancelStatus, cancelBody) = await PostEventAsync(
            host,
            BuildCancelEvent(Guid.NewGuid(), refs, posOrderNo: "T-NOT-EXIST").ToJsonString());
        Assert.Equal(HttpStatusCode.NotFound, cancelStatus);
        Assert.Equal("ORDER_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(cancelBody).ErrorCode);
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
            ["Timestamp"] = "2026-12-15T10:30:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = PosOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = DateTimeOffset.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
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

    private static JsonObject BuildRemoveEvent(
        Guid eventId,
        SeedRefs refs,
        int lineNo,
        decimal qty,
        string? reason = null,
        string posOrderNo = PosOrderNo)
    {
        var payload = new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["Qty"] = qty,
        };

        if (reason is not null)
        {
            payload["Reason"] = reason;
        }

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.Remove",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = "2026-12-15T10:40:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };
    }

    private static JsonObject BuildRenameEvent(
        Guid eventId,
        SeedRefs refs,
        int lineNo,
        string dishName,
        string posOrderNo = PosOrderNo) => new()
    {
        ["EventId"] = eventId.ToString("D"),
        ["EventType"] = "Item.Rename",
        ["PosSource"] = "SelfPos01",
        ["StoreId"] = refs.StoreId,
        ["Timestamp"] = "2026-12-15T10:41:00+08:00",
        ["ProtocolVersion"] = "1.0",
        ["Payload"] = new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["DishName"] = dishName,
        },
    };

    private static JsonObject BuildCancelEvent(
        Guid eventId,
        SeedRefs refs,
        string? reason = null,
        string posOrderNo = PosOrderNo)
    {
        var payload = new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
        };

        if (reason is not null)
        {
            payload["Reason"] = reason;
        }

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Order.Cancel",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = "2026-12-15T10:42:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };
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
