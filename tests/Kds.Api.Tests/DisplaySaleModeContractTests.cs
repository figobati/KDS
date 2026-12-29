namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 作业屏明细行契约测试：<c>DetailRowDto.SaleMode</c> 必须把品的售卖方式原样下发
/// （<c>ByWeight</c> 称重菜在卡片上点行 = 整行划完，不能按「划 1 份」发 Qty=1，
/// 否则服务端按 <c>WEIGHED_ITEM_NOT_SPLITTABLE</c> 拒掉）。
/// </summary>
public sealed class DisplaySaleModeContractTests
{
    private const string PosOrderNo = "T20261229901";

    private static readonly DateTimeOffset TimelineOrigin = new(
        DateTimeOffset.Now.Year,
        DateTimeOffset.Now.Month,
        DateTimeOffset.Now.Day,
        DateTimeOffset.Now.Hour,
        DateTimeOffset.Now.Minute,
        DateTimeOffset.Now.Second,
        DateTimeOffset.Now.Offset);

    private static string At(int offsetMinutes) =>
        TimelineOrigin
            .AddMinutes(offsetMinutes)
            .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    [Fact]
    public async Task ActiveItems_detail_row_carries_sale_mode()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // 先经 Menu.Sync 建一个称重品项（ByWeight + 0.1 步长，schema QtyStep multipleOf 0.1），再下单
        await SyncWeighedDishAsync(host, refs, "d_weighed_t1", "称重鲈鱼", 0.1m);

        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 2m, "宫保鸡丁", "d_kungpao"),
            Line(2, 1.332m, "称重鲈鱼", "d_weighed_t1"));
        Assert.Equal(2, created.DetailCount);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.TerminalId}/ActiveItems");
        var byPiece = screen.Details.Single(row => row.DetailId == created.DetailIds[0]);
        var byWeight = screen.Details.Single(row => row.DetailId == created.DetailIds[1]);

        Assert.Equal("ByPiece", byPiece.SaleMode);
        Assert.Equal("ByWeight", byWeight.SaleMode);
        Assert.Equal(1.332m, byWeight.Qty);
        Assert.Equal(1.332m, byWeight.RemainingQty);
        Assert.Equal(0.1m, byWeight.QtyStepSnapshot);

        // 线上 JSON 字段名 = SaleMode（PascalCase，前端 prototype 直接读这个键）
        var raw = await host.Client.GetStringAsync($"/api/Terminal/{refs.TerminalId}/ActiveItems");
        var json = JsonNode.Parse(raw)!;
        var details = json["Details"]!.AsArray();
        var byPieceJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == created.DetailIds[0].ToString("D"));
        var byWeightJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == created.DetailIds[1].ToString("D"));
        Assert.Equal("ByPiece", byPieceJson!["SaleMode"]!.GetValue<string>());
        Assert.Equal("ByWeight", byWeightJson!["SaleMode"]!.GetValue<string>());
    }

    private static async Task SyncWeighedDishAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        string itemCode,
        string dishName,
        decimal qtyStep)
    {
        var envelope = new JsonObject
        {
            ["EventId"] = Guid.NewGuid().ToString("D"),
            ["EventType"] = "Menu.Sync",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = At(-30),
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["Items"] = new JsonArray(
                    new JsonObject
                    {
                        ["ItemCode"] = itemCode,
                        ["ItemName"] = new JsonObject { ["zh-CN"] = dishName },
                        ["TypeCode"] = "HT",
                        ["SaleMode"] = "ByWeight",
                        ["QtyStep"] = qtyStep,
                        ["Unit"] = "千克",
                        ["IsEnabled"] = true,
                    }),
            },
        };

        using var content = new StringContent(envelope.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var parsed = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", parsed.ErrorCode);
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
            ["Timestamp"] = At(0),
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = PosOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = At(0),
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

        using var content = new StringContent(create.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var parsed = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", parsed.ErrorCode);
        return parsed;
    }

    private static JsonObject Line(int lineNo, decimal qty, string dishName, string itemCode) =>
        new()
        {
            ["LineNo"] = lineNo,
            ["ItemCode"] = itemCode,
            ["DishName"] = dishName,
            ["Qty"] = qty,
            ["IsGift"] = false,
            ["GiftQty"] = 0,
        };

    private static async Task<SeedRefs> LoadRefsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
        var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003");
        var terminal = await db.TerminalConfigs.AsNoTracking().SingleAsync(item => item.TerminalCode == "SCR-PREP-01");
        return new SeedRefs(store.StoreId, table.Uid, table.TableCode, terminal.Uid);
    }

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode, Guid TerminalId);
}
