namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// STAGE_NO_STATION 有痕降级 · 卡A 集成验收（设计 <c>docs/Design/stage-no-station-degradation.md</c> §4 / §6 / §9）：
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），覆盖 B1 落库断言 / B3 / B8 / B9 / B14 与三处 <c>Warnings</c> 契约序列化。
/// </summary>
/// <remarks>
/// 「无档口品项」构造：插入一个 <c>DishItem</c>，其 <c>DishTypeId</c> 指向一个不存在的品类
/// （任何档口的 <c>IncludeTypeIds</c> 都不含它，黑白名单也不含该品项）→ <c>StationMatcher.Match</c> 命中 0 档口。
/// 这样既有「dish 存在」（与 B3 的 <c>dish is null</c> 分得开），又不影响种子其余品项的档口命中。
/// </remarks>
public sealed class StageNoStationDegradationTests
{
    private const string CompositeScreenCode = "SCR-ALL-01";
    private const string NoStationItemCode = "d_nostation";
    private const string NoStationDishName = "无档口菜";
    private const string NoStationCode = "STAGE_NO_STATION";
    private const string DishNotFoundCode = "DISH_ITEM_NOT_FOUND";

    // ── B1：三态 ∧ 划满 ∧ matched=∅ → 落 Done + SkippedStages + 三面降级码 ─────────────────────────

    [Fact]
    public async Task B1_ThreeState_FullBump_NoStation_WritesDoneWithWarningTrace()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await SeedNoStationDishAsync(host);
        var terminalId = await ResolveTerminalIdAsync(host, CompositeScreenCode);

        var (orderId, detailId) = await CreateOrderAsync(host, "T20261231001", [(NoStationItemCode, NoStationDishName, 1m)]);

        // 事前：行级 Warnings（ActiveItems / Poll 同值；种子正常行恒空数组）
        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = active.Details.Single(item => item.DetailId == detailId);
        Assert.Equal("Prep", row.Stage);
        Assert.Equal([NoStationCode], row.Warnings);
        Assert.All(
            active.Details.Where(item => item.DetailId != detailId),
            other => Assert.Empty(other.Warnings));

        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{terminalId}/Poll?sinceRevision={active.Revision - 1}");
        var pollRow = poll.UpsertDetails.Single(item => item.DetailId == detailId);
        Assert.Equal([NoStationCode], pollRow.Warnings);

        // 事中：一次划满
        var bumped = await BumpAsync(host, terminalId, row, row.RemainingQty, clientEventId: Guid.NewGuid());

        // 既有字段语义一字不变（200 OK / Done / Completed / Advances=false / NextStage=null）
        Assert.Equal("OK", bumped.ErrorCode);
        Assert.Equal("Prep", bumped.FromStage);
        Assert.Equal("Done", bumped.ToStage);
        Assert.Equal("Completed", bumped.StageStatus);
        Assert.True(bumped.IsFullComplete);
        Assert.False(bumped.Advances);
        Assert.Null(bumped.NextStage);
        Assert.Equal([NoStationCode], bumped.Warnings);

