namespace Kds.Api.Tests;

using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 补推甄别 E3：<c>Order.Create</c> 的 <c>BusinessDate</c> / <c>MealPeriod</c> 按 <c>OrderCreateTime</c> 落库快照
/// （PRD 03 §2.13.2 规则 1-2、§2.13.3、§2.13.6；契约 §6.5 验收点 5 / §7 边界 1-2）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）；营业日边界取相对「今天」的下单时刻，避免硬编码日期随时间失效。
/// 餐段按 <c>StoreConfig.MealPeriods</c> 标准分区配置：Breakfast 06:00–10:30 / Lunch 10:30–14:00 /
/// Closed 14:00–17:00 / Dinner 17:00–21:30 / LateNight 21:30–次日 06:00。
/// </remarks>
public sealed class PosOrderCreateBusinessDateTests
{
    private const string StandardMealPeriodsJson =
        """
        [
          {"Code":"Breakfast","Start":"06:00","End":"10:30"},
          {"Code":"Lunch","Start":"10:30","End":"14:00"},
          {"Code":"Closed","Start":"14:00","End":"17:00"},
          {"Code":"Dinner","Start":"17:00","End":"21:30"},
          {"Code":"LateNight","Start":"21:30","End":"06:00"}
        ]
        """;

    [Fact]
    public async Task Order_create_at_055959_belongs_to_previous_business_day_and_late_night_meal_period()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await ConfigureMealPeriodsAsync(host);

        // 05:59:59 早于 06:00 营业日边界 → 归前一个营业日（左闭右开 [D 06:00, D+1 06:00)）
        var orderCreateTime = LocalAt(DateTimeOffset.Now.Date.AddDays(-1), 5, 59, 59);
        var expectedBusinessDate = DateOnly.FromDateTime(orderCreateTime.LocalDateTime).AddDays(-1);
        var eventId = Guid.NewGuid();

        var (status, body) = await PostEventAsync(
            host,
            BuildEvent(eventId, refs, "T-BD-055959", orderCreateTime).ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);

        await using var db = host.CreateDbContext();
        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
        Assert.Equal(orderCreateTime, header.OrderCreateTime);
        Assert.Equal(expectedBusinessDate, header.BusinessDate);
        Assert.Equal(MealPeriod.LateNight, header.MealPeriod);
        Assert.True(header.ReceivedAt > header.OrderCreateTime);

        var details = await db.OrderDetails.AsNoTracking()
            .Where(detail => detail.OrderId == response.OrderId)
            .ToListAsync();
        Assert.NotEmpty(details);
        Assert.All(details, detail => Assert.Equal(expectedBusinessDate, detail.BusinessDate));

