namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kds.Api;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

/// <summary>
/// 限量扣减 + 定时恢复（设计 <c>docs/Design/sold-out-void.md</c> §8 / §12 B26–B29、B50–B53）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite）：限量扣减挂点经 <c>POST /api/Pos/Events</c>（<c>Order.Create</c> /
/// <c>Order.Update</c> / <c>Item.Remove</c> / <c>Item.SoldOut</c>）验证；定时恢复/跨日失效直调
/// <see cref="SoldOutExpiryHostedService.EmitOnceAsync"/>（确定性时钟，不依赖等待）。
/// </remarks>
public sealed class SoldOutExpiryTests
{
    private const string KungPao = "d_kungpao";
    private const string Rice = "d_rice";
    private const string WaterFish = "d_waterfish";
    private const string Cauliflower = "d_cauliflower";

    // ── B26 ★ 限量扣减 + 自动沽清 ─────────────────────────────────────────────

    [Fact]
    public async Task B26_LimitedQty_DeductsPerOrder_CrossesOnSecond_ThirdNotCappedNorEnqueued()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var logUid = await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 2m;
            log.SoldQty = 0m;
            log.ReasonCode = 10;
            log.RequestedFrom = "Admin";
        });

        // 第 1 份：SoldQty=1，未跨线 → 不沽清、不入队、无告警
        var first = await CreateOrderAsync(host, refs, "T20261227001", Line(1, 1m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(1m, log.SoldQty);
            Assert.Equal("Active", log.Status);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == first.EventId)).ErrorCode);
        }

        // 第 2 份：跨线 → SoldQty=2、IsSoldOut=true（PosEvent:LimitReached）+ 入队 1 条 Item.SoldOutRequest(Mode=Notify)
        var second = await CreateOrderAsync(host, refs, "T20261227002", Line(1, 1m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(2m, log.SoldQty);
            Assert.Equal("Active", log.Status);
            var dish = await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId);
            Assert.True(dish.IsSoldOut);
            Assert.Equal("PosEvent:LimitReached", dish.UpdatedBy);

            var message = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Item.SoldOutRequest");
            Assert.Equal("Pending", message.Status);
            Assert.StartsWith("Item.SoldOutRequest:d_kungpao:", message.IdempotencyKey, StringComparison.Ordinal);
            using var payload = JsonDocument.Parse(message.Payload);
            var root = payload.RootElement;
            Assert.Equal("Notify", root.GetProperty("Mode").GetString());
            var entry = Assert.Single(root.GetProperty("Items").EnumerateArray());
            Assert.Equal(dishId, entry.GetProperty("Target").GetProperty("DishItemId").GetGuid());
            Assert.Equal(KungPao, entry.GetProperty("Target").GetProperty("ItemCode").GetString());
            Assert.Equal("LimitedQty", entry.GetProperty("SoldOutType").GetString());
            Assert.Equal(2m, entry.GetProperty("LimitQty").GetDecimal());
            Assert.Equal(10, root.GetProperty("ReasonCode").GetInt32());
            Assert.False(root.TryGetProperty("Remark", out _));
            Assert.False(root.TryGetProperty("RequestedBy", out _));
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == second.EventId)).ErrorCode);
        }

        // 投影已重载：屏上行 IsSoldOut=true（红线 1：读快照）
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetDish(dishId, out var dishState));
        Assert.True(dishState.IsSoldOut);
        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = Assert.Single(active.Details, item => item.DetailId == first.DetailIds[0]);
        Assert.True(row.IsSoldOut);

        // 第 3 份：不封顶 SoldQty=3、不再入队；下单时已沽清 → EventLog 记 ITEM_SOLDOUT 告警
        var third = await CreateOrderAsync(host, refs, "T20261227003", Line(1, 1m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(3m, log.SoldQty);
            Assert.Equal("Active", log.Status);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == third.EventId);
            Assert.Equal("ITEM_SOLDOUT", eventLog.ErrorCode);
        }
    }

    // ── B26 补：Order.Update 只算新增明细；改既有行数量不重复扣 ─────────────────

    [Fact]
    public async Task B26b_OrderUpdate_DeductsAddedLinesOnly_ExistingQtyChangeDoesNotDeduct()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var logUid = await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 2m;
            log.SoldQty = 0m;
            log.RequestedFrom = "Admin";
        });

        // 先下别的菜（不扣）
        await CreateOrderAsync(host, refs, "T20261227011", Line(1, 1m, "米饭", Rice));

        // 加菜新增行 → 扣 1 份
        var added = await UpdateOrderAsync(host, refs, "T20261227011", Line(2, 1m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(1m, log.SoldQty);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == added.EventId)).ErrorCode);
        }

        // 改既有行数量 1 → 2：只算新增明细，不重复扣
        await UpdateOrderAsync(host, refs, "T20261227011", Line(2, 2m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(1m, log.SoldQty);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        // 再加一行（新增）→ 跨线
        await UpdateOrderAsync(host, refs, "T20261227011", Line(3, 1m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(2m, log.SoldQty);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
        }
    }

    // ── B26 补：限量含赠菜 ───────────────────────────────────────────────────

    [Fact]
    public async Task B26c_LimitedQty_CountsGiftQtyWithinOrderedQty()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var logUid = await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 2m;
            log.SoldQty = 0m;
            log.RequestedFrom = "Admin";
        });

        // 赠菜 2 份（Qty=2, GiftQty=2, IsGift=true）→ 下单即占配额，直接跨线
        await CreateOrderAsync(host, refs, "T20261227021", Line(1, 2m, "宫保鸡丁", KungPao, giftQty: 2m));

        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(2m, log.SoldQty);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
        }
    }

    // ── 能力位 / 模式降级：PosOnly 仍本地扣减与沽清，但不入队 ──────────────────

    [Fact]
    public async Task PosOnly_mode_StillDeductsLocally_WithoutEnqueue()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(x => x.Uid).FirstAsync();
            store.SoldOutMode = "PosOnly";
            await db.SaveChangesAsync();
        }

        var logUid = await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 1m;
            log.SoldQty = 0m;
            log.RequestedFrom = "Admin";
        });

        var created = await CreateOrderAsync(host, refs, "T20261227031", Line(1, 1m, "宫保鸡丁", KungPao));

        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(1m, log.SoldQty);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == created.EventId)).ErrorCode);
        }
    }

    [Fact]
    public async Task SupportsSoldOut_false_StillDeductsLocally_WithoutEnqueue()
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "appsettings.json"),
                """
                {
                  "Kds": {
                    "Pos": {
                      "Capabilities": {
                        "SupportsUnableToCook": true,
                        "SupportsSoldOut": false
                      }
                    }
                  }
                }
                """);
            var options = new KdsApiOptions
            {
                ConnectionString = "Data Source=" + Path.Combine(directory, "kds.db"),
                DatabaseProvider = KdsApiOptions.ProviderSqlite,
                StoreId = "123",
                Port = 0,
                UseWindowsService = false,
                SeedDemoOrders = true,
                ServeStaticFiles = false,
                ContentRootPath = directory,
            };
            await using var app = KdsApiHost.Build(options);
            await KdsApiHost.InitializeAsync(app);

            Guid dishId;
            Guid tableId;
            string storeId;
            string tableCode;
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
                var store = await db.StoreConfigs.AsNoTracking().OrderBy(x => x.Uid).FirstAsync();
                storeId = store.StoreId;
                dishId = (await db.DishItems.AsNoTracking().SingleAsync(x => x.ItemCode == KungPao)).Uid;
                var table = await db.DiningTables.AsNoTracking().SingleAsync(x => x.TableCode == "ka003");
                tableId = table.Uid;
                tableCode = table.TableCode;
                db.SoldOutLogs.Add(NewLog(storeId, dishId, "宫保鸡丁", log =>
                {
                    log.Status = "Active";
                    log.SoldOutType = "LimitedQty";
                    log.LimitQty = 1m;
                    log.SoldQty = 0m;
                    log.RequestedFrom = "Admin";
                }));
                await db.SaveChangesAsync();
            }

            var now = DateTimeOffset.Now;
            var json = BuildCreateEvent(
                    Guid.NewGuid(),
                    storeId,
                    tableId,
                    tableCode,
                    "T20261227041",
                    Line(1, 1m, "宫保鸡丁", KungPao))
                .ToJsonString();

            await using (var scope = app.Services.CreateAsyncScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<PosEventService>();
                var outcome = await service.HandleAsync(json, now);
                Assert.True(outcome.IsSuccess, outcome.Error?.ToString());
            }

            await using (var scope = app.Services.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
                var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.DishItemId == dishId);
                Assert.Equal(1m, log.SoldQty);
                Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
                Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
            }
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    // ── B27 限量扣减退菜不回补 ───────────────────────────────────────────────

    [Fact]
    public async Task B27_ItemRemove_DoesNotRefundLimitedQty()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var logUid = await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 2m;
            log.SoldQty = 2m;
            log.RequestedFrom = "Admin";
        });
        await SetDishSoldOutAsync(host, dishId, true);

        await CreateOrderAsync(host, refs, "T20261227051", Line(1, 1m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            // 已耗尽：before(2) < Limit(2) 不成立 → 不跨线、不再入队；SoldQty 不封顶
            Assert.Equal(3m, (await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid)).SoldQty);
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
        }

        var (status, body) = await PostEventAsync(
            host,
            BuildRemoveEvent(Guid.NewGuid(), refs, "T20261227051", lineNo: 1, qty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(3m, log.SoldQty);
            Assert.Equal("Active", log.Status);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
        }
    }

    // ── B28 限量售罄后再恢复：新限量记录 SoldQty 从 0 计 ──────────────────────

    [Fact]
    public async Task B28_AfterRelease_NewLimitedLog_StartsSoldQtyFromZero()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var oldUid = await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 2m;
            log.SoldQty = 2m;
            log.RequestedFrom = "Admin";
        });
        await SetDishSoldOutAsync(host, dishId, true);

        // Release（恢复）：管理端 Release 写 Ended/Manual + IsSoldOut=false（本卡范围外，直写库模拟）
        var releasedAt = TruncateToSeconds(DateTimeOffset.Now);
        await using (var db = host.CreateDbContext())
        {
            var oldLog = await db.SoldOutLogs.SingleAsync(row => row.Uid == oldUid);
            oldLog.Status = "Ended";
            oldLog.EndReason = "Manual";
            oldLog.EndAt = releasedAt;
            oldLog.UpdatedAt = releasedAt;
            var dish = await db.DishItems.SingleAsync(row => row.Uid == dishId);
            dish.IsSoldOut = false;
            dish.UpdatedAt = releasedAt;
            dish.UpdatedBy = "Admin:Release";
            await db.SaveChangesAsync();
        }

        // 再发起新限量记录（SoldQty 从 0 计）
        var newUid = await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 2m;
            log.SoldQty = 0m;
            log.StartAt = releasedAt;
            log.RequestedFrom = "Admin";
        });

        await CreateOrderAsync(host, refs, "T20261227061", Line(1, 1m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            var newLog = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == newUid);
            var oldLog = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == oldUid);
            Assert.Equal(1m, newLog.SoldQty);
            Assert.Equal(2m, oldLog.SoldQty);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
        }

        await CreateOrderAsync(host, refs, "T20261227062", Line(1, 1m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            var newLog = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == newUid);
            Assert.Equal(2m, newLog.SoldQty);
            Assert.Equal("Active", newLog.Status);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            var outbox = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Item.SoldOutRequest");
            using var payload = JsonDocument.Parse(outbox.Payload);
            Assert.Equal(2m, payload.RootElement.GetProperty("Items")[0].GetProperty("LimitQty").GetDecimal());
        }
    }

    // ── B29 ★ 沽清中菜下单：接受 + EventLog ITEM_SOLDOUT + 不入队（UntilManual） ─

    [Fact]
    public async Task B29_OrderForSoldOutDish_IsAccepted_WithItemSoldOutWarning_NoEnqueueForUntilManual()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);

        // 先经入站 Active（UntilManual）让品项沽清
        var soldOutEventId = Guid.NewGuid();
        var (soStatus, soBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                soldOutEventId,
                refs,
                [SoldOutItem(KungPao, "Active", soldOutType: "UntilManual")],
                timestamp: Iso(DateTimeOffset.Now)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, soStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(soBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        // 沽清中菜下单 → 绝不拒单
        var created = await CreateOrderAsync(host, refs, "T20261227071", Line(1, 1m, "宫保鸡丁", KungPao));

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(row => row.DetailId == created.DetailIds[0]);
            Assert.Equal(dishId, detail.DishItemId);
            Assert.Equal(1m, detail.Qty);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == created.EventId);
            Assert.Equal("ITEM_SOLDOUT", eventLog.ErrorCode);
            Assert.Contains(dishId.ToString("N"), eventLog.ErrorMessage, StringComparison.OrdinalIgnoreCase);

            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            // UntilManual 不入队；无任何 SoldOutLog 变更
            Assert.Equal(0, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
        }

        // 屏上行 IsSoldOut=true（快照）
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetDish(dishId, out var dishState));
        Assert.True(dishState.IsSoldOut);
        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = Assert.Single(active.Details, item => item.DetailId == created.DetailIds[0]);
        Assert.True(row.IsSoldOut);
    }

    // ── B50 ★ 定时到点恢复（EndAt 保持计划时刻，未来行不动） ──────────────────

    [Fact]
    public async Task B50_UntilTime_Expired_RestoresWithAutoTime_KeepingPlannedEndAt_FutureRowUntouched()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var kungPaoId = await DishIdAsync(host, KungPao);
        var riceId = await DishIdAsync(host, Rice);
        var now = TruncateToSeconds(DateTimeOffset.Now);
        var businessDate = BusinessDateOf(now);

        var expiredUid = await SeedLogAsync(host, refs.StoreId, kungPaoId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "UntilTime";
            log.StartAt = now.AddMinutes(-10);
            log.EndAt = now.AddSeconds(-1);
            log.BusinessDate = businessDate;
            log.RequestedFrom = "Admin";
        });
        var futureUid = await SeedLogAsync(host, refs.StoreId, riceId, "米饭", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "UntilTime";
            log.StartAt = now.AddMinutes(-10);
            log.EndAt = now.AddSeconds(30);
            log.BusinessDate = businessDate;
            log.RequestedFrom = "Admin";
        });
        await SetDishSoldOutAsync(host, kungPaoId, true);
        await SetDishSoldOutAsync(host, riceId, true);

        var service = host.Services.GetRequiredService<SoldOutExpiryHostedService>();
        var result = await service.EmitOnceAsync(now);
        Assert.Equal(1, result.AutoTimeCount);
        Assert.Equal(0, result.CrossDayCount);

        await using (var db = host.CreateDbContext())
        {
            var expired = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == expiredUid);
            Assert.Equal("Ended", expired.Status);
            Assert.Equal("AutoTime", expired.EndReason);
            // EndAt 保持计划时刻（不改写为 now）
            Assert.Equal(now.AddSeconds(-1), expired.EndAt);
            Assert.Equal(now, expired.UpdatedAt);

            var future = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == futureUid);
            Assert.Equal("Active", future.Status);
            Assert.Null(future.EndReason);
            Assert.Equal(now.AddSeconds(30), future.EndAt);

            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == kungPaoId)).IsSoldOut);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == riceId)).IsSoldOut);

            var op = await db.OperationLogs.AsNoTracking().SingleAsync(row => row.Action == "ItemSoldOutExpire");
            Assert.Equal("Auto:1;CrossDay:0", op.AfterState);
            Assert.Equal("Success", op.Result);
            Assert.Equal(now, op.OccurredAt);
        }

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetDish(kungPaoId, out var expiredDish));
        Assert.False(expiredDish.IsSoldOut);
        Assert.True(snapshot.TryGetDish(riceId, out var futureDish));
        Assert.True(futureDish.IsSoldOut);

        // 再跑一拍：无新增收口 → 不写第二条 OperationLog，已结束行不重复改写
        var second = await service.EmitOnceAsync(now);
        Assert.Equal(0, second.AutoTimeCount);
        Assert.Equal(0, second.CrossDayCount);
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(row => row.Action == "ItemSoldOutExpire"));
            var expired = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == expiredUid);
            Assert.Equal("AutoTime", expired.EndReason);
            Assert.Equal(now.AddSeconds(-1), expired.EndAt);
        }
    }

    // ── B51 ★ 跨营业日失效（Requested + Active 均收口） ──────────────────────

    [Fact]
    public async Task B51_CrossDay_ClosesRequestedAndActive_WithCrossDayAndEndAtNow()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var kungPaoId = await DishIdAsync(host, KungPao);
        var riceId = await DishIdAsync(host, Rice);
        var fishId = await DishIdAsync(host, WaterFish);
        var cauliflowerId = await DishIdAsync(host, Cauliflower);
        var now = TruncateToSeconds(DateTimeOffset.Now);
        var businessDate = BusinessDateOf(now);
        var yesterday = businessDate.AddDays(-1);

        var requestedUid = await SeedLogAsync(host, refs.StoreId, kungPaoId, "宫保鸡丁", log =>
        {
            log.Status = "Requested";
            log.SoldOutType = "UntilManual";
            log.StartAt = now.AddDays(-1);
            log.BusinessDate = yesterday;
            log.RequestedFrom = "Kds";
        });
        var activeUid = await SeedLogAsync(host, refs.StoreId, riceId, "米饭", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "UntilManual";
            log.StartAt = now.AddDays(-1);
            log.BusinessDate = yesterday;
            log.RequestedFrom = "Admin";
        });
        var activeUntilTimeUid = await SeedLogAsync(host, refs.StoreId, fishId, "水煮鱼", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "UntilTime";
            log.StartAt = now.AddDays(-1);
            log.EndAt = now.AddSeconds(60); // 计划时刻未到，但营业日已过期 → 规则②收口
            log.BusinessDate = yesterday;
            log.RequestedFrom = "Admin";
        });
        var todayUid = await SeedLogAsync(host, refs.StoreId, cauliflowerId, "干锅花菜", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "UntilManual";
            log.StartAt = now.AddMinutes(-10);
            log.BusinessDate = businessDate;
            log.RequestedFrom = "Admin";
        });
        await SetDishSoldOutAsync(host, riceId, true);
        await SetDishSoldOutAsync(host, fishId, true);
        await SetDishSoldOutAsync(host, cauliflowerId, true);

        var service = host.Services.GetRequiredService<SoldOutExpiryHostedService>();
        var result = await service.EmitOnceAsync(now);
        Assert.Equal(0, result.AutoTimeCount);
        Assert.Equal(3, result.CrossDayCount);

        await using (var db = host.CreateDbContext())
        {
            foreach (var uid in new[] { requestedUid, activeUid, activeUntilTimeUid })
            {
                var row = await db.SoldOutLogs.AsNoTracking().SingleAsync(log => log.Uid == uid);
                Assert.Equal("Ended", row.Status);
                Assert.Equal("CrossDay", row.EndReason);
                Assert.Equal(now, row.EndAt);
                Assert.Equal(now, row.UpdatedAt);
            }

            var today = await db.SoldOutLogs.AsNoTracking().SingleAsync(log => log.Uid == todayUid);
            Assert.Equal("Active", today.Status);
            Assert.Null(today.EndReason);

            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == kungPaoId)).IsSoldOut);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == riceId)).IsSoldOut);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == fishId)).IsSoldOut);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == cauliflowerId)).IsSoldOut);

            var op = await db.OperationLogs.AsNoTracking().SingleAsync(row => row.Action == "ItemSoldOutExpire");
            Assert.Equal("Auto:0;CrossDay:3", op.AfterState);
        }

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetDish(riceId, out var riceDish));
        Assert.False(riceDish.IsSoldOut);
        Assert.True(snapshot.TryGetDish(fishId, out var fishDish));
        Assert.False(fishDish.IsSoldOut);
        Assert.True(snapshot.TryGetDish(cauliflowerId, out var cauliflowerDish));
        Assert.True(cauliflowerDish.IsSoldOut);
    }

    // ── B52 定时器与人工 Release 并发：条件更新只成功一次，OperationLog 不双写 ──

    [Fact]
    public async Task B52_ExpiryAndReleaseRace_ConditionalUpdateOnlyOneWins()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var service = host.Services.GetRequiredService<SoldOutExpiryHostedService>();
        var now = TruncateToSeconds(DateTimeOffset.Now);
        var businessDate = BusinessDateOf(now);

        // 场景 A：人工 Release 先到（条件更新成功）→ 定时器后到影响 0 行跳过（不覆盖 Manual、不写 OperationLog）
        var kungPaoId = await DishIdAsync(host, KungPao);
        var logA = await SeedLogAsync(host, refs.StoreId, kungPaoId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "UntilTime";
            log.StartAt = now.AddMinutes(-10);
            log.EndAt = now.AddSeconds(-1);
            log.BusinessDate = businessDate;
            log.RequestedFrom = "Admin";
        });
        await SetDishSoldOutAsync(host, kungPaoId, true);

        var releasedAt = now.AddSeconds(-1);
        int releaseRows;
        await using (var db = host.CreateDbContext())
        {
            releaseRows = await db.SoldOutLogs
                .Where(row => row.Uid == logA && (row.Status == "Requested" || row.Status == "Active"))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, "Ended")
                    .SetProperty(row => row.EndReason, "Manual")
                    .SetProperty(row => row.EndAt, releasedAt)
                    .SetProperty(row => row.UpdatedAt, releasedAt));
        }

        Assert.Equal(1, releaseRows);

        var resultA = await service.EmitOnceAsync(now);
        Assert.Equal(0, resultA.AutoTimeCount + resultA.CrossDayCount);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.SoldOutLogs.AsNoTracking().SingleAsync(log => log.Uid == logA);
            Assert.Equal("Ended", row.Status);
            Assert.Equal("Manual", row.EndReason);
            Assert.Equal(releasedAt, row.EndAt);
            Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == "ItemSoldOutExpire"));
        }

        // 场景 B：定时器先到（AutoTime）→ 人工 Release 条件更新后到影响 0 行（不覆盖 AutoTime / EndAt）
        var riceId = await DishIdAsync(host, Rice);
        var plannedEnd = now.AddSeconds(-1);
        var logB = await SeedLogAsync(host, refs.StoreId, riceId, "米饭", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "UntilTime";
            log.StartAt = now.AddMinutes(-10);
            log.EndAt = plannedEnd;
            log.BusinessDate = businessDate;
            log.RequestedFrom = "Admin";
        });
        await SetDishSoldOutAsync(host, riceId, true);

        var resultB = await service.EmitOnceAsync(now);
        Assert.Equal(1, resultB.AutoTimeCount);
        Assert.Equal(0, resultB.CrossDayCount);

        int releaseRowsAfter;
        await using (var db = host.CreateDbContext())
        {
            releaseRowsAfter = await db.SoldOutLogs
                .Where(row => row.Uid == logB && (row.Status == "Requested" || row.Status == "Active"))
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(row => row.Status, "Ended")
                    .SetProperty(row => row.EndReason, "Manual")
                    .SetProperty(row => row.EndAt, now)
                    .SetProperty(row => row.UpdatedAt, now));

            var row = await db.SoldOutLogs.AsNoTracking().SingleAsync(log => log.Uid == logB);
            Assert.Equal("Ended", row.Status);
            Assert.Equal("AutoTime", row.EndReason);
            Assert.Equal(plannedEnd, row.EndAt);
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.Action == "ItemSoldOutExpire"));
        }

        Assert.Equal(0, releaseRowsAfter);

        // 场景 C：两拍同时跑 → 条件更新只成功一次，OperationLog 只写 1 行
        var fishId = await DishIdAsync(host, WaterFish);
        var fishPlannedEnd = now.AddSeconds(-1);
        var logC = await SeedLogAsync(host, refs.StoreId, fishId, "水煮鱼", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "UntilTime";
            log.StartAt = now.AddMinutes(-10);
            log.EndAt = fishPlannedEnd;
            log.BusinessDate = businessDate;
            log.RequestedFrom = "Admin";
        });
        await SetDishSoldOutAsync(host, fishId, true);

        var results = await Task.WhenAll(service.EmitOnceAsync(now), service.EmitOnceAsync(now));
        Assert.Equal(1, results.Sum(result => result.AutoTimeCount));
        Assert.Equal(0, results.Sum(result => result.CrossDayCount));

        await using (var db = host.CreateDbContext())
        {
            var row = await db.SoldOutLogs.AsNoTracking().SingleAsync(log => log.Uid == logC);
            Assert.Equal("Ended", row.Status);
            Assert.Equal("AutoTime", row.EndReason);
            Assert.Equal(fishPlannedEnd, row.EndAt);

            // 场景 B 1 行 + 场景 C 1 行（场景 A 被 Release 抢先，定时器未写）
            // 不在 SQL 里 ORDER BY DateTimeOffset（SQLite provider 不支持，D14）
            var ops = await db.OperationLogs.AsNoTracking()
                .Where(log => log.Action == "ItemSoldOutExpire")
                .ToListAsync();
            Assert.Equal(2, ops.Count);
            Assert.All(ops, op => Assert.Equal("Auto:1;CrossDay:0", op.AfterState));
        }
    }

    // ── B53 ★ 限量 SoldQty 由 POS 覆盖 ───────────────────────────────────────

    [Fact]
    public async Task B53_PosActiveOverwrite_SetsSoldQty_AndNotExhaustedKeepsIsSoldOutFalse()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var logUid = await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 5m;
            log.SoldQty = 1m;
            log.StartAt = T0;
            log.RequestedFrom = "Pos";
        });

        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                [SoldOutItem(KungPao, "Active", soldOutType: "LimitedQty", limitQty: 5m, soldQty: 4m, startAt: T0)],
                timestamp: Iso(DateTimeOffset.Now)).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal("Active", log.Status);
            Assert.Equal(4m, log.SoldQty);
            Assert.Equal(5m, log.LimitQty);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        // 后续下单从 POS 覆盖值继续累加：4 + 1 = 5 → 跨线耗尽
        await CreateOrderAsync(host, refs, "T20261227081", Line(1, 1m, "宫保鸡丁", KungPao));
        await using (var db = host.CreateDbContext())
        {
            var log = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == logUid);
            Assert.Equal(5m, log.SoldQty);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Item.SoldOutRequest"));
        }
    }

    // ── 注册与周期 ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Expiry_hosted_service_is_registered_with_default_60s_interval()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var hosted = host.Services.GetServices<IHostedService>().OfType<SoldOutExpiryHostedService>().ToList();
        Assert.Single(hosted);

        var service = host.Services.GetRequiredService<SoldOutExpiryHostedService>();
        Assert.Equal(60, SoldOutExpiryHostedService.DefaultIntervalSeconds);
        Assert.Equal(TimeSpan.FromSeconds(60), service.Interval);
    }

    // ── 夹具 ─────────────────────────────────────────────────────────────────

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-15T10:00:00+08:00", CultureInfo.InvariantCulture);

    private static string Iso(DateTimeOffset value)
        => value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var offset = value.Offset;
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(offset);
    }

    private static DateOnly BusinessDateOf(DateTimeOffset at, int businessDayStartHour = 6)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < businessDayStartHour ? date.AddDays(-1) : date;
    }

    private static SoldOutLog NewLog(string storeId, Guid dishItemId, string dishName, Action<SoldOutLog>? configure = null)
    {
        var now = TruncateToSeconds(DateTimeOffset.Now);
        var log = new SoldOutLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            DishItemId = dishItemId,
            DishTypeId = null,
            DishNameSnapshot = dishName,
            SoldOutType = "UntilManual",
            SoldQty = 0m,
            ReasonCode = 10,
            StartAt = now.AddMinutes(-10),
            Status = "Active",
            RequestedBy = null,
            RequestedFrom = "Admin",
            BusinessDate = BusinessDateOf(now),
            CreatedAt = now,
            UpdatedAt = now,
            IsDeleted = false,
        };
        configure?.Invoke(log);
        return log;
    }

    private static async Task<Guid> SeedLogAsync(
        KdsApiTestHost host,
        string storeId,
        Guid dishItemId,
        string dishName,
        Action<SoldOutLog> configure)
    {
        var log = NewLog(storeId, dishItemId, dishName, configure);
        await using var db = host.CreateDbContext();
        db.SoldOutLogs.Add(log);
        await db.SaveChangesAsync();
        return log.Uid;
    }

    private static async Task SetDishSoldOutAsync(KdsApiTestHost host, Guid dishId, bool isSoldOut)
    {
        await using var db = host.CreateDbContext();
        var dish = await db.DishItems.SingleAsync(row => row.Uid == dishId);
        dish.IsSoldOut = isSoldOut;
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> DishIdAsync(KdsApiTestHost host, string itemCode)
    {
        await using var db = host.CreateDbContext();
        return (await db.DishItems.AsNoTracking().SingleAsync(row => row.ItemCode == itemCode)).Uid;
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

    private static JsonObject BuildCreateEvent(
        Guid eventId,
        string storeId,
        Guid tableId,
        string tableCode,
        string posOrderNo,
        params JsonObject[] lines)
    {
        var stamp = Iso(DateTimeOffset.Now.AddHours(-1));
        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = storeId,
            ["Timestamp"] = stamp,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = stamp,
                ["IsSharedTable"] = true,
                ["Tables"] = new JsonArray(
                    new JsonObject
                    {
                        ["TableId"] = tableId.ToString("D"),
                        ["TableCode"] = tableCode,
                        ["SortOrder"] = 2,
                        ["AreaName"] = "一楼大厅",
                    }),
                ["Lines"] = ToArray(lines),
            },
        };
    }

    private static async Task<PosEventResponse> CreateOrderAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        string posOrderNo,
        params JsonObject[] lines)
    {
        var create = BuildCreateEvent(
            Guid.NewGuid(), refs.StoreId, refs.TableId, refs.TableCode, posOrderNo, lines);
        var (status, body) = await PostEventAsync(host, create.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        return response;
    }

    private static async Task<PosEventResponse> UpdateOrderAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        string posOrderNo,
        params JsonObject[] lines)
    {
        var update = new JsonObject
        {
            ["EventId"] = Guid.NewGuid().ToString("D"),
            ["EventType"] = "Order.Update",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = Iso(DateTimeOffset.Now),
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["Lines"] = ToArray(lines),
            },
        };
        var (status, body) = await PostEventAsync(host, update.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        return response;
    }

    private static JsonObject BuildRemoveEvent(
        Guid eventId,
        SeedRefs refs,
        string posOrderNo,
        int lineNo,
        decimal qty)
        => new()
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.Remove",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = Iso(DateTimeOffset.Now),
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["LineNo"] = lineNo,
                ["Qty"] = qty,
            },
        };

    private static JsonObject SoldOutItem(
        string itemCode,
        string status,
        string? soldOutType = null,
        decimal? limitQty = null,
        decimal? soldQty = null,
        DateTimeOffset? startAt = null,
        DateTimeOffset? endAt = null,
        string? endReason = null)
    {
        var item = new JsonObject
        {
            ["Target"] = new JsonObject { ["ItemCode"] = itemCode },
            ["Status"] = status,
        };
        if (soldOutType is not null)
        {
            item["SoldOutType"] = soldOutType;
        }

        if (limitQty is not null)
        {
            item["LimitQty"] = limitQty.Value;
        }

        if (soldQty is not null)
        {
            item["SoldQty"] = soldQty.Value;
        }

        if (startAt is not null)
        {
            item["StartAt"] = Iso(startAt.Value);
        }

        if (endAt is not null)
        {
            item["EndAt"] = Iso(endAt.Value);
        }

        if (endReason is not null)
        {
            item["EndReason"] = endReason;
        }

        return item;
    }

    private static JsonObject BuildSoldOutEvent(
        Guid eventId,
        SeedRefs refs,
        JsonObject[] items,
        string timestamp)
        => new()
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.SoldOut",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = timestamp,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject { ["Items"] = ToArray(items) },
        };

    private static JsonObject Line(
        int lineNo,
        decimal qty,
        string dishName,
        string? itemCode,
        decimal giftQty = 0m)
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

        return line;
    }

    private static JsonArray ToArray(params JsonObject[] items)
    {
        var array = new JsonArray();
        foreach (var item in items)
        {
            array.Add(item);
        }

        return array;
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-soldout-expiry-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结果
        }
    }

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode, Guid PrepTerminalId);
}
