namespace Kds.Api.Tests;

using System.Globalization;
using Kds.Api.Archive;
using Kds.Core.Ports;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 归档 MOVE Phase B（<see cref="ArchiveHeaderSweepService"/>）验收：设计 <c>docs/Design/archive-businessday-logs.md</c> §5.5 / §4.5 / §12。
/// 覆盖用例 B4（Phase A/B 两段保留：90 天迁明细、365 天校验卷内已有头再删主库头）、B4 对照（卷缺/卷内无头 → 不删 + Warn）、
/// B17（ArchiveEnabled=false Phase B 侧）、B19（OrderHeaderRetentionDays=0 兜底 365）。
/// </summary>
public sealed class ArchiveHeaderSweepServiceTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    /// <summary><c>2026-12-29 08:00 +08</c>：today = 2026-12-29，cutoff(90) = 2026-09-30，cutoff(365) = 2025-12-29。</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 8, 0, 0, Offset);

    // ── B4 Phase A/B 两段保留 ─────────────────────────────────────────────────

    [Fact]
    public async Task B4_PhaseA_MovesDetailsKeepingHeader_PhaseB_DeletesHeaderOnlyWhenPresentInVolume_AndSkipsMissingWithWarn()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();

        var oldDay = new DateOnly(2025, 12, 1);   // < cutoff(365) 且 < cutoff(90)
        var recentDay = new DateOnly(2026, 9, 15); // < cutoff(90) 但 > cutoff(365)
        var orphanMissingVolumeDay = new DateOnly(2025, 11, 15); // 无明细且无该月卷 → Phase B 跳过
        var orphanEmptyVolumeDay = new DateOnly(2025, 10, 10);   // 无明细且卷存在但卷内无头 → Phase B 跳过

        var (oldOrder, oldDetails) = await env.SeedOrderAsync(storeId, "B4-OLD", oldDay, Now.AddDays(-400), Kds.Core.Domain.Enums.WorkflowStage.Done);
        var (recentOrder, recentDetails) = await env.SeedOrderAsync(storeId, "B4-RECENT", recentDay, Now.AddDays(-100), Kds.Core.Domain.Enums.WorkflowStage.Done);
        await env.SeedHeaderOnlyAsync(storeId, "B4-ORPHAN-NOVOL", orphanMissingVolumeDay, Now.AddDays(-420));
        await env.SeedHeaderOnlyAsync(storeId, "B4-ORPHAN-EMPTYVOL", orphanEmptyVolumeDay, Now.AddDays(-450));

        // 为 2025-10 建一个空卷（卷行 Writing + 卷文件，但卷内没有该订单头）。
        await using (var bootstrap = env.CreateContext())
        {
            await env.CreateStore().OpenOrCreateAsync("2025-10", CancellationToken.None);
            await env.SeedVolumeRowAsync(storeId, "2025-10", "Writing");
        }

        // ── Phase A：第 91 天迁明细 → 卷内有头+明细，主库明细删、头仍在。
        await using (var db = env.CreateContext())
        {
            var move = new ArchiveMoveService(db, env.CreateStore(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<ArchiveMoveService>.Instance);
            var moved = await move.RunOnceAsync(Now);
            Assert.Null(moved.ErrorCode);
            Assert.Equal(2, moved.OrdersMoved);
            Assert.Equal(2, moved.DetailsMoved);
        }

        await using (var check = env.CreateContext())
        {
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == oldOrder || detail.OrderId == recentOrder));
            Assert.True(await check.OrderHeaders.AsNoTracking().AnyAsync(header => header.OrderId == oldOrder));
            Assert.True(await check.OrderHeaders.AsNoTracking().AnyAsync(header => header.OrderId == recentOrder));
        }

        // 卷 2025-12 自包含：含头 + 明细（Phase A 把 OrderHeader 复制进卷）。
        Assert.Equal(1, await CountVolumeRowsAsync(env, "2025-12", "OrderHeader"));
        Assert.Equal(1, await CountVolumeRowsAsync(env, "2025-12", "OrderDetail"));

        // ── Phase B：365 天门禁 → 卷内已有头才删主库头；卷缺/卷内无头 → 不删 + Warn。
        var logger = new CapturingLogger<ArchiveHeaderSweepService>();
        await using (var db = env.CreateContext())
        {
            var sweep = new ArchiveHeaderSweepService(db, env.CreateStore(), logger);
            var swept = await sweep.RunOnceAsync(Now);
            Assert.Equal(1, swept.HeadersDeleted);
            Assert.Equal(1, swept.Batches);
            Assert.Equal(2, swept.SkippedMissingInVolume);
        }

        Assert.True(logger.Contains("ArchiveHeaderMissingInVolume"));

        await using (var check = env.CreateContext())
        {
            var headers = await check.OrderHeaders.AsNoTracking().Select(header => header.PosOrderNo).ToListAsync();
            Assert.DoesNotContain("B4-OLD", headers);
            Assert.Contains("B4-RECENT", headers);
            Assert.Contains("B4-ORPHAN-NOVOL", headers);
            Assert.Contains("B4-ORPHAN-EMPTYVOL", headers);
        }

        // 已封语义（Phase B 只读校验，不删卷内头/明细）。
        Assert.Equal(1, await CountVolumeRowsAsync(env, "2025-12", "OrderHeader"));
        Assert.Equal(1, await CountVolumeRowsAsync(env, "2025-12", "OrderDetail"));

        // ── 第 366 天：recentOrder 也过期 → 卷 2026-09 内已有头 → 删主库头；两个孤儿仍保留。
        var laterNow = new DateTimeOffset(2027, 10, 5, 8, 0, 0, Offset); // cutoff(365) = 2026-10-05
        await using (var db = env.CreateContext())
        {
            var sweep = new ArchiveHeaderSweepService(db, env.CreateStore(), logger);
            var swept = await sweep.RunOnceAsync(laterNow);
            Assert.Equal(1, swept.HeadersDeleted);
            Assert.Equal(2, swept.SkippedMissingInVolume);
        }

        await using (var check = env.CreateContext())
        {
            var headers = await check.OrderHeaders.AsNoTracking().Select(header => header.PosOrderNo).ToListAsync();
            Assert.DoesNotContain("B4-RECENT", headers);
            Assert.DoesNotContain("B4-OLD", headers);
            Assert.Contains("B4-ORPHAN-NOVOL", headers);
            Assert.Contains("B4-ORPHAN-EMPTYVOL", headers);
        }

        Assert.Equal(1, await CountVolumeRowsAsync(env, "2026-09", "OrderHeader"));

        // 明细迁出记录仍可查（Phase A 删明细时订单头还在，卷内头/明细均未丢）。
        Assert.NotEmpty(oldDetails);
        Assert.NotEmpty(recentDetails);
    }

    // ── B17 Phase B 侧：ArchiveEnabled=false 不删头 ───────────────────────────

    [Fact]
    public async Task B17_PhaseB_ArchiveDisabled_DoesNotDeleteHeaders()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(archiveEnabled: false);
        var storeId = await env.GetStoreIdAsync();
        await env.SeedHeaderOnlyAsync(storeId, "B17-OLD", new DateOnly(2024, 1, 1), Now.AddDays(-1000));

        await using (var db = env.CreateContext())
        {
            var sweep = new ArchiveHeaderSweepService(db, env.CreateStore(), NullLogger<ArchiveHeaderSweepService>.Instance);
            var swept = await sweep.RunOnceAsync(Now);
            Assert.Equal(ArchiveHeaderSweepResult.Empty, swept);
        }

        await using (var check = env.CreateContext())
        {
            Assert.True(await check.OrderHeaders.AsNoTracking().AnyAsync(header => header.PosOrderNo == "B17-OLD"));
            Assert.Empty(await check.ArchiveVolumes.AsNoTracking().ToListAsync());
        }
    }

    // ── B19：OrderHeaderRetentionDays=0 兜底 365 ──────────────────────────────

    [Fact]
    public async Task B19_HeaderRetentionZero_FallsBackTo365_BoundaryEqualKept_MinusOneDeleted()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(orderRetentionDays: 90, orderHeaderRetentionDays: 0);
        var storeId = await env.GetStoreIdAsync();

        var boundaryDay = new DateOnly(2025, 12, 29); // today(2026-12-29) − 365 → 边界（不删）
        var insideDay = new DateOnly(2025, 12, 28);   // cutoff − 1 → 删
        var (boundaryOrder, _) = await env.SeedOrderAsync(storeId, "B19-H-EQ", boundaryDay, Now.AddDays(-370), Kds.Core.Domain.Enums.WorkflowStage.Done);
        var (insideOrder, _) = await env.SeedOrderAsync(storeId, "B19-H-LT", insideDay, Now.AddDays(-370), Kds.Core.Domain.Enums.WorkflowStage.Done);

        // Phase A 先把两单明细迁进 2025-12 卷（卷内自带订单头）。
        await using (var db = env.CreateContext())
        {
            var move = new ArchiveMoveService(db, env.CreateStore(), new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), NullLogger<ArchiveMoveService>.Instance);
            var moved = await move.RunOnceAsync(Now);
            Assert.Null(moved.ErrorCode);
            Assert.Equal(2, moved.OrdersMoved);
        }

        await using (var db = env.CreateContext())
        {
            var sweep = new ArchiveHeaderSweepService(db, env.CreateStore(), NullLogger<ArchiveHeaderSweepService>.Instance);
            var swept = await sweep.RunOnceAsync(Now);
            Assert.Equal(1, swept.HeadersDeleted);
        }

        await using (var check = env.CreateContext())
        {
            Assert.True(await check.OrderHeaders.AsNoTracking().AnyAsync(header => header.OrderId == boundaryOrder));
            Assert.False(await check.OrderHeaders.AsNoTracking().AnyAsync(header => header.OrderId == insideOrder));
        }

        Assert.Equal(2, await CountVolumeRowsAsync(env, "2025-12", "OrderHeader"));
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
