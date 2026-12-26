namespace Kds.Api.Tests;

using System.Net;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 沽清/报损卡 8（设计 <c>docs/Design/sold-out-void.md</c> §9.4 / C9）：快照沽清标记
/// <c>MasterSnapshotData.SoldOutByDish</c> + <c>DetailRowDto.SoldOutPending</c>。
/// </summary>
/// <remarks>
/// 走真宿主（真 SQLite 迁移 + 真种子），直接断言 <see cref="SnapshotLoader.LoadAsync"/> 派生的
/// <see cref="SoldOutState"/>（Pending / ActiveEffective / LimitedRemaining）与作业屏 <c>ActiveItems</c> 行上的
/// <c>SoldOutPending</c>；不写库路径（端点业务逻辑属卡 3/5/6/7）。
/// </remarks>
public sealed class SoldOutSnapshotTests
{
    // ── §9.4 派生全矩阵 ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task LoadAsync_derives_Pending_ActiveEffective_and_LimitedRemaining_from_open_logs()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (storeId, startHour) = await LoadStoreAsync(host);
        var dishIds = await PickDishIdsAsync(host, 10);
        var now = TruncateToSeconds(DateTimeOffset.Now);
        var businessDate = BusinessDateOf(now, startHour);

        // 0 仅 Requested → 申请中
        await AddLogAsync(host, storeId, dishIds[0], SoldOutRules.StatusRequested, now, businessDate);
        // 1 仅 Active + UntilManual → 已生效沽清，无限量
        await AddLogAsync(host, storeId, dishIds[1], SoldOutRules.StatusActive, now, businessDate);
        // 2 Active 限量 5/2 → 未耗尽（ActiveEffective=false），剩 3
        await AddLogAsync(host, storeId, dishIds[2], SoldOutRules.StatusActive, now, businessDate, log =>
        {
            log.SoldOutType = SoldOutRules.TypeLimitedQty;
            log.LimitQty = 5m;
            log.SoldQty = 2m;
        });
        // 3 Active 限量 5/7 → 超卖夹到 0，已生效
        await AddLogAsync(host, storeId, dishIds[3], SoldOutRules.StatusActive, now, businessDate, log =>
        {
            log.SoldOutType = SoldOutRules.TypeLimitedQty;
            log.LimitQty = 5m;
            log.SoldQty = 7m;
        });
        // 4 两条 Active 限量 5/1（剩 4）与 10/3（剩 7）→ 多条取最小 4
        await AddLogAsync(host, storeId, dishIds[4], SoldOutRules.StatusActive, now, businessDate, log =>
        {
            log.SoldOutType = SoldOutRules.TypeLimitedQty;
            log.LimitQty = 5m;
            log.SoldQty = 1m;
        });
        await AddLogAsync(host, storeId, dishIds[4], SoldOutRules.StatusActive, now, businessDate, log =>
        {
            log.SoldOutType = SoldOutRules.TypeLimitedQty;
            log.LimitQty = 10m;
            log.SoldQty = 3m;
        });
        // 5 Requested + Active UntilTime → Pending 与 ActiveEffective 同时置位
        await AddLogAsync(host, storeId, dishIds[5], SoldOutRules.StatusRequested, now, businessDate);
        await AddLogAsync(host, storeId, dishIds[5], SoldOutRules.StatusActive, now, businessDate, log =>
        {
            log.SoldOutType = SoldOutRules.TypeUntilTime;
            log.EndAt = now.AddHours(1);
        });
        // 6 Active 限量 5/5 → 刚好耗尽（已生效，剩 0）
        await AddLogAsync(host, storeId, dishIds[6], SoldOutRules.StatusActive, now, businessDate, log =>
        {
            log.SoldOutType = SoldOutRules.TypeLimitedQty;
            log.LimitQty = 5m;
            log.SoldQty = 5m;
        });
        // 7 已结束 / 已驳回记录不参与
        await AddLogAsync(host, storeId, dishIds[7], SoldOutRules.StatusEnded, now, businessDate);
        await AddLogAsync(host, storeId, dishIds[7], SoldOutRules.StatusRejected, now, businessDate);
        // 8 已软删的 Requested 不参与
        await AddLogAsync(host, storeId, dishIds[8], SoldOutRules.StatusRequested, now, businessDate, log => log.IsDeleted = true);
        // 9 他店的 Requested 不参与；本店 Active 限量但 LimitQty 为空的脏数据 → 无限量、未生效
        await AddLogAsync(host, "OTHER-STORE", dishIds[9], SoldOutRules.StatusRequested, now, businessDate);
        await AddLogAsync(host, storeId, dishIds[9], SoldOutRules.StatusActive, now, businessDate, log =>
        {
            log.SoldOutType = SoldOutRules.TypeLimitedQty;
            log.LimitQty = null;
            log.SoldQty = 0m;
        });

