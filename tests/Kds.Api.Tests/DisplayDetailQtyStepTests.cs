namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 作业屏明细行契约测试：<c>DetailRowDto.QtyStepSnapshot</c> 必须把行快照的步长原样下发
/// （桌台模式「部分划」弹窗按步长校验数量 / 决定是否显示小数点；不再由前端猜默认值）。
/// </summary>
public sealed class DisplayDetailQtyStepTests
{
    private const string PosOrderNo = "T20261228991";

    private static readonly DateTimeOffset TimelineOrigin = new(
        DateTimeOffset.Now.Year,
        DateTimeOffset.Now.Month,
        DateTimeOffset.Now.Day,
        DateTimeOffset.Now.Hour,
        DateTimeOffset.Now.Minute,
        DateTimeOffset.Now.Second,
        DateTimeOffset.Now.Offset);

    private static string At(int hour, int minute) =>
        TimelineOrigin
            .AddMinutes(((hour - 10) * 60) + (minute - 30) - 60)
            .ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    [Fact]
    public async Task ActiveItems_detail_row_carries_qty_step_snapshot()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // 行 1：POS 明确带 QtyStep=0.5（称重 / 半份菜）；行 2：不带 QtyStep，落默认 1
        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 1m, "宫保鸡丁", "d_kungpao", qtyStep: 0.5m),
            Line(2, 2m, "拍黄瓜", "d_cucumber"));
        Assert.Equal(2, created.DetailCount);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var halfStep = screen.Details.Single(row => row.DetailId == created.DetailIds[0]);
        var defaultStep = screen.Details.Single(row => row.DetailId == created.DetailIds[1]);

        Assert.Equal(0.5m, halfStep.QtyStepSnapshot);
        Assert.Equal(1m, defaultStep.QtyStepSnapshot);

        // 线上 JSON 字段名 = QtyStepSnapshot（PascalCase，前端 prototype 直接读这个键）
        var raw = await host.Client.GetStringAsync($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var json = JsonNode.Parse(raw)!;
        var details = json["Details"]!.AsArray();
        var halfJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == created.DetailIds[0].ToString("D"));
        var defaultJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == created.DetailIds[1].ToString("D"));
        Assert.Equal(0.5m, halfJson!["QtyStepSnapshot"]!.GetValue<decimal>());
        Assert.Equal(1m, defaultJson!["QtyStepSnapshot"]!.GetValue<decimal>());

        // 落库值就是下发值来源（直连同一个 SQLite 文件核对）
        await using var db = host.CreateDbContext();
        var persisted = await db.OrderDetails
            .AsNoTracking()
            .Where(detail => detail.OrderId == created.OrderId)
            .OrderBy(detail => detail.LineNo)
            .ToListAsync();
        Assert.Equal(2, persisted.Count);
        Assert.Equal(0.5m, persisted[0].QtyStepSnapshot);
        Assert.Equal(1m, persisted[1].QtyStepSnapshot);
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
            ["Timestamp"] = At(10, 30),
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = PosOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = At(10, 30),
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

    private static JsonObject Line(
        int lineNo,
        decimal qty,
        string dishName,
        string itemCode,
        decimal? qtyStep = null)
    {
        var line = new JsonObject
        {
            ["LineNo"] = lineNo,
            ["ItemCode"] = itemCode,
            ["DishName"] = dishName,
            ["Qty"] = qty,
            ["IsGift"] = false,
            ["GiftQty"] = 0,
        };
        if (qtyStep is not null)
        {
            line["QtyStep"] = qtyStep.Value;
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

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode, Guid PrepTerminalId);
}
