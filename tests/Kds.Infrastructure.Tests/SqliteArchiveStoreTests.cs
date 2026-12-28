namespace Kds.Infrastructure.Tests;

using System.Globalization;
using System.Text.RegularExpressions;
using Kds.Core.Archive;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 归档卷存储层（<see cref="SqliteArchiveStore"/>）验收：设计 <c>docs/Design/archive-businessday-logs.md</c> §4 / §5.7 / §12。
/// 覆盖用例 B1（卷结构对齐）、B10（同批重跑幂等）与封卷/校验/只读会话原语（本卡 §4 目标 1）。
/// </summary>
public sealed class SqliteArchiveStoreTests
{
    private const string StoreId = "123";
    private static readonly TimeSpan Offset = TimeSpan.FromHours(8);
    private static readonly DateTimeOffset At = new(2026, 10, 20, 18, 30, 5, Offset);
    private static readonly DateOnly BusinessDate = new(2026, 10, 20);

    // ── B1 卷结构对齐 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task B1_OpenOrCreate_CreatesDeleteJournal_NoWalFiles_MetaRow_AndSchemaMatchesMainDdl()
    {
        await using var env = ArchiveTestEnvironment.Create();
        var store = env.CreateStore();

        var info = await store.OpenOrCreateAsync("2026-10", CancellationToken.None);

        Assert.True(info.Created);
        Assert.Equal("Sqlite", info.Engine);
        Assert.Equal("2026-10", info.VolumeMonth);
        Assert.Equal("archive/2026/2026-10/orders-2026-10.db", info.FilePath);

        var volumePath = env.ArchiveRootPath + "/2026/2026-10/orders-2026-10.db";
        Assert.True(File.Exists(volumePath));
        Assert.False(File.Exists(volumePath + "-wal"));
        Assert.False(File.Exists(volumePath + "-shm"));

        // 幂等：再开一次不重建（Created=false），ArchiveMeta 仍单行。
        var second = await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        Assert.False(second.Created);

        await using var connection = new SqliteConnection(ReadOnlyConnectionString(volumePath));
        await connection.OpenAsync();

        // journal_mode=delete（D2：卷库不用 WAL）。
        await using (var pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("delete", Convert.ToString(await pragma.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }

        // ArchiveMeta 单行：SchemaVersion=1 / SealedAt NULL / Checksum NULL / RowCount NULL。
        await using (var meta = connection.CreateCommand())
        {
            meta.CommandText = "SELECT VolumeMonth, SchemaVersion, SealedAt, RowCountOrder, RowCountDetail, Checksum FROM ArchiveMeta;";
            await using var reader = await meta.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("2026-10", reader.GetString(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.True(reader.IsDBNull(2));
            Assert.True(reader.IsDBNull(3));
            Assert.True(reader.IsDBNull(4));
            Assert.True(reader.IsDBNull(5));
            Assert.False(await reader.ReadAsync());
        }

        // 卷内三表逐列（名/类型/顺序）与主库 DDL 一致；列名集合与主库迁移库一致。
        var ddl = LoadMainDdl();
        foreach (var table in new[] { "OrderHeader", "OrderDetail", "OperationLog" })
        {
            var volumeColumns = await ReadTableInfoAsync(connection, table);
            var ddlColumns = ParseDdlColumns(ddl, table);
            Assert.Equal(ddlColumns.Count, volumeColumns.Count);
            Assert.Equal(ddlColumns.Select(c => c.Name).ToArray(), volumeColumns.Select(c => c.Name).ToArray());
            Assert.Equal(ddlColumns.Select(c => c.Type).ToArray(), volumeColumns.Select(c => c.Type).ToArray());

            var mainColumns = await ReadTableInfoAsync(env.MainConnectionString, table);
            Assert.Equal(
                mainColumns.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray(),
                volumeColumns.Select(c => c.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        }

        // 卷内不复制主库业务索引（只靠 PRIMARY KEY）：卷库内除自动索引外无其他索引。
        await using (var indexes = connection.CreateCommand())
        {
            indexes.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%';";
            Assert.Equal(0, Convert.ToInt32(await indexes.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
    }

    // ── B10 同批重跑幂等 + 只读会话读回 ─────────────────────────────────────

    [Fact]
    public async Task B10_MoveBatchAsync_CalledTwice_IsIdempotent_AndReadSessionReturnsRows()
    {
        await using var env = ArchiveTestEnvironment.Create();
        var orderId = Guid.NewGuid();
        var detail1 = Guid.NewGuid();
        var detail2 = Guid.NewGuid();
        var logUid = Guid.NewGuid();
        await using (var db = env.CreateContext())
        {
            db.OrderHeaders.Add(NewHeader(orderId, "P20261020-0001", BusinessDate, At));
            db.OrderDetails.Add(NewDetail(detail1, orderId, 1, BusinessDate, At));
            db.OrderDetails.Add(NewDetail(detail2, orderId, 2, BusinessDate, At));
            db.OperationLogs.Add(NewOperationLog(logUid, orderId, detail1, BusinessDate, At));
            await db.SaveChangesAsync();
        }

        var store = env.CreateStore();
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        var request = new MoveBatchRequest("2026-10", StoreId, [orderId], BusinessDate, BusinessDate, At);

        var first = await store.MoveBatchAsync(request, CancellationToken.None);
        Assert.Equal("2026-10", first.VolumeMonth);
        Assert.Equal(1, first.HeaderRowsInserted);
        Assert.Equal(0, first.HeaderRowsAlreadyPresent);
        Assert.Equal(2, first.DetailRowsInserted);
        Assert.Equal(0, first.DetailRowsAlreadyPresent);
        Assert.Equal(1, first.OperationLogRowsInserted);

        var second = await store.MoveBatchAsync(request, CancellationToken.None);
        Assert.Equal(0, second.HeaderRowsInserted);
        Assert.Equal(1, second.HeaderRowsAlreadyPresent);
        Assert.Equal(0, second.DetailRowsInserted);
        Assert.Equal(2, second.DetailRowsAlreadyPresent);
        Assert.Equal(0, second.OperationLogRowsInserted);

        var counts = await store.CountBatchAsync("2026-10", [orderId], CancellationToken.None);
        Assert.Equal(new ArchiveCounts(1, 2), counts);

        await using var session = await store.OpenReadSessionAsync(["2026-10"], CancellationToken.None);
        Assert.Equal(["2026-10"], session.Months);

        var orders = await session.QueryOrdersAsync(
            new ArchiveQueryRequest("2026-10", BusinessDate, BusinessDate, "P20261020-0001", null, 10),
            CancellationToken.None);
        var order = Assert.Single(orders);
        Assert.Equal(orderId, order.OrderId);
        Assert.Equal("P20261020-0001", order.PosOrderNo);
        Assert.Equal(BusinessDate, order.BusinessDate);
        Assert.Equal(2, order.TotalLines);

        var details = await session.QueryDetailsAsync(
            new ArchiveDetailQuery(BusinessDate, BusinessDate, new ArchiveDetailFilter("All"), 0, 50),
            CancellationToken.None);
        Assert.Equal(2, details.Count);
        Assert.All(details, row => Assert.Equal(orderId, row.OrderId));
        Assert.Equal(2, details.Sum(row => row.Qty));

        var summary = await session.SumByBusinessDateAsync(BusinessDate, BusinessDate, new ArchiveDetailFilter("All"), CancellationToken.None);
        Assert.Equal(2, summary.Count);
        Assert.Equal(2m, summary.Qty);

        // 只读会话：卷未挂载 / 缺失 → 明确错误（不静默空）。
        await Assert.ThrowsAsync<ArgumentException>(() => store.OpenReadSessionAsync([], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.OpenReadSessionAsync(["2026-07", "2026-08", "2026-09", "2026-10"], CancellationToken.None));
        var missing = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.OpenReadSessionAsync(["2026-09"], CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.VolumeMissing, missing.Code);
    }

    // ── 封卷 / 校验原语 + 封卷后禁止写入 ─────────────────────────────────────

    [Fact]
    public async Task SealAsync_WritesMetaAndIndexes_VerifyOk_ThenRejectsWrites()
    {
        await using var env = ArchiveTestEnvironment.Create();
        var orderId = Guid.NewGuid();
        var detailId = Guid.NewGuid();
        await using (var db = env.CreateContext())
        {
            db.OrderHeaders.Add(NewHeader(orderId, "P20261020-0002", BusinessDate, At));
            db.OrderDetails.Add(NewDetail(detailId, orderId, 1, BusinessDate, At));
            await db.SaveChangesAsync();
        }

        var store = env.CreateStore(vacuumOnSeal: true);
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        var request = new MoveBatchRequest("2026-10", StoreId, [orderId], BusinessDate, BusinessDate, At);
        await store.MoveBatchAsync(request, CancellationToken.None);

        var descriptor = new ArchiveVolumeDescriptor("2026-10", StoreId, "archive/2026/2026-10/orders-2026-10.db", "Sqlite");
        var sealedResult = await store.SealAsync(descriptor, CancellationToken.None);
        Assert.Equal("2026-10", sealedResult.VolumeMonth);
        Assert.Equal(1, sealedResult.RowCountOrder);
        Assert.Equal(1, sealedResult.RowCountDetail);
        Assert.True(sealedResult.SizeBytes > 0);
        Assert.Equal(64, sealedResult.Checksum.Length);
        Assert.Equal(sealedResult.Checksum.ToLowerInvariant(), sealedResult.Checksum);

        // 卷内 ArchiveMeta + 4 个 IX_Archive_* 索引。
        var volumePath = env.ArchiveRootPath + "/2026/2026-10/orders-2026-10.db";
        await using (var connection = new SqliteConnection(ReadOnlyConnectionString(volumePath)))
        {
            await connection.OpenAsync();
            await using var meta = connection.CreateCommand();
            meta.CommandText = "SELECT SealedAt, RowCountOrder, RowCountDetail, Checksum, KdsVersion FROM ArchiveMeta;";
            await using var reader = await meta.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.False(reader.IsDBNull(0));
            Assert.Equal(1, reader.GetInt32(1));
            Assert.Equal(1, reader.GetInt32(2));
            Assert.Equal(sealedResult.Checksum, reader.GetString(3));
            Assert.False(reader.IsDBNull(4));

            await using var indexes = connection.CreateCommand();
            indexes.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('IX_Archive_Order_Time','IX_Archive_Order_No','IX_Archive_Detail_Order','IX_Archive_Detail_Time');";
            Assert.Equal(4, Convert.ToInt32(await indexes.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }

        var verify = await store.VerifyAsync(descriptor, CancellationToken.None);
        Assert.True(verify.Ok);
        Assert.Null(verify.FailureCode);

        // 封卷后写入 → 拒绝（ArchiveStoreException(Sealed)），卷行数不变。
        var rejected = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.MoveBatchAsync(request, CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.Sealed, rejected.Code);

        // 篡改卷内一行 → Verify 报 ChecksumMismatch。
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = volumePath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE OrderDetail SET Qty = 99 WHERE DetailId = $id;";
            update.Parameters.AddWithValue("$id", detailId.ToString("D").ToUpperInvariant());
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }

        var tampered = await store.VerifyAsync(descriptor, CancellationToken.None);
        Assert.False(tampered.Ok);
        Assert.Equal(ArchiveVerifyFailureCodes.ChecksumMismatch, tampered.FailureCode);
    }

    [Fact]
    public async Task MoveBatchAsync_VolumeMissing_ThrowsVolumeMissing_AndDeleteBatchIsNotSupported()
    {
        await using var env = ArchiveTestEnvironment.Create();
        var store = env.CreateStore();
        var request = new MoveBatchRequest("2026-10", StoreId, [Guid.NewGuid()], BusinessDate, BusinessDate, At);

        var missing = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.MoveBatchAsync(request, CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.VolumeMissing, missing.Code);

        var countsMissing = await Assert.ThrowsAsync<ArchiveStoreException>(
            () => store.CountBatchAsync("2026-10", [Guid.NewGuid()], CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.VolumeMissing, countsMissing.Code);

        await Assert.ThrowsAsync<NotSupportedException>(() => store.DeleteBatchAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task OpenReadSession_SchemaTooNew_ThrowsSchemaTooNew()
    {
        await using var env = ArchiveTestEnvironment.Create();
        var store = env.CreateStore();
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        var volumePath = env.ArchiveRootPath + "/2026/2026-10/orders-2026-10.db";
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = volumePath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE ArchiveMeta SET SchemaVersion = 99;";
            await update.ExecuteNonQueryAsync();
        }

        var exception = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.OpenReadSessionAsync(["2026-10"], CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.SchemaTooNew, exception.Code);

        var verify = await store.VerifyAsync(new ArchiveVolumeDescriptor("2026-10", StoreId, null, "Sqlite"), CancellationToken.None);
        Assert.False(verify.Ok);
        Assert.Equal(ArchiveVerifyFailureCodes.SchemaTooNew, verify.FailureCode);
    }

    // ── B13 封卷后写保护：OpenOrCreateAsync 写入路径被拒，只读会话仍可用 ──────

    [Fact]
    public async Task B13_OpenOrCreate_OnSealedVolume_ThrowsSealed_AndReadSessionStillWorks()
    {
        await using var env = ArchiveTestEnvironment.Create();
        var orderId = Guid.NewGuid();
        var detailId = Guid.NewGuid();
        await using (var db = env.CreateContext())
        {
            db.OrderHeaders.Add(NewHeader(orderId, "P20261020-0003", BusinessDate, At));
            db.OrderDetails.Add(NewDetail(detailId, orderId, 1, BusinessDate, At));
            await db.SaveChangesAsync();
        }

        var store = env.CreateStore();
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        var request = new MoveBatchRequest("2026-10", StoreId, [orderId], BusinessDate, BusinessDate, At);
        await store.MoveBatchAsync(request, CancellationToken.None);
        var descriptor = new ArchiveVolumeDescriptor("2026-10", StoreId, "archive/2026/2026-10/orders-2026-10.db", "Sqlite");
        await store.SealAsync(descriptor, CancellationToken.None);

        // 封卷后 OpenOrCreateAsync（写入路径）→ 拒绝 Sealed，不重建/不覆写卷。
        var openRejected = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.OpenOrCreateAsync("2026-10", CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.Sealed, openRejected.Code);

        var moveRejected = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.MoveBatchAsync(request, CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.Sealed, moveRejected.Code);

        // 只读会话仍可用；卷内行数不变。
        var counts = await store.CountBatchAsync("2026-10", [orderId], CancellationToken.None);
        Assert.Equal(new ArchiveCounts(1, 1), counts);
        await using var session = await store.OpenReadSessionAsync(["2026-10"], CancellationToken.None);
        var orders = await session.QueryOrdersAsync(
            new ArchiveQueryRequest("2026-10", BusinessDate, BusinessDate, "P20261020-0003", null, 10),
            CancellationToken.None);
        Assert.Single(orders);
    }

    // ── 封卷原语：显式 SealedAt（Master 时钟）+ 卷内营业日边界探测 ─────────────

    [Fact]
    public async Task SealAsync_WithExplicitSealedAt_WritesItToMeta_AndProbeReadsBusinessDateBounds()
    {
        await using var env = ArchiveTestEnvironment.Create();
        var orderId = Guid.NewGuid();
        var detailId = Guid.NewGuid();
        await using (var db = env.CreateContext())
        {
            db.OrderHeaders.Add(NewHeader(orderId, "P20261020-0004", BusinessDate, At));
            db.OrderDetails.Add(NewDetail(detailId, orderId, 1, BusinessDate, At));
            await db.SaveChangesAsync();
        }

        var store = env.CreateStore();
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        await store.MoveBatchAsync(
            new MoveBatchRequest("2026-10", StoreId, [orderId], BusinessDate, BusinessDate, At),
            CancellationToken.None);

        var descriptor = new ArchiveVolumeDescriptor("2026-10", StoreId, "archive/2026/2026-10/orders-2026-10.db", "Sqlite");
        var sealedAt = new DateTimeOffset(2026, 12, 29, 8, 0, 0, TimeSpan.FromHours(8));
        var probe = Assert.IsAssignableFrom<IArchiveVolumeStoreProbe>(store);
        var result = await probe.SealAsync(descriptor, sealedAt, CancellationToken.None);
        Assert.Equal(sealedAt, result.SealedAt);

        // 卷内 ArchiveMeta.SealedAt 用传入的 Master 时钟（秒级 ISO-8601 带偏移）。
        var volumePath = env.ArchiveRootPath + "/2026/2026-10/orders-2026-10.db";
        await using (var connection = new SqliteConnection(ReadOnlyConnectionString(volumePath)))
        {
            await connection.OpenAsync();
            await using var meta = connection.CreateCommand();
            meta.CommandText = "SELECT SealedAt FROM ArchiveMeta LIMIT 1;";
            Assert.Equal("2026-12-29T08:00:00+08:00", Convert.ToString(await meta.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }

        var bounds = await probe.ReadBusinessDateBoundsAsync("2026-10", CancellationToken.None);
        Assert.Equal(new ArchiveBusinessDateBounds(BusinessDate, BusinessDate), bounds);
    }

    // ── B16 SchemaVersion=0（非法/缺失）→ 读侧按 Corrupted；Verify 判 MetaMissing ──

    [Fact]
    public async Task B16_SchemaVersionZero_OpenReadSessionCorrupted_VerifyReturnsMetaMissing()
    {
        await using var env = ArchiveTestEnvironment.Create();
        var store = env.CreateStore();
        await store.OpenOrCreateAsync("2026-10", CancellationToken.None);
        var volumePath = env.ArchiveRootPath + "/2026/2026-10/orders-2026-10.db";
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = volumePath, Pooling = false }.ToString()))
        {
            await connection.OpenAsync();
            await using var update = connection.CreateCommand();
            update.CommandText = "UPDATE ArchiveMeta SET SchemaVersion = 0;";
            await update.ExecuteNonQueryAsync();
        }

        var exception = await Assert.ThrowsAsync<ArchiveStoreException>(() => store.OpenReadSessionAsync(["2026-10"], CancellationToken.None));
        Assert.Equal(ArchiveStoreErrorCodes.Corrupted, exception.Code);

        var verify = await store.VerifyAsync(new ArchiveVolumeDescriptor("2026-10", StoreId, null, "Sqlite"), CancellationToken.None);
        Assert.False(verify.Ok);
        Assert.Equal(ArchiveVerifyFailureCodes.MetaMissing, verify.FailureCode);
    }

    // ── 辅助：临时环境 / 造数 / DDL 解析 ─────────────────────────────────────

    private static string ReadOnlyConnectionString(string path)
        => new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString();

    private static async Task<List<TableColumn>> ReadTableInfoAsync(SqliteConnection connection, string table)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\");";
        var columns = new List<TableColumn>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(new TableColumn(reader.GetString(1), reader.GetString(2)));
        }

        return columns;
    }

    private static async Task<List<TableColumn>> ReadTableInfoAsync(string connectionString, string table)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        return await ReadTableInfoAsync(connection, table);
    }

    private static string LoadMainDdl()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "docs", "Prd", "KDS-DDL-SQLite.sql");
            if (File.Exists(candidate))
            {
                var raw = File.ReadAllText(candidate);
                var marker = raw.IndexOf("KDS-UPGRADE-SCRIPT-BEGIN", StringComparison.Ordinal);
                return marker < 0 ? raw : raw[..marker];
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("找不到 docs/Prd/KDS-DDL-SQLite.sql（测试需在仓库内运行）");
    }

    private static List<TableColumn> ParseDdlColumns(string ddl, string table)
    {
        var match = Regex.Match(ddl, @"CREATE TABLE\s+" + table + @"\s*\((.*?)\n\);", RegexOptions.Singleline);
        Assert.True(match.Success, $"主库 DDL 缺少 {table}");
        var columns = new List<TableColumn>();
        foreach (var rawLine in match.Groups[1].Value.Split('\n'))
        {
            var commentIndex = rawLine.IndexOf("--", StringComparison.Ordinal);
            var line = (commentIndex >= 0 ? rawLine[..commentIndex] : rawLine).Trim().TrimEnd(',');
            if (line.Length == 0)
            {
                continue;
            }

            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            columns.Add(new TableColumn(parts[0].Trim('"'), parts[1]));
        }

        return columns;
    }

    private static OrderHeader NewHeader(Guid orderId, string posOrderNo, DateOnly businessDate, DateTimeOffset at) => new()
    {
        OrderId = orderId,
        StoreId = StoreId,
        PosOrderNo = posOrderNo,
        OrderType = OrderType.DineIn,
        GuestCount = 2,
        TableUids = Guid.NewGuid().ToString("D"),
        PosSource = "Tests",
        IsSharedTable = false,
        IsHeld = false,
        OrderCreateTime = at,
        ReceivedAt = at,
        CompletedAt = at,
        BusinessDate = businessDate,
        MealPeriod = MealPeriod.Dinner,
        OrderStatus = OrderStatus.Normal,
        Version = 1,
        CreatedAt = at,
        CreatedBy = "Tests",
        UpdatedAt = at,
        UpdatedBy = "Tests",
        IsDeleted = false,
    };

    private static OrderDetail NewDetail(Guid detailId, Guid orderId, int lineNo, DateOnly businessDate, DateTimeOffset at) => new()
    {
        DetailId = detailId,
        OrderId = orderId,
        TableId = Guid.NewGuid(),
        LineNo = lineNo,
        DishName = "宫保鸡丁",
        Qty = 1m,
        CompletedQty = 1m,
        CancelledQty = 0m,
        QtyStepSnapshot = 1m,
        Unit = "份",
        StagePathSnapshot = "Prep,Cook,Expo",
        StageStatus = StageStatus.Completed,
        WorkflowStage = WorkflowStage.Done,
        StatusUpdatedAt = at,
        TotalWaitBeginTime = at,
        TotalTimeoutSeconds = 900,
        TotalTimeoutSource = TimeoutSource.Store,
        BusinessDate = businessDate,
        MealPeriod = MealPeriod.Dinner,
        Version = 1,
        CreatedAt = at,
        CreatedBy = "Tests",
        UpdatedAt = at,
        UpdatedBy = "Tests",
        IsDeleted = false,
    };

    private static OperationLog NewOperationLog(Guid uid, Guid orderId, Guid detailId, DateOnly businessDate, DateTimeOffset at) => new()
    {
        Uid = uid,
        StoreId = StoreId,
        OperatorName = "测试员",
        Action = "StageComplete",
        OrderId = orderId,
        DetailId = detailId,
        Stage = WorkflowStage.Done,
        IsUndoable = false,
        Result = "Success",
        BusinessDate = businessDate,
        OccurredAt = at,
        CreatedAt = at,
    };

    private sealed record TableColumn(string Name, string Type);
}

/// <summary>归档测试隔离环境：模板迁移库（进程级缓存一份）+ 每用例独立副本目录 + 独立卷根。</summary>
internal sealed class ArchiveTestEnvironment : IAsyncDisposable
{
    private static readonly Lazy<string> TemplatePath = new(CreateTemplate, LazyThreadSafetyMode.ExecutionAndPublication);

    private readonly string _rootDirectory;

    private ArchiveTestEnvironment(string rootDirectory)
    {
        _rootDirectory = rootDirectory;
        DatabasePath = Path.Combine(rootDirectory, "kds.db");
        ArchiveRootPath = Path.Combine(rootDirectory, "archive");
    }

    public string DatabasePath { get; }

    public string ArchiveRootPath { get; }

    public string MainConnectionString => new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString();

    public static ArchiveTestEnvironment Create()
    {
        var root = Path.Combine(Path.GetTempPath(), "kds-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var environment = new ArchiveTestEnvironment(root);
        File.Copy(TemplatePath.Value, environment.DatabasePath);
        return environment;
    }

    public KdsDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<KdsDbContext>()
            .UseSqlite(MainConnectionString)
            .Options;
        return new KdsDbContext(options);
    }

    public SqliteArchiveStore CreateStore(bool vacuumOnSeal = false, string? kdsVersion = "tests")
        => new(ArchiveRootPath, MainConnectionString, vacuumOnSeal, kdsVersion);

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_rootDirectory))
            {
                Directory.Delete(_rootDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }

    private static string CreateTemplate()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-archive-template-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "kds.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();
        var options = new DbContextOptionsBuilder<KdsDbContext>().UseSqlite(connectionString).Options;
        using var context = new KdsDbContext(options);
        context.Database.Migrate();
        SqliteConnection.ClearAllPools();
        return databasePath;
    }
}
