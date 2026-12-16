namespace Kds.Infrastructure.Persistence;

using System.Data;
using System.Data.Common;
using System.Globalization;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 数据库自动初始化（PRD 10 §13.10.1「SQLite 全自动」）：建目录 → 建库（定死建库参数）→ 迁移 → 种子。
/// <para>
/// 首次启动用户零操作；<b>幂等</b>——重复调用不重建库、不重复迁移、不重复写种子。
/// </para>
/// <para>
/// 只对 SQLite 做建库参数设定（<c>page_size</c> / <c>auto_vacuum</c> 创建后不可改，必须建库时定死）；
/// SQL Server 的建库走图形化向导（PRD §13.10.2–§13.10.4），不在本类职责内，本类对其只执行迁移 + 种子。
/// </para>
/// </summary>
public sealed class KdsDatabaseInitializer
{
    /// <summary>SQLite 页大小（PRD 10 §13.10.1 / 性能设计 §3.1；WAL 下 4096 为基线）。</summary>
    private const int SqlitePageSize = 4096;

    private readonly KdsDbContext _db;
    private readonly string _storeId;

    /// <summary>以门店运行库上下文构造。</summary>
    /// <param name="db">门店运行库上下文（连接串已由组合根从 <c>connection.json</c> 读出并注入）。</param>
    /// <param name="storeId">部署配置的门店标识（<c>Kds:StoreId</c>）；缺省用 <see cref="SeedIdentifiers.StoreId"/>。</param>
    public KdsDatabaseInitializer(KdsDbContext db, string? storeId = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        _db = db;
        _storeId = storeId ?? SeedIdentifiers.StoreId;
        if (!StoreIdRules.IsValid(_storeId))
        {
            throw new InvalidOperationException(
                $"Kds:StoreId 非法：'{_storeId}'（要求非空且长度不超过 {StoreIdRules.ContractMaxLength}）。");
        }
    }

    /// <summary>
    /// 同步版本：建库 + 迁移 + 种子。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>初始化报告。</returns>
    public DatabaseInitializationReport Initialize(CancellationToken cancellationToken = default)
        => InitializeAsync(cancellationToken).GetAwaiter().GetResult();

    /// <summary>
    /// 建目录 + 建库（SQLite 定死 <c>page_size</c> / <c>auto_vacuum</c>）+ <c>Database.Migrate()</c> + 种子。
    /// </summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>初始化报告（库路径 / 是否新建 / 迁移数 / 种子行数 / 建库参数实测值）。</returns>
    public async Task<DatabaseInitializationReport> InitializeAsync(CancellationToken cancellationToken = default)
    {
        var connection = _db.Database.GetDbConnection();
        var databasePath = ResolveSqlitePath(connection);
        var isSqlite = databasePath is not null;
        var databaseCreated = false;

        if (databasePath is not null)
        {
            databaseCreated = !File.Exists(databasePath);
            var directory = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }

        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        if (databasePath is not null)
        {
            if (databaseCreated)
            {
                // 建库参数必须早于任何建表动作：创建后不可改（PRD 10 §13.10.1）
                await ExecuteNonQueryAsync(connection, $"PRAGMA page_size = {SqlitePageSize};", cancellationToken)
                    .ConfigureAwait(false);
                await ExecuteNonQueryAsync(connection, "PRAGMA auto_vacuum = INCREMENTAL;", cancellationToken)
                    .ConfigureAwait(false);
            }

            // 连接级 PRAGMA（与 DDL 头部一致）：WAL 读写不互斥、NORMAL 同步，busy_timeout 兜并发写
            await ExecuteNonQueryAsync(connection, "PRAGMA journal_mode = WAL;", cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "PRAGMA synchronous = NORMAL;", cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "PRAGMA busy_timeout = 5000;", cancellationToken).ConfigureAwait(false);
            await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys = ON;", cancellationToken).ConfigureAwait(false);
        }

        var appliedBefore = (await _db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).Count();

        await _db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);

