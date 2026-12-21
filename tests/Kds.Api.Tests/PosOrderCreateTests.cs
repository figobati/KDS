namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 入站订单接收（<c>POST /api/Pos/Events</c> · <c>Order.Create</c>）契约测试（PRD 08 §10.2 / §10.3）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：断言一律看响应体、库表与 <c>ActiveItems</c>/<c>Poll</c> 投影，
/// 不 mock 自证。样例报文按 <c>docs/Prd/schema/inbound.schema.json</c> 手写，用于验证 schema 严格校验。
/// </remarks>
public sealed class PosOrderCreateTests
{
    [Fact]
    public async Task Valid_order_create_persists_order_and_details_and_they_show_up_on_the_screen()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var eventId = Guid.NewGuid();

        // 投影基线：POST 之前的 Revision（用于验证 Poll 增量能看到新菜）
        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");

        var (status, body) = await PostEventAsync(host, BuildEvent(eventId, refs).ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(eventId, response.EventId);
        Assert.Equal("Order.Create", response.EventType);
        Assert.Equal("T20261215001", response.PosOrderNo);
        Assert.Equal(2, response.DetailCount);
        Assert.Equal(2, response.DetailIds.Count);
        Assert.NotEqual(Guid.Empty, response.OrderId);

        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
            Assert.Equal("T20261215001", header.PosOrderNo);
            Assert.Equal(refs.StoreId, header.StoreId);
            Assert.Equal(Kds.Core.Domain.Enums.OrderType.DineIn, header.OrderType);
            Assert.Equal(4, header.GuestCount);
            Assert.Equal("SelfPos01", header.PosSource);
            Assert.False(header.IsSharedTable);
            Assert.Equal("客人过生日", header.Remark);
            Assert.Equal(Kds.Core.Domain.Enums.OrderStatus.Normal, header.OrderStatus);

            // 一行 = 一个 POS LineNo（D13）：同品项两行不合并
            var details = await db.OrderDetails
                .AsNoTracking()
                .Where(detail => detail.OrderId == response.OrderId)
                .OrderBy(detail => detail.LineNo)
                .ToListAsync();
            Assert.Equal(2, details.Count);
            Assert.Equal([1, 2], details.Select(detail => detail.LineNo).ToArray());
            Assert.All(details, detail =>
            {
                Assert.Equal("宫保鸡丁", detail.DishName);
                Assert.Equal(refs.DishId, detail.DishItemId);
                Assert.Equal(refs.TableId, detail.TableId);
                Assert.Equal(refs.TableCode, detail.TableNo);
                Assert.Equal(0m, detail.CompletedQty);
                Assert.Equal(0m, detail.CancelledQty);
                Assert.Equal(1m, detail.QtyStepSnapshot);
                Assert.Equal(Kds.Core.Domain.Enums.WorkflowStage.Prep, detail.WorkflowStage);
                Assert.Equal(Kds.Core.Domain.Enums.StageStatus.Waiting, detail.StageStatus);
                Assert.Equal("Prep,Cook,Expo", detail.StagePathSnapshot);
                Assert.Equal(1, detail.Version);
                Assert.Equal(1200, detail.TotalTimeoutSeconds);
            });

            Assert.Equal(2m, details[0].Qty);
            Assert.Equal(0m, details[0].GiftQty);
            Assert.False(details[0].IsGift);
            Assert.Equal("标准", details[0].Spec);
            Assert.Equal("少辣", details[0].Taste);
            Assert.Equal("爆炒", details[0].Method);
            Assert.Equal("[\"Allergy-Peanut\"]", details[0].SpecialFlags);
            Assert.Equal(1m, details[1].Qty);
            Assert.Equal(1m, details[1].GiftQty);
            Assert.True(details[1].IsGift);

            var relation = await db.OrderTableRels.AsNoTracking().SingleAsync(rel => rel.OrderId == response.OrderId);
            Assert.Equal(refs.TableId, relation.TableId);
            Assert.Equal(refs.TableCode, relation.TableCodeSnapshot);
            Assert.Equal("Active", relation.Status);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Order.Create", eventLog.EventType);
            Assert.Equal("SelfPos01", eventLog.PosSource);
            Assert.Equal("1.0", eventLog.ProtocolVersion);
            Assert.Equal("Processed", eventLog.ProcessStatus);
            Assert.Equal(new DateTimeOffset(2026, 12, 15, 10, 30, 0, TimeSpan.FromHours(8)), eventLog.SourceTimestamp);
            Assert.Contains("T20261215001", eventLog.Payload, StringComparison.Ordinal);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("OrderCreate", operation.Action);
            Assert.Equal(response.OrderId, operation.OrderId);
            Assert.Equal("Success", operation.Result);
        }

