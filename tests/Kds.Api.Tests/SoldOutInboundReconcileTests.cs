namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 入站回传对账补齐（设计 <c>docs/Design/sold-out-void.md</c> §6 / §12 B30–B39）。
/// </summary>
/// <remarks>
/// 覆盖 <c>Item.SoldOut</c> 矩阵（Active 迟到忽略/刷新、ApprovedAt 只首次写、Ended cutoff 不误关新沽清、
/// EndReason 推断、Rejected 不动 Active / 重复告警 / 迟到告警）、三条不变量、§6.3 迟到回传时序，
/// 以及 <c>Item.Void</c> 原因缺省保持原值（null=待归因）与 Void 行 qty 守卫。
/// </remarks>
public sealed class SoldOutInboundReconcileTests
{
    private const string KungPao = "d_kungpao";
    private const string Rice = "d_rice";
    private const string PosOrderNo = "T20261216010";

    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-15T10:00:00+08:00");
    private static readonly DateTimeOffset T1 = DateTimeOffset.Parse("2026-12-15T10:05:00+08:00");
    private static readonly DateTimeOffset T2 = DateTimeOffset.Parse("2026-12-15T10:10:00+08:00");
    private static readonly DateTimeOffset T3 = DateTimeOffset.Parse("2026-12-15T10:20:00+08:00");
    private static readonly DateTimeOffset T4 = DateTimeOffset.Parse("2026-12-15T10:22:00+08:00");

    // ── B30 ★ 入站 Active 迟到忽略 ────────────────────────────────────────────