        var applied = await _db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false);
        var pending = await _db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false);

        // 顺序固定：MigrateAsync → StoreIdentityReconciler（值对齐）→ SeedAsync（幂等种子）
        var reconcile = await new StoreIdentityReconciler(_db).ReconcileAsync(_storeId, cancellationToken).ConfigureAwait(false);
        var seed = await SeedData.SeedAsync(_db, reconcile.StoreId, cancellationToken).ConfigureAwait(false);

        var pageSize = databasePath is null ? 0 : await QueryIntAsync(connection, "PRAGMA page_size;", cancellationToken).ConfigureAwait(false);
        var autoVacuum = databasePath is null ? 0 : await QueryIntAsync(connection, "PRAGMA auto_vacuum;", cancellationToken).ConfigureAwait(false);

        return new DatabaseInitializationReport(
            Provider: _db.Database.ProviderName ?? "unknown",
            DatabasePath: databasePath,
            DatabaseCreated: databaseCreated,
            AppliedMigrationCountBefore: appliedBefore,
            AppliedMigrationCount: applied.Count(),
            PendingMigrationCount: pending.Count(),
            SeedInsertedRows: seed.InsertedRows,
            SeedAlreadyApplied: seed.AlreadySeeded,
            SqlitePageSize: pageSize,
            SqliteAutoVacuum: (SqliteAutoVacuumMode)autoVacuum,
            StoreId: reconcile.StoreId,
            StoreIdReboundFrom: reconcile.ReboundFrom,
            StoreIdReboundRows: reconcile.ReboundRows);
    }

    /// <summary>取 SQLite 数据文件绝对路径；非 SQLite（SQL Server 等）返回 <c>null</c>。</summary>
    /// <param name="connection">上下文连接。</param>
    /// <returns>库文件绝对路径或 <c>null</c>。</returns>
    private static string? ResolveSqlitePath(DbConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (!string.Equals(connection.GetType().Name, "SqliteConnection", StringComparison.Ordinal))
        {
            return null;
        }

        var dataSource = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(connection.ConnectionString).DataSource;

        // 内存库（:memory: / file::memory:）没有文件路径，测试与设计时用
        if (string.IsNullOrWhiteSpace(dataSource)
            || string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase)
            || dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return Path.GetFullPath(dataSource);
    }

    /// <summary>执行无结果集的 SQL（PRAGMA）。</summary>
    /// <param name="connection">已打开的连接。</param>
    /// <param name="sql">SQL 文本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>异步任务。</returns>
    private static async Task ExecuteNonQueryAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>读取单值整型 SQL 结果（PRAGMA 实测值）。</summary>
    /// <param name="connection">已打开的连接。</param>
    /// <param name="sql">SQL 文本。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>整型结果；读不到返回 0。</returns>
    private static async Task<int> QueryIntAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull
            ? 0
            : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }
}

/// <summary>数据库初始化报告（组合根据此记日志 / 健康检查展示，PRD 10 §13.10.1「⑤ 记日志」）。</summary>
/// <param name="Provider">EF provider 名。</param>
/// <param name="DatabasePath">SQLite 库文件绝对路径（非 SQLite 为 <c>null</c>）。</param>
/// <param name="DatabaseCreated">本次是否新建了库文件。</param>
/// <param name="AppliedMigrationCountBefore">迁移前已应用数量（&gt;0 说明是升级存量库）。</param>
/// <param name="AppliedMigrationCount">迁移后已应用数量。</param>
/// <param name="PendingMigrationCount">仍未应用的数量（正常应为 0）。</param>
/// <param name="SeedInsertedRows">本次种子写入行数。</param>
/// <param name="SeedAlreadyApplied">种子是否已在种子态（幂等命中）。</param>
/// <param name="SqlitePageSize">SQLite 实测页大小（目标 4096）。</param>
/// <param name="SqliteAutoVacuum">SQLite 实测自动清理模式（目标 <c>Incremental</c>）。</param>
/// <param name="StoreId">对齐后的本店门店标识（<c>StoreConfig.StoreId</c>）。</param>
/// <param name="StoreIdReboundFrom">被改写的旧 StoreId（未改写为 <see langword="null"/>）。</param>
/// <param name="StoreIdReboundRows">本次 StoreId 改写行数（幂等启动为 0）。</param>
public sealed record DatabaseInitializationReport(
    string Provider,
    string? DatabasePath,
    bool DatabaseCreated,
    int AppliedMigrationCountBefore,
    int AppliedMigrationCount,
    int PendingMigrationCount,
    int SeedInsertedRows,
    bool SeedAlreadyApplied,
    int SqlitePageSize,
    SqliteAutoVacuumMode SqliteAutoVacuum,
    string StoreId,
    string? StoreIdReboundFrom,
    int StoreIdReboundRows)
{
    /// <summary>是否「建库 + 迁移 + 种子」三步都到位（可以对外服务）。</summary>
    public bool IsReady => PendingMigrationCount == 0 && SqlitePageSize is 0 or 4096;
}

/// <summary>SQLite <c>auto_vacuum</c> 取值（PRAGMA 实测值，PRD 10 §13.10.1 目标 <see cref="Incremental"/>）。</summary>
public enum SqliteAutoVacuumMode
{
    /// <summary>关闭（SQLite 默认）。</summary>
    None = 0,

    /// <summary>全量回收。</summary>
    Full = 1,

    /// <summary>增量回收（KDS 建库目标值）。</summary>
    Incremental = 2,
}
