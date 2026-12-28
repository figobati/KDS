namespace Kds.Api.Tests;

using System.Globalization;
using System.Text;
using Kds.Api.Archive;
using Kds.Api.Contracts;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 归档封卷服务（<see cref="ArchiveSealService"/>）验收：设计 <c>docs/Design/archive-businessday-logs.md</c> §6.1–§6.6 / §12。
/// 覆盖 B11（六步 + 幂等）、B12（崩溃重封 S5/S6）、B13（封卷后写保护）、B14（VerifyAsync 判定部分）、B16（SchemaVersion 读侧口径）与巡检轮转。
/// </summary>
public sealed class ArchiveSealServiceTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    /// <summary>固定当前时刻：<c>2026-12-29 08:00 +08</c>（<c>BusinessDayStartHour=6</c> → today = 2026-12-29，当前营业月 = 2026-12）。</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 8, 0, 0, Offset);

    private static readonly DateOnly OctoberBusinessDate = new(2026, 10, 15);

    // ── B11 封卷六步 + 幂等 ───────────────────────────────────────────────────

    [Fact]
    public async Task B11_SealPendingAsync_SealsOldMonthVolume_SixSteps_AndSecondCallIsIdempotent()
    {
        var prepared = await PrepareOldMonthVolumeAsync();
        await using var env = prepared.Env;
        var state = new ArchiveRuntimeState();

        ArchiveSealResult first;
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            first = await service.SealPendingAsync(Now);
        }

        // 只封旧月（2026-10）；当月卷 2026-12 保持 Writing。
        Assert.Equal(["2026-10"], first.SealedMonths);
        Assert.Empty(first.SkippedMonths);
        Assert.Null(first.ErrorCode);
        Assert.Equal(1, first.SealedCount);

        string checksum;
        long sizeBytes;
        DateTimeOffset sealedAt;
        await using (var db = env.CreateContext())
        {
            var oct = await db.ArchiveVolumes.AsNoTracking().SingleAsync(volume => volume.VolumeMonth == "2026-10");
            Assert.Equal(ArchiveVolumeStatuses.Sealed, oct.Status);
            Assert.Equal(Now, oct.SealedAt);
            Assert.Equal(2, oct.RowCount);
            Assert.Equal(2, oct.RowCount); // 明细行数（设计 §3.3：RowCount = 卷内订单明细行数）
            Assert.NotNull(oct.SizeBytes);
            Assert.Equal(new FileInfo(env.ArchiveFilePath("2026-10")).Length, oct.SizeBytes);
            Assert.NotNull(oct.Checksum);
            Assert.Equal(64, oct.Checksum!.Length);
            Assert.Equal(oct.Checksum.ToLowerInvariant(), oct.Checksum);
            Assert.Equal(OctoberBusinessDate, oct.BusinessDateFrom);
            Assert.Equal(OctoberBusinessDate, oct.BusinessDateTo);
            Assert.Equal(Now, oct.UpdatedAt);
            Assert.Equal(Now, oct.UpdatedAt);
            checksum = oct.Checksum;
            sizeBytes = oct.SizeBytes!.Value;
            sealedAt = oct.SealedAt!.Value;

            var dec = await db.ArchiveVolumes.AsNoTracking().SingleAsync(volume => volume.VolumeMonth == "2026-12");
            Assert.Equal(ArchiveVolumeStatuses.Writing, dec.Status);
            Assert.Null(dec.SealedAt);
            Assert.Null(dec.Checksum);
            Assert.Null(dec.SizeBytes);
        }

        // 卷内：ArchiveMeta 字段齐全 + 4 个 IX_Archive_* 索引 + ANALYZE 统计表。
        await using (var connection = await OpenVolumeAsync(env, "2026-10"))
        {
            await using var meta = connection.CreateCommand();
            meta.CommandText = "SELECT VolumeMonth, SchemaVersion, SealedAt, RowCountOrder, RowCountDetail, Checksum, KdsVersion FROM ArchiveMeta LIMIT 1;";
            await using var reader = await meta.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("2026-10", reader.GetString(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.False(reader.IsDBNull(2));
            Assert.Equal("2026-12-29T08:00:00+08:00", reader.GetString(2));
            Assert.Equal(1, reader.GetInt32(3));
            Assert.Equal(2, reader.GetInt32(4));
            Assert.Equal(checksum, reader.GetString(5));
            Assert.Equal("tests", reader.GetString(6));
            Assert.False(await reader.ReadAsync());

            await using var indexes = connection.CreateCommand();
            indexes.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN "
                + "('IX_Archive_Order_Time','IX_Archive_Order_No','IX_Archive_Detail_Order','IX_Archive_Detail_Time');";
            Assert.Equal(4, Convert.ToInt32(await indexes.ExecuteScalarAsync(), CultureInfo.InvariantCulture));

            await using var analyze = connection.CreateCommand();
            analyze.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'sqlite_stat1';";
            Assert.Equal(1, Convert.ToInt32(await analyze.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }

        // 当月卷（2026-12）未被封：ArchiveMeta.SealedAt 仍为 NULL。
        await using (var connection = await OpenVolumeAsync(env, "2026-12"))
        {
            await using var meta = connection.CreateCommand();
            meta.CommandText = "SELECT SealedAt, Checksum FROM ArchiveMeta LIMIT 1;";
            await using var reader = await meta.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.True(reader.IsDBNull(0));
            Assert.True(reader.IsDBNull(1));
        }

        // 二次调用幂等：无新的封卷、字段不变、不报错。
        ArchiveSealResult second;
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            second = await service.SealPendingAsync(Now);
        }

        Assert.Empty(second.SealedMonths);
        Assert.Empty(second.SkippedMonths);
        Assert.Null(second.ErrorCode);

        await using (var db = env.CreateContext())
        {
            var oct = await db.ArchiveVolumes.AsNoTracking().SingleAsync(volume => volume.VolumeMonth == "2026-10");
            Assert.Equal(ArchiveVolumeStatuses.Sealed, oct.Status);
            Assert.Equal(sealedAt, oct.SealedAt);
            Assert.Equal(checksum, oct.Checksum);
            Assert.Equal(sizeBytes, oct.SizeBytes);
            Assert.Equal(2, oct.RowCount);
        }

        // 封卷后单卷校验通过（VerifyAsync 判定）。
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            var verify = await service.VerifyAsync("2026-10", Now);
            Assert.True(verify.Ok);
            Assert.Null(verify.FailureCode);
        }
    }

    // ── 步骤 1：仍有待迁批次 → 本轮不封卷 ─────────────────────────────────────

    [Fact]
    public async Task SealPendingAsync_WhenMonthStillHasMigratableOrders_SkipsSealingThatMonth()
    {
        var prepared = await PrepareOldMonthVolumeAsync();
        await using var env = prepared.Env;

        // 再造一单 2026-10-20：到期且整单终态，但主库未迁出 → Phase A 仍有候选。
        await env.SeedOrderAsync(prepared.StoreId, "SEAL-PENDING", new DateOnly(2026, 10, 20), Now.AddDays(-19), WorkflowStage.Done);

        ArchiveSealResult result;
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance);
            result = await service.SealPendingAsync(Now);
        }

        Assert.Empty(result.SealedMonths);
        Assert.Equal(["2026-10"], result.SkippedMonths);
        Assert.Null(result.ErrorCode);

        await using (var db = env.CreateContext())
        {
            var oct = await db.ArchiveVolumes.AsNoTracking().SingleAsync(volume => volume.VolumeMonth == "2026-10");
            Assert.Equal(ArchiveVolumeStatuses.Writing, oct.Status);
            Assert.Null(oct.SealedAt);
            Assert.Null(oct.Checksum);
        }
    }

    // ── B12 封卷中途崩溃（S5/S6）重封一致 ─────────────────────────────────────

    [Fact]
    public async Task B12_CrashMidSeal_StatusResetToWriting_ResealIsConsistent()
    {
        var prepared = await PrepareOldMonthVolumeAsync();
        await using var env = prepared.Env;
        var state = new ArchiveRuntimeState();

        ArchiveSealResult first;
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            first = await service.SealPendingAsync(Now);
        }

        Assert.Equal(["2026-10"], first.SealedMonths);
        Assert.Null(first.ErrorCode);

        string firstChecksum;
        await using (var db = env.CreateContext())
        {
            firstChecksum = (await db.ArchiveVolumes.AsNoTracking().SingleAsync(volume => volume.VolumeMonth == "2026-10")).Checksum!;

            // 模拟 S5/S6 崩溃现场：卷已建索引/meta（封卷已完成），但 ArchiveVolume 状态被回退为 Writing。
            var volume = await db.ArchiveVolumes.SingleAsync(row => row.VolumeMonth == "2026-10");
            volume.Status = ArchiveVolumeStatuses.Writing;
            volume.SealedAt = null;
            volume.Checksum = null;
            await db.SaveChangesAsync();
        }

        ArchiveSealResult second;
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            second = await service.SealPendingAsync(Now);
        }

        // 重封：索引 IF NOT EXISTS 不报错、Checksum 与之前一致、最终 Sealed。
        Assert.Equal(["2026-10"], second.SealedMonths);
        Assert.Null(second.ErrorCode);

        await using (var db = env.CreateContext())
        {
            var volume = await db.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-10");
            Assert.Equal(ArchiveVolumeStatuses.Sealed, volume.Status);
            Assert.Equal(firstChecksum, volume.Checksum);
            Assert.Equal(Now, volume.SealedAt);
            Assert.Equal(2, volume.RowCount);
            Assert.Equal(OctoberBusinessDate, volume.BusinessDateFrom);
            Assert.Equal(OctoberBusinessDate, volume.BusinessDateTo);

            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            var verify = await service.VerifyAsync("2026-10", Now);
            Assert.True(verify.Ok);
        }

        // 索引仍为 4 个（不重复建、不报错）。
        await using (var connection = await OpenVolumeAsync(env, "2026-10"))
        {
            await using var indexes = connection.CreateCommand();
            indexes.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN "
                + "('IX_Archive_Order_Time','IX_Archive_Order_No','IX_Archive_Detail_Order','IX_Archive_Detail_Time');";
            Assert.Equal(4, Convert.ToInt32(await indexes.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
    }

    // ── B13 封卷后写保护（MoveBatch / OpenOrCreate 被拒；只读仍可用）───────────

    [Fact]
    public async Task B13_AfterSeal_WritePathsAreRejected_AndReadSessionStillWorks()
    {
        var prepared = await PrepareOldMonthVolumeAsync();
        await using var env = prepared.Env;
        var store = prepared.Store;

        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, store, NullLogger<ArchiveSealService>.Instance);
            var result = await service.SealPendingAsync(Now);
            Assert.Equal(["2026-10"], result.SealedMonths);
        }

        var request = new MoveBatchRequest("2026-10", prepared.StoreId, [prepared.OrderId], OctoberBusinessDate, OctoberBusinessDate, Now);
        var moveRejected = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.MoveBatchAsync(request, CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.Sealed, moveRejected.Code);

        var openRejected = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.OpenOrCreateAsync("2026-10", CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.Sealed, openRejected.Code);

        // 卷内行数不变（CountBatch 只读仍可用）。
        var counts = await store.CountBatchAsync("2026-10", [prepared.OrderId], CancellationToken.None);
        Assert.Equal(new ArchiveCounts(1, 2), counts);

        // 只读会话仍可用（查询封卷后的数据）。
        await using var session = await store.OpenReadSessionAsync(["2026-10"], CancellationToken.None);
        var orders = await session.QueryOrdersAsync(
            new ArchiveQueryRequest("2026-10", new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 31), null, null, 10),
            CancellationToken.None);
        var order = Assert.Single(orders);
        Assert.Equal(prepared.OrderId, order.OrderId);
        Assert.Equal(2, order.TotalLines);
    }

    // ── B14 VerifyAsync 判定（ChecksumMismatch / IntegrityCheckFailed）─────────

    [Fact]
    public async Task B14_VerifyAsync_TamperedRow_ReturnsChecksumMismatch_MarksCorrupted_AndRecordsFailure()
    {
        var prepared = await PrepareOldMonthVolumeAsync();
        await using var env = prepared.Env;
        var state = new ArchiveRuntimeState();

        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            var sealedResult = await service.SealPendingAsync(Now);
            Assert.Equal(["2026-10"], sealedResult.SealedMonths);
        }

        // 篡改卷内一行数量 → Checksum 变。
        await ExecuteVolumeSqlAsync(
            env,
            "2026-10",
            $"UPDATE OrderDetail SET Qty = 99 WHERE DetailId = '{prepared.DetailIds[0].ToString("D").ToUpperInvariant()}';");

        var verifyAt = Now.AddHours(1);
        ArchiveVerifyResult verify;
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            verify = await service.VerifyAsync("2026-10", verifyAt);
        }

        Assert.False(verify.Ok);
        Assert.Equal(ArchiveVerifyFailureCodes.ChecksumMismatch, verify.FailureCode);
        Assert.Equal(ArchiveVerifyFailureCodes.ChecksumMismatch, state.GetVerifyFailure("2026-10"));

        await using (var db = env.CreateContext())
        {
            var volume = await db.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-10");
            Assert.Equal(ArchiveVolumeStatuses.Corrupted, volume.Status);
            Assert.Equal(verifyAt, volume.UpdatedAt);

            // selfcheck：ArchiveChecksumFailed + ArchiveVolumeCorrupted（Error）。
            var selfCheck = new ArchiveSelfCheckService(
                db,
                prepared.Store,
                new ArchivePaths(env.ArchiveRootPath),
                new ArchiveFixedClock(verifyAt),
                NullLogger<ArchiveSelfCheckService>.Instance,
                state);
            var items = await selfCheck.CheckAsync();
            Assert.Contains(items, item => item.Code == "ArchiveChecksumFailed:2026-10" && item.Level == "Error" && item.Category == "Archive");
            Assert.Contains(items, item => item.Code == "ArchiveVolumeCorrupted:2026-10" && item.Level == "Error" && item.Category == "Archive");
        }
    }

    [Fact]
    public async Task B14_VerifyAsync_GarbageVolumeFile_ReturnsIntegrityCheckFailed_AndMarksCorrupted()
    {
        var prepared = await PrepareOldMonthVolumeAsync();
        await using var env = prepared.Env;
        var state = new ArchiveRuntimeState();

        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            var sealedResult = await service.SealPendingAsync(Now);
            Assert.Equal(["2026-10"], sealedResult.SealedMonths);
        }

        // 把卷文件改成非 SQLite 字节（模拟损坏）。
        File.WriteAllBytes(env.ArchiveFilePath("2026-10"), Encoding.UTF8.GetBytes("this is not a sqlite archive volume — corrupted bytes"));

        var verifyAt = Now.AddHours(2);
        ArchiveVerifyResult verify;
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            verify = await service.VerifyAsync("2026-10", verifyAt);
        }

        Assert.False(verify.Ok);
        Assert.Equal(ArchiveVerifyFailureCodes.IntegrityCheckFailed, verify.FailureCode);
        Assert.Equal(ArchiveVerifyFailureCodes.IntegrityCheckFailed, state.GetVerifyFailure("2026-10"));

        await using (var db = env.CreateContext())
        {
            var volume = await db.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-10");
            Assert.Equal(ArchiveVolumeStatuses.Corrupted, volume.Status);
            Assert.Equal(verifyAt, volume.UpdatedAt);
        }
    }

    // ── B16 SchemaVersion=99 读侧口径 ─────────────────────────────────────────

    [Fact]
    public async Task B16_SchemaVersion99_VerifyReturnsSchemaTooNew_AndMarksCorrupted()
    {
        var prepared = await PrepareOldMonthVolumeAsync();
        await using var env = prepared.Env;
        var state = new ArchiveRuntimeState();

        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            var sealedResult = await service.SealPendingAsync(Now);
            Assert.Equal(["2026-10"], sealedResult.SealedMonths);
        }

        await ExecuteVolumeSqlAsync(env, "2026-10", "UPDATE ArchiveMeta SET SchemaVersion = 99;");

        var verifyAt = Now.AddHours(3);
        ArchiveVerifyResult verify;
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, prepared.Store, NullLogger<ArchiveSealService>.Instance, state);
            verify = await service.VerifyAsync("2026-10", verifyAt);
        }

        Assert.False(verify.Ok);
        Assert.Equal(ArchiveVerifyFailureCodes.SchemaTooNew, verify.FailureCode);
        Assert.Equal(ArchiveVerifyFailureCodes.SchemaTooNew, state.GetVerifyFailure("2026-10"));

        await using (var db = env.CreateContext())
        {
            var volume = await db.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-10");
            Assert.Equal(ArchiveVolumeStatuses.Corrupted, volume.Status);

            // 读侧拒绝：只读会话抛 SchemaTooNew（不是静默空列表）。
            var exception = await Assert.ThrowsAsync<ArchiveStoreException>(() => prepared.Store.OpenReadSessionAsync(["2026-10"], CancellationToken.None));
            Assert.Equal(ArchiveStoreErrorCodes.SchemaTooNew, exception.Code);
        }
    }

    // ── §6.6 封卷后巡检（轮转抽 1 卷）────────────────────────────────────────

    [Fact]
    public async Task PatrolAsync_VerifiesOldestSealedVolume_AndRotatesThroughCycle()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(orderRetentionDays: 30);
        var storeId = await env.GetStoreIdAsync();
        await env.SeedOrderAsync(storeId, "PATROL-20261015", OctoberBusinessDate, Now.AddDays(-20), WorkflowStage.Done);
        await env.SeedOrderAsync(storeId, "PATROL-20261105", new DateOnly(2026, 11, 5), Now.AddDays(-10), WorkflowStage.Done);
        var store = env.CreateStore(vacuumOnSeal: false);

        await using (var db = env.CreateContext())
        {
            var move = new ArchiveMoveService(db, store, new ConfigurationBuilder().Build(), NullLogger<ArchiveMoveService>.Instance);
            var moveResult = await move.RunOnceAsync(Now);
            Assert.Null(moveResult.ErrorCode);
            Assert.Equal(2, moveResult.OrdersMoved);

            var seal = new ArchiveSealService(db, store, NullLogger<ArchiveSealService>.Instance);
            var sealResult = await seal.SealPendingAsync(Now);
            Assert.Equal(["2026-10", "2026-11"], sealResult.SealedMonths);
        }

        var state = new ArchiveRuntimeState();
        await using (var db = env.CreateContext())
        {
            var service = new ArchiveSealService(db, store, NullLogger<ArchiveSealService>.Instance, state);
            var first = await service.PatrolAsync(Now.AddMinutes(1));
            Assert.Equal("2026-10", first.VolumeMonth);
            Assert.NotNull(first.Result);
            Assert.True(first.Result!.Ok);

            var second = await service.PatrolAsync(Now.AddMinutes(2));
            Assert.Equal("2026-11", second.VolumeMonth);
            Assert.True(second.Result!.Ok);

            // 一轮结束后重新从最旧开始轮转。
            var third = await service.PatrolAsync(Now.AddMinutes(3));
            Assert.Equal("2026-10", third.VolumeMonth);
            Assert.True(third.Result!.Ok);
        }
    }

    // ── 辅助：造数 / 直连卷 ───────────────────────────────────────────────────

    /// <summary>
    /// 造两个卷：旧月 2026-10（经 MOVE Phase A 迁入一单 2 明细 → Writing）+ 当月 2026-12（空卷 Writing）。
    /// <c>OrderRetentionDays=30</c>（cutoff = 2026-11-29），业务日 2026-10-15 到期且整单终态。
    /// </summary>
    private static async Task<PreparedVolume> PrepareOldMonthVolumeAsync()
    {
        var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(orderRetentionDays: 30);
        var storeId = await env.GetStoreIdAsync();
        var (orderId, detailIds) = await env.SeedOrderAsync(
            storeId,
            "SEAL-20261015",
            OctoberBusinessDate,
            Now.AddDays(-20),
            WorkflowStage.Done,
            WorkflowStage.Done);
        var store = env.CreateStore(vacuumOnSeal: false);
        await using (var db = env.CreateContext())
        {
            var move = new ArchiveMoveService(db, store, new ConfigurationBuilder().Build(), NullLogger<ArchiveMoveService>.Instance);
            var moveResult = await move.RunOnceAsync(Now);
            Assert.Null(moveResult.ErrorCode);
            Assert.Equal(1, moveResult.OrdersMoved);
            Assert.Equal(1, moveResult.Batches);
        }

        // 当月卷（2026-12）保持 Writing（不预先建空卷——这里只为验证封卷只扫旧月）。
        await env.SeedVolumeRowAsync(storeId, "2026-12", ArchiveVolumeStatuses.Writing);
        await store.OpenOrCreateAsync("2026-12", CancellationToken.None);

        return new PreparedVolume(env, storeId, store, orderId, detailIds);
    }

    private static async Task<SqliteConnection> OpenVolumeAsync(ArchiveApiTestEnvironment env, string volumeMonth)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = env.ArchiveFilePath(volumeMonth),
            Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        return connection;
    }

    private static async Task ExecuteVolumeSqlAsync(ArchiveApiTestEnvironment env, string volumeMonth, string sql)
    {
        await using var connection = await OpenVolumeAsync(env, volumeMonth);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed record PreparedVolume(
        ArchiveApiTestEnvironment Env,
        string StoreId,
        SqliteArchiveStore Store,
        Guid OrderId,
        List<Guid> DetailIds);
}
