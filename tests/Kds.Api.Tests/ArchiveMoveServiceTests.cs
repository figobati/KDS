namespace Kds.Api.Tests;

using System.Globalization;
using Kds.Api.Archive;
using Kds.Core;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 归档 MOVE Phase A（<see cref="ArchiveMoveService"/>）验收：设计 <c>docs/Design/archive-businessday-logs.md</c> §5.1 / §5.2 / §5.7 / §12。
/// 覆盖用例 B2（跨月营业日归属）、B3（非终态整单不迁）、B5（水位续跑）、B6/B7（崩溃恢复幂等 S1/S4）、
/// B8（写卷失败不动主库）、B9（行数不等不删）、B17（ArchiveEnabled=false）、B18（迟到行留主库）、B19（cutoff 边界）。
/// </summary>
public sealed class ArchiveMoveServiceTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    /// <summary>固定当前时刻：<c>2026-12-29 08:00 +08</c>（<c>BusinessDayStartHour=6</c> → today = 2026-12-29，cutoff(90) = 2026-09-30，cutoff(365) = 2025-12-29）。</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 8, 0, 0, Offset);

    private static readonly DateOnly Cutoff90 = new(2026, 9, 30);
    private static readonly DateOnly DueDate = new(2026, 9, 29);

    // ── B2 跨月营业日归属 ─────────────────────────────────────────────────────

    [Fact]
    public async Task B2_CrossMonthBusinessDate_RoutesOrderToItsBusinessMonthVolume()
    {
        // 营业日边界（BusinessDayStartHour=6，左闭右开）：11-01 05:30 归 10-31，06:00 归 11-01。
        Assert.Equal(new DateOnly(2026, 10, 31), BusinessDay.BusinessDateOf(new DateTimeOffset(2026, 11, 1, 5, 30, 0, Offset), 6));
        Assert.Equal(new DateOnly(2026, 11, 1), BusinessDay.BusinessDateOf(new DateTimeOffset(2026, 11, 1, 6, 0, 0, Offset), 6));

        var now = new DateTimeOffset(2027, 2, 1, 8, 0, 0, Offset); // cutoff = 2026-11-03
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();

        var (octOrder, _) = await env.SeedOrderAsync(storeId, "B2-20261031", new DateOnly(2026, 10, 31), now.AddDays(-10), WorkflowStage.Done);
        var (novOrder, _) = await env.SeedOrderAsync(storeId, "B2-20261101", new DateOnly(2026, 11, 1), now.AddDays(-9), WorkflowStage.Done);

        await using var db = env.CreateContext();
        var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(now);

        Assert.Null(result.ErrorCode);
        Assert.Equal(2, result.OrdersMoved);
        Assert.Equal(2, result.Batches);

        // 2026-10 卷只含 10-31 单；2026-11 卷只含 11-01 单。
        Assert.Equal([octOrder], await ReadVolumeOrderIdsAsync(env, "2026-10"));
        Assert.Equal([novOrder], await ReadVolumeOrderIdsAsync(env, "2026-11"));

        await using var check = env.CreateContext();
        Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == octOrder || detail.OrderId == novOrder));
        var octVolume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(volume => volume.VolumeMonth == "2026-10");
        Assert.Equal("Writing", octVolume.Status);
        Assert.Equal("orders-2026-10.db", octVolume.FileName);
        Assert.Equal("archive/2026/2026-10/orders-2026-10.db", octVolume.FilePath);
        Assert.Equal("Sqlite", octVolume.Engine);
        Assert.Equal(new DateOnly(2026, 10, 31), octVolume.LastMovedBusinessDate);
        Assert.Equal(new DateOnly(2026, 10, 31), octVolume.BusinessDateFrom);
        Assert.Equal(new DateOnly(2026, 10, 31), octVolume.BusinessDateTo);
        Assert.Equal(1, octVolume.RowCount);
        Assert.Null(octVolume.SizeBytes);
        Assert.Null(octVolume.Checksum);
        Assert.Null(octVolume.SealedAt);

        var novVolume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(volume => volume.VolumeMonth == "2026-11");
        Assert.Equal("archive/2026/2026-11/orders-2026-11.db", novVolume.FilePath);
        Assert.Equal(new DateOnly(2026, 11, 1), novVolume.LastMovedBusinessDate);
    }

    // ── B3 非终态整单不迁 ─────────────────────────────────────────────────────

    [Fact]
    public async Task B3_NonTerminalDetail_BlocksWholeOrder_ThenMovesAfterTerminal()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        var (orderId, detailIds) = await env.SeedOrderAsync(
            storeId,
            "B3-0001",
            DueDate,
            Now.AddDays(-20),
            WorkflowStage.Done,
            WorkflowStage.Done,
            WorkflowStage.Done,
            WorkflowStage.Done,
            WorkflowStage.Cook);

        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(0, result.OrdersMoved);
            Assert.Equal(0, result.Batches);
        }

        // 主库 5 条明细原样保留；卷未建、ArchiveVolume 无行。
        await using (var check = env.CreateContext())
        {
            Assert.Equal(5, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            Assert.Empty(await check.ArchiveVolumes.AsNoTracking().ToListAsync());
        }

        Assert.False(File.Exists(env.ArchiveFilePath("2026-09")));

        // 该明细变 Done 后下一拍整单迁走。
        await using (var db = env.CreateContext())
        {
            var blocked = await db.OrderDetails.SingleAsync(detail => detail.DetailId == detailIds[4]);
            blocked.WorkflowStage = WorkflowStage.Done;
            await db.SaveChangesAsync();
        }

        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(1, result.OrdersMoved);
            Assert.Equal(5, result.DetailsMoved);
            Assert.Equal(1, result.Batches);
        }

        await using (var check = env.CreateContext())
        {
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal(5, volume.RowCount);
            Assert.Equal(DueDate, volume.LastMovedBusinessDate);
        }

        Assert.Equal([orderId], await ReadVolumeOrderIdsAsync(env, "2026-09"));
        Assert.Equal(5, await CountVolumeRowsAsync(env, "2026-09", "OrderDetail"));
        Assert.Equal(1, await CountVolumeRowsAsync(env, "2026-09", "OperationLog"));
    }

    // ── B5 水位断点续跑 ───────────────────────────────────────────────────────

    [Fact]
    public async Task B5_WatermarkResumesAcrossTicks_AndIsMonotonic()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();

        var day1 = new DateOnly(2026, 9, 20);
        var day2 = new DateOnly(2026, 9, 21);
        var day3 = new DateOnly(2026, 9, 22);
        var (o1, _) = await env.SeedOrderAsync(storeId, "B5-001", day1, Now.AddDays(-60), WorkflowStage.Done);
        var (o2, _) = await env.SeedOrderAsync(storeId, "B5-002", day1, Now.AddDays(-60), WorkflowStage.Done);
        var (o3, _) = await env.SeedOrderAsync(storeId, "B5-003", day2, Now.AddDays(-59), WorkflowStage.Done);
        var (o4, _) = await env.SeedOrderAsync(storeId, "B5-004", day3, Now.AddDays(-58), WorkflowStage.Done);

        // 第 1 拍：BatchSize=2、每拍 1 批 → 只迁第 1 天的两单。
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore(), batchSize: 2, maxBatches: 1).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(2, result.OrdersMoved);
            Assert.Equal(1, result.Batches);
        }

        Assert.Equal(new[] { o1, o2 }.OrderBy(id => id.ToString("D"), StringComparer.Ordinal), (await ReadVolumeOrderIdsAsync(env, "2026-09")).OrderBy(id => id.ToString("D"), StringComparer.Ordinal));
        await using (var check = env.CreateContext())
        {
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal(day1, volume.LastMovedBusinessDate);
            Assert.Equal(2, volume.RowCount);
        }

        // 第 2 拍：从水位继续 → 迁走后两单（BatchSize=3）。
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore(), batchSize: 3, maxBatches: 5).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(2, result.OrdersMoved);
            Assert.Equal(1, result.Batches);
        }

        await using (var check = env.CreateContext())
        {
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal(day3, volume.LastMovedBusinessDate);
            Assert.Equal(day1, volume.BusinessDateFrom);
            Assert.Equal(day3, volume.BusinessDateTo);
            Assert.Equal(4, volume.RowCount);
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == o3 || detail.OrderId == o4));
        }

        // 第 3 拍（改 BatchSize 重跑）：无候选、结果幂等、水位单调不回退。
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore(), batchSize: 5, maxBatches: 5).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(0, result.OrdersMoved);
            Assert.Equal(0, result.Batches);
        }

        await using (var check = env.CreateContext())
        {
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal(day3, volume.LastMovedBusinessDate);
            Assert.Equal(4, volume.RowCount);
        }

        Assert.Equal(4, await CountVolumeRowsAsync(env, "2026-09", "OrderDetail"));
    }

    // ── B6 写卷后删主库前崩溃（S1） ────────────────────────────────────────────

    [Fact]
    public async Task B6_CrashAfterVolumeCommitBeforeMainDelete_RerunIsIdempotent_NoDuplicateNoLoss()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        var (orderId, _) = await env.SeedOrderAsync(storeId, "B6-0001", DueDate, Now.AddDays(-20), WorkflowStage.Done, WorkflowStage.Done);

        // 模拟崩溃现场：卷行已建（Writing）、卷内已写该批 2 行、主库未删、水位未推进。
        var bootstrapStore = env.CreateStore();
        await bootstrapStore.OpenOrCreateAsync("2026-09", CancellationToken.None);
        var committed = await bootstrapStore.MoveBatchAsync(
            new MoveBatchRequest("2026-09", storeId, [orderId], DueDate, DueDate, Now),
            CancellationToken.None);
        Assert.Equal(2, committed.DetailRowsInserted);
        await env.SeedVolumeRowAsync(storeId, "2026-09", "Writing");

        await using (var before = env.CreateContext())
        {
            Assert.Equal(2, await before.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
        }

        // 下一拍重跑：卷侧 INSERT OR IGNORE 0 新增 → 校验通过 → 删主库 → 推进水位。
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(1, result.OrdersMoved);
            Assert.Equal(2, result.DetailsMoved);
        }

        // 卷行数不变（无重复）。
        Assert.Equal(1, await CountVolumeRowsAsync(env, "2026-09", "OrderHeader"));
        Assert.Equal(2, await CountVolumeRowsAsync(env, "2026-09", "OrderDetail"));

        // 主库删全，水位推进。
        await using (var after = env.CreateContext())
        {
            Assert.Equal(0, await after.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            var volume = await after.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal(DueDate, volume.LastMovedBusinessDate);
            Assert.Equal(2, volume.RowCount);
        }
    }

    // ── B7 删主库后水位未更新（S4） ────────────────────────────────────────────

    [Fact]
    public async Task B7_CrashAfterMainDeleteBeforeWatermark_NextTickDoesNotDeleteTwice_AndLaterBatchAdvancesWatermark()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();

        var dateA = new DateOnly(2026, 9, 1);
        var dateB = new DateOnly(2026, 9, 15);
        var (orderA, _) = await env.SeedOrderAsync(storeId, "B7-A", dateA, Now.AddDays(-50), WorkflowStage.Done);
        var (orderB, _) = await env.SeedOrderAsync(storeId, "B7-B", dateB, Now.AddDays(-40), WorkflowStage.Done);

        // 模拟崩溃现场：卷内已有两单、主库明细已删、ArchiveVolume 水位未更新（null）。
        var bootstrapStore = env.CreateStore();
        await bootstrapStore.OpenOrCreateAsync("2026-09", CancellationToken.None);
        await bootstrapStore.MoveBatchAsync(
            new MoveBatchRequest("2026-09", storeId, [orderA, orderB], dateA, dateB, Now),
            CancellationToken.None);
        await env.SeedVolumeRowAsync(storeId, "2026-09", "Writing");
        await using (var db = env.CreateContext())
        {
            await db.OrderDetails.Where(detail => detail.OrderId == orderA || detail.OrderId == orderB).ExecuteDeleteAsync();
        }

        // 下一拍：主库无候选 → 不重复删、不丢数据、水位保持旧值。
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(0, result.OrdersMoved);
            Assert.Equal(0, result.DetailsMoved);
        }

        await using (var check = env.CreateContext())
        {
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Null(volume.LastMovedBusinessDate);
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderA || detail.OrderId == orderB));
        }

        Assert.Equal(2, await CountVolumeRowsAsync(env, "2026-09", "OrderDetail"));

        // 后续批量（新候选 09-25）把水位推进到新 max，且不丢失旧单卷内数据。
        var dateC = new DateOnly(2026, 9, 25);
        var (orderC, _) = await env.SeedOrderAsync(storeId, "B7-C", dateC, Now.AddDays(-30), WorkflowStage.Done);
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(1, result.OrdersMoved);
            Assert.Equal(1, result.DetailsMoved);
        }

        await using (var check = env.CreateContext())
        {
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal(dateC, volume.LastMovedBusinessDate);
            // 崩溃现场 From/To 与水位一同滞后（仅审计值，D4）；本批只把看到的 min/max 写进去。
            Assert.Equal(dateC, volume.BusinessDateFrom);
            Assert.Equal(dateC, volume.BusinessDateTo);
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderC));
        }

        Assert.Equal(
            new[] { orderA, orderB, orderC }.Select(id => id.ToString("D")).OrderBy(text => text, StringComparer.Ordinal).ToArray(),
            (await ReadVolumeOrderIdsAsync(env, "2026-09")).Select(id => id.ToString("D")).OrderBy(text => text, StringComparer.Ordinal).ToArray());
        Assert.Equal(3, await CountVolumeRowsAsync(env, "2026-09", "OrderDetail"));
        Assert.Equal(3, await CountVolumeRowsAsync(env, "2026-09", "OrderHeader"));
    }

    // ── B8 写卷失败（注入 IOException） ────────────────────────────────────────

    [Fact]
    public async Task B8_WriteVolumeFailure_LeavesMainUntouched_WatermarkUnchanged_ThenResumesNextTick()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        var (orderId, _) = await env.SeedOrderAsync(storeId, "B8-0001", DueDate, Now.AddDays(-20), WorkflowStage.Done, WorkflowStage.Done);

        var fakeStore = new FailingMoveArchiveStore(env.CreateStore());
        var logger = new CapturingLogger<ArchiveMoveService>();

        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, fakeStore, logger: logger).RunOnceAsync(Now);
            Assert.Equal(ArchiveLogCodes.WriteFailed, result.ErrorCode);
            Assert.True(result.Failed);
            Assert.Equal(0, result.OrdersMoved);
            Assert.Equal(0, result.DetailsMoved);
        }

        Assert.True(logger.Contains(ArchiveLogCodes.WriteFailed));

        // 主库计数不变、无删除、水位不动；卷行保留 Writing（下次重试）。
        await using (var check = env.CreateContext())
        {
            Assert.Equal(2, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal("Writing", volume.Status);
            Assert.Null(volume.LastMovedBusinessDate);
            Assert.Null(volume.RowCount);
        }

        // 恢复正常下一拍续跑成功。
        fakeStore.FailMoves = false;
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, fakeStore).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(1, result.OrdersMoved);
            Assert.Equal(2, result.DetailsMoved);
        }

        await using (var check = env.CreateContext())
        {
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal(DueDate, volume.LastMovedBusinessDate);
            Assert.Equal(2, volume.RowCount);
        }

        Assert.Equal(2, await CountVolumeRowsAsync(env, "2026-09", "OrderDetail"));
    }

    // ── B9 行数校验不等 ───────────────────────────────────────────────────────

    [Fact]
    public async Task B9_CountMismatch_DoesNotDeleteMain_LogsRowMismatch_AndSucceedsAfterRepair()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        var (orderId, _) = await env.SeedOrderAsync(storeId, "B9-0001", DueDate, Now.AddDays(-20), WorkflowStage.Done, WorkflowStage.Done);

        var shortStore = new ShortCountArchiveStore(env.CreateStore());
        var logger = new CapturingLogger<ArchiveMoveService>();

        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, shortStore, logger: logger).RunOnceAsync(Now);
            Assert.Equal(ArchiveLogCodes.RowMismatch, result.ErrorCode);
            Assert.Equal(0, result.OrdersMoved);
            Assert.Equal(0, result.Batches);
        }

        Assert.True(logger.Contains(ArchiveLogCodes.RowMismatch));

        // 主库不删、水位不推进。
        await using (var check = env.CreateContext())
        {
            Assert.Equal(2, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Null(volume.LastMovedBusinessDate);
            Assert.Null(volume.RowCount);
        }

        // 卷内实际已写完 2 行；下拍用正常存储重跑：INSERT OR IGNORE 幂等、计数相等 → 删主库并推进水位。
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(1, result.OrdersMoved);
            Assert.Equal(2, result.DetailsMoved);
        }

        await using (var check = env.CreateContext())
        {
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal(DueDate, volume.LastMovedBusinessDate);
            Assert.Equal(2, volume.RowCount);
        }

        Assert.Equal(2, await CountVolumeRowsAsync(env, "2026-09", "OrderDetail"));
    }

    // ── B17 ArchiveEnabled=false（MOVE 侧） ────────────────────────────────────

    [Fact]
    public async Task B17_ArchiveDisabled_DoesNotCreateVolumeOrDeleteMain()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(archiveEnabled: false);
        var storeId = await env.GetStoreIdAsync();
        var (orderId, _) = await env.SeedOrderAsync(storeId, "B17-0001", DueDate, Now.AddDays(-20), WorkflowStage.Done, WorkflowStage.Done);

        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Equal(ArchiveMoveResult.Empty, result);
        }

        Assert.False(Directory.Exists(env.ArchiveRootPath));
        await using (var check = env.CreateContext())
        {
            Assert.Equal(2, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            Assert.Empty(await check.ArchiveVolumes.AsNoTracking().ToListAsync());
        }
    }

    // ── B18 迟到行（业务日落已封月）留主库 ────────────────────────────────────

    [Fact]
    public async Task B18_LateRowInSealedMonth_SkippedAndKeptInMain_OtherMonthsStillMigrate()
    {
        var now = new DateTimeOffset(2027, 2, 1, 8, 0, 0, Offset); // today = 2027-02-01 → cutoff(90) = 2026-11-03
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();

        await env.SeedVolumeRowAsync(storeId, "2026-10", "Sealed", new DateOnly(2026, 10, 25), rowCount: 10);
        var (lateOrderId, _) = await env.SeedOrderAsync(storeId, "B18-LATE", new DateOnly(2026, 10, 20), now.AddDays(-100), WorkflowStage.Done);
        var (normalOrderId, _) = await env.SeedOrderAsync(storeId, "B18-NORMAL", new DateOnly(2026, 11, 1), now.AddDays(-70), WorkflowStage.Done);

        var logger = new CapturingLogger<ArchiveMoveService>();
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore(), logger: logger).RunOnceAsync(now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(1, result.LateRowsSkipped);
            Assert.Equal(1, result.OrdersMoved);
            Assert.Equal(1, result.DetailsMoved);
        }

        Assert.True(logger.Contains(ArchiveLogCodes.LateRows));

        // 迟到行留主库；已封月卷未被创建/改写。
        await using (var check = env.CreateContext())
        {
            Assert.Equal(1, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == lateOrderId));
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == normalOrderId));
            var sealedVolume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-10");
            Assert.Equal("Sealed", sealedVolume.Status);
            Assert.Equal(new DateOnly(2026, 10, 25), sealedVolume.LastMovedBusinessDate);
            Assert.Equal(10, sealedVolume.RowCount);
        }

        Assert.False(File.Exists(env.ArchiveFilePath("2026-10")));
        Assert.Equal([normalOrderId], await ReadVolumeOrderIdsAsync(env, "2026-11"));

        // Phase B 不删该单头（明细仍在主库 → 候选条件排除）；推进到 cutoff(365) 覆盖该营业日再跑。
        var laterNow = new DateTimeOffset(2027, 10, 25, 8, 0, 0, Offset); // cutoff(365) = 2026-10-25
        await using (var db = env.CreateContext())
        {
            var sweep = new ArchiveHeaderSweepService(db, env.CreateStore(), NullLogger<ArchiveHeaderSweepService>.Instance);
            var sweepResult = await sweep.RunOnceAsync(laterNow);
            Assert.Equal(0, sweepResult.HeadersDeleted);
        }

        await using (var check = env.CreateContext())
        {
            Assert.True(await check.OrderHeaders.AsNoTracking().AnyAsync(header => header.OrderId == lateOrderId));
            Assert.Equal(1, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == lateOrderId));
        }
    }

    // ── B19 cutoff 边界 ───────────────────────────────────────────────────────

    [Fact]
    public async Task B19_CutoffBoundary_EqualNotMoved_MinusOneMoved()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();

        var (boundaryOrder, _) = await env.SeedOrderAsync(storeId, "B19-EQ", Cutoff90, Now.AddDays(-90), WorkflowStage.Done);
        var (insideOrder, _) = await env.SeedOrderAsync(storeId, "B19-LT", Cutoff90.AddDays(-1), Now.AddDays(-91), WorkflowStage.Done);

        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(1, result.OrdersMoved);
        }

        await using (var check = env.CreateContext())
        {
            Assert.Equal(1, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == boundaryOrder));
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == insideOrder));
        }

        Assert.Equal([insideOrder], await ReadVolumeOrderIdsAsync(env, "2026-09"));
    }

    [Fact]
    public async Task B19_OrderRetentionDaysZero_FallsBackTo90()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(orderRetentionDays: 0);
        var storeId = await env.GetStoreIdAsync();

        var (boundaryOrder, _) = await env.SeedOrderAsync(storeId, "B19-Z-EQ", Cutoff90, Now.AddDays(-90), WorkflowStage.Done);
        var (insideOrder, _) = await env.SeedOrderAsync(storeId, "B19-Z-LT", Cutoff90.AddDays(-1), Now.AddDays(-91), WorkflowStage.Done);

        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(1, result.OrdersMoved);
        }

        await using (var check = env.CreateContext())
        {
            Assert.Equal(1, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == boundaryOrder));
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == insideOrder));
        }
    }

    [Fact]
    public async Task B19_ExtremeRetention_MovesNothing_NoException()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(orderRetentionDays: 36500);
        var storeId = await env.GetStoreIdAsync();
        var (orderId, _) = await env.SeedOrderAsync(storeId, "B19-MAX", new DateOnly(2020, 1, 1), Now.AddDays(-2000), WorkflowStage.Done);

        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, env.CreateStore()).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(0, result.OrdersMoved);
            Assert.Equal(0, result.Batches);
        }

        await using (var check = env.CreateContext())
        {
            Assert.Equal(1, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            Assert.Empty(await check.ArchiveVolumes.AsNoTracking().ToListAsync());
        }

        Assert.False(Directory.Exists(env.ArchiveRootPath));
    }

    // ── 宿主注册（KdsApiHost 仅注册行）────────────────────────────────────────

    [Fact]
    public async Task HostRegistration_ResolvesArchiveStoreAndServices_WithArchiveRootUnderDataDirectory()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var store = host.Services.GetRequiredService<IArchiveStore>();
        var sqliteStore = Assert.IsType<SqliteArchiveStore>(store);
        Assert.Equal("Sqlite", sqliteStore.Engine);
        Assert.Equal(Path.GetFullPath(Path.Combine(host.DataDirectory, "archive")), sqliteStore.ArchiveRootPath);

        using var scope = host.Services.CreateScope();
        var move = scope.ServiceProvider.GetRequiredService<ArchiveMoveService>();
        var sweep = scope.ServiceProvider.GetRequiredService<ArchiveHeaderSweepService>();
        Assert.NotNull(move);
        Assert.NotNull(sweep);

        // 种子 StoreConfig.ArchiveEnabled=false（缺省）→ 直调不建卷不删。
        var result = await move.RunOnceAsync(Now);
        Assert.Equal(ArchiveMoveResult.Empty, result);
        Assert.False(Directory.Exists(Path.Combine(host.DataDirectory, "archive")));
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────────

    private static ArchiveMoveService CreateMoveService(
        KdsDbContext db,
        IArchiveStore store,
        int? batchSize = null,
        int? maxBatches = null,
        ILogger<ArchiveMoveService>? logger = null)
    {
        var values = new Dictionary<string, string?>();
        if (batchSize is not null)
        {
            values[ArchiveMoveService.BatchSizeConfigurationKey] = batchSize.Value.ToString(CultureInfo.InvariantCulture);
        }

        if (maxBatches is not null)
        {
            values[ArchiveMoveService.MaxBatchesConfigurationKey] = maxBatches.Value.ToString(CultureInfo.InvariantCulture);
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ArchiveMoveService(db, store, configuration, logger ?? NullLogger<ArchiveMoveService>.Instance);
    }

    private static async Task<List<Guid>> ReadVolumeOrderIdsAsync(ArchiveApiTestEnvironment env, string volumeMonth)
    {
        var path = env.ArchiveFilePath(volumeMonth);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT OrderId FROM OrderHeader ORDER BY OrderId;";
        var ids = new List<Guid>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            ids.Add(Guid.Parse(reader.GetString(0)));
        }

        return ids;
    }

    private static async Task<int> CountVolumeRowsAsync(ArchiveApiTestEnvironment env, string volumeMonth, string table)
    {
        var path = env.ArchiveFilePath(volumeMonth);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM \"{table}\";";
        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
