namespace Kds.Api.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

/// <summary>
/// 管理端出站触发端点（OBS-2）契约测试：报损 / 沽清 / 做不了 / 跨日清理 → Outbox 回执，
/// 以及 Heartbeat 定时入队与 PosEventService 失败入队 Error。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子），断言一律看接口响应 + <c>OutboxMessage</c> 表 + 业务表，
/// 不 mock 自证；每条用例独立临时库。
/// </remarks>
public sealed class AdminOutboxEndpointsTests
{
    private const string CookScreenCode = "SCR-COOK-01";

    [Fact]
    public async Task Void_endpoint_updates_detail_and_enqueues_item_void_receipt()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (terminalId, screen) = await ResolveScreenAsync(host, CookScreenCode);
        var target = screen.Details.First(row => row.Qty > 1m);

        // 先划单 1 份让该行有已完成份数（报损不变量 VoidQty ≤ CompletedQty − 已报损）
        var (bumpStatus, bumpRaw) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(target.DetailId, target.Stage, 1m, target.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, bumpStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<BumpResponse>(bumpRaw).ErrorCode);

        var (status, raw) = await host.PostAsync("/api/Admin/voids", new AdminVoidRequest
        {
            DetailId = target.DetailId,
            VoidQty = 1m,
            VoidReasonCode = 40,
            VoidRemark = "打翻掉落",
            VoidedBy = "张师傅",
        });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminOutboxResponse>(raw);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.Void", response.EventType);
        Assert.Equal(target.DetailId, response.DetailId);
        Assert.NotEqual(Guid.Empty, response.OutboxUid);
        Assert.StartsWith("Item.Void:", response.IdempotencyKey, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Item.Void");
        Assert.Equal(response.OutboxUid, message.Uid);
        Assert.Equal(response.IdempotencyKey, message.IdempotencyKey);
        Assert.Equal("Pending", message.Status);
        Assert.StartsWith($"Item.Void:{target.DetailId}:", message.IdempotencyKey, StringComparison.Ordinal);

        using (var payload = JsonDocument.Parse(message.Payload))
        {
            var root = payload.RootElement;
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("PosOrderNo").GetString()));
            Assert.Equal(target.LineNo, root.GetProperty("LineNo").GetInt32());
            Assert.Equal(target.DetailId, root.GetProperty("DetailId").GetGuid());
            Assert.Equal(1m, root.GetProperty("VoidQty").GetDecimal());
            Assert.Equal(40, root.GetProperty("VoidReasonCode").GetInt32());
            Assert.Equal("打翻掉落", root.GetProperty("VoidRemark").GetString());
            Assert.Equal("张师傅", root.GetProperty("VoidedBy").GetString());
            Assert.True(root.GetProperty("VoidedAt").GetDateTimeOffset() > DateTimeOffset.MinValue);
        }

        var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == target.DetailId);
        Assert.Equal(1m, detail.VoidQty);
        Assert.Equal(40, detail.VoidReasonCode);
        Assert.Equal("打翻掉落", detail.VoidRemark);
        Assert.Equal("张师傅", detail.VoidBy);
        Assert.NotNull(detail.VoidAt);

        // 超出可报损份数 → 409 VOID_EXCEEDS_COMPLETED，不新增回执
        var (exceedStatus, exceedRaw) = await host.PostAsync("/api/Admin/voids", new AdminVoidRequest
        {
            DetailId = target.DetailId,
            VoidQty = 1m,
            VoidReasonCode = 40,
        });
        Assert.Equal(HttpStatusCode.Conflict, exceedStatus);
        Assert.Equal("VOID_EXCEEDS_COMPLETED", KdsApiTestHost.Parse<ApiError>(exceedRaw).ErrorCode);
        Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.Void"));
    }

    [Fact]
    public async Task SoldOut_endpoint_enqueues_sold_out_request_and_follows_store_mode()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        Guid dishId;
        string itemCode;
        await using (var db = host.CreateDbContext())
        {
            var dish = await db.DishItems.AsNoTracking()
                .Where(item => !item.IsDeleted && item.IsEnabled)
                .OrderBy(item => item.Uid)
                .FirstAsync();
            dishId = dish.Uid;
            itemCode = dish.ItemCode;
        }

        // 默认门店 SoldOutMode=PosConfirm → Requested + Mode=Request
        var (status, raw) = await host.PostAsync("/api/Admin/soldouts", new AdminSoldOutRequest
        {
            Items = [new AdminSoldOutItem { DishItemId = dishId, SoldOutType = "UntilManual" }],
            ReasonCode = 10,
            Remark = "食材售罄",
            RequestedBy = "COOK-01",
        });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminOutboxResponse>(raw);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.SoldOutRequest", response.EventType);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking()
                .SingleAsync(row => row.EventType == "Item.SoldOutRequest");
            Assert.Equal(response.OutboxUid, message.Uid);

            using var payload = JsonDocument.Parse(message.Payload);
            var root = payload.RootElement;
            Assert.Equal("Request", root.GetProperty("Mode").GetString());
            Assert.Equal(10, root.GetProperty("ReasonCode").GetInt32());
            Assert.Equal("食材售罄", root.GetProperty("Remark").GetString());
            Assert.Equal("COOK-01", root.GetProperty("RequestedBy").GetString());
            var item = root.GetProperty("Items")[0];
            Assert.Equal(dishId, item.GetProperty("Target").GetProperty("DishItemId").GetGuid());
            Assert.Equal(itemCode, item.GetProperty("Target").GetProperty("ItemCode").GetString());

            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.DishItemId == dishId);
            Assert.Equal("Requested", log.Status);
            Assert.Equal(10, log.ReasonCode);
            Assert.Equal("Admin", log.RequestedFrom);
            Assert.Equal("COOK-01", log.RequestedBy);

            var dish = await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId);
            Assert.False(dish.IsSoldOut);
        }

        // 切到 KdsDirect → Notify + 本地生效（SoldOutLog=Active、DishItem.IsSoldOut=true）
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.FirstAsync();
            store.SoldOutMode = "KdsDirect";
            await db.SaveChangesAsync();
        }

        var (directStatus, directRaw) = await host.PostAsync("/api/Admin/soldouts", new AdminSoldOutRequest
        {
            Items = [new AdminSoldOutItem { ItemCode = itemCode }],
            RequestedBy = "COOK-02",
        });
        Assert.Equal(HttpStatusCode.OK, directStatus);
        Assert.Equal("Item.SoldOutRequest", KdsApiTestHost.Parse<AdminOutboxResponse>(directRaw).EventType);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking()
                .Where(row => row.EventType == "Item.SoldOutRequest")
                .OrderBy(row => row.Uid)
                .ToListAsync();
            Assert.Equal(2, message.Count);
            var direct = message.Single(row => row.Payload.Contains("\"Mode\":\"Notify\"", StringComparison.Ordinal));
            using (var payload = JsonDocument.Parse(direct.Payload))
            {
                Assert.Equal("Notify", payload.RootElement.GetProperty("Mode").GetString());
            }

            Assert.Contains(
                await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync(),
                row => row.Status == "Active");
            var dish = await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId);
            Assert.True(dish.IsSoldOut);
        }

        // PosOnly → 拒绝 SOLD_OUT_POS_ONLY，不写记录
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.FirstAsync();
            store.SoldOutMode = "PosOnly";
            await db.SaveChangesAsync();
        }

        var (posOnlyStatus, posOnlyRaw) = await host.PostAsync("/api/Admin/soldouts", new AdminSoldOutRequest
        {
            Items = [new AdminSoldOutItem { DishItemId = dishId }],
        });
        Assert.Equal(HttpStatusCode.Conflict, posOnlyStatus);
        Assert.Equal("SOLD_OUT_POS_ONLY", KdsApiTestHost.Parse<ApiError>(posOnlyRaw).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(2, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
            Assert.Equal(2, await db.SoldOutLogs.AsNoTracking().CountAsync(row => row.DishItemId == dishId));
        }
    }

    [Fact]
    public async Task UnableToCook_endpoint_enqueues_receipt_without_changing_quantities()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        OrderHeader header;
        OrderDetail detail;
        await using (var db = host.CreateDbContext())
        {
            header = await db.OrderHeaders.AsNoTracking()
                .Where(order => !order.IsDeleted && order.OrderStatus != OrderStatus.Archived)
                .OrderBy(order => order.OrderId)
                .FirstAsync();
            detail = await db.OrderDetails.AsNoTracking()
                .Where(row => row.OrderId == header.OrderId && !row.IsDeleted && row.WorkflowStage == WorkflowStage.Cook)
                .OrderBy(row => row.LineNo)
                .FirstAsync();
        }

        var (status, raw) = await host.PostAsync("/api/Admin/unable-to-cook", new AdminUnableToCookRequest
        {
            PosOrderNo = header.PosOrderNo,
            LineNo = detail.LineNo,
            Reason = "鲈鱼已售完",
            RequestedBy = "COOK-01",
        });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminOutboxResponse>(raw);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Item.UnableToCook", response.EventType);
        Assert.Equal(detail.DetailId, response.DetailId);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking()
                .SingleAsync(row => row.EventType == "Item.UnableToCook");
            Assert.Equal(response.OutboxUid, message.Uid);

            using var payload = JsonDocument.Parse(message.Payload);
            var root = payload.RootElement;
            Assert.Equal(header.PosOrderNo, root.GetProperty("PosOrderNo").GetString());
            Assert.Equal(detail.LineNo, root.GetProperty("LineNo").GetInt32());
            Assert.Equal(detail.DetailId, root.GetProperty("DetailId").GetGuid());
            Assert.Equal("鲈鱼已售完", root.GetProperty("Reason").GetString());
            Assert.Equal("COOK-01", root.GetProperty("RequestedBy").GetString());
            Assert.True(root.GetProperty("RequestedAt").GetDateTimeOffset() > DateTimeOffset.MinValue);

            // KDS 绝不自行改数量（PRD 08 §10.4 / §4.7.2）
            var after = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detail.DetailId);
            Assert.Equal(detail.Qty, after.Qty);
            Assert.Equal(detail.CompletedQty, after.CompletedQty);
            Assert.Equal(detail.CancelledQty, after.CancelledQty);
            Assert.Equal(detail.Version, after.Version);
        }

        // 缺 Reason → 400 VALIDATION_FAILED，不入队
        var (badStatus, badRaw) = await host.PostAsync("/api/Admin/unable-to-cook", new AdminUnableToCookRequest
        {
            DetailId = detail.DetailId,
            Reason = " ",
        });
        Assert.Equal(HttpStatusCode.BadRequest, badStatus);
        Assert.Equal("VALIDATION_FAILED", KdsApiTestHost.Parse<ApiError>(badRaw).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.UnableToCook"));
        }
    }

    [Fact]
    public async Task CrossDay_close_marks_lines_closed_and_enqueues_full_cancel_receipt()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        OrderHeader header;
        OrderDetail detail;
        await using (var db = host.CreateDbContext())
        {
            header = await db.OrderHeaders.AsNoTracking()
                .Where(order => !order.IsDeleted && order.OrderStatus != OrderStatus.Archived)
                .OrderBy(order => order.OrderId)
                .FirstAsync();
            detail = await db.OrderDetails
                .Where(row => row.OrderId == header.OrderId && !row.IsDeleted)
                .OrderBy(row => row.LineNo)
                .FirstAsync();

            // 模拟跨营业日未完成（BusinessDate 早于当前营业日）
            detail.BusinessDate = DateOnly.FromDateTime(DateTime.Today).AddDays(-2);
            detail.IsCrossDay = true;
            detail.CrossDayDays = 2;
            await db.SaveChangesAsync();
        }

        var remaining = detail.Qty - detail.CancelledQty - detail.CompletedQty;
        var (status, raw) = await host.PostAsync("/api/Admin/crossday/close", new AdminCrossDayCloseRequest
        {
            DetailIds = [detail.DetailId],
            ClosedBy = "店长",
        });

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<AdminCrossDayCloseResponse>(raw);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(1, response.ClosedCount);
        Assert.Equal([detail.DetailId], response.DetailIds);
        var outboxUid = Assert.Single(response.OutboxUids);

        await using (var db = host.CreateDbContext())
        {
            var message = await db.OutboxMessages.AsNoTracking()
                .SingleAsync(row => row.EventType == "Item.Cancelled");
            Assert.Equal(outboxUid, message.Uid);
            Assert.StartsWith($"Item.Cancelled:{detail.DetailId}:", message.IdempotencyKey, StringComparison.Ordinal);

            using var payload = JsonDocument.Parse(message.Payload);
            var root = payload.RootElement;
            Assert.Equal(header.PosOrderNo, root.GetProperty("PosOrderNo").GetString());
            Assert.Equal(detail.LineNo, root.GetProperty("LineNo").GetInt32());
            Assert.Equal(remaining, root.GetProperty("CancelledQty").GetDecimal());
            Assert.Equal(detail.Qty, root.GetProperty("Qty").GetDecimal());
            Assert.Equal(0m, root.GetProperty("RemainingQty").GetDecimal());
            Assert.True(root.GetProperty("IsFullCancel").GetBoolean());
            Assert.Equal("CrossDayAutoClose", root.GetProperty("Source").GetString());
            Assert.Equal("跨日未完成自动清理", root.GetProperty("Reason").GetString());
            Assert.True(root.GetProperty("CancelledAt").GetDateTimeOffset() > DateTimeOffset.MinValue);

            var after = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == detail.DetailId);
            Assert.Equal(WorkflowStage.Closed, after.WorkflowStage);
            // 卡 7：管理端 HTTP 关闭恒 CrossDayManual（CrossDayAutoClose 仅自动策略/内部入参）
            Assert.Equal("CrossDayManual", after.ClosedReason);
            Assert.NotNull(after.ClosedAt);
            Assert.Equal(detail.CancelledQty + remaining, after.CancelledQty);
            Assert.Equal(detail.Version + 1, after.Version);

            var log = await db.OperationLogs.AsNoTracking()
                .SingleAsync(row => row.DetailId == detail.DetailId && row.Action == "CrossDayClose");
            Assert.Equal("店长", log.OperatorName);
            Assert.Equal(remaining, log.Qty);
        }

        // 幂等：再清一次已终态行 → 400 DetailNotActive，不新增回执
        var (againStatus, againRaw) = await host.PostAsync("/api/Admin/crossday/close", new AdminCrossDayCloseRequest
        {
            DetailIds = [detail.DetailId],
        });
        Assert.Equal(HttpStatusCode.BadRequest, againStatus);
        Assert.Equal("VALIDATION_FAILED", KdsApiTestHost.Parse<ApiError>(againRaw).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.Cancelled"));
        }
    }

    [Fact]
    public async Task Heartbeat_hosted_service_is_registered_and_enqueues_heartbeat_receipt()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var hosted = host.Services.GetServices<IHostedService>().OfType<HeartbeatHostedService>().ToList();
        Assert.Single(hosted);

        var service = host.Services.GetRequiredService<HeartbeatHostedService>();
        Assert.Equal(TimeSpan.FromSeconds(HeartbeatHostedService.DefaultIntervalSeconds), service.Interval);

        var now = DateTimeOffset.Now;
        var outboxUid = await service.EmitOnceAsync(now);
        Assert.NotNull(outboxUid);

        await using var db = host.CreateDbContext();
        var storeId = await db.StoreConfigs.AsNoTracking().Select(config => config.StoreId).FirstAsync();
        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Heartbeat");
        Assert.Equal(outboxUid, message.Uid);
        Assert.Equal("Pending", message.Status);
        Assert.StartsWith("Heartbeat:", message.IdempotencyKey, StringComparison.Ordinal);
        Assert.Matches(@"^Heartbeat:\d+:[0-9a-f]{32}$", message.IdempotencyKey);
        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal(storeId, root.GetProperty("StoreId").GetString());
        Assert.True(root.GetProperty("SentAt").GetDateTimeOffset() > DateTimeOffset.MinValue);
        Assert.Equal(0, root.GetProperty("PendingOutboxCount").GetInt32());
        Assert.True(root.GetProperty("DbHealthy").GetBoolean());
    }

    [Fact]
    public async Task Pos_event_service_enqueues_error_receipt_when_inbound_event_is_rejected()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        string storeId;
        await using (var db = host.CreateDbContext())
        {
            storeId = await db.StoreConfigs.AsNoTracking().Select(config => config.StoreId).FirstAsync();
        }

        var eventId = Guid.NewGuid();
        var json = $$"""
            {
              "EventId": "{{eventId:D}}",
              "EventType": "Order.Create",
              "PosSource": "SelfPos01",
              "StoreId": "{{storeId}}",
              "Timestamp": "{{DateTimeOffset.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture)}}",
              "ProtocolVersion": "1.0",
              "Payload": {}
            }
            """;

        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("VALIDATION_FAILED", KdsApiTestHost.Parse<ApiError>(raw).ErrorCode);

        await using var verifyDb = host.CreateDbContext();
        var message = await verifyDb.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Error");
        Assert.Equal("Pending", message.Status);
        Assert.StartsWith($"Error:{eventId:N}:VALIDATION_FAILED:", message.IdempotencyKey, StringComparison.Ordinal);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal(eventId, root.GetProperty("EventId").GetGuid());
        Assert.Equal("VALIDATION_FAILED", root.GetProperty("ErrorCode").GetString());
        var errorMessage = root.GetProperty("ErrorMessage").GetString();
        Assert.False(string.IsNullOrWhiteSpace(errorMessage));
        Assert.True(errorMessage!.Length <= 500, "ErrorMessage 不得超过 schema maxLength 500");
    }

    private static async Task<(Guid TerminalId, ActiveItemsResponse Screen)> ResolveScreenAsync(
        KdsApiTestHost host,
        string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var terminal = terminals.Items.Single(item => item.TerminalCode == terminalCode);
        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminal.Uid}/ActiveItems");
        return (terminal.Uid, screen);
    }
}
