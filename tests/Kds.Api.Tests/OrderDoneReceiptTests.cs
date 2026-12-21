namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Outbox;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 出站整单完成回执 <c>Order.Done</c> 契约测试（PRD 08 §10.4：整单全部明细到达终态）。
/// </summary>
/// <remarks>
/// <para>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子），断言一律看 <c>OutboxMessage</c> 表与接口响应，不 mock 自证。
/// </para>
/// <para>
/// 用例把品类 <c>HT</c> 的默认工序路径配成单段 <c>Prep</c>（<c>DishType.DefaultStagePath</c>，合法配置），
/// 这样划单一次就落终态 <c>Done</c>；三态多段流程（<c>Prep,Cook,Expo</c>）在 Expo 段的推进问题不属本卡范围。
/// </para>
/// </remarks>
public sealed class OrderDoneReceiptTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string DishTypeCode = "HT";

    /// <summary>单段工序路径（切配即终态，用于把整单划到 <c>Done</c>）。</summary>
    private const string SingleStagePath = "Prep";

    [Fact]
    public async Task Single_line_order_enqueues_order_done_only_after_it_reaches_the_terminal_stage()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await ConfigureSingleStageWorkflowAsync(host);

        var created = await CreateOrderAsync(host, "T20261215099", lineCount: 1, firstLineQty: 1m);
        var detailId = Assert.Single(created.DetailIds);

        Assert.Equal(0, await CountOrderDoneAsync(host));

        var prepTerminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var row = await FindRowAsync(host, prepTerminalId, detailId);
        Assert.Equal("Prep", row.Stage);

        var bump = await BumpFullAsync(host, prepTerminalId, row);
        Assert.Equal("OK", bump.ErrorCode);
        Assert.Equal("Done", bump.ToStage);
        Assert.True(bump.IsFullComplete);

        await using var db = host.CreateDbContext();
        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Order.Done");

        Assert.Equal("Pos", message.TargetKind);
        Assert.Equal(OutboxStatuses.Pending, message.Status);
        Assert.Equal(0, message.RetryCount);
        Assert.Null(message.SentAt);
        Assert.Equal($"Order.Done:{created.OrderId}", message.IdempotencyKey);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal("T20261215099", root.GetProperty("PosOrderNo").GetString());
        Assert.Equal(created.OrderId, root.GetProperty("OrderId").GetGuid());
        Assert.True(root.GetProperty("CompletedAt").GetDateTimeOffset() > DateTimeOffset.MinValue);
        Assert.Equal(1, root.GetProperty("DetailCount").GetInt32());
        Assert.True(root.GetProperty("TotalElapsedSeconds").GetInt32() >= 0);
    }

    [Fact]
    public async Task Multi_line_order_enqueues_order_done_only_when_every_line_is_done()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await ConfigureSingleStageWorkflowAsync(host);

        // 两行明细：第一行 2 份（可部分划单），第二行 1 份
        var created = await CreateOrderAsync(host, "T20261215100", lineCount: 2, firstLineQty: 2m);
        Assert.Equal(2, created.DetailIds.Count);

        var prepTerminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);
        var firstId = created.DetailIds[0];
        var secondId = created.DetailIds[1];

        // 第一行只划 1 份（部分完成）：未到终态 → 不发 Order.Done
        var firstRow = await FindRowAsync(host, prepTerminalId, firstId);
        var partial = await BumpAsync(host, prepTerminalId, firstRow, 1m);
        Assert.Equal("OK", partial.ErrorCode);
        Assert.False(partial.IsFullComplete);
        Assert.Equal("Prep", partial.ToStage);
        Assert.Equal(0, await CountOrderDoneAsync(host));

        // 第一行划完（到终态），但第二行仍在待处理 → 整单未完成，不发 Order.Done
        var firstRowAgain = await FindRowAsync(host, prepTerminalId, firstId);
        var firstDone = await BumpFullAsync(host, prepTerminalId, firstRowAgain);
        Assert.Equal("OK", firstDone.ErrorCode);
        Assert.Equal("Done", firstDone.ToStage);
        Assert.Equal(0, await CountOrderDoneAsync(host));

        // 第二行划完（最后一条非终态明细到终态）→ Order.Done 入队一次
        var secondRow = await FindRowAsync(host, prepTerminalId, secondId);
        var secondDone = await BumpFullAsync(host, prepTerminalId, secondRow);
        Assert.Equal("OK", secondDone.ErrorCode);
        Assert.Equal("Done", secondDone.ToStage);

        await using var db = host.CreateDbContext();
        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Order.Done");

        Assert.Equal("Pos", message.TargetKind);
        Assert.Equal(OutboxStatuses.Pending, message.Status);
        Assert.Equal($"Order.Done:{created.OrderId}", message.IdempotencyKey);

        using var payload = JsonDocument.Parse(message.Payload);
        var root = payload.RootElement;
        Assert.Equal("T20261215100", root.GetProperty("PosOrderNo").GetString());
        Assert.Equal(created.OrderId, root.GetProperty("OrderId").GetGuid());
        Assert.Equal(2, root.GetProperty("DetailCount").GetInt32());
        Assert.True(root.GetProperty("CompletedAt").GetDateTimeOffset() > DateTimeOffset.MinValue);
        Assert.True(root.GetProperty("TotalElapsedSeconds").GetInt32() >= 0);
    }

    [Fact]
    public async Task Order_done_is_not_queued_twice_after_undo_and_rebump()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await ConfigureSingleStageWorkflowAsync(host);

        var created = await CreateOrderAsync(host, "T20261215101", lineCount: 1, firstLineQty: 1m);
        var detailId = Assert.Single(created.DetailIds);
        var prepTerminalId = await ResolveTerminalIdAsync(host, PrepScreenCode);

        var row = await FindRowAsync(host, prepTerminalId, detailId);
        var doneBump = await BumpFullAsync(host, prepTerminalId, row);
        Assert.Equal("Done", doneBump.ToStage);
        Assert.Equal(1, await CountOrderDoneAsync(host));

        // 撤销「Prep → Done」→ 再划一次回到 Done：幂等键 Order.Done:{OrderId} 拦住第二次入队
        var (undoStatus, undoBody) = await host.PostAsync(
            $"/api/Terminal/{prepTerminalId}/Undo",
            new UndoRequest(doneBump.OperationUid, doneBump.Version, null, "tester", null));
        Assert.Equal(HttpStatusCode.OK, undoStatus);
        var undone = KdsApiTestHost.Parse<UndoResponse>(undoBody);
        Assert.Equal("OK", undone.ErrorCode);
        Assert.Equal("Prep", undone.RestoredStage);

        var restoredRow = await FindRowAsync(host, prepTerminalId, detailId);
        Assert.Equal("Prep", restoredRow.Stage);
        var rebump = await BumpFullAsync(host, prepTerminalId, restoredRow);
        Assert.Equal("OK", rebump.ErrorCode);
        Assert.Equal("Done", rebump.ToStage);

        await using var db = host.CreateDbContext();
        Assert.Equal(1, await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Order.Done"));
        var message = await db.OutboxMessages.AsNoTracking().SingleAsync(row => row.EventType == "Order.Done");
        Assert.Equal($"Order.Done:{created.OrderId}", message.IdempotencyKey);
    }

    /// <summary>把 <c>HT</c> 品类的默认工序路径改成单段 <c>Prep</c>（划单一次即达终态）。</summary>
    private static async Task ConfigureSingleStageWorkflowAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var affected = await db.DishTypes
            .Where(type => type.TypeCode == DishTypeCode)
            .ExecuteUpdateAsync(setters => setters.SetProperty(type => type.DefaultStagePath, _ => SingleStagePath));
        Assert.True(affected > 0, "种子应存在 HT 品类");
    }

    /// <summary>经入站 <c>Order.Create</c> 建一张新订单（明细全部用宫保鸡丁 / <c>HT</c> 品类）。</summary>
    private static async Task<(Guid OrderId, IReadOnlyList<Guid> DetailIds)> CreateOrderAsync(
        KdsApiTestHost host,
        string posOrderNo,
        int lineCount,
        decimal firstLineQty)
    {
        string storeId;
        Guid tableId;
        string tableCode;
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
            var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003");
            storeId = store.StoreId;
            tableId = table.Uid;
            tableCode = table.TableCode;
        }

        var lines = new JsonArray();
        for (var index = 0; index < lineCount; index++)
        {
            lines.Add(new JsonObject
            {
                ["LineNo"] = index + 1,
                ["ItemCode"] = "d_kungpao",
                ["DishName"] = "宫保鸡丁",
                ["Qty"] = index == 0 ? firstLineQty : 1m,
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
            ["Timestamp"] = "2026-12-15T10:30:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = DateTimeOffset.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                ["IsSharedTable"] = false,
                ["Tables"] = new JsonArray(
                    new JsonObject
                    {
                        ["TableId"] = tableId.ToString("D"),
                        ["TableCode"] = tableCode,
                        ["SortOrder"] = 2,
                        ["AreaName"] = "一楼大厅",
                    }),
                ["Lines"] = lines,
            },
        };

        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Order.Create 失败：{response.StatusCode} {raw}");

        var created = KdsApiTestHost.Parse<PosEventResponse>(raw);
        Assert.Equal("OK", created.ErrorCode);
        Assert.Equal(lineCount, created.DetailIds.Count);
        return (created.OrderId, created.DetailIds);
    }

    private static async Task<Guid> ResolveTerminalIdAsync(KdsApiTestHost host, string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.Single(item => item.TerminalCode == terminalCode).Uid;
    }

    private static async Task<DetailRowDto> FindRowAsync(KdsApiTestHost host, Guid terminalId, Guid detailId)
    {
        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        Assert.Equal("OK", screen.ErrorCode);
        return screen.Details.Single(row => row.DetailId == detailId);
    }

    private static Task<BumpResponse> BumpFullAsync(KdsApiTestHost host, Guid terminalId, DetailRowDto row)
        => BumpAsync(host, terminalId, row, row.RemainingQty);

    private static async Task<BumpResponse> BumpAsync(
        KdsApiTestHost host,
        Guid terminalId,
        DetailRowDto row,
        decimal qty)
    {
        var (status, body) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(row.DetailId, row.Stage, qty, row.Version, null, "tester", null));
        Assert.True(status == HttpStatusCode.OK, $"Bump 失败：{status} {body}");
        return KdsApiTestHost.Parse<BumpResponse>(body);
    }

    private static async Task<int> CountOrderDoneAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return await db.OutboxMessages.AsNoTracking().CountAsync(row => row.EventType == "Order.Done");
    }
}