        var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
        Assert.Equal(expectedBusinessDate, operation.BusinessDate);
    }

    [Fact]
    public async Task Order_create_at_060000_belongs_to_new_business_day_and_breakfast_meal_period()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await ConfigureMealPeriodsAsync(host);

        // 06:00:00 恰在营业日起点（左闭）→ 归当天新营业日
        var orderCreateTime = LocalAt(DateTimeOffset.Now.Date.AddDays(-1), 6, 0, 0);
        var expectedBusinessDate = DateOnly.FromDateTime(orderCreateTime.LocalDateTime);
        var eventId = Guid.NewGuid();

        var (status, body) = await PostEventAsync(
            host,
            BuildEvent(eventId, refs, "T-BD-060000", orderCreateTime).ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);

        await using var db = host.CreateDbContext();
        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
        Assert.Equal(expectedBusinessDate, header.BusinessDate);
        Assert.Equal(MealPeriod.Breakfast, header.MealPeriod);

        var details = await db.OrderDetails.AsNoTracking()
            .Where(detail => detail.OrderId == response.OrderId)
            .ToListAsync();
        Assert.All(details, detail => Assert.Equal(expectedBusinessDate, detail.BusinessDate));
    }

    [Fact]
    public async Task Order_created_at_2350_and_backfilled_after_midnight_still_belongs_to_order_day()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await ConfigureMealPeriodsAsync(host);

        // 昨天 23:50 下单，今天补推（接收时刻已过零点）→ 仍归下单日，而不是接收日
        var orderCreateTime = LocalAt(DateTimeOffset.Now.Date.AddDays(-1), 23, 50, 0);
        var orderDate = DateOnly.FromDateTime(orderCreateTime.LocalDateTime);
        var receivedDate = DateOnly.FromDateTime(DateTimeOffset.Now.LocalDateTime);
        Assert.NotEqual(orderDate, receivedDate);

        var eventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildEvent(eventId, refs, "T-BD-2350", orderCreateTime).ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);

        await using var db = host.CreateDbContext();
        var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
        Assert.Equal(receivedDate, DateOnly.FromDateTime(header.ReceivedAt.LocalDateTime));
        Assert.Equal(orderDate, header.BusinessDate);
        Assert.NotEqual(receivedDate, header.BusinessDate);
        Assert.Equal(MealPeriod.LateNight, header.MealPeriod);
    }

    [Fact]
    public async Task Cross_business_day_unfinished_slow_order_is_kept_with_original_business_date_snapshot()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.SingleAsync();
            Assert.Equal("MarkOnly", store.CrossDayHandleMode);
        }

        var refs = await ConfigureMealPeriodsAsync(host);

        // 昨天 23:50 下单的慢单：今天已是新营业日，但快照按 §2.14 默认 MarkOnly 保留、不改写
        var orderCreateTime = LocalAt(DateTimeOffset.Now.Date.AddDays(-1), 23, 50, 0);
        var orderDate = DateOnly.FromDateTime(orderCreateTime.LocalDateTime);
        var eventId = Guid.NewGuid();

        var (status, body) = await PostEventAsync(
            host,
            BuildEvent(eventId, refs, "T-BD-SLOW", orderCreateTime).ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var header = await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.OrderId == response.OrderId);
            Assert.Equal(orderDate, header.BusinessDate);
            Assert.Equal(OrderStatus.Normal, header.OrderStatus);

            var details = await db.OrderDetails.AsNoTracking()
                .Where(detail => detail.OrderId == response.OrderId)
                .ToListAsync();
            Assert.NotEmpty(details);
            Assert.All(details, detail =>
            {
                Assert.Equal(orderDate, detail.BusinessDate);
                Assert.Equal(WorkflowStage.Prep, detail.WorkflowStage);
                Assert.Equal(StageStatus.Waiting, detail.StageStatus);
                Assert.False(detail.IsCrossDay);
            });
        }

        // 慢单仍在作业屏可见（未被「营业日外」拒收或自动清理）
        var active = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{refs.PrepTerminalId}/ActiveItems");
        Assert.Contains(active.Details, row => row.DetailId == response.DetailIds[0]);
    }

    private static async Task<SeedRefs> ConfigureMealPeriodsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.SingleAsync();
        store.BusinessDayStartHour = 6;
        store.MealPeriods = StandardMealPeriodsJson;
        await db.SaveChangesAsync();

        var dish = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_kungpao");
        var terminal = await db.TerminalConfigs.AsNoTracking().SingleAsync(item => item.TerminalCode == "SCR-PREP-01");

        return new SeedRefs(store.StoreId, dish.Uid, terminal.Uid);
    }

    private static DateTimeOffset LocalAt(DateTime date, int hour, int minute, int second)
        => new(date.Add(new TimeSpan(hour, minute, second)), DateTimeOffset.Now.Offset);

    private static JsonObject BuildEvent(
        Guid eventId,
        SeedRefs refs,
        string posOrderNo,
        DateTimeOffset orderCreateTime)
    {
        var timestamp = orderCreateTime.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture);

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = timestamp,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = timestamp,
                ["IsSharedTable"] = false,
                ["Tables"] = new JsonArray(),
                ["Lines"] = new JsonArray(
                    new JsonObject
                    {
                        ["LineNo"] = 1,
                        ["ItemCode"] = "d_kungpao",
                        ["DishName"] = "宫保鸡丁",
                        ["Qty"] = 1,
                    }),
            },
        };
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed record SeedRefs(string StoreId, Guid DishId, Guid PrepTerminalId);
}
