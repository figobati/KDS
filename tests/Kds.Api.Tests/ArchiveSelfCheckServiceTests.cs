namespace Kds.Api.Tests;

using Kds.Api.Archive;
using Kds.Api.Contracts;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 归档自检（<see cref="ArchiveSelfCheckService"/>，<c>Category="Archive"</c>）验收：设计 §4.6 / §4.5 / §10.6 / §12。
/// 覆盖 selfcheck 项：ArchiveDisabled、ArchiveVolumeMissingFile（B15）、ArchiveVolumeCorrupted（B14）、
/// ArchiveVolumeStuckWriting、ArchiveLateRows（B18）、ArchiveChecksumFailed、ArchiveWriteFailed；以及
/// <c>GET /api/Admin/Health/SelfCheck</c> 追加 <c>Archive</c> 类。
/// </summary>
public sealed class ArchiveSelfCheckServiceTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    /// <summary>固定当前时刻：<c>2026-12-29 08:00 +08</c>（today = 2026-12-29，当前营业月 = 2026-12）。</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 8, 0, 0, Offset);

    // ── §4.5 ArchiveEnabled=false → 仅 ArchiveDisabled Info ───────────────────

    [Fact]
    public async Task Check_WhenArchiveDisabled_EmitsArchiveDisabledInfoOnly()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(archiveEnabled: false);
        var storeId = await env.GetStoreIdAsync();
        // 即使存在 Writing 卷行，关闭归档时也只报 ArchiveDisabled（不建卷/不巡检，§4.5）。
        await env.SeedVolumeRowAsync(storeId, "2026-10", ArchiveVolumeStatuses.Writing);

        await using var db = env.CreateContext();
        var items = await CreateSelfCheck(db, env.CreateStore(), env, Now).CheckAsync();

        var item = Assert.Single(items);
        Assert.Equal("ArchiveDisabled", item.Code);
        Assert.Equal("Info", item.Level);
        Assert.Equal("Archive", item.Category);
    }

    // ── 健康卷：无 Error/Warn ────────────────────────────────────────────────

    [Fact]
    public async Task Check_WhenSealedVolumeHealthy_ReturnsNoErrorsOrWarnings()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(orderRetentionDays: 30);
        var storeId = await env.GetStoreIdAsync();
        var store = env.CreateStore(vacuumOnSeal: false);
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        await env.SeedVolumeRowAsync(storeId, "2026-10", ArchiveVolumeStatuses.Sealed);
        await store.SealAsync(
            new ArchiveVolumeDescriptor("2026-10", storeId, ArchiveVolumeLayout.RelativeFilePath("2026-10"), "Sqlite"),
            CancellationToken.None);

        await using var db = env.CreateContext();
        var items = await CreateSelfCheck(db, store, env, Now).CheckAsync();

        Assert.DoesNotContain(items, item => item.Level == "Error");
        Assert.DoesNotContain(items, item => item.Level == "Warn");
        Assert.All(items, item => Assert.Equal("Archive", item.Category));
    }

    // ── B15 缺失文件 → ArchiveVolumeMissingFile:{month} Error ────────────────

    [Fact]
    public async Task B15_Check_VolumeRowWithoutFile_EmitsArchiveVolumeMissingFileError()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        // 行存在（Sealed）但卷文件不在。
        await env.SeedVolumeRowAsync(storeId, "2026-10", ArchiveVolumeStatuses.Sealed);

        await using var db = env.CreateContext();
        var items = await CreateSelfCheck(db, env.CreateStore(), env, Now).CheckAsync();

        var item = Assert.Single(items);
        Assert.Equal("ArchiveVolumeMissingFile:2026-10", item.Code);
        Assert.Equal("Error", item.Level);
        Assert.Equal("Archive", item.Category);
        Assert.False(string.IsNullOrWhiteSpace(item.Detail));
    }

    // ── B14 损坏卷 → ArchiveVolumeCorrupted:{month} Error（读会话抛 Corrupted）────

    [Fact]
    public async Task B14_Check_CorruptedVolumeFile_EmitsArchiveVolumeCorruptedError()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        var store = env.CreateStore(vacuumOnSeal: false);
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        await env.SeedVolumeRowAsync(storeId, "2026-10", ArchiveVolumeStatuses.Sealed);

        // 卷文件改成非 SQLite 字节（状态仍是 Sealed → 靠 OpenReadSession 判损坏）。
        File.WriteAllBytes(env.ArchiveFilePath("2026-10"), [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07]);

        await using var db = env.CreateContext();
        var items = await CreateSelfCheck(db, store, env, Now).CheckAsync();

        Assert.Contains(items, item => item.Code == "ArchiveVolumeCorrupted:2026-10" && item.Level == "Error" && item.Category == "Archive");
        Assert.DoesNotContain(items, item => item.Code == "ArchiveVolumeMissingFile:2026-10");
    }

    [Fact]
    public async Task Check_CorruptedStatus_EmitsCorruptedAndChecksumFailed_FromSelfVerify()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        var store = env.CreateStore(vacuumOnSeal: false);
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        await env.SeedVolumeRowAsync(storeId, "2026-10", ArchiveVolumeStatuses.Corrupted);
        await store.SealAsync(
            new ArchiveVolumeDescriptor("2026-10", storeId, ArchiveVolumeLayout.RelativeFilePath("2026-10"), "Sqlite"),
            CancellationToken.None);

        // 状态已 Corrupted 但上次失败原因未知（无内存态）→ selfcheck 现算 Verification：
        // 空卷未篡改时 checksum 仍匹配（Seal 后 meta.Checksum = 空串 sha），所以这里改成篡改后的情形：
        // 直接改 meta.Checksum 使重算不等。
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = env.ArchiveFilePath("2026-10"), Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE ArchiveMeta SET Checksum = 'deadbeef';";
            await command.ExecuteNonQueryAsync();
        }

        await using var db = env.CreateContext();
        var state = new ArchiveRuntimeState();
        var items = await CreateSelfCheck(db, store, env, Now, state).CheckAsync();

        Assert.Contains(items, item => item.Code == "ArchiveVolumeCorrupted:2026-10" && item.Level == "Error");
        Assert.Contains(items, item => item.Code == "ArchiveChecksumFailed:2026-10" && item.Level == "Error");
    }

    // ── ArchiveVolumeStuckWriting:{month} Warn ───────────────────────────────

    [Fact]
    public async Task Check_WritingVolumeFromPastMonth_EmitsStuckWritingWarn_ButCurrentMonthDoesNot()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        var store = env.CreateStore(vacuumOnSeal: false);
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        await env.SeedVolumeRowAsync(storeId, "2026-10", ArchiveVolumeStatuses.Writing);
        await store.OpenOrCreateAsync("2026-12", CancellationToken.None);
        await env.SeedVolumeRowAsync(storeId, "2026-12", ArchiveVolumeStatuses.Writing);

        await using var db = env.CreateContext();
        var items = await CreateSelfCheck(db, store, env, Now).CheckAsync();

        var stuck = Assert.Single(items, item => item.Code == "ArchiveVolumeStuckWriting:2026-10");
        Assert.Equal("Warn", stuck.Level);
        Assert.Equal("Archive", stuck.Category);
        Assert.DoesNotContain(items, item => item.Code == "ArchiveVolumeStuckWriting:2026-12");
    }

    // ── B18 迟到行 → ArchiveLateRows:{n} Warn ────────────────────────────────

    [Fact]
    public async Task B18_Check_DueTerminalOrderInSealedMonth_EmitsArchiveLateRowsWarn()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(orderRetentionDays: 30);
        var storeId = await env.GetStoreIdAsync();
        var store = env.CreateStore(vacuumOnSeal: false);
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        await env.SeedVolumeRowAsync(storeId, "2026-10", ArchiveVolumeStatuses.Sealed);
        await store.SealAsync(
            new ArchiveVolumeDescriptor("2026-10", storeId, ArchiveVolumeLayout.RelativeFilePath("2026-10"), "Sqlite"),
            CancellationToken.None);

        // 已封月里补推一单：到期（2026-10-20 < cutoff 2026-11-29）且整单终态、仍在主库 → 迟到行 1。
        await env.SeedOrderAsync(storeId, "LATE-20261020", new DateOnly(2026, 10, 20), Now.AddDays(-30), WorkflowStage.Done);
        // 非终态单不算迟到行候选（Phase A 不选它）。
        await env.SeedOrderAsync(storeId, "LATE-COOK", new DateOnly(2026, 10, 21), Now.AddDays(-30), WorkflowStage.Cook);

        await using var db = env.CreateContext();
        var items = await CreateSelfCheck(db, store, env, Now).CheckAsync();

        var late = Assert.Single(items, item => item.Code == "ArchiveLateRows:1");
        Assert.Equal("Warn", late.Level);
        Assert.Equal("Archive", late.Category);
    }

    // ── ArchiveWriteFailed:{reason} Warn（内存运行态）─────────────────────────

    [Fact]
    public async Task Check_WhenRuntimeStateHasWriteError_EmitsArchiveWriteFailedWarn()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(orderRetentionDays: 30);
        var state = new ArchiveRuntimeState();
        state.RecordWriteError("ARCHIVE_WRITE_FAILED", "磁盘已满（模拟）");

        await using var db = env.CreateContext();
        var items = await CreateSelfCheck(db, env.CreateStore(), env, Now, state).CheckAsync();

        var item = Assert.Single(items, row => row.Code == "ArchiveWriteFailed:ARCHIVE_WRITE_FAILED");
        Assert.Equal("Warn", item.Level);
        Assert.Equal("Archive", item.Category);
        Assert.Contains("磁盘已满", item.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_AfterSealServiceRecordsFailure_SelfCheckReportsArchiveWriteFailed()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync(orderRetentionDays: 30);
        var storeId = await env.GetStoreIdAsync();
        // Sealed 行的卷文件被删 → seal 服务封卷（若 Writing）或巡检会失败；这里直接置 Writing 且无文件。
        await env.SeedVolumeRowAsync(storeId, "2026-10", ArchiveVolumeStatuses.Writing);
        var state = new ArchiveRuntimeState();

        await using (var db = env.CreateContext())
        {
            var seal = new ArchiveSealService(db, env.CreateStore(), NullLogger<ArchiveSealService>.Instance, state);
            var result = await seal.SealPendingAsync(Now);
            Assert.Empty(result.SealedMonths);
            Assert.Equal(ArchiveLogCodes.WriteFailed, result.ErrorCode);
        }

        await using (var db = env.CreateContext())
        {
            var items = await CreateSelfCheck(db, env.CreateStore(), env, Now, state).CheckAsync();
            Assert.Contains(items, item => item.Code == "ArchiveWriteFailed:ARCHIVE_WRITE_FAILED" && item.Level == "Warn");
        }
    }

    // ── GET /api/Admin/Health/SelfCheck 追加 Archive 类（统一模型，不失败整响应）──

    [Fact]
    public async Task HealthSelfCheck_AppendsArchiveCategory_AndReflectsArchiveDisabled()
    {
        await using var host = await KdsApiTestHost.StartAsync(clock: new ArchiveFixedClock(Now));

        var unified = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");
        Assert.Contains(unified.Categories, category => category.Category == "Voice");
        var archive = unified.Categories.Single(category => category.Category == "Archive");
        Assert.Equal(archive.Items.Count(item => item.Level == "Error"), archive.Errors);
        Assert.Equal(archive.Items.Count(item => item.Level == "Warn"), archive.Warnings);
        Assert.All(archive.Items, item => Assert.Equal("Archive", item.Category));

        // 关闭归档 → ArchiveDisabled Info。
        await using (var db = host.CreateDbContext())
        {
            var config = await db.StoreConfigs.OrderBy(row => row.Uid).FirstAsync();
            config.ArchiveEnabled = false;
            await db.SaveChangesAsync();
        }

        var disabled = await host.GetAsync<HealthSelfCheckResponse>("/api/Admin/Health/SelfCheck");
        var archiveDisabled = disabled.Categories.Single(category => category.Category == "Archive");
        var item = Assert.Single(archiveDisabled.Items);
        Assert.Equal("ArchiveDisabled", item.Code);
        Assert.Equal("Info", item.Level);
        Assert.Equal("Archive", item.Category);
        Assert.Equal(0, archiveDisabled.Errors);
    }

    private static ArchiveSelfCheckService CreateSelfCheck(
        KdsDbContext db,
        IArchiveStore store,
        ArchiveApiTestEnvironment env,
        DateTimeOffset now,
        ArchiveRuntimeState? state = null)
        => new(
            db,
            store,
            new ArchivePaths(env.ArchiveRootPath),
            new ArchiveFixedClock(now),
            NullLogger<ArchiveSelfCheckService>.Instance,
            state);
}

/// <summary>固定时刻时钟（测试用；本地时区固定 +08:00，与测试数据偏移一致）。</summary>
internal sealed class ArchiveFixedClock(DateTimeOffset now) : TimeProvider
{
    private static readonly TimeZoneInfo Zone =
        TimeZoneInfo.CreateCustomTimeZone("Test+08", TimeSpan.FromHours(8), "Test+08", "Test+08");

    public override DateTimeOffset GetUtcNow() => now.ToUniversalTime();

    public override TimeZoneInfo LocalTimeZone => Zone;
}
