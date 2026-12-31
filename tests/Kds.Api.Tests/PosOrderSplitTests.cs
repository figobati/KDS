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
/// 入站 <c>Order.Split</c>（拆单 / 并台 / 换桌）契约测试（<c>POST /api/Pos/Events</c>，PRD 08 §10.3）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：每条用例先发真实 <c>Order.Create</c> 建单，再发 <c>Order.Split</c>，
/// 断言响应体、<c>OrderHeader</c> / <c>OrderTableRel</c> / <c>OrderDetail</c> / <c>EventLog</c> / <c>OperationLog</c>
/// 与 <c>ActiveItems</c> / <c>Poll</c> 投影（不只 mock 自证）。
/// </remarks>
public sealed class PosOrderSplitTests
{
    private const string PosOrderNo = "T20261215021";
    private const string MovedTableCode = "ka005";
    private const string SecondMovedTableCode = "ka006";

    [Fact]
    public async Task Table_move_closes_the_old_relation_opens_the_new_one_and_shows_on_the_new_table()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"), Line(2, 1m, "水煮鱼", "d_waterfish"));

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var beforeRows = before.Details.Where(row => created.DetailIds.Contains(row.DetailId)).ToList();
        Assert.Equal(2, beforeRows.Count);
        Assert.All(beforeRows, row =>
        {
            Assert.Equal(refs.TableId, row.TableId);
            Assert.Equal(refs.TableCode, row.TableNo);
        });

        var eventId = Guid.NewGuid();
        var evt = BuildSplitEvent(
            eventId,
            refs,
            Tables(Table(refs.MoveTableId, MovedTableCode)),
            moves: null);

        var (status, body) = await PostEventAsync(host, evt.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(eventId, response.EventId);
        Assert.Equal("Order.Split", response.EventType);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(PosOrderNo, response.PosOrderNo);
        Assert.Equal(2, response.DetailCount);
        Assert.Equal(created.DetailIds.OrderBy(id => id), response.DetailIds.OrderBy(id => id));

        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == created.OrderId);
            Assert.Equal(2, header.Version);
            Assert.Equal(refs.MoveTableId.ToString("D"), header.TableUids);
            Assert.Equal("PosEvent:Order.Split", header.UpdatedBy);
            Assert.Equal(OrderStatus.Normal, header.OrderStatus);

            var relations = await db.OrderTableRels
                .AsNoTracking()
                .Where(relation => relation.OrderId == created.OrderId)
                .ToListAsync();
            Assert.Equal(2, relations.Count);
            var oldRelation = Assert.Single(relations, relation => relation.TableId == refs.TableId);
            Assert.Equal("Closed", oldRelation.Status);
            var newRelation = Assert.Single(relations, relation => relation.TableId == refs.MoveTableId);
            Assert.Equal("Active", newRelation.Status);
            Assert.Equal(MovedTableCode, newRelation.TableCodeSnapshot);
            Assert.Equal(4, newRelation.SortOrderSnapshot);
            Assert.Equal("一楼大厅", newRelation.AreaNameSnapshot);
            Assert.Equal("PosEvent:Order.Split", newRelation.UpdatedBy);

