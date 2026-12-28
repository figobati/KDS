namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 入站改单（<c>POST /api/Pos/Events</c> · <c>Order.Update</c>）契约测试（PRD 08 §10.3）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：每条用例都先发真实 <c>Order.Create</c> 建单，
/// 再发 <c>Order.Update</c> 改单，断言响应体、库表与 <c>ActiveItems</c> / <c>Poll</c> 投影（不只 mock 自证）。
/// </remarks>
public sealed class PosOrderUpdateTests
{
    private const string PosOrderNo = "T20261215001";

    [Fact]
    public async Task Adding_a_dish_creates_a_new_line_and_it_shows_up_on_the_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs);

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var eventId = Guid.NewGuid();
        var update = BuildUpdateEvent(
            eventId,
            refs,
            Line(2, 3m, dishName: "宫保鸡丁", itemCode: "d_kungpao"));

        var (status, body) = await PostEventAsync(host, update.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Update", response.EventType);
        Assert.Equal(PosOrderNo, response.PosOrderNo);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(1, response.DetailCount);
        var addedDetailId = Assert.Single(response.DetailIds);
        Assert.NotEqual(created.DetailIds[0], addedDetailId);

        await using (var db = host.CreateDbContext())
        {
            var details = await db.OrderDetails
                .AsNoTracking()
                .Where(detail => detail.OrderId == created.OrderId)
                .OrderBy(detail => detail.LineNo)
                .ToListAsync();
            Assert.Equal(2, details.Count);

            var added = details.Single(detail => detail.DetailId == addedDetailId);
            Assert.Equal(2, added.LineNo);
            Assert.Equal("宫保鸡丁", added.DishName);
            Assert.Equal(refs.DishId, added.DishItemId);
            Assert.Equal(refs.TableId, added.TableId);
            Assert.Equal(refs.TableCode, added.TableNo);
            Assert.Equal(3m, added.Qty);
            Assert.Equal(0m, added.CompletedQty);
            Assert.Equal(0m, added.CancelledQty);
            Assert.Equal(Kds.Core.Domain.Enums.WorkflowStage.Prep, added.WorkflowStage);
            Assert.Equal(Kds.Core.Domain.Enums.StageStatus.Waiting, added.StageStatus);
            Assert.True(added.IsAdded);
            Assert.Equal(1, added.Version);
            Assert.Equal("PosEvent:Order.Update", added.CreatedBy);
            Assert.Equal("PosEvent:Order.Update", added.UpdatedBy);

            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == created.OrderId);
            Assert.Equal(2, header.Version);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Update", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderUpdate", operation.Action);
            Assert.Equal(created.OrderId, operation.OrderId);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏可见：新加的行出现在 Prep，剩余份数 = Qty
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = after.Details.SingleOrDefault(item => item.DetailId == addedDetailId);
        Assert.NotNull(row);
        Assert.Equal("Prep", row!.Stage);
        Assert.Equal("Waiting", row.StageStatus);
        Assert.Equal(3m, row.Qty);
        Assert.Equal(3m, row.RemainingQty);
        Assert.Equal(refs.TableCode, row.TableNo);

        // Poll 增量同样可见
        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.False(poll.RequiredFullSync);
        Assert.Contains(poll.UpsertDetails, item => item.DetailId == addedDetailId && item.Qty == 3m);
    }

    [Fact]
    public async Task Changing_qty_updates_the_existing_line_and_projection()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs);
        var detailId = created.DetailIds[0];

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var eventId = Guid.NewGuid();
        var update = BuildUpdateEvent(
            eventId,
            refs,
            Line(1, 4m, dishName: "宫保鸡丁", itemCode: "d_kungpao", spec: "标准", taste: "少辣", method: "爆炒"));

        var (status, body) = await PostEventAsync(host, update.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(1, response.DetailCount);
        Assert.Equal(detailId, Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(4m, detail.Qty);
            Assert.Equal(0m, detail.CompletedQty);
            Assert.Equal(0m, detail.CancelledQty);
            Assert.Equal(2, detail.Version);
            Assert.Equal("PosEvent:Order.Update", detail.UpdatedBy);
            Assert.Equal(1, await db.OrderDetails.AsNoTracking().CountAsync(item => item.OrderId == created.OrderId));
        }

        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = after.Details.Single(item => item.DetailId == detailId);
        Assert.Equal(4m, row.Qty);
        Assert.Equal(4m, row.RemainingQty);
        Assert.Equal(2, row.Version);

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.Contains(poll.UpsertDetails, item => item.DetailId == detailId && item.Qty == 4m && item.RemainingQty == 4m);
    }

    [Fact]
    public async Task Changing_remark_and_spec_updates_header_and_line_and_is_visible()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, remark: "客人过生日");
        var detailId = created.DetailIds[0];

        var eventId = Guid.NewGuid();
        var update = BuildUpdateEvent(
            eventId,
            refs,
            Line(1, 2m, dishName: "宫保鸡丁", itemCode: null, spec: "大份", taste: "微辣", method: "清蒸"));
        update["Payload"]!.AsObject()["Remark"] = new JsonObject { ["zh-CN"] = "不要香菜" };

        var (status, body) = await PostEventAsync(host, update.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(detailId, Assert.Single(response.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == created.OrderId);
            Assert.Equal("不要香菜", header.Remark);

            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal("大份", detail.Spec);
            Assert.Equal("微辣", detail.Taste);
            Assert.Equal("清蒸", detail.Method);
            Assert.Equal(2m, detail.Qty);
            Assert.Equal(refs.DishId, detail.DishItemId);
            Assert.Equal(2, detail.Version);
        }

        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = after.Details.SingleOrDefault(item => item.DetailId == detailId);
        Assert.NotNull(row);
        Assert.Equal("大份", row!.Spec);
        Assert.Equal("微辣", row.Taste);
        Assert.Equal("清蒸", row.Method);
    }

    [Fact]
    public async Task Duplicate_update_event_id_returns_the_first_result_and_applies_once()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs);
        var detailId = created.DetailIds[0];

        var eventId = Guid.NewGuid();
        var json = BuildUpdateEvent(
            eventId,
            refs,
            Line(1, 4m, dishName: "宫保鸡丁", itemCode: "d_kungpao")).ToJsonString();

        var (firstStatus, firstBody) = await PostEventAsync(host, json);
        var (secondStatus, secondBody) = await PostEventAsync(host, json);

        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.Equal(firstBody, secondBody);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(4m, detail.Qty);
            Assert.Equal(2, detail.Version);
            Assert.Equal(1, await db.OrderDetails.AsNoTracking().CountAsync(item => item.OrderId == created.OrderId));
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        }
    }

    [Fact]
    public async Task Qty_below_completed_plus_cancelled_is_rejected_with_4xx()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs);
        var detailId = created.DetailIds[0];

        // 模拟该行已完成 1 份 + 已取消 1 份（整行 Qty = 2）
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
            detail.CompletedQty = 1m;
            detail.CancelledQty = 1m;
            await db.SaveChangesAsync();
        }

        var eventId = Guid.NewGuid();
        var update = BuildUpdateEvent(
            eventId,
            refs,
            Line(1, 1m, dishName: "宫保鸡丁", itemCode: "d_kungpao"));

        var (status, body) = await PostEventAsync(host, update.ToJsonString());

        Assert.True(
            status is HttpStatusCode.BadRequest or HttpStatusCode.Conflict,
            $"改数量低于已完成+已取消应返回 4xx，实际 {(int)status}");
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Contains("QtyBelowCompleted", error.Reason, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(2m, detail.Qty);
            Assert.Equal(1, detail.Version);
            Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        }
    }

    [Fact]
    public async Task Update_schema_is_strict_and_unknown_pos_order_no_is_order_not_found()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // 缺 Payload.Lines → 400 VALIDATION_FAILED（schema 严格口径）
        var missingLines = BuildUpdateEvent(Guid.NewGuid(), refs);
        missingLines["Payload"]!.AsObject().Remove("Lines");
        var (missingStatus, missingBody) = await PostEventAsync(host, missingLines.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, missingStatus);
        var missingError = KdsApiTestHost.Parse<ApiError>(missingBody);
        Assert.Equal("VALIDATION_FAILED", missingError.ErrorCode);
        Assert.Contains("Lines", missingError.Reason, StringComparison.Ordinal);

        // Payload 多余字段 / 明细多余字段 → 拒收（additionalProperties:false）
        var extraPayload = BuildUpdateEvent(
            Guid.NewGuid(),
            refs,
            Line(1, 2m, dishName: "宫保鸡丁", itemCode: "d_kungpao"));
        extraPayload["Payload"]!.AsObject()["UnexpectedPayloadField"] = 1;
        var (extraPayloadStatus, extraPayloadBody) = await PostEventAsync(host, extraPayload.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, extraPayloadStatus);
        var extraPayloadError = KdsApiTestHost.Parse<ApiError>(extraPayloadBody);
        Assert.Equal("VALIDATION_FAILED", extraPayloadError.ErrorCode);
        Assert.Contains("UnexpectedPayloadField", extraPayloadError.Reason, StringComparison.Ordinal);

        var extraLine = BuildUpdateEvent(
            Guid.NewGuid(),
            refs,
            Line(1, 2m, dishName: "宫保鸡丁", itemCode: "d_kungpao"));
        extraLine["Payload"]!["Lines"]!.AsArray()[0]!.AsObject()["UnexpectedLineField"] = true;
        var (extraLineStatus, extraLineBody) = await PostEventAsync(host, extraLine.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, extraLineStatus);
        var extraLineError = KdsApiTestHost.Parse<ApiError>(extraLineBody);
        Assert.Equal("VALIDATION_FAILED", extraLineError.ErrorCode);
        Assert.Contains("UnexpectedLineField", extraLineError.Reason, StringComparison.Ordinal);

        // 合法改单但 PosOrderNo 不存在 → 404 ORDER_NOT_FOUND
        var unknown = BuildUpdateEvent(
            Guid.NewGuid(),
            refs,
            "T-NOT-EXIST",
            Line(1, 2m, dishName: "宫保鸡丁", itemCode: "d_kungpao"));
        var (unknownStatus, unknownBody) = await PostEventAsync(host, unknown.ToJsonString());
        Assert.Equal(HttpStatusCode.NotFound, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("ORDER_NOT_FOUND", unknownError.ErrorCode);
        Assert.Contains("T-NOT-EXIST", unknownError.Reason, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == PosOrderNo));
    }

    [Fact]
    public async Task Legacy_order_add_falls_back_to_the_only_active_relation_when_source_table_id_is_new()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs);

        // 老单形态（UID 化前）：rel.TableId / detail.TableId 存旧标识（OrderZhuoTai.UID），
        // POS 现发 SourceTableId = BaseZhuoTai.UID（新值，refs.TableId），两者对不上。
        var legacyTableIdByCurrent = await RewriteLegacyRelationTableIdsAsync(host, created.OrderId, refs.TableId);
        var legacyTableId = legacyTableIdByCurrent[refs.TableId];

        var eventId = Guid.NewGuid();
        var update = BuildUpdateEvent(
            eventId,
            refs,
            Line(2, 3m, dishName: "宫保鸡丁", itemCode: "d_kungpao", sourceTableId: refs.TableId));

        var (status, body) = await PostEventAsync(host, update.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Order.Update", response.EventType);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(1, response.DetailCount);
        var addedDetailId = Assert.Single(response.DetailIds);

        await using (var db = host.CreateDbContext())
        {
            var added = await db.OrderDetails.AsNoTracking().SingleAsync(detail => detail.DetailId == addedDetailId);
            Assert.Equal(2, added.LineNo);
            // 回退命中唯一 Active 关联：新行挂到该关联的 TableId（旧标识），桌台号取关联快照
            Assert.Equal(legacyTableId, added.TableId);
            Assert.Equal(refs.TableCode, added.TableNo);
            Assert.Equal(refs.DishId, added.DishItemId);
            Assert.Equal(3m, added.Qty);
            Assert.True(added.IsAdded);
            Assert.Equal(1, added.Version);

            // 只读侧兼容：老单 rel.TableId 不回改，也不新增关联
            var relations = await db.OrderTableRels
                .AsNoTracking()
                .Where(relation => relation.OrderId == created.OrderId)
                .ToListAsync();
            var relation = Assert.Single(relations);
            Assert.Equal(legacyTableId, relation.TableId);
            Assert.Equal("Active", relation.Status);
            Assert.Equal(refs.TableCode, relation.TableCodeSnapshot);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Update", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);
        }

        // 屏端投影同样可见（新行挂在同一桌台号下）
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = after.Details.SingleOrDefault(item => item.DetailId == addedDetailId);
        Assert.NotNull(row);
        Assert.Equal(legacyTableId, row!.TableId);
        Assert.Equal(refs.TableCode, row.TableNo);
        Assert.Equal(3m, row.Qty);
        Assert.Equal(3m, row.RemainingQty);
    }

    [Fact]
    public async Task Legacy_order_add_with_multiple_relations_and_unmatched_source_table_id_is_rejected()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderWithTablesAsync(
            host,
            refs,
            Tables(
                Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅"),
                Table(refs.MoveTableId, refs.MoveTableCode)),
            remark: null,
            Line(1, 2m, dishName: "宫保鸡丁", itemCode: "d_kungpao"));
        await RewriteLegacyRelationTableIdsAsync(host, created.OrderId, refs.TableId, refs.MoveTableId);

        // 多个 Active 关联（联台 / 拆台）且 SourceTableId 对不上任何关联、也没带桌台码 → 无法唯一判定，仍 400
        var eventId = Guid.NewGuid();
        var update = BuildUpdateEvent(
            eventId,
            refs,
            Line(2, 1m, dishName: "宫保鸡丁", itemCode: "d_kungpao", sourceTableId: Guid.NewGuid()));

        var (status, body) = await PostEventAsync(host, update.ToJsonString());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Contains("UnknownSourceTable:LineNo:2", error.Reason, StringComparison.Ordinal);

        // 拒收零落库：明细 / 事件日志 / 操作日志保持建单后原样，关联不被改写
        await using var db = host.CreateDbContext();
        Assert.Equal(1, await db.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == created.OrderId));
        Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        var relations = await db.OrderTableRels
            .AsNoTracking()
            .Where(relation => relation.OrderId == created.OrderId)
            .ToListAsync();
        Assert.Equal(2, relations.Count);
        Assert.All(relations, relation => Assert.Equal("Active", relation.Status));
        Assert.DoesNotContain(relations, relation => relation.TableId == refs.TableId || relation.TableId == refs.MoveTableId);
    }

    [Fact]
    public async Task Legacy_order_add_falls_back_by_table_code_snapshot_across_multiple_relations()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderWithTablesAsync(
            host,
            refs,
            Tables(
                Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅"),
                Table(refs.MoveTableId, refs.MoveTableCode)),
            remark: null,
            Line(1, 2m, dishName: "宫保鸡丁", itemCode: "d_kungpao"));
        var legacyTableIdByCurrent = await RewriteLegacyRelationTableIdsAsync(host, created.OrderId, refs.TableId, refs.MoveTableId);

        // 多桌台老单（两个 Active 关联 TableId 都是旧标识）：唯一关联兜底不可用；
        // 报文 Payload.Tables 随行带出 TableCode（TableRef），按 TableCodeSnapshot 命中 ka003 那条关联。
        var eventId = Guid.NewGuid();
        var update = BuildUpdateEvent(
            eventId,
            refs,
            Line(2, 1m, dishName: "水煮鱼", itemCode: "d_waterfish", sourceTableId: refs.TableId));
        update["Payload"]!.AsObject()["Tables"] = Tables(
            Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅"),
            Table(refs.MoveTableId, refs.MoveTableCode));

        var (status, body) = await PostEventAsync(host, update.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(created.OrderId, response.OrderId);
        Assert.Equal(1, response.DetailCount);
        var addedDetailId = Assert.Single(response.DetailIds);

        await using (var db = host.CreateDbContext())
        {
            var added = await db.OrderDetails.AsNoTracking().SingleAsync(detail => detail.DetailId == addedDetailId);
            Assert.Equal(2, added.LineNo);
            Assert.Equal(legacyTableIdByCurrent[refs.TableId], added.TableId);
            Assert.Equal(refs.TableCode, added.TableNo);
            Assert.NotEqual(legacyTableIdByCurrent[refs.MoveTableId], added.TableId);
            Assert.True(added.IsAdded);

            // 老单两条关联都保持旧标识不被回改
            var relations = await db.OrderTableRels
                .AsNoTracking()
                .Where(relation => relation.OrderId == created.OrderId)
                .ToListAsync();
            Assert.Equal(2, relations.Count);
            Assert.All(relations, relation => Assert.Equal("Active", relation.Status));
            var ka003Relation = Assert.Single(relations, relation => relation.TableCodeSnapshot == refs.TableCode);
            Assert.Equal(legacyTableIdByCurrent[refs.TableId], ka003Relation.TableId);
        }
    }

    private static async Task<PosEventResponse> CreateOrderAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        string? remark = null)
        => await CreateOrderWithTablesAsync(
            host,
            refs,
            Tables(Table(refs.TableId, refs.TableCode, sortOrder: 2, areaName: "一楼大厅")),
            remark,
            Line(1, 2m, dishName: "宫保鸡丁", itemCode: "d_kungpao", spec: "标准", taste: "少辣", method: "爆炒"));

    private static async Task<PosEventResponse> CreateOrderWithTablesAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        JsonArray tables,
        string? remark,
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
                ["Tables"] = tables,
                ["Lines"] = new JsonArray(lines),
            },
        };

        if (remark is not null)
        {
            create["Payload"]!.AsObject()["Remark"] = new JsonObject { ["zh-CN"] = remark };
        }

        var (status, body) = await PostEventAsync(host, create.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        return response;
    }

    /// <summary>
    /// 模拟 UID 化前建的老单：把该单每条 <c>OrderTableRel.TableId</c> 改成旧标识（<c>OrderZhuoTai.UID</c> 语义），
    /// 明细的 <c>TableId</c> 同步改成对应旧值；返回「现 TableId → 旧 TableId」映射。
    /// </summary>
    private static async Task<Dictionary<Guid, Guid>> RewriteLegacyRelationTableIdsAsync(
        KdsApiTestHost host,
        Guid orderId,
        params Guid[] expectedCurrentTableIds)
    {
        await using var db = host.CreateDbContext();
        var relations = await db.OrderTableRels
            .Where(relation => relation.OrderId == orderId)
            .ToListAsync();
        Assert.Equal(
            expectedCurrentTableIds.OrderBy(id => id).ToList(),
            relations.Select(relation => relation.TableId).OrderBy(id => id).ToList());

        var legacyTableIdByCurrent = new Dictionary<Guid, Guid>(relations.Count);
        foreach (var relation in relations)
        {
            var legacyTableId = Guid.NewGuid();
            legacyTableIdByCurrent[relation.TableId] = legacyTableId;
            relation.TableId = legacyTableId;
        }

        var details = await db.OrderDetails
            .Where(detail => detail.OrderId == orderId)
            .ToListAsync();
        foreach (var detail in details)
        {
            detail.TableId = legacyTableIdByCurrent[detail.TableId];
        }

        await db.SaveChangesAsync();
        return legacyTableIdByCurrent;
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

    private static JsonObject BuildUpdateEvent(
        Guid eventId,
        SeedRefs refs,
        params JsonObject[] lines)
        => BuildUpdateEvent(eventId, refs, PosOrderNo, lines);

    private static JsonObject BuildUpdateEvent(
        Guid eventId,
        SeedRefs refs,
        string posOrderNo,
        params JsonObject[] lines)
        => new()
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Order.Update",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = "2026-12-15T10:35:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["Lines"] = new JsonArray(lines),
            },
        };

    private static JsonObject Line(
        int lineNo,
        decimal qty,
        string dishName,
        string? itemCode,
        string? spec = null,
        string? taste = null,
        string? method = null,
        decimal giftQty = 0m,
        Guid? sourceTableId = null)
    {
        var line = new JsonObject
        {
            ["LineNo"] = lineNo,
            ["DishName"] = dishName,
            ["Qty"] = qty,
            ["IsGift"] = giftQty > 0m,
            ["GiftQty"] = giftQty,
        };

        if (itemCode is not null)
        {
            line["ItemCode"] = itemCode;
        }

        if (spec is not null)
        {
            line["Spec"] = spec;
        }

        if (taste is not null)
        {
            line["Taste"] = taste;
        }

        if (method is not null)
        {
            line["Method"] = method;
        }

        if (sourceTableId is not null)
        {
            line["SourceTableId"] = sourceTableId.Value.ToString("D");
        }

        return line;
    }

    private static async Task<SeedRefs> LoadRefsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
        var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003");
        var moveTable = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka005");
        var dish = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_kungpao");
        var terminal = await db.TerminalConfigs.AsNoTracking().SingleAsync(item => item.TerminalCode == "SCR-PREP-01");

        return new SeedRefs(
            store.StoreId,
            table.Uid,
            table.TableCode,
            moveTable.Uid,
            moveTable.TableCode,
            dish.Uid,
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
        string MoveTableCode,
        Guid DishId,
        Guid PrepTerminalId);
}
