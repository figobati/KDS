namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// tester 独立验收（t_11d22867）：走真 Kestrel 的 <c>Poll</c> HTTP 增量路径验证超时/预警实时判定。
/// </summary>
/// <remarks>
/// 与 coder 的单测不同点：这里不直接调 <c>DisplayQueryService.TryBuildDetailRow</c>，
/// 而是 ① 发真实 <c>Order.Create</c> 建行 → ② 把 <c>LastFireAt</c> 拨到 25′ 前（> 1200s）→
/// ③ 发 <c>Item.Notice</c> 让该行进 <c>Poll</c> 的 Revision 窗口 → ④ <c>GET /api/Terminal/{id}/Poll</c>
/// 断言 <c>UpsertDetails</c> 下发的 <c>IsTimeout</c>/<c>IsWarn</c> 按请求时刻重算；
/// 再把 <c>LastFireAt</c> 拨到 15.5′（930s &lt; 0.8×1200=960s）断言不得进预警（旧前端 0.75=900s 会误报）。
/// </remarks>
public sealed class AcceptancePollTimeoutRealtimeTests
{
    private const string PosOrderNo = "T20261231011";

    private static DateTimeOffset TimelineOrigin => DateTimeOffset.Now;

    [Fact]
    public async Task Poll_http_upsert_recomputes_timeout_and_warn_at_request_time()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);

        // ① 真实 Order.Create（走 POS 入站契约，落库 + 更新快照 + 记 Revision）
        var created = await CreateOrderAsync(host, refs, 1m, "宫保鸡丁", "d_kungpao");
        var detailId = Assert.Single(created.DetailIds);

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var beforeRow = before.Details.Single(item => item.DetailId == detailId);
        Assert.False(beforeRow.IsTimeout);
        Assert.False(beforeRow.IsWarn);

        // ② 把 LastFireAt 拨到 25′ 前（1500s > 1200s），NotifyState=Fired
        await BackdateAsync(host, detailId, 1500);

        // ③ Item.Notice 让该行进 Revision 窗口（不重载快照：PosEventService 用库里的最新行刷新投影）
        var noticeAt = Iso(DateTimeOffset.Now);
        var (noticeStatus, noticeBody) = await PostEventAsync(
            host,
            BuildItemNoticeEvent(Guid.NewGuid(), refs, lineNo: 1, noticeName: "先上", occurredAt: noticeAt).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, noticeStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(noticeBody).ErrorCode);

        // ④ Poll HTTP 增量：按请求时刻重算 → 超时
        var poll = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={before.Revision}");
        Assert.True(poll.RevChanged);
        var pollRow = poll.UpsertDetails.Single(item => item.DetailId == detailId);
        Assert.True(pollRow.WaitSeconds >= 1500, $"WaitSeconds 应 ≈1500（实测 {pollRow.WaitSeconds}）");
        Assert.True(pollRow.IsTimeout, "Poll 增量：WaitSeconds(≥1500) > TotalTimeoutSeconds(1200) → IsTimeout=true");
        Assert.True(pollRow.IsWarn, "Poll 增量：已过 0.8×1200=960s → IsWarn=true");

        // ActiveItems 与 Poll 同口径
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var afterRow = after.Details.Single(item => item.DetailId == detailId);
        Assert.True(afterRow.IsTimeout);
        Assert.True(afterRow.IsWarn);

        // 原始 JSON：PascalCase，IsWarn 是服务端字段（不是 camelCase）
        var raw = await host.Client.GetStringAsync($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        var rawRow = JsonNode.Parse(raw)!["Details"]!.AsArray()
            .Single(node => node!["DetailId"]!.GetValue<string>() == detailId.ToString("D"));
        Assert.True(rawRow!["IsTimeout"]!.GetValue<bool>());
        Assert.True(rawRow["IsWarn"]!.GetValue<bool>());
        Assert.Null(rawRow["isWarn"]);

        // ⑤ 拨回 15.5′（930s）：低于 0.8×1200=960s → 不得预警、不得超时（旧前端 0.75=900s 会误报预警）
        await BackdateAsync(host, detailId, 930);
        var (secondStatus, _) = await PostEventAsync(
            host,
            BuildItemNoticeEvent(Guid.NewGuid(), refs, lineNo: 1, noticeName: "先上2", occurredAt: Iso(DateTimeOffset.Now.AddSeconds(1))).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, secondStatus);

        var poll2 = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={poll.ServerRevision}");
        var pollRow2 = poll2.UpsertDetails.Single(item => item.DetailId == detailId);
        Assert.False(pollRow2.IsTimeout);
        Assert.False(pollRow2.IsWarn, "930s < 960s(0.8×1200) → IsWarn 必须为 false（不得按 0.75 提前预警）");

        // 拨到 17′（1020s ∈ [960, 1200]）→ 预警但不超时
        await BackdateAsync(host, detailId, 1020);
        var (thirdStatus, _) = await PostEventAsync(
            host,
            BuildItemNoticeEvent(Guid.NewGuid(), refs, lineNo: 1, noticeName: "先上3", occurredAt: Iso(DateTimeOffset.Now.AddSeconds(2))).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, thirdStatus);

        var poll3 = await host.GetAsync<PollResponse>(
            $"/api/Terminal/{refs.PrepTerminalId}/Poll?sinceRevision={poll2.ServerRevision}");
        var pollRow3 = poll3.UpsertDetails.Single(item => item.DetailId == detailId);
        Assert.True(pollRow3.IsWarn);
        Assert.False(pollRow3.IsTimeout);

        // 收尾：取消订单
        await PostEventAsync(
            host,
            BuildEnvelope(Guid.NewGuid(), refs, "Order.Cancel", Iso(DateTimeOffset.Now.AddSeconds(3)), new JsonObject { ["PosOrderNo"] = PosOrderNo }).ToJsonString());
    }

    private static async Task BackdateAsync(KdsApiTestHost host, Guid detailId, int secondsAgo)
    {
        await using var db = host.CreateDbContext();
        var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
        detail.LastFireAt = DateTimeOffset.Now.AddSeconds(-secondsAgo);
        detail.NotifyState = (int)NotifyState.Fired;
        detail.TotalTimeoutSeconds = 1200;
        await db.SaveChangesAsync();
    }

    private static async Task<PosEventResponse> CreateOrderAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        decimal qty,
        string dishName,
        string itemCode)
    {
        var ts = Iso(DateTimeOffset.Now);
        var line = new JsonObject
        {
            ["LineNo"] = 1,
            ["ItemCode"] = itemCode,
            ["DishName"] = dishName,
            ["Qty"] = qty,
            ["IsGift"] = false,
            ["GiftQty"] = 0,
        };
        var create = new JsonObject
        {
            ["EventId"] = Guid.NewGuid().ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = ts,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = PosOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = ts,
                ["IsSharedTable"] = false,
                ["Tables"] = new JsonArray(
                    new JsonObject
                    {
                        ["TableId"] = refs.TableId.ToString("D"),
                        ["TableCode"] = refs.TableCode,
                        ["SortOrder"] = 2,
                        ["AreaName"] = "一楼大厅",
                    }),
                ["Lines"] = new JsonArray(line),
            },
        };

        var (status, body) = await PostEventAsync(host, create.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        return response;
    }

    private static JsonObject BuildEnvelope(Guid eventId, SeedRefs refs, string eventType, string timestamp, JsonObject payload) => new()
    {
        ["EventId"] = eventId.ToString("D"),
        ["EventType"] = eventType,
        ["PosSource"] = "SelfPos01",
        ["StoreId"] = refs.StoreId,
        ["Timestamp"] = timestamp,
        ["ProtocolVersion"] = "1.0",
        ["Payload"] = payload,
    };

    private static JsonObject BuildItemNoticeEvent(
        Guid eventId,
        SeedRefs refs,
        int lineNo,
        string noticeName,
        string occurredAt)
        => BuildEnvelope(
            eventId,
            refs,
            "Item.Notice",
            occurredAt,
            new JsonObject
            {
                ["PosOrderNo"] = PosOrderNo,
                ["LineNo"] = lineNo,
                ["NoticeName"] = noticeName,
                ["OccurredAt"] = occurredAt,
            });

    private static string Iso(DateTimeOffset value)
        => value.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);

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

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode, Guid PrepTerminalId);
}
