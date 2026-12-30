namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 排序补齐（PRD 04 §3.1.1 / §3.2.3）：<see cref="DetailRowDto.TableSortOrder"/> =
/// 桌台排序号快照（堂食取 <c>DiningTable.SortOrder</c>，外卖单 <c>TableId=Guid.Empty</c> 恒 <see langword="null"/> 排最后）。
/// 随 <c>ActiveItems</c> / <c>Poll</c> 下发（PascalCase）。
/// </summary>
public sealed class DisplayTableSortOrderTests
{
    private const string PosOrderNo = "T20261231991";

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
    public async Task ActiveItems_dine_in_row_carries_DiningTable_SortOrder_and_takeout_is_null()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // 堂食：ka003 种子里 DiningTable.SortOrder = 2
        var dine = await CreateOrderAsync(host, refs, PosOrderNo, dineIn: true, Line(1, 1m, "宫保鸡丁", "d_kungpao"));
        Assert.Equal(1, dine.DetailCount);

        // 外卖：无桌台（Tables: [] → TableId=Guid.Empty）
        var take = await CreateOrderAsync(host, refs, "T20261231992", dineIn: false, Line(1, 1m, "宫保鸡丁", "d_kungpao"));
        Assert.Equal(1, take.DetailCount);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var dineRow = screen.Details.Single(row => row.DetailId == dine.DetailIds[0]);
        var takeRow = screen.Details.Single(row => row.DetailId == take.DetailIds[0]);

        Assert.Equal(2, dineRow.TableSortOrder);
        Assert.Equal(refs.TableSortOrder, dineRow.TableSortOrder);
        Assert.Null(takeRow.TableSortOrder);

        // 线上 JSON：PascalCase，堂食为数字、外卖为 null
        var raw = await host.Client.GetStringAsync($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var json = JsonNode.Parse(raw)!;
        var details = json["Details"]!.AsArray();
        var dineJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == dine.DetailIds[0].ToString("D"));
        var takeJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == take.DetailIds[0].ToString("D"));
        Assert.Equal(2, dineJson!["TableSortOrder"]!.GetValue<int>());
        Assert.Null(takeJson!["TableSortOrder"]);
        Assert.True(takeJson.AsObject().ContainsKey("TableSortOrder"), "外卖行也应带 TableSortOrder 键（值为 null）");
        Assert.Null(dineJson["tableSortOrder"]);
    }

    [Fact]
    public async Task TableSortOrder_follows_DiningTable_SortOrder_after_projection_reload()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        var created = await CreateOrderAsync(host, refs, PosOrderNo, dineIn: true, Line(1, 1m, "宫保鸡丁", "d_kungpao"));

        // 管理端改 DiningTable.SortOrder（订单行的 OrderDetail.TableSortOrder 快照不改）→ 重载投影后 DTO 跟着走
        await using (var db = host.CreateDbContext())
        {
            var table = await db.DiningTables.SingleAsync(item => item.Uid == refs.TableId);
            table.SortOrder = 7;
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = screen.Details.Single(item => item.DetailId == created.DetailIds[0]);
        Assert.Equal(7, row.TableSortOrder);

        // Poll 增量走同一条 ToDto（TryBuildDetailRow）：同样带上
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetTerminal(refs.PrepTerminalId, out var terminal));
        Assert.True(snapshot.TryGetLine(created.DetailIds[0], out var line));
        var display = host.Services.GetRequiredService<DisplayQueryService>();
        Assert.True(display.TryBuildDetailRow(terminal, line, terminal.DefaultView, false, DateTimeOffset.Now, out var pollRow));
        Assert.Equal(7, pollRow!.TableSortOrder);
    }

    [Fact]
    public void DetailRowDto_defaults_keep_legacy_construction_and_TableSortOrder_null()
    {
        var dto = new DetailRowDto(
            Guid.NewGuid(),
            Guid.NewGuid(),
            Guid.NewGuid(),
            "A01",
            "A01",
            "一楼大厅",
            1,
            "宫保鸡丁",
            null,
            null,
            null,
            1m,
            0m,
            0m,
            1m,
            "份",
            "Prep",
            "Waiting",
            1,
            false,
            false,
            false,
            false,
            false,
            null,
            false,
            900,
            0,
            "k",
            false);

        Assert.Null(dto.TableSortOrder);

        var json = WireJson.Serialize(dto);
        Assert.Contains("\"TableSortOrder\":null", json, StringComparison.Ordinal);

        var withSort = dto with { TableSortOrder = 5 };
        Assert.Contains("\"TableSortOrder\":5", WireJson.Serialize(withSort), StringComparison.Ordinal);
    }

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var journal = host.Services.GetRequiredService<RevisionJournal>();
        await using var db = host.CreateDbContext();
        var data = await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now);
        snapshot.Load(data);
        journal.Reset(snapshot.Revision);
    }

    private static async Task<PosEventResponse> CreateOrderAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        string posOrderNo,
        bool dineIn,
        params JsonObject[] lines)
    {
        var tables = new JsonArray();
        if (dineIn)
        {
            tables.Add(new JsonObject
            {
                ["TableId"] = refs.TableId.ToString("D"),
                ["TableCode"] = refs.TableCode,
                ["SortOrder"] = refs.TableSortOrder,
                ["AreaName"] = "一楼大厅",
            });
        }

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
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = dineIn ? "DineIn" : "Takeaway",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = At(10, 30),
                ["IsSharedTable"] = false,
                ["Tables"] = tables,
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
        string itemCode)
        => new()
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
        return new SeedRefs(store.StoreId, table.Uid, table.TableCode, table.SortOrder, terminal.Uid);
    }

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode, int TableSortOrder, Guid PrepTerminalId);
}
