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
/// 作业屏套餐显示（PRD D17 / 03 §2.12.2 / 08 §10.5.1，t_043b0335）：
/// <c>OrderDetail.IsComboItem/ComboNo/ComboName/ComboSeq</c> → <see cref="SnapshotLoader"/> →
/// <see cref="Kds.Api.Snapshot.LineState"/> → <see cref="DetailRowDto"/>（随 <c>ActiveItems</c> / <c>Poll</c> 下发，PascalCase）。
/// <list type="bullet">
/// <item>DetailRowDto 只加 3 个字段：<c>ComboNo</c> / <c>ComboName</c> / <c>ComboSeq</c>（不加 <c>ComboItemTotal</c>）；</item>
/// <item><c>ComboName</c> 按门店主语言 <c>MainLang</c> 解析（LocalizedText JSON 走 <c>ResolveName</c>，与打印侧同口径）；</item>
/// <item>普通行 / <c>ComboName</c> 为空的行：3 字段为 null，不编造值。</item>
/// </list>
/// </summary>
public sealed class DisplayComboFieldsTests
{
    private const string PosOrderNo = "T20261231981";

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
    public async Task ActiveItems_combo_row_outputs_ComboNo_ComboName_ComboSeq_in_pascal_case()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 1m, "宫保鸡丁", "d_kungpao"),
            Line(
                2,
                2m,
                "水煮鱼",
                "d_waterfish",
                isComboItem: true,
                comboNo: "C-981-01",
                comboName: "双人商务餐",
                comboSeq: 2,
                comboItemTotal: 4),
            // 套餐子项但 ComboName 为空（POS 没给套餐名）：ComboNo / ComboSeq 照下，ComboName 为 null，不编造
            Line(
                3,
                1m,
                "干锅花菜",
                "d_cauliflower",
                isComboItem: true,
                comboNo: "C-981-02",
                comboSeq: 1));
        Assert.Equal(3, created.DetailCount);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var normalRow = screen.Details.Single(row => row.DetailId == created.DetailIds[0]);
        var comboRow = screen.Details.Single(row => row.DetailId == created.DetailIds[1]);
        var namelessComboRow = screen.Details.Single(row => row.DetailId == created.DetailIds[2]);

        // 普通行：3 字段全 null，IsComboItem=false
        Assert.False(normalRow.IsComboItem);
        Assert.Null(normalRow.ComboNo);
        Assert.Null(normalRow.ComboName);
        Assert.Null(normalRow.ComboSeq);

        // 套餐子项：3 字段按落库值下发
        Assert.True(comboRow.IsComboItem);
        Assert.Equal("C-981-01", comboRow.ComboNo);
        Assert.Equal("双人商务餐", comboRow.ComboName);
        Assert.Equal(2, comboRow.ComboSeq);

        // ComboName 空：不编造（null），ComboNo / ComboSeq 原样
        Assert.True(namelessComboRow.IsComboItem);
        Assert.Equal("C-981-02", namelessComboRow.ComboNo);
        Assert.Null(namelessComboRow.ComboName);
        Assert.Equal(1, namelessComboRow.ComboSeq);

        // 线上 JSON：字段名 PascalCase；无 camelCase；不下发 ComboItemTotal（契约只加 3 字段）
        var raw = await host.Client.GetStringAsync($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var json = JsonNode.Parse(raw)!;
        var details = json["Details"]!.AsArray();
        var comboJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == created.DetailIds[1].ToString("D"));
        var normalJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == created.DetailIds[0].ToString("D"));
        var namelessJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == created.DetailIds[2].ToString("D"));

        Assert.Equal("C-981-01", comboJson!["ComboNo"]!.GetValue<string>());
        Assert.Equal("双人商务餐", comboJson["ComboName"]!.GetValue<string>());
        Assert.Equal(2, comboJson["ComboSeq"]!.GetValue<int>());
        Assert.Null(comboJson["ComboItemTotal"]);
        Assert.Null(normalJson!["ComboNo"]);
        Assert.Null(normalJson["ComboName"]);
        Assert.Null(normalJson["ComboSeq"]);
        Assert.Null(namelessJson!["ComboName"]);
        Assert.Null(comboJson["comboNo"]);
        Assert.Null(comboJson["comboName"]);
        Assert.Null(comboJson["comboSeq"]);

        // Poll 增量走同一条 ToDto（TerminalSyncService → DisplayQueryService.TryBuildDetailRow）：3 字段同样带上
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetTerminal(refs.PrepTerminalId, out var prepTerminal));
        Assert.True(snapshot.TryGetLine(created.DetailIds[1], out var comboLine));
        var display = host.Services.GetRequiredService<DisplayQueryService>();
        Assert.True(display.TryBuildDetailRow(prepTerminal, comboLine, prepTerminal.DefaultView, false, DateTimeOffset.Now, out var pollRow));
        Assert.Equal("C-981-01", pollRow!.ComboNo);
        Assert.Equal("双人商务餐", pollRow.ComboName);
        Assert.Equal(2, pollRow.ComboSeq);
        Assert.True(pollRow.IsComboItem);
        Assert.True(snapshot.TryGetLine(created.DetailIds[0], out var normalLine));
        Assert.True(display.TryBuildDetailRow(prepTerminal, normalLine, prepTerminal.DefaultView, false, DateTimeOffset.Now, out var pollNormalRow));
        Assert.Null(pollNormalRow!.ComboNo);
        Assert.Null(pollNormalRow.ComboName);
        Assert.Null(pollNormalRow.ComboSeq);
    }

    [Fact]
    public async Task ComboName_localized_json_is_resolved_by_store_MainLang()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        var created = await CreateOrderAsync(
            host,
            refs,
            Line(
                1,
                1m,
                "宫保鸡丁",
                "d_kungpao",
                isComboItem: true,
                comboNo: "C-981-11",
                comboName: "占位名",
                comboSeq: 1,
                comboItemTotal: 2));

        // 落库的 ComboName 是 LocalizedText JSON 原文（POS 可能写多语言 JSON）：快照按门店主语言（zh-CN）解析
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(row => row.DetailId == created.DetailIds[0]);
            detail.ComboName = "{\"en-US\":\"Combo for Two\",\"zh-CN\":\"双人商务餐\",\"zh-TW\":\"雙人商務餐\"}";
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var row = screen.Details.Single(item => item.DetailId == created.DetailIds[0]);
        Assert.Equal("双人商务餐", row.ComboName);
        Assert.Equal("C-981-11", row.ComboNo);
        Assert.Equal(1, row.ComboSeq);
    }

    [Fact]
    public void DetailRowDto_defaults_keep_legacy_construction_and_combo_fields_null()
    {
        // 既有构造（到 IsSoldOut 为止的 30 个位置参数，后面的可选参数全走默认值）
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

        Assert.Null(dto.ComboNo);
        Assert.Null(dto.ComboName);
        Assert.Null(dto.ComboSeq);

        // JSON 形状（线上口径 WireJson = PascalCase）：3 字段始终序列化；不改名、不新增 ComboItemTotal
        var json = WireJson.Serialize(dto);
        Assert.Contains("\"ComboNo\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"ComboName\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"ComboSeq\":null", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ComboItemTotal\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"comboNo\"", json, StringComparison.Ordinal);

        var combo = dto with { IsComboItem = true, ComboNo = "C-1", ComboName = "双人商务餐", ComboSeq = 3 };
        Assert.True(combo.IsComboItem);
        Assert.Equal("C-1", combo.ComboNo);
        Assert.Equal("双人商务餐", combo.ComboName);
        Assert.Equal(3, combo.ComboSeq);

        var comboJson = JsonNode.Parse(WireJson.Serialize(combo))!;
        Assert.Equal("C-1", comboJson["ComboNo"]!.GetValue<string>());
        Assert.Equal("双人商务餐", comboJson["ComboName"]!.GetValue<string>());
        Assert.Equal(3, comboJson["ComboSeq"]!.GetValue<int>());
        Assert.Null(comboJson["comboNo"]);
        Assert.Null(comboJson["ComboItemTotal"]);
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
        bool isComboItem = false,
        string? comboNo = null,
        string? comboName = null,
        int? comboSeq = null,
        int? comboItemTotal = null)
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
        if (isComboItem)
        {
            line["IsComboItem"] = true;
        }

        if (comboNo is not null)
        {
            line["ComboNo"] = comboNo;
        }

        if (comboName is not null)
        {
            line["ComboName"] = comboName;
        }

        if (comboSeq is not null)
        {
            line["ComboSeq"] = comboSeq;
        }

        if (comboItemTotal is not null)
        {
            line["ComboItemTotal"] = comboItemTotal;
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