        // 事后留痕：写库结果与今天一致 + 留痕列带码
        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(WorkflowStage.Done, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Completed, persisted.StageStatus);
            Assert.Equal("Cook,Expo", persisted.SkippedStages);
            Assert.False(persisted.IsCrossDay);
            Assert.Equal(0, persisted.CrossDayDays);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == bumped.OperationUid);
            Assert.Equal("StageComplete", operation.Action);
            Assert.Equal("Success", operation.Result);
            Assert.Equal(NoStationCode, operation.WarningCodes);
            Assert.Null(operation.Remark);
            Assert.Equal(orderId, operation.OrderId);
            Assert.Equal(detailId, operation.DetailId);

            // Item.Complete + Order.Done 照常入 Outbox
            var itemComplete = await db.OutboxMessages.AsNoTracking()
                .SingleAsync(message => message.EventType == "Item.Complete" && message.IdempotencyKey.Contains(detailId.ToString("N")));
            Assert.Equal("Pos", itemComplete.TargetKind);
            using (var payload = System.Text.Json.JsonDocument.Parse(itemComplete.Payload))
            {
                Assert.Equal("Prep", payload.RootElement.GetProperty("Stage").GetString());
                Assert.Equal(
                    ["Cook", "Expo"],
                    payload.RootElement.GetProperty("SkippedStages").EnumerateArray().Select(item => item.GetString()!).ToArray());
            }

            var orderDone = await db.OutboxMessages.AsNoTracking()
                .SingleAsync(message => message.EventType == "Order.Done" && message.IdempotencyKey == $"Order.Done:{orderId}");
            Assert.Equal("Pos", orderDone.TargetKind);
        }

        // 读端：GET /api/Admin/Logs?kind=Operation 原样返回 WarningCodes
        var businessDate = DateOnly.FromDateTime(DateTimeOffset.Now.DateTime);
        var logs = await host.GetAsync<AdminLogsResponse<AdminOperationLogDto>>(
            $"/api/Admin/Logs?kind=Operation&from={businessDate:yyyy-MM-dd}&to={businessDate:yyyy-MM-dd}&pageSize=200");
        Assert.Equal("OK", logs.ErrorCode);
        var logDto = logs.Items.Single(item => item.Uid == bumped.OperationUid);
        Assert.Equal(NoStationCode, logDto.WarningCodes);
        Assert.Equal("Success", logDto.Result);
    }

    // ── B3：dish is null → 行级/划单仍 STAGE_NO_STATION；OrderCreate 落 DISH_ITEM_NOT_FOUND ────────

    [Fact]
    public async Task B3_DishItemNotFound_RowAndBumpUseStageNoStation_OrderCreateLogUsesDishItemNotFound()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminalId = await ResolveTerminalIdAsync(host, CompositeScreenCode);

        // ItemCode 在 DishItem 表查不到 → dish is null（不拒单）
        var (orderId, detailId) = await CreateOrderAsync(host, "T20261231002", [("d_ghost_missing", "幽灵菜", 1m)]);

        await using (var db = host.CreateDbContext())
        {
            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Null(persisted.DishItemId);

            var createLog = await db.OperationLogs.AsNoTracking()
                .SingleAsync(log => log.Action == "OrderCreate" && log.OrderId == orderId);
            Assert.Equal(DishNotFoundCode, createLog.WarningCodes);
            Assert.Equal("Success", createLog.Result);
        }

        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = active.Details.Single(item => item.DetailId == detailId);
        Assert.Equal([NoStationCode], row.Warnings);

        // 划满：屏端/划单只认 STAGE_NO_STATION（不是 DISH_ITEM_NOT_FOUND）
        var bumped = await BumpAsync(host, terminalId, row, row.RemainingQty, clientEventId: Guid.NewGuid());
        Assert.Equal("OK", bumped.ErrorCode);
        Assert.Equal("Done", bumped.ToStage);
        Assert.Equal([NoStationCode], bumped.Warnings);
        Assert.DoesNotContain(DishNotFoundCode, bumped.Warnings);

        await using (var db = host.CreateDbContext())
        {
            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == bumped.OperationUid);
            Assert.Equal("StageComplete", operation.Action);
            Assert.Equal("Success", operation.Result);
            Assert.Equal(NoStationCode, operation.WarningCodes);
        }
    }

    // ── B8：撤销 / 重划 —— 原行 WarningCodes 保留（历史事实），撤销行不写码 ──────────────────────

    [Fact]
    public async Task B8_UndoKeepsOriginalWarningCodes_UndoLogIsNull_RebumpCarriesWarningAgain()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await SeedNoStationDishAsync(host);
        var terminalId = await ResolveTerminalIdAsync(host, CompositeScreenCode);
        var (_, detailId) = await CreateOrderAsync(host, "T20261231003", [(NoStationItemCode, NoStationDishName, 1m)]);

        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = active.Details.Single(item => item.DetailId == detailId);
        var firstBump = await BumpAsync(host, terminalId, row, row.RemainingQty, clientEventId: Guid.NewGuid());
        Assert.Equal([NoStationCode], firstBump.Warnings);

        var (undoStatus, undoBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Undo",
            new UndoRequest(firstBump.OperationUid, firstBump.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, undoStatus);
        var undone = KdsApiTestHost.Parse<UndoResponse>(undoBody);
        Assert.Equal("OK", undone.ErrorCode);
        Assert.Equal("Prep", undone.RestoredStage);
        Assert.Equal("Waiting", undone.StageStatus);

        await using (var db = host.CreateDbContext())
        {
            // 原 StageComplete 行保留降级码；撤销那笔不写码
            var original = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == firstBump.OperationUid);
            Assert.Equal(NoStationCode, original.WarningCodes);
            Assert.Equal("Success", original.Result);

            var undoLog = await db.OperationLogs.AsNoTracking()
                .SingleAsync(log => log.Action == "StageUndo" && log.DetailId == detailId);
            Assert.Null(undoLog.WarningCodes);
        }

        // 重划：按新一笔重新判定 → 再带 STAGE_NO_STATION，并新增一条带码的 StageComplete 行
        var restored = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var restoredRow = restored.Details.Single(item => item.DetailId == detailId);
        Assert.Equal("Prep", restoredRow.Stage);
        Assert.Equal([NoStationCode], restoredRow.Warnings);

        var rebump = await BumpAsync(host, terminalId, restoredRow, restoredRow.RemainingQty, clientEventId: Guid.NewGuid());
        Assert.Equal("OK", rebump.ErrorCode);
        Assert.Equal("Done", rebump.ToStage);
        Assert.Equal([NoStationCode], rebump.Warnings);
        Assert.NotEqual(firstBump.OperationUid, rebump.OperationUid);

        await using (var db = host.CreateDbContext())
        {
            var second = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == rebump.OperationUid);
            Assert.Equal("StageComplete", second.Action);
            Assert.Equal(NoStationCode, second.WarningCodes);
            Assert.Equal(
                2,
                await db.OperationLogs.AsNoTracking()
                    .CountAsync(log => log.Action == "StageComplete" && log.DetailId == detailId));
        }
    }

    // ── B9：幂等重放 → 200 DUPLICATE_EVENT、Warnings=[]、不新增 OperationLog ──────────────────────

    [Fact]
    public async Task B9_IdempotentReplay_ReturnsDuplicateEventWithEmptyWarnings_AndNoNewLog()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await SeedNoStationDishAsync(host);
        var terminalId = await ResolveTerminalIdAsync(host, CompositeScreenCode);
        var (_, detailId) = await CreateOrderAsync(host, "T20261231004", [(NoStationItemCode, NoStationDishName, 1m)]);

        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = active.Details.Single(item => item.DetailId == detailId);

        var clientEventId = Guid.NewGuid();
        var request = new BumpRequest(row.DetailId, row.Stage, row.RemainingQty, row.Version, clientEventId, "tester", null);
        var (firstStatus, firstBody) = await host.PostAsync($"/api/Terminal/{terminalId}/Bump", request);
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        var first = KdsApiTestHost.Parse<BumpResponse>(firstBody);
        Assert.Equal("OK", first.ErrorCode);
        Assert.Equal([NoStationCode], first.Warnings);

        var (secondStatus, secondBody) = await host.PostAsync($"/api/Terminal/{terminalId}/Bump", request);
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var second = KdsApiTestHost.Parse<BumpResponse>(secondBody);
        Assert.Equal("DUPLICATE_EVENT", second.ErrorCode);
        Assert.Empty(second.Warnings);

        await using (var db = host.CreateDbContext())
        {
            var logs = await db.OperationLogs.AsNoTracking()
                .Where(log => log.Action == "StageComplete" && log.DetailId == detailId)
                .ToListAsync();
            var only = Assert.Single(logs);
            Assert.Equal(NoStationCode, only.WarningCodes);
        }
    }

    // ── B14：并发两屏同时划同一条无档口行 → 先到 200+码，后到 409 VERSION_CONFLICT 且失败信封不带 Warnings ──

    [Fact]
    public async Task B14_ConcurrentBump_SingleWinnerWithWarning_LoserGetsVersionConflictWithoutWarnings()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await SeedNoStationDishAsync(host);
        var terminalId = await ResolveTerminalIdAsync(host, CompositeScreenCode);
        var (_, detailId) = await CreateOrderAsync(host, "T20261231005", [(NoStationItemCode, NoStationDishName, 1m)]);

        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = active.Details.Single(item => item.DetailId == detailId);

        var path = $"/api/Terminal/{terminalId}/Bump";
        var firstTask = host.PostAsync(path, new BumpRequest(row.DetailId, row.Stage, row.RemainingQty, row.Version, Guid.NewGuid(), "tester-1", null));
        var secondTask = host.PostAsync(path, new BumpRequest(row.DetailId, row.Stage, row.RemainingQty, row.Version, Guid.NewGuid(), "tester-2", null));
        var results = await Task.WhenAll(firstTask, secondTask);

        var ok = Assert.Single(results, result => result.Status == HttpStatusCode.OK);
        var conflict = Assert.Single(results, result => result.Status == HttpStatusCode.Conflict);

        var winner = KdsApiTestHost.Parse<BumpResponse>(ok.Body);
        Assert.Equal("OK", winner.ErrorCode);
        Assert.Equal("Done", winner.ToStage);
        Assert.Equal([NoStationCode], winner.Warnings);

        var error = KdsApiTestHost.Parse<ApiError>(conflict.Body);
        Assert.Equal("VERSION_CONFLICT", error.ErrorCode);
        Assert.DoesNotContain("Warnings", conflict.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("warnings", conflict.Body, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            var only = Assert.Single(await db.OperationLogs.AsNoTracking()
                .Where(log => log.Action == "StageComplete" && log.DetailId == detailId)
                .ToListAsync());
            Assert.Equal(NoStationCode, only.WarningCodes);
            Assert.Equal(winner.OperationUid, only.Uid);
        }
    }

    // ── 契约序列化：三处 Warnings 为 [] 非 null、PascalCase、既有字段不变 ───────────────────────────

    [Fact]
    public async Task Contract_WarningsSerializeAsEmptyArray_NeverNull_PascalCase_ExistingFieldsUnchanged()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await SeedNoStationDishAsync(host);
        var terminalId = await ResolveTerminalIdAsync(host, CompositeScreenCode);

        // 正常品项（宫保鸡丁 / HT，命中多个档口）→ 行级 Warnings=[]（数组，非 null）
        var (_, normalDetailId) = await CreateOrderAsync(host, "T20261231006", [("d_kungpao", "宫保鸡丁", 1m)]);
        // 无档口品项（命中 0 档口）→ 行级 Warnings=["STAGE_NO_STATION"]（不同桌台，避免 TABLE_OCCUPIED）
        var (_, noStationDetailId) = await CreateOrderAsync(host, "T20261231008", [(NoStationItemCode, NoStationDishName, 1m)], "ka004");

        var rawActive = await host.Client.GetStringAsync($"/api/Terminal/{terminalId}/ActiveItems");
        var activeRoot = JsonNode.Parse(rawActive)!.AsObject();
        var rows = activeRoot["Details"]!.AsArray();
        var normalRow = rows.Single(node => node!["DetailId"]!.GetValue<string>() == normalDetailId.ToString("D"))!.AsObject();
        Assert.NotNull(normalRow["Warnings"]);
        Assert.Empty(normalRow["Warnings"]!.AsArray());
        Assert.False(normalRow.ContainsKey("warnings"));
        // 既有字段名 / Casing 不变
        Assert.True(normalRow.ContainsKey("IsTimeout"));
        Assert.True(normalRow.ContainsKey("IsWarn"));
        Assert.True(normalRow.ContainsKey("TableSortOrder"));
        Assert.True(normalRow.ContainsKey("DetailId"));

        // 正常划单（Prep → Cook）：响应 Warnings=[] 非 null
        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var normal = screen.Details.Single(item => item.DetailId == normalDetailId);
        var (normalStatus, normalBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(normal.DetailId, normal.Stage, normal.RemainingQty, normal.Version, Guid.NewGuid(), "tester", null));
        Assert.Equal(HttpStatusCode.OK, normalStatus);
        var normalBumpRoot = JsonNode.Parse(normalBody)!.AsObject();
        Assert.Equal("OK", normalBumpRoot["ErrorCode"]!.GetValue<string>());
        Assert.NotNull(normalBumpRoot["Warnings"]);
        Assert.Empty(normalBumpRoot["Warnings"]!.AsArray());
        Assert.False(normalBumpRoot.ContainsKey("warnings"));
        // 既有字段一个不少
        foreach (var key in new[] { "ErrorCode", "DetailId", "OperationUid", "Qty", "RemainingQty", "Version", "FromStage", "ToStage", "StageStatus", "IsFullComplete", "Advances", "NextStage", "Revision", "ServerNow" })
        {
            Assert.True(normalBumpRoot.ContainsKey(key), $"BumpResponse 缺既有字段 {key}");
        }

        // 无档口行：Warnings=["STAGE_NO_STATION"]（数组元素为 UPPER_SNAKE 线上码）
        var noStation = screen.Details.Single(item => item.DetailId == noStationDetailId);
        Assert.Equal([NoStationCode], noStation.Warnings);
    }

    // ── 二态门店：行级 Warnings 恒 []（不随 matched=∅ 亮角标）─────────────────────────────────────

    [Fact]
    public async Task B7_TwoState_NoStationRow_HasEmptyRowWarnings()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await SeedNoStationDishAsync(host);
        var terminalId = await ResolveTerminalIdAsync(host, CompositeScreenCode);

        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
            store.EnableWorkflowState = false;
            await db.SaveChangesAsync();

            var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
            snapshot.Load(await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now));
        }

        var (_, detailId) = await CreateOrderAsync(host, "T20261231007", [(NoStationItemCode, NoStationDishName, 1m)]);

        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = active.Details.Single(item => item.DetailId == detailId);
        Assert.Empty(row.Warnings);

        // 二态：BumpRequest.Stage 必须留空（二态没有工序）
        var (bumpStatus, bumpBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(row.DetailId, null, row.RemainingQty, row.Version, Guid.NewGuid(), "tester", null));
        Assert.Equal(HttpStatusCode.OK, bumpStatus);
        var bumped = KdsApiTestHost.Parse<BumpResponse>(bumpBody);
        Assert.Equal("OK", bumped.ErrorCode);
        Assert.Equal("Done", bumped.ToStage);
        Assert.Empty(bumped.Warnings);

        await using (var db = host.CreateDbContext())
        {
            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == bumped.OperationUid);
            Assert.Null(operation.WarningCodes);
            Assert.Equal("Success", operation.Result);
        }
    }

    // ── 测试夹具 ────────────────────────────────────────────────────────────────────────────────

    /// <summary>插入一个命中 0 档口的品项（<c>DishItemId</c> 存在，但品类不在任何档口的反选白名单里）。</summary>
    private static async Task SeedNoStationDishAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var storeId = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).Select(config => config.StoreId).FirstAsync();
        var existing = await db.DishItems.AsNoTracking().SingleOrDefaultAsync(item => item.StoreId == storeId && item.ItemCode == NoStationItemCode);
        if (existing is null)
        {
            var now = DateTimeOffset.Now;
            db.DishItems.Add(new DishItem
            {
                Uid = Guid.Parse("d0000000-0000-0000-0000-0000000000aa"),
                StoreId = storeId,
                ItemCode = NoStationItemCode,
                ItemName = "{\"zh-CN\":\"" + NoStationDishName + "\"}",
                DishTypeId = Guid.Parse("d0000000-0000-0000-0000-0000000000bb"), // 不存在的品类 → 任何档口都不命中
                SaleMode = SaleMode.ByPiece,
                QtyStep = 1m,
                Unit = "份",
                IsEnabled = true,
                SortOrder = 99,
                CreatedAt = now,
                CreatedBy = "tester",
                UpdatedAt = now,
                UpdatedBy = "tester",
            });
            await db.SaveChangesAsync();
        }

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        snapshot.Load(await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now));
    }

    private static async Task<(Guid OrderId, Guid DetailId)> CreateOrderAsync(
        KdsApiTestHost host,
        string posOrderNo,
        (string ItemCode, string DishName, decimal Qty)[] lines,
        string tableCode = "ka003")
    {
        string storeId;
        Guid tableId;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
            var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == tableCode);
            storeId = store.StoreId;
            tableId = table.Uid;
        }

        var lineNodes = new JsonArray();
        for (var index = 0; index < lines.Length; index++)
        {
            lineNodes.Add(new JsonObject
            {
                ["LineNo"] = index + 1,
                ["ItemCode"] = lines[index].ItemCode,
                ["DishName"] = lines[index].DishName,
                ["Qty"] = lines[index].Qty,
                ["IsGift"] = false,
                ["GiftQty"] = 0,
            });
        }

        var body = new JsonObject
        {
            ["EventId"] = Guid.NewGuid().ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = storeId,
            ["Timestamp"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = DateTimeOffset.Now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                ["IsSharedTable"] = false,
                ["Tables"] = new JsonArray(
                    new JsonObject
                    {
                        ["TableId"] = tableId.ToString("D"),
                        ["TableCode"] = tableCode,
                        ["SortOrder"] = 2,
                        ["AreaName"] = "一楼大厅",
                    }),
                ["Lines"] = lineNodes,
            },
        };

        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Order.Create 失败：{response.StatusCode} {raw}");

        var created = KdsApiTestHost.Parse<PosEventResponse>(raw);
        Assert.Equal("OK", created.ErrorCode);
        Assert.Equal(lines.Length, created.DetailIds.Count);
        return (created.OrderId, created.DetailIds[0]);
    }

    private static async Task<Guid> ResolveTerminalIdAsync(KdsApiTestHost host, string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.Single(item => item.TerminalCode == terminalCode).Uid;
    }

    private static async Task<BumpResponse> BumpAsync(
        KdsApiTestHost host,
        Guid terminalId,
        DetailRowDto row,
        decimal qty,
        Guid? clientEventId)
    {
        var (status, body) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(row.DetailId, row.Stage, qty, row.Version, clientEventId, "tester", null));
        Assert.True(status == HttpStatusCode.OK, $"Bump 失败：{status} {body}");
        return KdsApiTestHost.Parse<BumpResponse>(body);
    }
}