            var details = await db.OrderDetails
                .AsNoTracking()
                .Where(detail => detail.OrderId == created.OrderId)
                .OrderBy(detail => detail.LineNo)
                .ToListAsync();
            Assert.Equal(2, details.Count);
            Assert.All(details, detail =>
            {
                Assert.Equal(refs.MoveTableId, detail.TableId);
                Assert.Equal(MovedTableCode, detail.TableNo);
                Assert.Equal(4, detail.TableSortOrder);
                Assert.Equal(2, detail.Version);
                Assert.Equal("PosEvent:Order.Split", detail.UpdatedBy);
            });

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Split", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderSplit", operation.Action);
            Assert.Equal(created.OrderId, operation.OrderId);
            Assert.Equal(2, operation.Qty);
            Assert.Equal(2, operation.VersionAt);
            Assert.Equal("Success", operation.Result);
            Assert.Equal(PosOrderNo, operation.Remark);
        }

        // 作业屏：两行都挂到新桌台（新桌台号可见，旧桌台不再出现）
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var afterRows = after.Details.Where(row => created.DetailIds.Contains(row.DetailId)).ToList();
        Assert.Equal(2, afterRows.Count);
        Assert.All(afterRows, row =>
        {
            Assert.Equal(refs.MoveTableId, row.TableId);
            Assert.Equal(MovedTableCode, row.TableNo);
            Assert.Equal(row.Qty, row.RemainingQty);
        });

        // Poll 增量：同一批 DetailId 以新 TableId / TableNo upsert，不掉行
        var poll = await host.GetAsync<PollResponse>($"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.All(created.DetailIds, id => Assert.Contains(
            poll.UpsertDetails,
            row => row.DetailId == id && row.TableId == refs.MoveTableId && row.TableNo == MovedTableCode));
        Assert.DoesNotContain(poll.DeletedDetails, id => created.DetailIds.Contains(id));

        // 幂等：同 EventId 重投 → 响应逐字相等，不再改版本 / 不再开关关联
        var replayEvent = BuildSplitEvent(eventId, refs, Tables(Table(refs.MoveTableId, MovedTableCode)), moves: null);
        var (replayStatus, replayBody) = await PostEventAsync(host, replayEvent.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(body, replayBody);

        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == created.OrderId);
            Assert.Equal(2, header.Version);
            var relations = await db.OrderTableRels.AsNoTracking().Where(relation => relation.OrderId == created.OrderId).ToListAsync();
            Assert.Equal(2, relations.Count);
            Assert.Equal("Closed", Assert.Single(relations, relation => relation.TableId == refs.TableId).Status);
            Assert.Equal("Active", Assert.Single(relations, relation => relation.TableId == refs.MoveTableId).Status);
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        }
    }

    [Fact]
    public async Task Merging_a_second_table_opens_its_relation_and_keeps_details_where_they_are()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"));

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");

        var eventId = Guid.NewGuid();
        var evt = BuildSplitEvent(
            eventId,
            refs,
            Tables(Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅"), Table(refs.MoveTableId, MovedTableCode)),
            moves: null);

        var (status, body) = await PostEventAsync(host, evt.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(0, response.DetailCount);
        Assert.Empty(response.DetailIds);

        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == created.OrderId);
            Assert.Equal(2, header.Version);
            Assert.Equal(
                string.Join(',', refs.TableId.ToString("D"), refs.MoveTableId.ToString("D")),
                header.TableUids);

            var relations = await db.OrderTableRels
                .AsNoTracking()
                .Where(relation => relation.OrderId == created.OrderId)
                .ToListAsync();
            Assert.Equal(2, relations.Count);
            Assert.Equal("Active", Assert.Single(relations, relation => relation.TableId == refs.TableId).Status);
            var openedRelation = Assert.Single(relations, relation => relation.TableId == refs.MoveTableId);
            Assert.Equal("Active", openedRelation.Status);
            Assert.Equal(MovedTableCode, openedRelation.TableCodeSnapshot);
            Assert.Equal(4, openedRelation.SortOrderSnapshot);

            // 明细原地不动（并台只加桌台关联，不改挂行）
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == created.DetailIds[0]);
            Assert.Equal(refs.TableId, detail.TableId);
            Assert.Equal(refs.TableCode, detail.TableNo);
            Assert.Equal(1, detail.Version);
            Assert.Equal("PosEvent:Order.Create", detail.UpdatedBy);
        }

        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = Assert.Single(after.Details, item => item.DetailId == created.DetailIds[0]);
        Assert.Equal(refs.TableId, row.TableId);
        Assert.Equal(refs.TableCode, row.TableNo);
        Assert.Equal(before.Revision, after.Revision);
    }

    [Fact]
    public async Task Split_moves_listed_lines_to_a_derived_order_and_leaves_the_rest_on_the_source()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 1m, "水煮鱼", "d_waterfish"));
        var keptDetailId = created.DetailIds[0];
        var movedDetailId = created.DetailIds[1];

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");

        var eventId = Guid.NewGuid();
        var evt = BuildSplitEvent(
            eventId,
            refs,
            Tables(Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅")),
            Moves((2, refs.MoveTableId)));

        var (status, body) = await PostEventAsync(host, evt.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Split", response.EventType);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(PosOrderNo, response.PosOrderNo);
        Assert.Equal(1, response.DetailCount);
        Assert.Equal(movedDetailId, Assert.Single(response.DetailIds));

        Guid splitOrderId;
        await using (var db = host.CreateDbContext())
        {
            var headers = await db.OrderHeaders
                .AsNoTracking()
                .Where(order => order.StoreId == refs.StoreId
                    && (order.PosOrderNo == PosOrderNo || order.PosOrderNo == PosOrderNo + "-S1"))
                .ToListAsync();
            Assert.Equal(2, headers.Count);

            var source = Assert.Single(headers, order => order.PosOrderNo == PosOrderNo);
            var split = Assert.Single(headers, order => order.PosOrderNo == PosOrderNo + "-S1");
            splitOrderId = split.OrderId;

            Assert.Equal(created.OrderId, source.OrderId);
            Assert.NotEqual(created.OrderId, split.OrderId);
            Assert.Equal(2, source.Version);
            Assert.Equal(refs.TableId.ToString("D"), source.TableUids);

            Assert.Equal(refs.StoreId, split.StoreId);
            Assert.Equal(OrderStatus.Normal, split.OrderStatus);
            Assert.Equal(OrderType.DineIn, split.OrderType);
            Assert.Equal(source.OrderCreateTime, split.OrderCreateTime);
            Assert.Equal(source.BusinessDate, split.BusinessDate);
            Assert.Equal("SelfPos01", split.PosSource);
            Assert.Equal(OrderStatus.Normal, split.OrderStatus);
            Assert.Equal("PosEvent:Order.Split", split.CreatedBy);
            Assert.Equal("PosEvent:Order.Split", split.UpdatedBy);
            Assert.Equal(1, split.Version);
            Assert.Equal(refs.MoveTableId.ToString("D"), split.TableUids);

            var sourceRelations = await db.OrderTableRels
                .AsNoTracking()
                .Where(relation => relation.OrderId == created.OrderId)
                .ToListAsync();
            var sourceRelation = Assert.Single(sourceRelations);
            Assert.Equal(refs.TableId, sourceRelation.TableId);
            Assert.Equal("Active", sourceRelation.Status);

            var splitRelations = await db.OrderTableRels
                .AsNoTracking()
                .Where(relation => relation.OrderId == splitOrderId)
                .ToListAsync();
            var splitRelation = Assert.Single(splitRelations);
            Assert.Equal(refs.MoveTableId, splitRelation.TableId);
            Assert.Equal("Active", splitRelation.Status);
            Assert.Equal(MovedTableCode, splitRelation.TableCodeSnapshot);
            Assert.Equal(4, splitRelation.SortOrderSnapshot);
            Assert.Equal("一楼大厅", splitRelation.AreaNameSnapshot);

            // 明细拆分：源单留 LineNo 1 且原地不动；LineNo 2 整行迁到新单 + 目标桌台
            var keptDetail = await db.OrderDetails.AsNoTracking().SingleAsync(detail => detail.DetailId == keptDetailId);
            Assert.Equal(created.OrderId, keptDetail.OrderId);
            Assert.Equal(refs.TableId, keptDetail.TableId);
            Assert.Equal(refs.TableCode, keptDetail.TableNo);
            Assert.Equal(2m, keptDetail.Qty);
            Assert.Equal(1, keptDetail.Version);

            var movedDetail = await db.OrderDetails.AsNoTracking().SingleAsync(detail => detail.DetailId == movedDetailId);
            Assert.Equal(splitOrderId, movedDetail.OrderId);
            Assert.Equal(refs.MoveTableId, movedDetail.TableId);
            Assert.Equal(MovedTableCode, movedDetail.TableNo);
            Assert.Equal(4, movedDetail.TableSortOrder);
            Assert.Equal(2, movedDetail.LineNo);
            Assert.Equal(1m, movedDetail.Qty);
            Assert.Equal(0m, movedDetail.CancelledQty);
            Assert.Equal(WorkflowStage.Prep, movedDetail.WorkflowStage);
            Assert.Equal(2, movedDetail.Version);
            Assert.Equal("PosEvent:Order.Split", movedDetail.UpdatedBy);

            Assert.Equal(2, await db.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == created.OrderId || detail.OrderId == splitOrderId));

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Split", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderSplit", operation.Action);
            Assert.Equal(created.OrderId, operation.OrderId);
            Assert.Equal(1, operation.Qty);
            Assert.Equal(2, operation.VersionAt);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏：源单行挂原桌台，拆出的一行挂新单 + 新桌台（两个订单各自正确）
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var keptRow = Assert.Single(after.Details, row => row.DetailId == keptDetailId);
        Assert.Equal(created.OrderId, keptRow.OrderId);
        Assert.Equal(refs.TableId, keptRow.TableId);
        Assert.Equal(refs.TableCode, keptRow.TableNo);
        Assert.Equal(2m, keptRow.RemainingQty);

        var movedRow = Assert.Single(after.Details, row => row.DetailId == movedDetailId);
        Assert.Equal(splitOrderId, movedRow.OrderId);
        Assert.Equal(refs.MoveTableId, movedRow.TableId);
        Assert.Equal(MovedTableCode, movedRow.TableNo);
        Assert.Equal(1m, movedRow.RemainingQty);

        var poll = await host.GetAsync<PollResponse>($"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(
            poll.UpsertDetails,
            row => row.DetailId == movedDetailId && row.OrderId == splitOrderId && row.TableId == refs.MoveTableId && row.TableNo == MovedTableCode);
        Assert.DoesNotContain(poll.UpsertDetails, row => row.DetailId == keptDetailId);
        Assert.Empty(poll.DeletedDetails);
    }

    [Fact]
    public async Task Split_move_with_blank_to_table_id_maps_to_empty_guid()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 1m, "水煮鱼", "d_waterfish"));
        var keptDetailId = created.DetailIds[0];
        var movedDetailId = created.DetailIds[1];

        // POS 确认清单 A4：Moves.ToTableId 空串 "" 等价空 GUID（schema 已放宽为 GuidOrEmptyOrBlank）。
        var moves = new JsonArray(new JsonObject
        {
            ["LineNo"] = 2,
            ["ToTableId"] = "",
        });
        var eventId = Guid.NewGuid();
        var evt = BuildSplitEvent(
            eventId,
            refs,
            Tables(Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅")),
            moves);

        var (status, body) = await PostEventAsync(host, evt.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Split", response.EventType);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(1, response.DetailCount);
        Assert.Equal(movedDetailId, Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var headers = await db.OrderHeaders
                .AsNoTracking()
                .Where(order => order.StoreId == refs.StoreId
                    && (order.PosOrderNo == PosOrderNo || order.PosOrderNo == PosOrderNo + "-S1"))
                .ToListAsync();
            Assert.Equal(2, headers.Count);
            var source = Assert.Single(headers, order => order.PosOrderNo == PosOrderNo);
            var split = Assert.Single(headers, order => order.PosOrderNo == PosOrderNo + "-S1");
            Assert.Equal(refs.TableId.ToString("D"), source.TableUids);

            // 新单唯一目标桌台为空串 → Guid.Empty：不写入 TableUids，关联落 Guid.Empty 无桌台占位
            Assert.Null(split.TableUids);
            var splitRelation = Assert.Single(await db.OrderTableRels
                .AsNoTracking()
                .Where(relation => relation.OrderId == split.OrderId)
                .ToListAsync());
            Assert.Equal(Guid.Empty, splitRelation.TableId);
            Assert.Null(splitRelation.TableCodeSnapshot);
            Assert.Null(splitRelation.SortOrderSnapshot);
            Assert.Equal("Active", splitRelation.Status);

            var keptDetail = await db.OrderDetails.AsNoTracking().SingleAsync(detail => detail.DetailId == keptDetailId);
            Assert.Equal(created.OrderId, keptDetail.OrderId);
            Assert.Equal(refs.TableId, keptDetail.TableId);
            Assert.Equal(refs.TableCode, keptDetail.TableNo);

            var movedDetail = await db.OrderDetails.AsNoTracking().SingleAsync(detail => detail.DetailId == movedDetailId);
            Assert.Equal(split.OrderId, movedDetail.OrderId);
            Assert.Equal(Guid.Empty, movedDetail.TableId);
            Assert.Null(movedDetail.TableNo);
            Assert.Null(movedDetail.TableSortOrder);
            Assert.Equal(2, movedDetail.Version);
            Assert.Equal("PosEvent:Order.Split", movedDetail.UpdatedBy);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Split", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);
        }
    }

    [Fact]
    public async Task Repeated_splits_derive_incrementing_order_numbers()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 1m, "水煮鱼", "d_waterfish"),
            Line(3, 1m, "清蒸鲈鱼", "d_steambass"));

        var first = BuildSplitEvent(
            Guid.NewGuid(),
            refs,
            Tables(Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅")),
            Moves((2, refs.MoveTableId)));
        var (firstStatus, _) = await PostEventAsync(host, first.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        var second = BuildSplitEvent(
            Guid.NewGuid(),
            refs,
            Tables(Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅")),
            Moves((3, refs.SecondMoveTableId)));
        var (secondStatus, secondBody) = await PostEventAsync(host, second.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var secondResponse = KdsApiTestHost.Parse<PosEventResponse>(secondBody);
        Assert.Equal(created.OrderId, secondResponse.OrderId);
        Assert.Equal(created.DetailIds[2], Assert.Single(secondResponse.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var headers = await db.OrderHeaders
                .AsNoTracking()
                .Where(order => order.StoreId == refs.StoreId
                    && (order.PosOrderNo == PosOrderNo
                        || order.PosOrderNo == PosOrderNo + "-S1"
                        || order.PosOrderNo == PosOrderNo + "-S2"))
                .ToListAsync();
            Assert.Equal(3, headers.Count);

            var source = Assert.Single(headers, order => order.PosOrderNo == PosOrderNo);
            var firstSplit = Assert.Single(headers, order => order.PosOrderNo == PosOrderNo + "-S1");
            var secondSplit = Assert.Single(headers, order => order.PosOrderNo == PosOrderNo + "-S2");

            Assert.Equal(3, source.Version);
            Assert.Equal(refs.TableId.ToString("D"), source.TableUids);

            var sourceDetail = Assert.Single(await db.OrderDetails.AsNoTracking().Where(detail => detail.OrderId == source.OrderId).ToListAsync());
            Assert.Equal(1, sourceDetail.LineNo);

            var firstDetail = Assert.Single(await db.OrderDetails.AsNoTracking().Where(detail => detail.OrderId == firstSplit.OrderId).ToListAsync());
            Assert.Equal(2, firstDetail.LineNo);
            Assert.Equal(refs.MoveTableId, firstDetail.TableId);

            var secondDetail = Assert.Single(await db.OrderDetails.AsNoTracking().Where(detail => detail.OrderId == secondSplit.OrderId).ToListAsync());
            Assert.Equal(3, secondDetail.LineNo);
            Assert.Equal(refs.SecondMoveTableId, secondDetail.TableId);
            Assert.Equal(SecondMovedTableCode, secondDetail.TableNo);
            Assert.Equal(5, secondDetail.TableSortOrder);
        }
    }

    [Fact]
    public async Task Replayed_split_event_returns_first_result_and_does_not_create_duplicate_order()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"), Line(2, 1m, "水煮鱼", "d_waterfish"));
        var movedDetailId = created.DetailIds[1];

        var eventId = Guid.NewGuid();
        var evt = BuildSplitEvent(
            eventId,
            refs,
            Tables(Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅")),
            Moves((2, refs.MoveTableId)));

        var (firstStatus, firstBody) = await PostEventAsync(host, evt.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        var replayEvent = BuildSplitEvent(
            eventId,
            refs,
            Tables(Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅")),
            Moves((2, refs.MoveTableId)));
        var (replayStatus, replayBody) = await PostEventAsync(host, replayEvent.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(firstBody, replayBody);

        await using (var db = host.CreateDbContext())
        {
            var headers = await db.OrderHeaders
                .AsNoTracking()
                .Where(order => order.StoreId == refs.StoreId
                    && (order.PosOrderNo == PosOrderNo || order.PosOrderNo.StartsWith(PosOrderNo + "-S")))
                .ToListAsync();
            Assert.Equal(2, headers.Count);
            var split = Assert.Single(headers, order => order.PosOrderNo == PosOrderNo + "-S1");
            Assert.Equal(1, split.Version);

            var movedDetail = await db.OrderDetails.AsNoTracking().SingleAsync(detail => detail.DetailId == movedDetailId);
            Assert.Equal(split.OrderId, movedDetail.OrderId);
            Assert.Equal(2, movedDetail.Version);

            var source = Assert.Single(headers, order => order.PosOrderNo == PosOrderNo);
            Assert.Equal(2, source.Version);

            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
            Assert.Equal(1, await db.OrderTableRels.AsNoTracking().CountAsync(relation => relation.OrderId == split.OrderId));
        }
    }

    [Fact]
    public async Task Split_rejects_malformed_payloads_and_invalid_moves_without_writing()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", "d_kungpao"), Line(2, 1m, "水煮鱼", "d_waterfish"));

        // schema 严格：缺 Tables
        var missingTables = BuildSplitEvent(Guid.NewGuid(), refs, Tables(), moves: null);
        missingTables["Payload"]!.AsObject().Remove("Tables");
        await AssertValidationFailedAsync(host, missingTables, "Tables");

        // 注：Tables 空数组已按契约放宽（minItems 0，等价无桌台），不再作为拒收用例。

        // schema 严格：Payload 多余字段
        var extraField = BuildSplitEvent(Guid.NewGuid(), refs, Tables(Table(refs.MoveTableId, MovedTableCode)), moves: null);
        extraField["Payload"]!.AsObject()["UnexpectedField"] = "x";
        await AssertValidationFailedAsync(host, extraField, "UnexpectedField");

        // schema 严格：Moves 项缺 ToTableId
        var incompleteMove = BuildSplitEvent(
            Guid.NewGuid(),
            refs,
            Tables(Table(refs.TableId, refs.TableCode)),
            moves: Moves((2, refs.MoveTableId)));
        incompleteMove["Payload"]!["Moves"]![0]!.AsObject().Remove("ToTableId");
        await AssertValidationFailedAsync(host, incompleteMove, "ToTableId");

        // 业务校验：Moves.LineNo 不在本单明细
        await AssertValidationFailedAsync(
            host,
            BuildSplitEvent(Guid.NewGuid(), refs, Tables(Table(refs.TableId, refs.TableCode)), Moves((99, refs.MoveTableId))),
            "UnknownMoveLineNo:99");

        // 业务校验：Moves.ToTableId 解析不到桌台
        await AssertValidationFailedAsync(
            host,
            BuildSplitEvent(Guid.NewGuid(), refs, Tables(Table(refs.TableId, refs.TableCode)), Moves((2, Guid.NewGuid()))),
            "UnknownMoveTable");

        // 业务校验：Tables 重复桌台
        await AssertValidationFailedAsync(
            host,
            BuildSplitEvent(
                Guid.NewGuid(),
                refs,
                Tables(Table(refs.TableId, refs.TableCode), Table(refs.TableId, refs.TableCode)),
                moves: null),
            "DuplicateTableId");

        // 业务校验：Moves 覆盖全部明细（拆单必须是部分迁移）
        await AssertValidationFailedAsync(
            host,
            BuildSplitEvent(
                Guid.NewGuid(),
                refs,
                Tables(Table(refs.TableId, refs.TableCode)),
                Moves((1, refs.MoveTableId), (2, refs.MoveTableId))),
            "MovesCoversAllLines");

        // 业务校验：Moves 同一 LineNo 重复
        await AssertValidationFailedAsync(
            host,
            BuildSplitEvent(
                Guid.NewGuid(),
                refs,
                Tables(Table(refs.TableId, refs.TableCode)),
                Moves((2, refs.MoveTableId), (2, refs.SecondMoveTableId))),
            "DuplicateMoveLineNo:2");

        // 未知订单号 → 404 ORDER_NOT_FOUND
        var unknownOrder = BuildSplitEvent(
            Guid.NewGuid(),
            refs,
            Tables(Table(refs.TableId, refs.TableCode)),
            moves: null,
            posOrderNo: "T20261215999");
        var (unknownStatus, unknownBody) = await PostEventAsync(host, unknownOrder.ToJsonString());
        Assert.Equal(HttpStatusCode.NotFound, unknownStatus);
        Assert.Equal("ORDER_NOT_FOUND", KdsApiTestHost.Parse<ApiError>(unknownBody).ErrorCode);

        // 所有拒收均零落库：订单 / 明细 / 桌台关联 / 事件日志 / 操作日志保持建单后原样
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.StoreId == refs.StoreId && order.PosOrderNo.StartsWith(PosOrderNo)));
            var details = await db.OrderDetails.AsNoTracking().Where(detail => detail.OrderId == created.OrderId).OrderBy(detail => detail.LineNo).ToListAsync();
            Assert.Equal(2, details.Count);
            Assert.All(details, detail =>
            {
                Assert.Equal(refs.TableId, detail.TableId);
                Assert.Equal(refs.TableCode, detail.TableNo);
                Assert.Equal(1, detail.Version);
            });

            var relations = await db.OrderTableRels.AsNoTracking().Where(relation => relation.OrderId == created.OrderId).ToListAsync();
            var relation = Assert.Single(relations);
            Assert.Equal(refs.TableId, relation.TableId);
            Assert.Equal("Active", relation.Status);

            Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventType == "Order.Split"));
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync());
            Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == "OrderSplit"));
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck"));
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

    private static JsonObject Table(Guid tableId, string tableCode, int? sortOrder = null, string? areaName = null)
    {
        var table = new JsonObject
        {
            ["TableId"] = tableId.ToString("D"),
            ["TableCode"] = tableCode,
        };
        if (sortOrder is not null)
        {
            table["SortOrder"] = sortOrder;
        }

        if (areaName is not null)
        {
            table["AreaName"] = areaName;
        }

        return table;
    }

    private static JsonArray Tables(params JsonObject[] tables)
    {
        var array = new JsonArray();
        foreach (var table in tables)
        {
            array.Add(table);
        }

        return array;
    }

    private static JsonArray Moves(params (int LineNo, Guid ToTableId)[] moves)
    {
        var array = new JsonArray();
        foreach (var (lineNo, toTableId) in moves)
        {
            array.Add(new JsonObject
            {
                ["LineNo"] = lineNo,
                ["ToTableId"] = toTableId.ToString("D"),
            });
        }

        return array;
    }

    private static JsonObject BuildSplitEvent(
        Guid eventId,
        SeedRefs refs,
        JsonArray tables,
        JsonArray? moves = null,
        string posOrderNo = PosOrderNo)
    {
        var payload = new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["Tables"] = tables,
        };
        if (moves is not null)
        {
            payload["Moves"] = moves;
        }

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Order.Split",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = "2026-12-15T10:45:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };
    }

    private static async Task<SeedRefs> LoadRefsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
        var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003");
        var moveTable = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == MovedTableCode);
        var secondMoveTable = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == SecondMovedTableCode);
        var terminal = await db.TerminalConfigs.AsNoTracking().SingleAsync(item => item.TerminalCode == "SCR-PREP-01");

        return new SeedRefs(
            store.StoreId,
            table.Uid,
            table.TableCode,
            moveTable.Uid,
            secondMoveTable.Uid,
            terminal.Uid);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed record SeedRefs(
        string StoreId,
        Guid TableId,
        string TableCode,
        Guid MoveTableId,
        Guid SecondMoveTableId,
        Guid PrepTerminalId);
}
