namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Api.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 归档/营业日/日志-卡 8（设计 <c>docs/Design/archive-businessday-logs.md</c> §9.7 / B42）：
/// 展示字段最小集 —— <c>OrderDetail.IsCrossDay/CrossDayDays</c> → <see cref="SnapshotLoader"/> →
/// <see cref="Kds.Core.Domain.LineSnapshot"/> → <see cref="DetailRowDto"/>（随 <c>ActiveItems</c> / <c>Poll</c> 下发，PascalCase）。
/// </summary>
public sealed class DisplayCrossDayFieldsTests
{
    private const string PosOrderNo = "T20261229991";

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
    public async Task ActiveItems_cross_day_row_outputs_IsCrossDay_true_and_CrossDayDays_in_pascal_case()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        var created = await CreateOrderAsync(
            host,
            refs,
            Line(1, 1m, "宫保鸡丁", "d_kungpao"),
            Line(2, 2m, "拍黄瓜", "d_cucumber"));
        Assert.Equal(2, created.DetailCount);

        // 普通行（未跨日）：两个字段输出 false / 0
        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var normalBefore = before.Details.Single(row => row.DetailId == created.DetailIds[0]);
        Assert.False(normalBefore.IsCrossDay);
        Assert.Equal(0, normalBefore.CrossDayDays);
        var otherBefore = before.Details.Single(row => row.DetailId == created.DetailIds[1]);
        Assert.False(otherBefore.IsCrossDay);
        Assert.Equal(0, otherBefore.CrossDayDays);

        // 卡 7 写库后的形态：行 1 跨日挂 2 天（列已存在，这里直连同一个 SQLite 文件改列）
        await using (var db = host.CreateDbContext())
        {
            var crossDayDetail = await db.OrderDetails.SingleAsync(row => row.DetailId == created.DetailIds[0]);
            crossDayDetail.IsCrossDay = true;
            crossDayDetail.CrossDayDays = 2;
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var crossDayRow = screen.Details.Single(row => row.DetailId == created.DetailIds[0]);
        var normalRow = screen.Details.Single(row => row.DetailId == created.DetailIds[1]);
        Assert.True(crossDayRow.IsCrossDay);
        Assert.Equal(2, crossDayRow.CrossDayDays);
        Assert.False(normalRow.IsCrossDay);
        Assert.Equal(0, normalRow.CrossDayDays);

        // 线上 JSON：字段名 PascalCase，且两行都带这两个键（值类型默认值也序列化）
        var raw = await host.Client.GetStringAsync($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var json = JsonNode.Parse(raw)!;
        var details = json["Details"]!.AsArray();
        var crossDayJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == created.DetailIds[0].ToString("D"));
        var normalJson = details.Single(node => node!["DetailId"]!.GetValue<string>() == created.DetailIds[1].ToString("D"));

        Assert.True(crossDayJson!["IsCrossDay"]!.GetValue<bool>());
        Assert.Equal(2, crossDayJson["CrossDayDays"]!.GetValue<int>());
        Assert.False(normalJson!["IsCrossDay"]!.GetValue<bool>());
        Assert.Equal(0, normalJson["CrossDayDays"]!.GetValue<int>());

        // PascalCase：小写 camelCase 键不存在
        Assert.Null(crossDayJson["isCrossDay"]);
        Assert.Null(crossDayJson["crossDayDays"]);
        Assert.Null(normalJson["isCrossDay"]);
        Assert.Null(normalJson["crossDayDays"]);

        // Poll 增量走同一条 ToDto（TerminalSyncService → DisplayQueryService.TryBuildDetailRow）：两字段同样带上
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetTerminal(refs.PrepTerminalId, out var prepTerminal));
        Assert.True(snapshot.TryGetLine(created.DetailIds[0], out var crossDayLine));
        var display = host.Services.GetRequiredService<DisplayQueryService>();
        Assert.True(display.TryBuildDetailRow(prepTerminal, crossDayLine, prepTerminal.DefaultView, false, DateTimeOffset.Now, out var pollRow));
        Assert.True(pollRow!.IsCrossDay);
        Assert.Equal(2, pollRow.CrossDayDays);
        Assert.True(snapshot.TryGetLine(created.DetailIds[1], out var normalLine));
        Assert.True(display.TryBuildDetailRow(prepTerminal, normalLine, prepTerminal.DefaultView, false, DateTimeOffset.Now, out var pollNormalRow));
        Assert.False(pollNormalRow!.IsCrossDay);
        Assert.Equal(0, pollNormalRow.CrossDayDays);
    }

    [Fact]
    public void DetailRowDto_defaults_keep_legacy_construction_and_cross_day_off()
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

        Assert.False(dto.IsCrossDay);
        Assert.Equal(0, dto.CrossDayDays);
        Assert.False(dto.SoldOutPending);
        Assert.Equal(1m, dto.QtyStepSnapshot);

        // JSON 形状（线上口径 WireJson = PascalCase，与 MVC 管道一致）：两字段始终序列化
        var json = WireJson.Serialize(dto);
        Assert.Contains("\"IsCrossDay\":false", json, StringComparison.Ordinal);
        Assert.Contains("\"CrossDayDays\":0", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"isCrossDay\"", json, StringComparison.Ordinal);

        var crossDay = dto with { IsCrossDay = true, CrossDayDays = 2 };
        Assert.True(crossDay.IsCrossDay);
        Assert.Equal(2, crossDay.CrossDayDays);
        var crossJson = WireJson.Serialize(crossDay);
        Assert.Contains("\"IsCrossDay\":true", crossJson, StringComparison.Ordinal);
        Assert.Contains("\"CrossDayDays\":2", crossJson, StringComparison.Ordinal);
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
        return new SeedRefs(store.StoreId, table.Uid, table.TableCode, terminal.Uid);
    }

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode, Guid PrepTerminalId);
}