    [Fact]
    public async Task B30_StaleActive_AfterEnded_IsIgnored_WithWarning()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Ended";
            log.StartAt = T0;
            log.EndAt = T1;
            log.EndReason = "Manual";
            log.RequestedFrom = "Kds";
        });

        var eventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                eventId,
                refs,
                [Item("d_kungpao", "Active", soldOutType: "UntilManual", startAt: T0)],
                timestamp: "2026-12-15T10:06:00+08:00").ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            // 不新增行、不改已有 Ended 行
            var logs = await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync();
            var log = Assert.Single(logs);
            Assert.Equal("Ended", log.Status);
            Assert.Equal(T1, log.EndAt);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == eventId);
            Assert.Equal("STALE_SOLDOUT_ACTIVE", eventLog.ErrorCode);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    [Fact]
    public async Task StaleActive_WithoutStartAt_UsesEnvelopeTimestamp_AndBoundaryEqualToEndAtIsNotStale()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Ended";
            log.StartAt = T0;
            log.EndAt = T1;
            log.EndReason = "Manual";
        });

        // item.StartAt 缺省 → 用信封 Timestamp (10:04) 比；ended.EndAt(10:05) > 10:04 → 迟到忽略
        var staleId = Guid.NewGuid();
        var (staleStatus, staleBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                staleId,
                refs,
                [Item("d_kungpao", "Active", soldOutType: "UntilManual")],
                timestamp: "2026-12-15T10:04:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, staleStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(staleBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.SoldOutLogs.AsNoTracking().CountAsync(row => row.DishItemId == dishId));
            Assert.Equal("STALE_SOLDOUT_ACTIVE", (await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == staleId)).ErrorCode);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        // ended.EndAt == item.StartAt（相等不算迟到，规则是 >）→ 新建 Active 行
        var freshId = Guid.NewGuid();
        var (freshStatus, freshBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                freshId,
                refs,
                [Item("d_kungpao", "Active", soldOutType: "UntilManual", startAt: T1)],
                timestamp: "2026-12-15T10:06:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, freshStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(freshBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var logs = await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync();
            Assert.Equal(2, logs.Count);
            var active = Assert.Single(logs, row => row.Status == "Active");
            Assert.Equal(T1, active.StartAt);
            Assert.Equal("Pos", active.RequestedFrom);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == freshId)).ErrorCode);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── B31 迟到 Active（新沽清）复用刷新 ────────────────────────────────────

    [Fact]
    public async Task B31_Active_ReusesOpenRequestedRow_InPlace()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var s2Uid = Guid.NewGuid();
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Uid = s2Uid;
            log.Status = "Requested";
            log.StartAt = T3;
            log.RequestedBy = "SCR-PREP-01";
            log.RequestedFrom = "Kds";
        });

        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                [Item("d_kungpao", "Active", soldOutType: "UntilManual", startAt: T4)],
                timestamp: "2026-12-15T10:25:00+08:00",
                approvedBy: "经理").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync());
            Assert.Equal(s2Uid, log.Uid);
            Assert.Equal("Active", log.Status);
            Assert.Equal(T4, log.StartAt);
            Assert.Equal("Kds", log.RequestedFrom);
            Assert.Equal("SCR-PREP-01", log.RequestedBy);
            Assert.Equal("经理", log.ApprovedBy);
            Assert.Equal(response.ProcessedAt, log.ApprovedAt);
            Assert.Null(log.EndAt);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── B32 ★ 入站 Ended 迟到不误关新沽清 ────────────────────────────────────

    [Fact]
    public async Task B32_StaleEnded_DoesNotCloseNewerRequested()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var s2Uid = Guid.NewGuid();
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Uid = s2Uid;
            log.Status = "Requested";
            log.StartAt = T3;
            log.RequestedFrom = "Admin";
        });

        // cutoff = item.EndAt = t2 (10:10) < S2.StartAt (t3 10:20) → 不收口
        var eventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                eventId,
                refs,
                [Item("d_kungpao", "Ended", endAt: T2)],
                timestamp: "2026-12-15T10:26:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync());
            Assert.Equal(s2Uid, log.Uid);
            Assert.Equal("Requested", log.Status);
            Assert.Null(log.EndAt);
            Assert.Null(log.EndReason);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == eventId)).ErrorCode);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── B33 入站 Ended 正常收口 ──────────────────────────────────────────────

    [Fact]
    public async Task B33_Ended_ClosesActive_WithCutoffAndEndReason()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.StartAt = T0;
            log.ApprovedBy = "店长";
            log.ApprovedAt = T0;
            log.RequestedFrom = "Pos";
        });

        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                [Item("d_kungpao", "Ended", endAt: T1, endReason: "Manual")],
                timestamp: "2026-12-15T10:31:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync());
            Assert.Equal("Ended", log.Status);
            Assert.Equal(T1, log.EndAt);
            Assert.Equal("Manual", log.EndReason);
            Assert.Equal(response.ProcessedAt, log.UpdatedAt);
            Assert.Equal("店长", log.ApprovedBy);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── B34 EndReason 推断 LimitReached ──────────────────────────────────────

    [Fact]
    public async Task B34_Ended_WithoutEndReason_InfersLimitReachedWhenLimitedQtyExhausted_AndManualOtherwise()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 5m;
            log.SoldQty = 5m;
            log.StartAt = T0;
            log.RequestedFrom = "Admin";
        });

        // 无 item.EndAt → cutoff = 信封 Timestamp (10:31)；无 EndReason → 按该行 LimitedQty 5/5 推断 LimitReached
        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                [Item("d_kungpao", "Ended")],
                timestamp: "2026-12-15T10:31:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync());
            Assert.Equal("Ended", log.Status);
            Assert.Equal(DateTimeOffset.Parse("2026-12-15T10:31:00+08:00"), log.EndAt);
            Assert.Equal(SoldOutRules.EndLimitReached, log.EndReason);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        // 限量未耗尽的行，Ended 缺省 EndReason → Manual
        var riceId = await DishIdAsync(host, Rice);
        await SeedLogAsync(host, refs.StoreId, riceId, "米饭", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 5m;
            log.SoldQty = 2m;
            log.StartAt = T0;
            log.RequestedFrom = "Admin";
        });

        var (riceStatus, riceBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                [Item("d_rice", "Ended")],
                timestamp: "2026-12-15T10:32:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, riceStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(riceBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == riceId).ToListAsync());
            Assert.Equal("Ended", log.Status);
            Assert.Equal(SoldOutRules.EndManual, log.EndReason);
            Assert.Equal(DateTimeOffset.Parse("2026-12-15T10:32:00+08:00"), log.EndAt);
        }
    }

    // ── B35 入站 Rejected 不影响 Active ──────────────────────────────────────

    [Fact]
    public async Task B35_Rejected_DoesNotTouchActive_AndCreatesTraceRow()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var activeUid = Guid.NewGuid();
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Uid = activeUid;
            log.Status = "Active";
            log.StartAt = T0;
            log.ApprovedBy = "店长";
            log.ApprovedAt = T0;
            log.RequestedFrom = "Pos";
            log.CreatedAt = T0;
            log.UpdatedAt = T0;
        });

        var eventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                eventId,
                refs,
                [Item("d_kungpao", "Rejected")],
                timestamp: "2026-12-15T10:40:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var logs = await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync();
            Assert.Equal(2, logs.Count);

            // Active 行原封不动
            var active = logs.Single(row => row.Uid == activeUid);
            Assert.Equal("Active", active.Status);
            Assert.Null(active.EndAt);
            Assert.Null(active.EndReason);
            Assert.Equal(T0, active.UpdatedAt);
            Assert.Equal("店长", active.ApprovedBy);
            Assert.Equal(T0, active.ApprovedAt);

            // 新建 1 条 Rejected 留痕行
            var rejected = logs.Single(row => row.Uid != activeUid);
            Assert.Equal("Rejected", rejected.Status);
            Assert.Equal(response.ProcessedAt, rejected.EndAt);
            Assert.Null(rejected.ApprovedBy);
            Assert.Null(rejected.ApprovedAt);
            Assert.Equal("Pos", rejected.RequestedFrom);

            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == eventId)).ErrorCode);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── B36 Rejected 重复告警 ────────────────────────────────────────────────

    [Fact]
    public async Task B36_DuplicateRejected_IsIgnored_WithWarning()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Rejected";
            log.StartAt = T0;
            log.EndAt = T1;
            log.RequestedFrom = "Pos";
        });

        var eventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                eventId,
                refs,
                [Item("d_kungpao", "Rejected")],
                timestamp: "2026-12-15T10:40:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync());
            Assert.Equal("Rejected", log.Status);
            Assert.Equal(T1, log.EndAt);
            Assert.Equal("DUPLICATE_SOLDOUT_REJECTED", (await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == eventId)).ErrorCode);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    [Fact]
    public async Task StaleRejected_AfterEnded_IsIgnored_WithWarning()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Ended";
            log.StartAt = T0;
            log.EndAt = DateTimeOffset.Parse("2026-12-15T10:50:00+08:00");
            log.EndReason = "Manual";
            log.RequestedFrom = "Pos";
        });

        // ended.EndAt(10:50) >= 信封 Timestamp(10:45) → 迟到 Rejected 忽略 + STALE_SOLDOUT_REJECTED
        var eventId = Guid.NewGuid();
        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                eventId,
                refs,
                [Item("d_kungpao", "Rejected")],
                timestamp: "2026-12-15T10:45:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync());
            Assert.Equal("Ended", log.Status);
            Assert.Equal("STALE_SOLDOUT_REJECTED", (await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == eventId)).ErrorCode);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── B37 ★ 入站 Active 不抹 ApprovedAt ────────────────────────────────────

    [Fact]
    public async Task B37_ActiveRefresh_DoesNotOverwriteApprovedAtOrApprovedBy()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);
        var firstApprovedAt = DateTimeOffset.Parse("2026-12-15T09:00:00+08:00");
        var logUid = Guid.NewGuid();
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Uid = logUid;
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 5m;
            log.SoldQty = 0m;
            log.StartAt = T0;
            log.ApprovedBy = "经理";
            log.ApprovedAt = firstApprovedAt;
            log.RequestedFrom = "Kds";
            log.UpdatedAt = T0;
        });

        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                [Item("d_kungpao", "Active", soldOutType: "LimitedQty", limitQty: 5m, soldQty: 2m)],
                timestamp: "2026-12-15T10:40:00+08:00",
                approvedBy: "另一个POS用户").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync());
            Assert.Equal(logUid, log.Uid);
            Assert.Equal("Active", log.Status);
            Assert.Equal(2m, log.SoldQty);
            Assert.Equal(5m, log.LimitQty);
            Assert.Equal(firstApprovedAt, log.ApprovedAt);
            Assert.Equal("经理", log.ApprovedBy);
            Assert.Equal("Kds", log.RequestedFrom);
            Assert.Equal(response.ProcessedAt, log.UpdatedAt);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── B38 限量未耗尽 IsSoldOut=false ───────────────────────────────────────

    [Fact]
    public async Task B38_NewActiveLimitedQtyNotExhausted_DoesNotMarkSoldOut_UntilExhausted()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);

        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                [Item("d_kungpao", "Active", soldOutType: "LimitedQty", limitQty: 5m, soldQty: 2m, startAt: T0)],
                timestamp: "2026-12-15T10:40:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync());
            Assert.Equal("Active", log.Status);
            Assert.Equal("LimitedQty", log.SoldOutType);
            Assert.Equal(5m, log.LimitQty);
            Assert.Equal(2m, log.SoldQty);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);

        // 刷新到耗尽（SoldQty=5 ≥ LimitQty=5）→ IsSoldOut 翻 true，仍同一行
        var (exhaustStatus, exhaustBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                [Item("d_kungpao", "Active", soldOutType: "LimitedQty", limitQty: 5m, soldQty: 5m)],
                timestamp: "2026-12-15T10:41:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, exhaustStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(exhaustBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var log = Assert.Single(await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync());
            Assert.Equal("Active", log.Status);
            Assert.Equal(5m, log.SoldQty);
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── B39 重复 EventId 字节一致 ────────────────────────────────────────────

    [Fact]
    public async Task B39_DuplicateEventId_ReturnsByteIdenticalResponse_AndNoExtraRows()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);

        var eventId = Guid.NewGuid();
        var payload = BuildSoldOutEvent(
            eventId,
            refs,
            [Item("d_kungpao", "Active", soldOutType: "UntilManual", startAt: T0)],
            timestamp: "2026-12-15T10:40:00+08:00").ToJsonString();

        var (firstStatus, firstBody) = await PostEventAsync(host, payload);
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(firstBody).ErrorCode);

        // 重投（同 EventId，即使载荷内容不同也按幂等返回首次结果）
        var (replayStatus, replayBody) = await PostEventAsync(host, payload);
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(firstBody, replayBody);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.SoldOutLogs.AsNoTracking().CountAsync(row => row.DishItemId == dishId));
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(row => row.EventId == eventId));
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(row => row.ClientEventId == eventId));
            Assert.True((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── §6.3 迟到回传时序用例 ────────────────────────────────────────────────

    [Fact]
    public async Task LateCallbackSequence_StaleActiveIgnored_StaleEndedDoesNotCloseS2_ThenRejectedClosesS2()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var dishId = await DishIdAsync(host, KungPao);

        // t0 → t1：S1 已收口 Ended(EndAt=t1)
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Status = "Ended";
            log.StartAt = T0;
            log.EndAt = T1;
            log.EndReason = "Manual";
            log.RequestedFrom = "Kds";
        });

        // t2：POS 补推 S1 的 Active(StartAt=t0) → 忽略 + STALE_SOLDOUT_ACTIVE
        var staleActiveId = Guid.NewGuid();
        var (activeStatus, activeBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                staleActiveId,
                refs,
                [Item("d_kungpao", "Active", soldOutType: "UntilManual", startAt: T0)],
                timestamp: "2026-12-15T10:06:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, activeStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(activeBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.SoldOutLogs.AsNoTracking().CountAsync(row => row.DishItemId == dishId));
            Assert.Equal("STALE_SOLDOUT_ACTIVE", (await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == staleActiveId)).ErrorCode);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        // t3：再发起 S2 Requested(StartAt=t3)
        var s2Uid = Guid.NewGuid();
        await SeedLogAsync(host, refs.StoreId, dishId, "宫保鸡丁", log =>
        {
            log.Uid = s2Uid;
            log.Status = "Requested";
            log.StartAt = T3;
            log.RequestedBy = "SCR-PREP-01";
            log.RequestedFrom = "Kds";
        });

        // t4：POS 推 Ended(EndAt=t2<t3) → S2 不受影响，仍 Requested，无告警
        var staleEndedId = Guid.NewGuid();
        var (endedStatus, endedBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                staleEndedId,
                refs,
                [Item("d_kungpao", "Ended", endAt: T2, endReason: "Manual")],
                timestamp: "2026-12-15T10:26:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, endedStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(endedBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var s2 = await db.SoldOutLogs.AsNoTracking().SingleAsync(row => row.Uid == s2Uid);
            Assert.Equal("Requested", s2.Status);
            Assert.Null(s2.EndAt);
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == staleEndedId)).ErrorCode);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);

        // t5：POS 推 Rejected → 有 Requested(S2) → S2 转 Rejected
        var rejectId = Guid.NewGuid();
        var (rejectStatus, rejectBody) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                rejectId,
                refs,
                [Item("d_kungpao", "Rejected")],
                timestamp: "2026-12-15T10:30:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, rejectStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(rejectBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var logs = await db.SoldOutLogs.AsNoTracking().Where(row => row.DishItemId == dishId).ToListAsync();
            Assert.Equal(2, logs.Count);
            var s2 = logs.Single(row => row.Uid == s2Uid);
            Assert.Equal("Rejected", s2.Status);
            Assert.NotNull(s2.EndAt);
            Assert.Null(s2.EndReason);
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == rejectId)).ErrorCode);
        }

        await AssertInvariantAsync(host, refs.StoreId, dishId);
    }

    // ── Item.Void：原因缺省保持原值（null = 待归因）；Void 行 qty 守卫自然拦 ──

    [Fact]
    public async Task Void_without_reason_keeps_null_pending_Then_keeps_existing_reason()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 3m, "宫保鸡丁", KungPao));
        var detailId = created.DetailIds[0];

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
            detail.CompletedQty = 2m;
            await db.SaveChangesAsync();
        }

        // 第 1 次报损：不带 VoidReasonCode → null 待归因（不写 0/99）；不带 VoidRemark → null
        var firstEventId = Guid.NewGuid();
        var (firstStatus, firstBody) = await PostEventAsync(
            host,
            BuildVoidEvent(firstEventId, refs, lineNo: 1, voidQty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(firstBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(1m, detail.VoidQty);
            Assert.Null(detail.VoidReasonCode);
            Assert.Null(detail.VoidRemark);
            Assert.Null((await db.EventLogs.AsNoTracking().SingleAsync(row => row.EventId == firstEventId)).ErrorCode);
        }

        // 第 2 次报损：带原因 20 + 备注 → 写入
        var (secondStatus, secondBody) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), refs, lineNo: 1, voidQty: 1m, reasonCode: 20, remark: "客人说太咸").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(secondBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(2m, detail.VoidQty);
            Assert.Equal(20, detail.VoidReasonCode);
            Assert.Equal("客人说太咸", detail.VoidRemark);
        }

        // 第 3 次报损（部分，总量 3 已划 2 不可再报 → 先扩 CompletedQty）不带原因、不带备注 → 保持原值 20 / "客人说太咸"
        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
            detail.CompletedQty = 3m;
            await db.SaveChangesAsync();
        }

        var (thirdStatus, thirdBody) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), refs, lineNo: 1, voidQty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, thirdStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(thirdBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(3m, detail.VoidQty);
            Assert.Equal(20, detail.VoidReasonCode);
            Assert.Equal("客人说太咸", detail.VoidRemark);
            Assert.Equal(WorkflowStage.Void, detail.WorkflowStage);
            Assert.Equal(StageStatus.Completed, detail.StageStatus);
            Assert.Equal((int)NotifyState.Voided, detail.NotifyState);
        }
    }

    [Fact]
    public async Task Void_on_void_row_is_blocked_by_qty_guard_without_writes()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var created = await CreateOrderAsync(host, refs, Line(1, 2m, "宫保鸡丁", KungPao));
        var detailId = created.DetailIds[0];

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.SingleAsync(item => item.DetailId == detailId);
            detail.CompletedQty = 2m;
            await db.SaveChangesAsync();
        }

        var (fullStatus, fullBody) = await PostEventAsync(
            host,
            BuildVoidEvent(Guid.NewGuid(), refs, lineNo: 1, voidQty: 2m).ToJsonString());
        Assert.Equal(HttpStatusCode.OK, fullStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(fullBody).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(WorkflowStage.Void, detail.WorkflowStage);
            Assert.Equal(2m, detail.VoidQty);
            Assert.Null(detail.VoidReasonCode);
            Assert.Equal(2, detail.Version);
        }

        // Void 行再报损（新 EventId）→ qty 守卫自然拦：409 VOID_EXCEEDS_COMPLETED，无写入
        var secondEventId = Guid.NewGuid();
        var (secondStatus, secondBody) = await PostEventAsync(
            host,
            BuildVoidEvent(secondEventId, refs, lineNo: 1, voidQty: 1m).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, secondStatus);
        var error = KdsApiTestHost.Parse<ApiError>(secondBody);
        Assert.Equal("VOID_EXCEEDS_COMPLETED", error.ErrorCode);
        Assert.Contains("Voidable=0", error.Reason, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(WorkflowStage.Void, detail.WorkflowStage);
            Assert.Equal(2m, detail.VoidQty);
            Assert.Null(detail.VoidReasonCode);
            Assert.Equal(2, detail.Version);
            Assert.Equal(0, await db.EventLogs.AsNoTracking().CountAsync(row => row.EventId == secondEventId));
        }
    }

    // ── 不变量 1：IsSoldOut == ShouldFlipIsSoldOut(未删除未结束 SoldOutLog) ──

    [Fact]
    public async Task Invariant_Requested_And_LimitedNotExhausted_NeverMakeIsSoldOutTrue()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var refs = await LoadRefsAsync(host);
        var kungpaoId = await DishIdAsync(host, KungPao);
        var riceId = await DishIdAsync(host, Rice);

        // Requested 行（申请中）不使 IsSoldOut=true
        await SeedLogAsync(host, refs.StoreId, kungpaoId, "宫保鸡丁", log =>
        {
            log.Status = "Requested";
            log.StartAt = T0;
            log.RequestedFrom = "Kds";
        });

        // 限量未耗尽的 Active 不使 IsSoldOut=true
        await SeedLogAsync(host, refs.StoreId, riceId, "米饭", log =>
        {
            log.Status = "Active";
            log.SoldOutType = "LimitedQty";
            log.LimitQty = 5m;
            log.SoldQty = 4m;
            log.StartAt = T0;
            log.RequestedFrom = "Admin";
        });

        // 触发一次 Item.SoldOut（cutoff 早于 Requested.StartAt → 不收口），不变量仍成立
        var (status, body) = await PostEventAsync(
            host,
            BuildSoldOutEvent(
                Guid.NewGuid(),
                refs,
                [Item("d_kungpao", "Ended", endAt: T0.AddMinutes(-1))],
                timestamp: "2026-12-15T10:40:00+08:00").ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == kungpaoId)).IsSoldOut);
            Assert.False((await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == riceId)).IsSoldOut);
        }

        await AssertInvariantAsync(host, refs.StoreId, kungpaoId);
        await AssertInvariantAsync(host, refs.StoreId, riceId);
    }

    // ── 通道辅助 ─────────────────────────────────────────────────────────────

    /// <summary>不变量 1：<c>DishItem.IsSoldOut == SoldOutRules.ShouldFlipIsSoldOut(该品项未删除未结束 SoldOutLog)</c>。</summary>
    private static async Task AssertInvariantAsync(KdsApiTestHost host, string storeId, Guid dishId)
    {
        await using var db = host.CreateDbContext();
        var dish = await db.DishItems.AsNoTracking().SingleAsync(row => row.Uid == dishId);
        var open = await db.SoldOutLogs.AsNoTracking()
            .Where(row => !row.IsDeleted
                && row.StoreId == storeId
                && row.DishItemId == dishId
                && (row.Status == "Requested" || row.Status == "Active"))
            .ToListAsync();
        var expected = SoldOutRules.ShouldFlipIsSoldOut(
            open.Select(row => (row.Status, row.SoldOutType, row.LimitQty, row.SoldQty)));
        Assert.Equal(expected, dish.IsSoldOut);
    }

    private static DateOnly ExpectedBusinessDate(DateTimeOffset at)
    {
        var local = at.LocalDateTime;
        var date = DateOnly.FromDateTime(local);
        return local.Hour < 6 ? date.AddDays(-1) : date;
    }

    private static SoldOutLog NewLog(string storeId, Guid dishItemId, string dishName, Action<SoldOutLog>? configure = null)
    {
        var log = new SoldOutLog
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            DishItemId = dishItemId,
            DishTypeId = null,
            DishNameSnapshot = dishName,
            SoldOutType = "UntilManual",
            SoldQty = 0m,
            ReasonCode = 10,
            StartAt = T0,
            Status = "Active",
            RequestedBy = null,
            RequestedFrom = "Pos",
            BusinessDate = ExpectedBusinessDate(DateTimeOffset.Now),
            CreatedAt = T0,
            UpdatedAt = T0,
            IsDeleted = false,
        };
        configure?.Invoke(log);
        return log;
    }

    private static async Task SeedLogAsync(
        KdsApiTestHost host,
        string storeId,
        Guid dishItemId,
        string dishName,
        Action<SoldOutLog> configure)
    {
        await using var db = host.CreateDbContext();
        db.SoldOutLogs.Add(NewLog(storeId, dishItemId, dishName, configure));
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> DishIdAsync(KdsApiTestHost host, string itemCode)
    {
        await using var db = host.CreateDbContext();
        return (await db.DishItems.AsNoTracking().SingleAsync(row => row.ItemCode == itemCode)).Uid;
    }

    private static JsonObject Item(
        string itemCode,
        string status,
        string? soldOutType = null,
        decimal? limitQty = null,
        decimal? soldQty = null,
        DateTimeOffset? startAt = null,
        DateTimeOffset? endAt = null,
        string? endReason = null)
    {
        var item = new JsonObject
        {
            ["Target"] = new JsonObject { ["ItemCode"] = itemCode },
            ["Status"] = status,
        };
        if (soldOutType is not null)
        {
            item["SoldOutType"] = soldOutType;
        }

        if (limitQty is not null)
        {
            item["LimitQty"] = limitQty.Value;
        }

        if (soldQty is not null)
        {
            item["SoldQty"] = soldQty.Value;
        }

        if (startAt is not null)
        {
            item["StartAt"] = startAt.Value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        }

        if (endAt is not null)
        {
            item["EndAt"] = endAt.Value.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
        }

        if (endReason is not null)
        {
            item["EndReason"] = endReason;
        }

        return item;
    }

    private static JsonObject BuildSoldOutEvent(
        Guid eventId,
        SeedRefs refs,
        JsonArray items,
        string timestamp = "2026-12-15T10:51:00+08:00",
        string? remark = null,
        int? reasonCode = null,
        string? requestedFrom = null,
        string? approvedBy = null)
    {
        var payload = new JsonObject { ["Items"] = items };
        if (remark is not null)
        {
            payload["Remark"] = remark;
        }

        if (reasonCode is not null)
        {
            payload["ReasonCode"] = reasonCode.Value;
        }

        if (requestedFrom is not null)
        {
            payload["RequestedFrom"] = requestedFrom;
        }

        if (approvedBy is not null)
        {
            payload["ApprovedBy"] = approvedBy;
        }

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.SoldOut",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = timestamp,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };
    }

    private static JsonObject BuildVoidEvent(
        Guid eventId,
        SeedRefs refs,
        int lineNo,
        decimal voidQty,
        int? reasonCode = null,
        string? remark = null,
        string posOrderNo = PosOrderNo)
    {
        var payload = new JsonObject
        {
            ["PosOrderNo"] = posOrderNo,
            ["LineNo"] = lineNo,
            ["VoidQty"] = voidQty,
            ["OccurredAt"] = "2026-12-15T10:45:00+08:00",
        };

        if (reasonCode is not null)
        {
            payload["VoidReasonCode"] = reasonCode.Value;
        }

        if (remark is not null)
        {
            payload["VoidRemark"] = remark;
        }

        return new JsonObject
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Item.Void",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = "2026-12-15T10:46:00+08:00",
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };
    }

    private static string Timestamp => DateTimeOffset.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private static async Task<PosEventResponse> CreateOrderAsync(
        KdsApiTestHost host,
        SeedRefs refs,
        JsonObject line,
        string posOrderNo = PosOrderNo)
    {
        var create = new JsonObject
        {
            ["EventId"] = Guid.NewGuid().ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = refs.StoreId,
            ["Timestamp"] = Timestamp,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = Timestamp,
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

    private static JsonObject Line(int lineNo, decimal qty, string dishName, string? itemCode)
    {
        var line = new JsonObject
        {
            ["LineNo"] = lineNo,
            ["DishName"] = dishName,
            ["Qty"] = qty,
            ["IsGift"] = false,
            ["GiftQty"] = 0,
        };

        if (itemCode is not null)
        {
            line["ItemCode"] = itemCode;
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

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private sealed record SeedRefs(string StoreId, Guid TableId, string TableCode, Guid PrepTerminalId);
}