        await using var db = host.CreateDbContext();
        var data = await SnapshotLoader.LoadAsync(db, now);
        var soldOut = data.SoldOutByDish;

        // 9 的脏数据三项派生均为 false/null（等价于缺条目），字典只收有实际标记的品项
        Assert.Equal(7, soldOut.Count);
        Assert.False(soldOut.ContainsKey(dishIds[7]));
        Assert.False(soldOut.ContainsKey(dishIds[8]));
        Assert.False(soldOut.ContainsKey(dishIds[9]));

        Assert.Equal(new SoldOutState(true, false, null), soldOut[dishIds[0]]);
        Assert.Equal(new SoldOutState(false, true, null), soldOut[dishIds[1]]);
        Assert.Equal(new SoldOutState(false, false, 3m), soldOut[dishIds[2]]);
        Assert.Equal(new SoldOutState(false, true, 0m), soldOut[dishIds[3]]);
        Assert.Equal(new SoldOutState(false, false, 4m), soldOut[dishIds[4]]);
        Assert.Equal(new SoldOutState(true, true, null), soldOut[dishIds[5]]);
        Assert.Equal(new SoldOutState(false, true, 0m), soldOut[dishIds[6]]);
    }

    // ── DetailRowDto.SoldOutPending（C9） ──────────────────────────────────────────────────────

    [Fact]
    public async Task DetailRow_SoldOutPending_is_false_by_default_true_while_requested_and_cleared_after_approve()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (dishId, detailId, terminalId) = await PickCookDetailAsync(host);
        await SetDishIsSoldOutAsync(host, dishId, false);

        // 默认：无未结束沽清记录 → 字段存在且为 false（IsSoldOut 仍来自 DishItem.IsSoldOut）
        var rawBefore = await host.Client.GetStringAsync($"/api/Terminal/{terminalId}/ActiveItems");
        Assert.Contains("\"SoldOutPending\":false", rawBefore, StringComparison.Ordinal);
        var before = KdsApiTestHost.Parse<ActiveItemsResponse>(rawBefore);
        var beforeRow = before.Details.Single(row => row.DetailId == detailId);
        Assert.False(beforeRow.SoldOutPending);
        Assert.False(beforeRow.IsSoldOut);

        // 申请中（Requested）→ 该行 SoldOutPending=true；IsSoldOut 仍为 false
        var (storeId, startHour) = await LoadStoreAsync(host);
        var now = TruncateToSeconds(DateTimeOffset.Now);
        var requested = await AddLogAsync(
            host, storeId, dishId, SoldOutRules.StatusRequested, now, BusinessDateOf(now, startHour));
        await ReloadSnapshotAsync(host);

        var pendingScreen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var pendingRow = pendingScreen.Details.Single(row => row.DetailId == detailId);
        Assert.True(pendingRow.SoldOutPending);
        Assert.False(pendingRow.IsSoldOut);
        Assert.All(pendingScreen.Details.Where(row => row.DetailId != detailId), row => Assert.False(row.SoldOutPending));

        // 批准（Requested→Active，端点已重载投影）→ Pending 清零、IsSoldOut 翻 true
        var (status, body) = await host.PostAsync($"/api/Admin/SoldOuts/{requested.Uid}/Approve", new { });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            SoldOutRules.StatusActive,
            KdsApiTestHost.Parse<AdminWriteResponse<AdminSoldOutLogDto>>(body).Item.Status);

        var afterScreen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var afterRow = afterScreen.Details.Single(row => row.DetailId == detailId);
        Assert.False(afterRow.SoldOutPending);
        Assert.True(afterRow.IsSoldOut);
    }

    // ── MasterSnapshot 读取口 + 空快照 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task MasterSnapshot_TryGetSoldOut_reads_loaded_state_and_empty_snapshot_has_no_entries()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (storeId, startHour) = await LoadStoreAsync(host);
        var dishIds = await PickDishIdsAsync(host, 2);
        var now = TruncateToSeconds(DateTimeOffset.Now);
        await AddLogAsync(host, storeId, dishIds[0], SoldOutRules.StatusRequested, now, BusinessDateOf(now, startHour));

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        await using (var db = host.CreateDbContext())
        {
            snapshot.Load(await SnapshotLoader.LoadAsync(db, now));
        }

        Assert.True(snapshot.TryGetSoldOut(dishIds[0], out var state));
        Assert.Equal(new SoldOutState(true, false, null), state);
        Assert.False(snapshot.TryGetSoldOut(dishIds[1], out _));
        Assert.Empty(MasterSnapshotData.Empty.SoldOutByDish);
    }

    // ── 夹具 ──────────────────────────────────────────────────────────────────────────────────

    private static async Task<(string StoreId, int BusinessDayStartHour)> LoadStoreAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(x => x.Uid).FirstAsync();
        return (store.StoreId, store.BusinessDayStartHour);
    }

    private static async Task<List<Guid>> PickDishIdsAsync(KdsApiTestHost host, int count)
    {
        await using var db = host.CreateDbContext();
        var ids = await db.DishItems.AsNoTracking()
            .Where(item => !item.IsDeleted && item.IsEnabled)
            .OrderBy(item => item.Uid)
            .Select(item => item.Uid)
            .ToListAsync();
        Assert.True(ids.Count >= count, $"种子品项不足：需要 {count}，实际 {ids.Count}");
        return ids.Take(count).ToList();
    }

    private static async Task<SoldOutLog> AddLogAsync(
        KdsApiTestHost host,
        string storeId,
        Guid dishItemId,
        string status,
        DateTimeOffset now,
        DateOnly businessDate,
        Action<SoldOutLog>? configure = null)
    {
        Guid? dishTypeId;
        await using (var readDb = host.CreateDbContext())
        {
            dishTypeId = await readDb.DishItems.AsNoTracking()
                .Where(item => item.Uid == dishItemId)
                .Select(item => item.DishTypeId)
                .FirstOrDefaultAsync();
        }

        var log = new SoldOutLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            DishItemId = dishItemId,
            DishTypeId = dishTypeId,
            DishNameSnapshot = "测试菜",
            SoldOutType = SoldOutRules.TypeUntilManual,
            LimitQty = null,
            SoldQty = 0m,
            ReasonCode = 10,
            Remark = null,
            StartAt = now.AddMinutes(-30),
            EndAt = null,
            EndReason = null,
            Status = status,
            RequestedBy = "COOK-01",
            RequestedFrom = "Admin",
            ApprovedBy = status == SoldOutRules.StatusActive ? "manager" : null,
            ApprovedAt = status == SoldOutRules.StatusActive ? now.AddMinutes(-10) : null,
            BusinessDate = businessDate,
            CreatedAt = now.AddMinutes(-30),
            UpdatedAt = now.AddMinutes(-10),
            IsDeleted = false,
        };
        configure?.Invoke(log);

        await using var db = host.CreateDbContext();
        db.SoldOutLogs.Add(log);
        await db.SaveChangesAsync();
        return log;
    }

    private static async Task<(Guid DishItemId, Guid DetailId, Guid TerminalId)> PickCookDetailAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var orderIds = await db.OrderHeaders.AsNoTracking()
            .Where(order => !order.IsDeleted && order.OrderStatus != OrderStatus.Archived)
            .Select(order => order.OrderId)
            .ToListAsync();
        var detail = await db.OrderDetails.AsNoTracking()
            .Where(row => !row.IsDeleted
                && orderIds.Contains(row.OrderId)
                && row.WorkflowStage == WorkflowStage.Cook
                && row.DishItemId != null)
            .OrderBy(row => row.DetailId)
            .FirstAsync();

        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var cookTerminal = terminals.Items.First(terminal => terminal.VisibleStages.Contains("Cook"));
        return (detail.DishItemId!.Value, detail.DetailId, cookTerminal.Uid);
    }

    private static async Task SetDishIsSoldOutAsync(KdsApiTestHost host, Guid dishId, bool isSoldOut)
    {
        await using (var db = host.CreateDbContext())
        {
            var dish = await db.DishItems.FirstAsync(item => item.Uid == dishId);
            if (dish.IsSoldOut != isSoldOut)
            {
                dish.IsSoldOut = isSoldOut;
                await db.SaveChangesAsync();
            }
        }

        await ReloadSnapshotAsync(host);
    }

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        await using var db = host.CreateDbContext();
        snapshot.Load(await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now));
    }

    private static DateOnly BusinessDateOf(DateTimeOffset at, int startHour)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < startHour ? date.AddDays(-1) : date;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);
}