        // 作业屏可见：GET ActiveItems 能看到新菜（初始工序 Prep，剩余份数 = Qty）
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        foreach (var detailId in response.DetailIds)
        {
            var row = after.Details.SingleOrDefault(item => item.DetailId == detailId);
            Assert.NotNull(row);
            Assert.Equal("Prep", row!.Stage);
            Assert.Equal("Waiting", row.StageStatus);
            Assert.Equal(refs.TableCode, row.TableNo);
            Assert.Equal(row.Qty, row.RemainingQty);
            Assert.Equal(0m, row.CompletedQty);
        }

        var firstRow = after.Details.Single(item => item.DetailId == response.DetailIds[0]);
        var secondRow = after.Details.Single(item => item.DetailId == response.DetailIds[1]);
        Assert.Equal(2m, firstRow.Qty);
        Assert.Equal(2m, firstRow.RemainingQty);
        Assert.Equal(1m, secondRow.Qty);
        Assert.True(secondRow.IsGift);
        Assert.Equal(1m, secondRow.GiftQty);

        // 增量轮询同样可见（Poll 兜底通道）
        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        Assert.False(poll.RequiredFullSync);
        Assert.Contains(poll.UpsertDetails, row => row.DetailId == response.DetailIds[0]);
        Assert.Contains(poll.UpsertDetails, row => row.DetailId == response.DetailIds[1]);
    }

    [Fact]
    public async Task Duplicate_event_id_returns_the_first_result_and_does_not_create_a_second_order()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var eventId = Guid.NewGuid();
        var json = BuildEvent(eventId, refs).ToJsonString();

        var (firstStatus, firstBody) = await PostEventAsync(host, json);
        var (secondStatus, secondBody) = await PostEventAsync(host, json);

        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.Equal(firstBody, secondBody);

        var first = KdsApiTestHost.Parse<PosEventResponse>(firstBody);
        Assert.Equal("OK", first.ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215001"));
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(
                2,
                await db.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == first.OrderId));
            Assert.Equal(
                1,
                await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        }

        // 同 PosOrderNo 但新 EventId：不新建第二个订单（合并/更新归 Order.Update，本卡不猜着做）
        var (conflictStatus, conflictBody) = await PostEventAsync(
            host,
            BuildEvent(Guid.NewGuid(), refs).ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, conflictStatus);
        var conflict = KdsApiTestHost.Parse<ApiError>(conflictBody);
        Assert.Equal("VALIDATION_FAILED", conflict.ErrorCode);
        Assert.Contains("PosOrderNoAlreadyExists", conflict.Reason, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215001"));
            Assert.Equal(
                2,
                await db.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == first.OrderId));
        }
    }

    [Fact]
    public async Task Missing_required_fields_are_rejected_with_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        var cases = new List<(string Name, Action<JsonObject> Mutate, string ExpectedField)>
        {
            ("缺信封 EventId", root => root.Remove("EventId"), "EventId"),
            ("缺信封 ProtocolVersion", root => root.Remove("ProtocolVersion"), "ProtocolVersion"),
            ("缺 Payload.PosOrderNo", root => Payload(root).Remove("PosOrderNo"), "PosOrderNo"),
            ("缺 Payload.Tables", root => Payload(root).Remove("Tables"), "Tables"),
            ("缺 Payload.Lines", root => Payload(root).Remove("Lines"), "Lines"),
            ("缺明细 DishName", root => Lines(root)[0]!.AsObject().Remove("DishName"), "DishName"),
            ("缺明细 Qty", root => Lines(root)[0]!.AsObject().Remove("Qty"), "Qty"),
        };

        foreach (var (name, mutate, expectedField) in cases)
        {
            var root = BuildEvent(Guid.NewGuid(), refs);
            mutate(root);

            var (status, body) = await PostEventAsync(host, root.ToJsonString());
            Assert.True(status == HttpStatusCode.BadRequest, $"{name} 应返回 400，实际 {(int)status}");
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Contains(expectedField, error.Reason, StringComparison.Ordinal);
        }

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215001"));
    }

    [Fact]
    public async Task Extra_fields_are_rejected_not_silently_dropped()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        var cases = new List<(string Name, Action<JsonObject> Mutate, string ExtraField)>
        {
            ("信封多余字段", root => root["UnexpectedEnvelopeField"] = "x", "UnexpectedEnvelopeField"),
            ("Payload 多余字段", root => Payload(root)["UnexpectedPayloadField"] = 1, "UnexpectedPayloadField"),
            ("明细多余字段", root => Lines(root)[0]!.AsObject()["UnexpectedLineField"] = true, "UnexpectedLineField"),
            ("桌台多余字段", root => Tables(root)[0]!.AsObject()["UnexpectedTableField"] = "y", "UnexpectedTableField"),
            ("备注多余字段/非法语言键", root => Payload(root)["Remark"]!.AsObject()["ja-JP"] = "x", "ja-JP"),
        };

        foreach (var (name, mutate, extraField) in cases)
        {
            var root = BuildEvent(Guid.NewGuid(), refs);
            mutate(root);

            var (status, body) = await PostEventAsync(host, root.ToJsonString());
            Assert.True(status == HttpStatusCode.BadRequest, $"{name} 应返回 400，实际 {(int)status}");
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Contains(extraField, error.Reason, StringComparison.Ordinal);
        }

        // 非法类型（Qty 传字符串）同样拒收
        var wrongType = BuildEvent(Guid.NewGuid(), refs);
        Lines(wrongType)[0]!.AsObject()["Qty"] = "2";
        var (wrongTypeStatus, wrongTypeBody) = await PostEventAsync(host, wrongType.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, wrongTypeStatus);
        Assert.Equal("VALIDATION_FAILED", KdsApiTestHost.Parse<ApiError>(wrongTypeBody).ErrorCode);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215001"));
    }

    [Fact]
    public async Task Business_guards_reject_gift_overflow_occupied_table_and_unknown_event_type()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // 赠菜份数超过整行份数 → GIFT_QTY_EXCEEDS_QTY（400）
        var giftRoot = BuildEvent(Guid.NewGuid(), refs);
        Lines(giftRoot)[0]!.AsObject()["GiftQty"] = 3;
        var (giftStatus, giftBody) = await PostEventAsync(host, giftRoot.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, giftStatus);
        Assert.Equal("GIFT_QTY_EXCEEDS_QTY", KdsApiTestHost.Parse<ApiError>(giftBody).ErrorCode);

        // 叠台：演示订单占用 ka001，不声明拼桌 → TABLE_OCCUPIED（409）
        var occupiedRoot = BuildEvent(Guid.NewGuid(), refs, tableCode: "ka001", tableId: refs.OccupiedTableId, posOrderNo: "T20261215002");
        var (occupiedStatus, occupiedBody) = await PostEventAsync(host, occupiedRoot.ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, occupiedStatus);
        Assert.Equal("TABLE_OCCUPIED", KdsApiTestHost.Parse<ApiError>(occupiedBody).ErrorCode);

        // 显式声明拼桌 → 允许新建关联
        var sharedRoot = BuildEvent(Guid.NewGuid(), refs, tableCode: "ka001", tableId: refs.OccupiedTableId, posOrderNo: "T20261215003");
        Payload(sharedRoot)["IsSharedTable"] = true;
        var (sharedStatus, sharedBody) = await PostEventAsync(host, sharedRoot.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, sharedStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(sharedBody).ErrorCode);

        // 非 Order.Create 事件：本卡未承接，校验拒收（4xx），不落单
        var unknownRoot = BuildEvent(Guid.NewGuid(), refs, posOrderNo: "T20261215004");
        unknownRoot["EventType"] = "Order.Update";
        var (unknownStatus, unknownBody) = await PostEventAsync(host, unknownRoot.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, unknownStatus);
        Assert.Equal("VALIDATION_FAILED", KdsApiTestHost.Parse<ApiError>(unknownBody).ErrorCode);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215001"));
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215002"));
        Assert.Equal(1, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215003"));
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215004"));
    }

    [Fact]
    public async Task Order_create_with_empty_tables_array_is_accepted_as_no_table()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var eventId = Guid.NewGuid();
        var root = BuildEvent(eventId, refs, posOrderNo: "T20261215011");
        Payload(root)["Tables"] = new JsonArray();

        var (status, body) = await PostEventAsync(host, root.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("T20261215011", response.PosOrderNo);
        Assert.Equal(2, response.DetailCount);

        await using var db = host.CreateDbContext();
        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
        Assert.Null(header.TableUids);

        var relations = await db.OrderTableRels
            .AsNoTracking()
            .Where(relation => relation.OrderId == response.OrderId)
            .ToListAsync();
        Assert.DoesNotContain(relations, relation => relation.TableId != Guid.Empty);

        var details = await db.OrderDetails
            .AsNoTracking()
            .Where(detail => detail.OrderId == response.OrderId)
            .ToListAsync();
        Assert.Equal(2, details.Count);
        Assert.All(details, detail =>
        {
            Assert.Equal(Guid.Empty, detail.TableId);
            Assert.Equal(string.Empty, detail.TableNo);
            Assert.True(detail.Qty > 0m);
        });
    }

    [Fact]
    public async Task Order_create_with_blank_table_id_and_code_is_accepted_as_no_table()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var eventId = Guid.NewGuid();
        var root = BuildEvent(eventId, refs, posOrderNo: "T20261215012");
        Payload(root)["Tables"] = new JsonArray(
            new JsonObject
            {
                ["TableId"] = "",
                ["TableCode"] = "",
            });

        var (status, body) = await PostEventAsync(host, root.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("T20261215012", response.PosOrderNo);
        Assert.Equal(2, response.DetailCount);

        await using var db = host.CreateDbContext();
        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
        Assert.Null(header.TableUids);

        var relations = await db.OrderTableRels
            .AsNoTracking()
            .Where(relation => relation.OrderId == response.OrderId)
            .ToListAsync();
        Assert.DoesNotContain(relations, relation => relation.TableId != Guid.Empty);

        var details = await db.OrderDetails
            .AsNoTracking()
            .Where(detail => detail.OrderId == response.OrderId)
            .ToListAsync();
        Assert.Equal(2, details.Count);
        Assert.All(details, detail =>
        {
            Assert.Equal(Guid.Empty, detail.TableId);
            Assert.Equal(string.Empty, detail.TableNo);
        });
    }

    [Fact]
    public async Task Order_create_for_archived_pos_order_no_returns_404_order_archived_without_inserting()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // 先下一张正常单，再把主库该行置为 Archived（主库存在同单号归档行）
        var (firstStatus, firstBody) = await PostEventAsync(host, BuildEvent(Guid.NewGuid(), refs).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        var first = KdsApiTestHost.Parse<PosEventResponse>(firstBody);
        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.SingleAsync(order => order.OrderId == first.OrderId);
            header.OrderStatus = OrderStatus.Archived;
            await db.SaveChangesAsync();
        }

        // 补推甄别 E1：同 PosOrderNo 命中主库归档行 + 新 EventId → 404 ORDER_NOT_FOUND（Reason=OrderArchived），不 500
        var resendEventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(host, BuildEvent(resendEventId, refs).ToJsonString());

        Assert.Equal(HttpStatusCode.NotFound, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("ORDER_NOT_FOUND", error.ErrorCode);
        Assert.Contains("OrderArchived", error.Reason, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(error.ErrorMessage));

        await using (var verifyDb = host.CreateDbContext())
        {
            // 不新增订单（仍只有 1 张），归档行状态不被改写
            Assert.Equal(1, await verifyDb.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215001"));
            var archived = await verifyDb.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == first.OrderId);
            Assert.Equal(OrderStatus.Archived, archived.OrderStatus);

            // 失败路径入队 Error 回执：ErrorCode=ORDER_NOT_FOUND、Payload.EventId=原事件 EventId
            var receipt = await verifyDb.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Error");
            Assert.StartsWith($"Error:{resendEventId:N}:ORDER_NOT_FOUND:", receipt.IdempotencyKey, StringComparison.Ordinal);
            using var receiptPayload = JsonDocument.Parse(receipt.Payload);
            Assert.Equal("ORDER_NOT_FOUND", receiptPayload.RootElement.GetProperty("ErrorCode").GetString());
            Assert.Equal(resendEventId, receiptPayload.RootElement.GetProperty("EventId").GetGuid());
            Assert.Contains("OrderArchived", receiptPayload.RootElement.GetProperty("ErrorMessage").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Order_create_for_archived_pos_order_no_reports_order_archived_even_when_create_time_is_too_old()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        var (firstStatus, firstBody) = await PostEventAsync(host, BuildEvent(Guid.NewGuid(), refs).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        var first = KdsApiTestHost.Parse<PosEventResponse>(firstBody);
        await using (var archiveDb = host.CreateDbContext())
        {
            var header = await archiveDb.OrderHeaders.SingleAsync(order => order.OrderId == first.OrderId);
            header.OrderStatus = OrderStatus.Archived;
            await archiveDb.SaveChangesAsync();
        }

        // 归档行重放通常也是老单：E1（归档）优先于 E2（超龄），仍报 OrderArchived
        var resendEventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildEvent(resendEventId, refs, orderCreateTime: DateTimeOffset.Now.AddHours(-97)).ToJsonString());

        Assert.Equal(HttpStatusCode.NotFound, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("ORDER_NOT_FOUND", error.ErrorCode);
        Assert.Contains("OrderArchived", error.Reason, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        Assert.Equal(1, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215001"));
    }

    [Theory]
    [InlineData(-96.1)]
    [InlineData(-97.0)]
    public async Task Order_create_older_than_96_hours_is_rejected_with_404_order_too_old_and_writes_nothing(double hoursAgo)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var eventId = Guid.NewGuid();

        // 基线行数（种子库自带演示订单，按「前后不变」断言更稳）
        int headerCount;
        int detailCount;
        int relCount;
        int operationCount;
        await using (var before = host.CreateDbContext())
        {
            headerCount = await before.OrderHeaders.AsNoTracking().CountAsync();
            detailCount = await before.OrderDetails.AsNoTracking().CountAsync();
            relCount = await before.OrderTableRels.AsNoTracking().CountAsync();
            operationCount = await before.OperationLogs.AsNoTracking().CountAsync();
        }

        var (status, body) = await PostEventAsync(
            host,
            BuildEvent(
                eventId,
                refs,
                posOrderNo: "T20261215021",
                orderCreateTime: DateTimeOffset.Now.AddHours(hoursAgo)).ToJsonString());

        Assert.Equal(HttpStatusCode.NotFound, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("ORDER_NOT_FOUND", error.ErrorCode);
        Assert.Contains("OrderTooOld", error.Reason, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        // 不建单：Header / Detail / TableRel / OperationLog / EventLog 一律不落
        Assert.Equal(headerCount, await db.OrderHeaders.AsNoTracking().CountAsync());
        Assert.Equal(detailCount, await db.OrderDetails.AsNoTracking().CountAsync());
        Assert.Equal(relCount, await db.OrderTableRels.AsNoTracking().CountAsync());
        Assert.Equal(operationCount, await db.OperationLogs.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215021"));
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));

        // 失败路径入队 Error 回执：ErrorCode=ORDER_NOT_FOUND、Payload.EventId=原事件 EventId
        var receipt = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Error");
        Assert.StartsWith($"Error:{eventId:N}:ORDER_NOT_FOUND:", receipt.IdempotencyKey, StringComparison.Ordinal);
        using var receiptPayload = JsonDocument.Parse(receipt.Payload);
        Assert.Equal("ORDER_NOT_FOUND", receiptPayload.RootElement.GetProperty("ErrorCode").GetString());
        Assert.Equal(eventId, receiptPayload.RootElement.GetProperty("EventId").GetGuid());
        Assert.Contains("OrderTooOld", receiptPayload.RootElement.GetProperty("ErrorMessage").GetString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(-95.9)]
    [InlineData(-95.0)]
    public async Task Order_create_within_96_hours_is_accepted(double hoursAgo)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var eventId = Guid.NewGuid();
        var orderCreateTime = DateTimeOffset.Now.AddHours(hoursAgo);

        var (status, body) = await PostEventAsync(
            host,
            BuildEvent(
                eventId,
                refs,
                posOrderNo: "T20261215022",
                orderCreateTime: orderCreateTime).ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("T20261215022", response.PosOrderNo);

        await using var db = host.CreateDbContext();
        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
        Assert.Equal(OrderStatus.Normal, header.OrderStatus);
        Assert.Equal(orderCreateTime.ToUnixTimeSeconds(), header.OrderCreateTime.ToUnixTimeSeconds());
        Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Error"));
    }

    [Fact]
    public async Task Duplicate_event_id_replay_is_idempotent_before_archived_and_too_old_guards()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var eventId = Guid.NewGuid();
        var json = BuildEvent(eventId, refs).ToJsonString();

        var (firstStatus, firstBody) = await PostEventAsync(host, json);
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        // 归档该单（E1 条件成立）后同 EventId 原报文重投 → 先命中幂等返回首次结果（200 OK），不因 E1 改写成 404
        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.SingleAsync(order => order.PosOrderNo == "T20261215001");
            header.OrderStatus = OrderStatus.Archived;
            await db.SaveChangesAsync();
        }

        var (replayStatus, replayBody) = await PostEventAsync(host, json);
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(firstBody, replayBody);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(replayBody).ErrorCode);

        await using (var verifyDb = host.CreateDbContext())
        {
            Assert.Equal(1, await verifyDb.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215001"));
            Assert.Equal(1, await verifyDb.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(0, await verifyDb.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Error"));
        }
    }

    [Fact]
    public async Task Too_old_order_create_duplicate_event_id_keeps_returning_order_too_old_without_creating_anything()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var eventId = Guid.NewGuid();
        var json = BuildEvent(
            eventId,
            refs,
            posOrderNo: "T20261215023",
            orderCreateTime: DateTimeOffset.Now.AddHours(-97)).ToJsonString();

        var (firstStatus, firstBody) = await PostEventAsync(host, json);
        var (secondStatus, secondBody) = await PostEventAsync(host, json);

        Assert.Equal(HttpStatusCode.NotFound, firstStatus);
        Assert.Equal(HttpStatusCode.NotFound, secondStatus);
        Assert.Equal(firstBody, secondBody);
        var error = KdsApiTestHost.Parse<ApiError>(secondBody);
        Assert.Equal("ORDER_NOT_FOUND", error.ErrorCode);
        Assert.Contains("OrderTooOld", error.Reason, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261215023"));
        var receipts = await db.OutboxMessages.AsNoTracking().Where(row => row.EventType == "Error").ToListAsync();
        Assert.Equal(2, receipts.Count);
        Assert.All(
            receipts,
            receipt => Assert.StartsWith(
                $"Error:{eventId:N}:ORDER_NOT_FOUND:",
                receipt.IdempotencyKey,
                StringComparison.Ordinal));
    }

    private static async Task<SeedRefs> LoadRefsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
        var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003");
        var occupiedTable = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka001");
        var dish = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_kungpao");
        var terminal = await db.TerminalConfigs.AsNoTracking().SingleAsync(item => item.TerminalCode == "SCR-PREP-01");

        return new SeedRefs(
            store.StoreId,
            table.Uid,
            occupiedTable.Uid,
            dish.Uid,
            terminal.Uid,
            table.TableCode);
    }

    private static string ToIso(DateTimeOffset value) =>
        value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private static JsonObject BuildEvent(
        Guid eventId,
        SeedRefs refs,
        string posOrderNo = "T20261215001",
        string? tableCode = null,
        Guid? tableId = null,
        DateTimeOffset? orderCreateTime = null)
    {
        var resolvedTableId = tableId ?? refs.TableId;
        var resolvedTableCode = tableCode ?? refs.TableCode;

        // OrderCreateTime 必须落在接收时刻 96h 内（补推甄别 E2），默认取当前时刻前 1h；信封 Timestamp 保持原固定值。
        var createTimeIso = ToIso(orderCreateTime ?? DateTimeOffset.Now.AddHours(-1));

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = "2026-12-15T10:30:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 4,
                ["OrderCreateTime"] = createTimeIso,
                ["IsSharedTable"] = false,
                ["Remark"] = new JsonObject { ["zh-CN"] = "客人过生日" },
                ["Tables"] = new JsonArray(
                    new JsonObject
                    {
                        ["TableId"] = resolvedTableId.ToString("D"),
                        ["TableCode"] = resolvedTableCode,
                        ["SortOrder"] = 2,
                        ["AreaName"] = "一楼大厅",
                    }),
                ["Lines"] = new JsonArray(
                    new JsonObject
                    {
                        ["LineNo"] = 1,
                        ["ItemCode"] = "d_kungpao",
                        ["DishName"] = "宫保鸡丁",
                        ["Spec"] = "标准",
                        ["Taste"] = "少辣",
                        ["Method"] = "爆炒",
                        ["Qty"] = 2,
                        ["IsGift"] = false,
                        ["GiftQty"] = 0,
                        ["SpecialFlags"] = new JsonArray("Allergy-Peanut"),
                    },
                    new JsonObject
                    {
                        ["LineNo"] = 2,
                        ["ItemCode"] = "d_kungpao",
                        ["DishName"] = "宫保鸡丁",
                        ["Qty"] = 1,
                        ["GiftQty"] = 1,
                    }),
            },
        };
    }

    private static JsonObject Payload(JsonObject root) => root["Payload"]!.AsObject();

    private static JsonArray Lines(JsonObject root) => Payload(root)["Lines"]!.AsArray();

    private static JsonArray Tables(JsonObject root) => Payload(root)["Tables"]!.AsArray();

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed record SeedRefs(
        string StoreId,
        Guid TableId,
        Guid OccupiedTableId,
        Guid DishId,
        Guid PrepTerminalId,
        string TableCode);
}
