namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 入站 <c>StoreId</c> 全链路 string 契约测试（<c>docs/Design/store-id-string-migration.md</c> §3.9）：
/// string 合法值受理并逐列落库；JSON number / 空串 / 超 32 字符被 schema 拒收；
/// 格式合法但与本店 <c>StoreConfig.StoreId</c> 不一致 → 400 + Reason <c>StoreIdMismatch</c> 且零业务写入。
/// </summary>
public sealed class StoreIdStringContractTests
{
    [Fact]
    public async Task Inbound_StoreId_string_matching_config_is_accepted()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        Assert.Equal("123", refs.StoreId);

        var eventId = Guid.NewGuid();
        var root = BuildEvent(eventId, refs, "T20261216001");

        var (status, body) = await PostEventAsync(host, root.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(eventId, response.EventId);

        await using var db = host.CreateDbContext();
        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
        Assert.Equal("123", header.StoreId);

        var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
        Assert.Equal("123", eventLog.StoreId);

        var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
        Assert.Equal("123", operation.StoreId);
    }

    [Fact]
    public async Task Inbound_StoreId_as_json_number_is_rejected()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var root = BuildEvent(Guid.NewGuid(), refs, "T20261216002");
        root["StoreId"] = 123;

        var (status, body) = await PostEventAsync(host, root.ToJsonString());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Contains("$.StoreId", error.Reason, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261216002"));
    }

    [Fact]
    public async Task Inbound_StoreId_empty_string_is_rejected()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var root = BuildEvent(Guid.NewGuid(), refs, "T20261216003");
        root["StoreId"] = string.Empty;

        var (status, body) = await PostEventAsync(host, root.ToJsonString());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Contains("$.StoreId", error.Reason, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261216003"));
    }

    [Fact]
    public async Task Inbound_StoreId_longer_than_32_chars_is_rejected()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var root = BuildEvent(Guid.NewGuid(), refs, "T20261216004");
        root["StoreId"] = new string('1', 33);

        var (status, body) = await PostEventAsync(host, root.ToJsonString());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Contains("$.StoreId", error.Reason, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261216004"));
    }

    [Fact]
    public async Task Inbound_StoreId_not_matching_store_config_is_rejected_with_StoreIdMismatch()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var eventId = Guid.NewGuid();
        var root = BuildEvent(eventId, refs, "T20261216005");
        root["StoreId"] = "999";

        var (status, body) = await PostEventAsync(host, root.ToJsonString());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("StoreIdMismatch", error.Reason);

        // 强校验早于任何业务写入：订单 / 事件日志 / 操作日志均零新增
        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.OrderHeaders.AsNoTracking().CountAsync(order => order.PosOrderNo == "T20261216005"));
        Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
        Assert.Equal(0, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
    }

    [Fact]
    public async Task Inbound_StoreId_letters_matching_config_are_accepted()
    {
        await using var host = await KdsApiTestHost.StartAsync(storeId: "S001");
        var refs = await LoadRefsAsync(host);
        Assert.Equal("S001", refs.StoreId);
        var eventId = Guid.NewGuid();
        var root = BuildEvent(eventId, refs, "T20261216006");
        Assert.Equal("S001", root["StoreId"]!.GetValue<string>());

        var (status, body) = await PostEventAsync(host, root.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("T20261216006", response.PosOrderNo);

        await using var db = host.CreateDbContext();
        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
        Assert.Equal("S001", header.StoreId);
        var storeConfig = await db.StoreConfigs.AsNoTracking().SingleAsync();
        Assert.Equal("S001", storeConfig.StoreId);
    }

    private static async Task<SeedRefs> LoadRefsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
        var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003");

        return new SeedRefs(store.StoreId, table.Uid, table.TableCode);
    }

    private static JsonObject BuildEvent(Guid eventId, SeedRefs refs, string posOrderNo) => new()
    {
        ["EventId"] = eventId.ToString("D"),
        ["EventType"] = "Order.Create",
        ["PosSource"] = "SelfPos01",
        ["StoreId"] = refs.StoreId,
        ["Timestamp"] = "2026-12-16T10:30:00+08:00",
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
                    ["TableId"] = refs.TableId.ToString("D"),
                    ["TableCode"] = refs.TableCode,
                    ["SortOrder"] = 1,
                    ["AreaName"] = "一楼大厅",
                }),
            ["Lines"] = new JsonArray(
                new JsonObject
                {
                    ["LineNo"] = 1,
                    ["ItemCode"] = "d_kungpao",
                    ["DishName"] = "宫保鸡丁",
                    ["Qty"] = 1,
                    ["IsGift"] = false,
                    ["GiftQty"] = 0,
                }),
        },
    };

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode);
}
