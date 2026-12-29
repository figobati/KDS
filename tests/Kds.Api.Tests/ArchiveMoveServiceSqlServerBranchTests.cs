namespace Kds.Api.Tests;

using Kds.Api.Archive;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 卡 11：<see cref="ArchiveMoveService"/> 的 provider 分支验收（设计 <c>docs/Design/archive-businessday-logs.md</c> §5.4 / C17）：
/// <list type="bullet">
/// <item>SQL Server 卷存储（<see cref="IArchiveCrossDatabaseMoveStore.DeletesMainRowsOnMove"/> = true）的 <c>MoveBatchAsync</c> 已在同一事务内删主库明细 →
/// 服务不再发 EF <c>ExecuteDeleteAsync</c>（否则删 0 行会误报 <c>ARCHIVE_ROW_MISMATCH</c>），仍推进水位/行数/From/To。</item>
/// <item><c>ArchiveVolume</c> 登记按引擎分：<c>Engine=SqlServer</c> / <c>FileName=FilePath=KdsArchive_yyyy_MM</c>（C17）；SQLite 仍为 <c>orders-yyyy-MM.db</c> 相对路径（既有用例覆盖）。</item>
/// </list>
/// </summary>
public sealed class ArchiveMoveServiceSqlServerBranchTests
{
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);

    /// <summary>固定当前时刻（<c>BusinessDayStartHour=6</c> → today = 2026-12-29，cutoff(90) = 2026-09-30）。</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 8, 0, 0, Offset);

    private static readonly DateOnly DueDate = new(2026, 9, 29);

    [Fact]
    public async Task SqlServerStore_SingleTransactionMove_SkipsEfDelete_StillAdvancesWatermark_AndRegistersDatabaseName()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        var (orderId, _) = await env.SeedOrderAsync(storeId, "SS-0001", DueDate, Now.AddDays(-20), WorkflowStage.Done, WorkflowStage.Done);

        var store = new FakeSqlServerArchiveStore(env);
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, store).RunOnceAsync(Now);

            // 若服务仍对 SQL Server 发 EF ExecuteDelete（此时明细已由 MoveBatch 删除）就会 0 行 → ARCHIVE_ROW_MISMATCH；
            // 走 IArchiveCrossDatabaseMoveStore 分支后：无告警、按本批明细数计已删。
            Assert.Null(result.ErrorCode);
            Assert.Equal(1, result.OrdersMoved);
            Assert.Equal(2, result.DetailsMoved);
            Assert.Equal(1, result.Batches);
        }

        Assert.True(store.OpenOrCreateCalled);
        Assert.Equal("2026-09", store.OpenedMonth);
        Assert.Equal(1, store.MoveBatchCalls);
        Assert.Equal(2, store.DeletedMainDetails);
        Assert.True(store.FakeCountBatchCalled);

        await using (var check = env.CreateContext())
        {
            // 主库明细已删（由卷存储单事务删）、订单头保留（Phase A 不删头）。
            Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
            Assert.Equal(1, await check.OrderHeaders.AsNoTracking().CountAsync(header => header.OrderId == orderId));

            // C17：SQL Server 卷登记 Engine=SqlServer / FileName=FilePath=库名；水位/From/To/RowCount 照常推进。
            var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
            Assert.Equal("SqlServer", volume.Engine);
            Assert.Equal("KdsArchive_2026_09", volume.FileName);
            Assert.Equal("KdsArchive_2026_09", volume.FilePath);
            Assert.Equal("Writing", volume.Status);
            Assert.Equal(DueDate, volume.LastMovedBusinessDate);
            Assert.Equal(DueDate, volume.BusinessDateFrom);
            Assert.Equal(DueDate, volume.BusinessDateTo);
            Assert.Equal(2, volume.RowCount);
            Assert.Null(volume.SizeBytes);
            Assert.Null(volume.Checksum);
            Assert.Null(volume.SealedAt);
        }
    }

    [Fact]
    public async Task SqlServerStore_DoesNotOpenOrMove_WhenNoCandidates_AndLeavesNoVolumeRow()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        await env.SeedOrderAsync(storeId, "SS-0002", DueDate, Now.AddDays(-20), WorkflowStage.Done, WorkflowStage.Cook);

        var store = new FakeSqlServerArchiveStore(env);
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, store).RunOnceAsync(Now);
            Assert.Null(result.ErrorCode);
            Assert.Equal(0, result.OrdersMoved);
            Assert.Equal(0, result.Batches);
        }

        Assert.False(store.OpenOrCreateCalled);
        Assert.Equal(0, store.MoveBatchCalls);
        await using var check = env.CreateContext();
        Assert.Empty(await check.ArchiveVolumes.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task SqlServerStore_RowMismatchFromStore_StopsWithoutAdvancingWatermark()
    {
        await using var env = ArchiveApiTestEnvironment.Create();
        await env.ConfigureStoreAsync();
        var storeId = await env.GetStoreIdAsync();
        var (orderId, _) = await env.SeedOrderAsync(storeId, "SS-0003", DueDate, Now.AddDays(-20), WorkflowStage.Done, WorkflowStage.Done);

        // 注入「卷内少 1 行明细」→ CountBatch 与主库该批明细数不等 → ARCHIVE_ROW_MISMATCH，不推进水位。
        var store = new FakeSqlServerArchiveStore(env) { CountedDetailDelta = -1 };
        await using (var db = env.CreateContext())
        {
            var result = await CreateMoveService(db, store).RunOnceAsync(Now);
            Assert.Equal(ArchiveLogCodes.RowMismatch, result.ErrorCode);
            Assert.Equal(0, result.Batches);
        }

        await using var check = env.CreateContext();
        var volume = await check.ArchiveVolumes.AsNoTracking().SingleAsync(row => row.VolumeMonth == "2026-09");
        Assert.Equal("SqlServer", volume.Engine);
        Assert.Equal("KdsArchive_2026_09", volume.FileName);
        Assert.Equal("KdsArchive_2026_09", volume.FilePath);
        Assert.Null(volume.LastMovedBusinessDate);
        Assert.Null(volume.RowCount);
        Assert.Equal(0, await check.OrderDetails.AsNoTracking().CountAsync(detail => detail.OrderId == orderId));
    }

    private static ArchiveMoveService CreateMoveService(KdsDbContext db, IArchiveStore store)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        return new ArchiveMoveService(db, store, configuration, NullLogger<ArchiveMoveService>.Instance);
    }

    /// <summary>
    /// 假 SQL Server 卷存储：<c>MoveBatchAsync</c> 模拟设计 §5.4 的「同实例跨库单事务」——在同一事务内把主库明细删掉并「写卷」，
    /// <c>CountBatchAsync</c> 返回卷内该批计数（可由 <see cref="CountedDetailDelta"/> 注入偏差）。
    /// </summary>
    private sealed class FakeSqlServerArchiveStore : IArchiveStore, IArchiveCrossDatabaseMoveStore, IArchiveVolumeStoreProbe
    {
        private readonly ArchiveApiTestEnvironment _env;
        private ArchiveCounts _lastCounts = new(0, 0);

        public FakeSqlServerArchiveStore(ArchiveApiTestEnvironment env) => _env = env;

        public string Engine => SqlServerArchiveStore.EngineSqlServer;

        public bool DeletesMainRowsOnMove => true;

        public int CountedDetailDelta { get; init; }

        public bool OpenOrCreateCalled { get; private set; }

        public string? OpenedMonth { get; private set; }

        public int MoveBatchCalls { get; private set; }

        public int DeletedMainDetails { get; private set; }

        public bool FakeCountBatchCalled { get; private set; }

        public Task<ArchiveVolumeInfo> OpenOrCreateAsync(string volumeMonth, CancellationToken ct)
        {
            OpenOrCreateCalled = true;
            OpenedMonth = volumeMonth;
            return Task.FromResult(new ArchiveVolumeInfo(volumeMonth, SqlServerArchiveStore.DatabaseName(volumeMonth), Engine, true));
        }

        public async Task<MoveBatchResult> MoveBatchAsync(MoveBatchRequest req, CancellationToken ct)
        {
            MoveBatchCalls++;
            await using var db = _env.CreateContext();
            var ids = req.OrderIds.ToList();
            // 模拟同事务：读主库 → 写卷 → 校验 → 删主库明细（此处直接删，等价于卷存储内部完成）。
            var detailCount = await db.OrderDetails.Where(detail => ids.Contains(detail.OrderId)).ExecuteDeleteAsync(ct);
            var headerCount = await db.OrderHeaders.CountAsync(header => ids.Contains(header.OrderId), ct);
            DeletedMainDetails = detailCount;
            _lastCounts = new ArchiveCounts(headerCount, detailCount);
            return new MoveBatchResult(req.VolumeMonth, headerCount, 0, detailCount, 0, 0);
        }

        public Task<ArchiveCounts> CountBatchAsync(string volumeMonth, IReadOnlyList<Guid> orderIds, CancellationToken ct)
        {
            FakeCountBatchCalled = true;
            return Task.FromResult(new ArchiveCounts(_lastCounts.HeaderCount, _lastCounts.DetailCount + CountedDetailDelta));
        }

        public Task<int> DeleteBatchAsync(MoveBatchRequest req, CancellationToken ct) => Task.FromResult(0);

        public Task<SealResult> SealAsync(ArchiveVolumeDescriptor volume, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<SealResult> SealAsync(ArchiveVolumeDescriptor volume, DateTimeOffset sealedAt, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<ArchiveBusinessDateBounds?> ReadBusinessDateBoundsAsync(string volumeMonth, CancellationToken ct)
            => Task.FromResult<ArchiveBusinessDateBounds?>(null);

        public Task<ArchiveVerifyResult> VerifyAsync(ArchiveVolumeDescriptor volume, CancellationToken ct)
            => Task.FromResult(new ArchiveVerifyResult(true, null, null));

        public Task<ArchiveQuerySession> OpenReadSessionAsync(IReadOnlyList<string> months, CancellationToken ct)
            => throw new NotSupportedException();

        public IAsyncEnumerable<T> QueryAsync<T>(ArchiveQueryRequest request, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
