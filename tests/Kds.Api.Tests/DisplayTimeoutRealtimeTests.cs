namespace Kds.Api.Tests;

using System.Net;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 作业屏超时实时判定（t_73460897）：<c>ActiveItems</c> / <c>Poll</c> 下发的 <c>IsTimeout</c> / <c>IsWarn</c>
/// 必须按**请求时刻**重算，不能只取快照加载时的 <c>LineState.IsTimeoutNow</c> 快照值；
/// 预警比例取 <c>StoreConfig.WarnRatio</c>（0.8），不是前端写死的 0.75。
/// </summary>
public sealed class DisplayTimeoutRealtimeTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    // ── 1. 超时按请求时刻重算 ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ActiveItems_recomputes_IsTimeout_when_request_passes_threshold_after_snapshot_load()
    {
        var start = At(10, 0);
        var clock = new MutableClock(start.AddSeconds(60));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        var terminalId = await LoadTerminalIdAsync(host);

        var detailId = await SeedLineAsync(host, start, line =>
        {
            line.LastFireAt = start;
            line.TotalTimeoutSeconds = 1200;
            line.NotifyState = (int)NotifyState.Fired;
        });

        // 快照在 elapsed=60s（未超时）时加载：快照里的 IsTimeoutNow=false
        await ReloadSnapshotAsync(host, clock);

        var before = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var beforeRow = before.Details.Single(row => row.DetailId == detailId);
        Assert.Equal(60, beforeRow.WaitSeconds);
        Assert.False(beforeRow.IsTimeout);

        // 不重载快照，只把时钟拨到阈值之后（1201s > 1200s）→ 响应必须按请求时刻重算
        clock.Now = start.AddSeconds(1201);
        var after = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var afterRow = after.Details.Single(row => row.DetailId == detailId);
        Assert.Equal(1201, afterRow.WaitSeconds);
        Assert.True(afterRow.IsTimeout, "WaitSeconds(1201) > TotalTimeoutSeconds(1200) 时 IsTimeout 必须为 true（实时重算）");
        Assert.True(afterRow.IsWarn);
    }

    [Fact]
    public async Task ActiveItems_keeps_IsTimeout_false_at_or_below_threshold()
    {
        var start = At(10, 0);
        var clock = new MutableClock(start.AddSeconds(60));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        var terminalId = await LoadTerminalIdAsync(host);

        var detailId = await SeedLineAsync(host, start, line =>
        {
            line.LastFireAt = start;
            line.TotalTimeoutSeconds = 1200;
            line.NotifyState = (int)NotifyState.Fired;
        });
        await ReloadSnapshotAsync(host, clock);

        // 阈值边界：已用 == 阈值（1200）→ 严格大于才算超时
        clock.Now = start.AddSeconds(1200);
        var atEdge = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var edgeRow = atEdge.Details.Single(row => row.DetailId == detailId);
        Assert.Equal(1200, edgeRow.WaitSeconds);
        Assert.False(edgeRow.IsTimeout, "已用 == 阈值不算超时（TimeoutPolicy 严格大于）");

        // 未到阈值
        clock.Now = start.AddSeconds(1199);
        var below = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var belowRow = below.Details.Single(row => row.DetailId == detailId);
        Assert.Equal(1199, belowRow.WaitSeconds);
        Assert.False(belowRow.IsTimeout);
    }

    // ── 2. 预警比例 = StoreConfig.WarnRatio(0.8)，不是前端 0.75 ────────────────────────────────

    [Fact]
    public async Task ActiveItems_IsWarn_uses_store_WarnRatio_0_8_not_frontend_0_75()
    {
        var start = At(10, 0);
        var clock = new MutableClock(start.AddSeconds(60));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        var terminalId = await LoadTerminalIdAsync(host);

        var detailId = await SeedLineAsync(host, start, line =>
        {
            line.LastFireAt = start;
            line.TotalTimeoutSeconds = 1200;
            line.NotifyState = (int)NotifyState.Fired;
        });
        await ReloadSnapshotAsync(host, clock);

        // 950s：0.75×1200=900 会误报预警；Store WarnRatio=0.8 → 960s 才预警
        clock.Now = start.AddSeconds(950);
        var early = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var earlyRow = early.Details.Single(row => row.DetailId == detailId);
        Assert.Equal(950, earlyRow.WaitSeconds);
        Assert.False(earlyRow.IsWarn, "950s < 1200×0.8=960s，不得按 0.75(900s) 提前进预警");
        Assert.False(earlyRow.IsTimeout);

        // 960s：达到阈值 × 0.8（≥ 预警边界）
        clock.Now = start.AddSeconds(960);
        var warn = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var warnRow = warn.Details.Single(row => row.DetailId == detailId);
        Assert.Equal(960, warnRow.WaitSeconds);
        Assert.True(warnRow.IsWarn, "960s ≥ 1200×0.8 应进预警");
        Assert.False(warnRow.IsTimeout);

        // 线上 JSON：PascalCase 下发 IsWarn / IsTimeout
        var raw = await host.Client.GetStringAsync($"/api/Terminal/{terminalId}/ActiveItems");
        var json = JsonNode.Parse(raw)!;
        var rowJson = json["Details"]!.AsArray()
            .Single(node => node!["DetailId"]!.GetValue<string>() == detailId.ToString("D"));
        Assert.True(rowJson!["IsWarn"]!.GetValue<bool>());
        Assert.False(rowJson["IsTimeout"]!.GetValue<bool>());
        Assert.Null(rowJson["isWarn"]);
    }

    [Fact]
    public async Task ActiveItems_IsWarn_follows_store_warn_ratio_config_after_reload()
    {
        var start = At(10, 0);
        var clock = new MutableClock(start.AddSeconds(60));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        var terminalId = await LoadTerminalIdAsync(host);

        var detailId = await SeedLineAsync(host, start, line =>
        {
            line.LastFireAt = start;
            line.TotalTimeoutSeconds = 1200;
            line.NotifyState = (int)NotifyState.Fired;
        });

        // 门店把预警比例改成 0.5 → 600s 就应进预警（快照重载后生效）
        await using (var db = host.CreateDbContext())
        {
            var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
            store.WarnRatio = 0.5m;
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host, clock);

        clock.Now = start.AddSeconds(599);
        var below = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        Assert.False(below.Details.Single(row => row.DetailId == detailId).IsWarn);

        clock.Now = start.AddSeconds(600);
        var atWarn = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        Assert.True(atWarn.Details.Single(row => row.DetailId == detailId).IsWarn);
    }

    // ── 3. 语义保持：等叫不计时；ProducedAt 定格后不再超时/不变色 ────────────────────────────

    [Fact]
    public async Task Hold_line_never_times_out_or_warns()
    {
        var start = At(10, 0);
        var clock = new MutableClock(start.AddSeconds(60));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        var terminalId = await LoadTerminalIdAsync(host);

        var detailId = await SeedLineAsync(host, start, line =>
        {
            line.LastFireAt = start;
            line.IsHold = true;
            line.TotalTimeoutSeconds = 1200;
            line.NotifyState = (int)NotifyState.Held;
        });
        await ReloadSnapshotAsync(host, clock);

        clock.Now = start.AddMinutes(40);
        var response = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = response.Details.Single(item => item.DetailId == detailId);
        Assert.Equal(0, row.WaitSeconds);
        Assert.False(row.IsTimeout, "等叫不计时：超过阈值也不得判超时");
        Assert.False(row.IsWarn);
    }

    [Fact]
    public async Task Produced_line_is_frozen_and_never_times_out()
    {
        var start = At(10, 0);
        var clock = new MutableClock(start.AddSeconds(60));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        var terminalId = await LoadTerminalIdAsync(host);

        var detailId = await SeedLineAsync(host, start, line =>
        {
            line.LastFireAt = start;
            line.ProducedAt = start.AddSeconds(100);
            line.ProducedSeconds = 100;
            line.TotalTimeoutSeconds = 1200;
            line.NotifyState = (int)NotifyState.Fired;
        });
        await ReloadSnapshotAsync(host, clock);

        clock.Now = start.AddMinutes(40);
        var response = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = response.Details.Single(item => item.DetailId == detailId);
        Assert.False(row.IsTimeout, "ProducedAt 定格后按 ProducedSeconds(100s) 判，不再超时");
        Assert.False(row.IsWarn);
    }

    // ── 4. Poll/推送同一口径（TryBuildDetailRow）──────────────────────────────────────────────

    [Fact]
    public async Task TryBuildDetailRow_recomputes_timeout_for_poll_and_push()
    {
        var start = At(10, 0);
        var clock = new MutableClock(start.AddSeconds(60));
        await using var host = await KdsApiTestHost.StartAsync(clock: clock);
        var terminalId = await LoadTerminalIdAsync(host);

        var detailId = await SeedLineAsync(host, start, line =>
        {
            line.LastFireAt = start;
            line.TotalTimeoutSeconds = 1200;
            line.NotifyState = (int)NotifyState.Fired;
        });
        await ReloadSnapshotAsync(host, clock);

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetTerminal(terminalId, out var terminal));
        Assert.True(snapshot.TryGetLine(detailId, out var line));
        Assert.False(line.IsTimeoutNow, "快照里仍是加载时刻的旧值（未超时）");

        var display = host.Services.GetRequiredService<DisplayQueryService>();
        Assert.True(display.TryBuildDetailRow(terminal, line, terminal.DefaultView, false, start.AddSeconds(1210), out var pollRow));
        Assert.True(pollRow!.IsTimeout, "Poll/推送增量必须按 now 重算 IsTimeout");
        Assert.True(pollRow.IsWarn);
        Assert.Equal(1210, pollRow.WaitSeconds);
    }

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host, MutableClock clock)
    {
        await using var db = host.CreateDbContext();
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        snapshot.Load(await SnapshotLoader.LoadAsync(db, clock.GetLocalNow()));
    }

    private static async Task<Guid> LoadTerminalIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return (await db.TerminalConfigs.AsNoTracking().SingleAsync(item => item.TerminalCode == "SCR-PREP-01")).Uid;
    }

    /// <summary>种一行在制作中的明细（直接写库；不做 POS 事件，专注超时判定输入）。</summary>
    private static async Task<Guid> SeedLineAsync(KdsApiTestHost host, DateTimeOffset start, Action<OrderDetail> configure)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
        store.WarnRatio = 0.8m;
        var dish = await db.DishItems.AsNoTracking().OrderBy(item => item.Uid).FirstAsync();
        var table = await db.DiningTables.AsNoTracking().OrderBy(row => row.Uid).FirstAsync();
        var businessDate = DateOnly.FromDateTime(start.Date);

        var orderId = Guid.NewGuid();
        db.OrderHeaders.Add(new OrderHeader
        {
            OrderId = orderId,
            StoreId = store.StoreId,
            PosOrderNo = "TO-" + Guid.NewGuid().ToString("N")[..10],
            OrderType = OrderType.DineIn,
            GuestCount = 2,
            TableUids = table.Uid.ToString("D"),
            PosSource = "Tests",
            IsSharedTable = false,
            IsHeld = false,
            OrderCreateTime = start,
            ReceivedAt = start,
            BusinessDate = businessDate,
            OrderStatus = OrderStatus.Normal,
            Version = 1,
            CreatedAt = start,
            CreatedBy = "Tests",
            UpdatedAt = start,
            UpdatedBy = "Tests",
        });
        db.OrderTableRels.Add(new OrderTableRel
        {
            Uid = Guid.NewGuid(),
            OrderId = orderId,
            TableId = table.Uid,
            TableCodeSnapshot = table.TableCode,
            SortOrderSnapshot = table.SortOrder,
            AreaNameSnapshot = table.AreaName,
            Status = "Active",
            OpenedAt = start,
            CreatedAt = start,
            CreatedBy = "Tests",
            UpdatedAt = start,
            UpdatedBy = "Tests",
            IsDeleted = false,
        });

        var detailId = Guid.NewGuid();
        var detail = new OrderDetail
        {
            DetailId = detailId,
            OrderId = orderId,
            TableId = table.Uid,
            LineNo = 1,
            DishItemId = dish.Uid,
            DishName = dish.ItemName,
            Qty = 1m,
            CompletedQty = 0m,
            CancelledQty = 0m,
            QtyStepSnapshot = 1m,
            Unit = "份",
            TableNo = table.TableCode,
            TableSortOrder = table.SortOrder,
            IsGift = false,
            GiftQty = 0m,
            IsCancel = false,
            IsRemind = false,
            IsTimeout = false,
            RemindCount = 0,
            VoidQty = 0m,
            WorkflowStage = WorkflowStage.Prep,
            StageStatus = StageStatus.Waiting,
            StagePathSnapshot = "Prep,Cook,Expo",
            StatusUpdatedAt = start,
            TotalWaitBeginTime = start,
            TotalTimeoutSeconds = 1200,
            TotalTimeoutSource = TimeoutSource.Store,
            BusinessDate = businessDate,
            MealPeriod = MealPeriod.Breakfast,
            IsCrossDay = false,
            CrossDayDays = 0,
            Version = 1,
            CreatedAt = start,
            CreatedBy = "Tests",
            UpdatedAt = start,
            UpdatedBy = "Tests",
            IsDeleted = false,
        };
        configure(detail);
        db.OrderDetails.Add(detail);
        await db.SaveChangesAsync();
        return detailId;
    }

    private static DateTimeOffset At(int hour, int minute)
        => new(2026, 12, 20, hour, minute, 0, Offset);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.CreateCustomTimeZone(
            "KdsTimeoutTestFixed",
            Offset,
            "KdsTimeoutTestFixed",
            "KdsTimeoutTestFixed");
    }
}
