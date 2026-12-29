namespace Kds.Api.Diagnostics;

using System.Data;
using System.Data.Common;
using System.Globalization;
using Kds.Api.Configuration;
using Kds.Api.Contracts;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// <c>GET /api/Admin/Db/Status</c>（设计 <c>docs/Design/archive-businessday-logs.md</c> §10.5；D21 本期做）：
/// SQLite 走 <c>PRAGMA page_count/page_size/freelist_count/journal_mode/auto_vacuum</c> + 文件/WAL 大小；
/// SQL Server 走 <c>SERVERPROPERTY</c> + <c>sys.database_files</c> + <c>recovery_model_desc/log_reuse_wait_desc</c>；
/// <c>LastBackupAt</c> 取备份目录最新文件时间。
/// </summary>
/// <remarks>
/// <b>只读</b>：绝不执行 <c>VACUUM</c> / <c>SHRINK</c> / <c>CHECKPOINT</c>（checkpoint 归维护宿主 P6）；
/// 统计仅走 PRAGMA / 系统视图，不扫业务表、不改库（执行前后 <c>page_count</c> 不变）。
/// </remarks>
public sealed class DbStatusService
{
    private const long SqlServerPageSizeBytes = 8192L;

    private readonly KdsDbContext _db;
    private readonly KdsApiOptions _apiOptions;
    private readonly ILogger<DbStatusService> _logger;

    /// <summary>构造（scoped，与请求同 <see cref="KdsDbContext"/>）。</summary>
    /// <param name="db">主库上下文。</param>
    /// <param name="apiOptions">宿主参数（provider / 连接串 / 备份目录）。</param>
    /// <param name="logger">日志。</param>
    public DbStatusService(KdsDbContext db, KdsApiOptions apiOptions, ILogger<DbStatusService> logger)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(apiOptions);
        ArgumentNullException.ThrowIfNull(logger);
        _db = db;
        _apiOptions = apiOptions;
        _logger = logger;
    }

    /// <summary>读取数据库状态（只读）；异常 → <c>500 INTERNAL_ERROR</c> 结果。</summary>
    /// <param name="now">Master 时钟当前时刻（本地）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>状态或错误信封。</returns>
    public async Task<ApiOutcome<DbStatusResponse>> GetStatusAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var status = await BuildStatusAsync(now, cancellationToken).ConfigureAwait(false);
            return ApiOutcome<DbStatusResponse>.Ok(status);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Db/Status 读取失败");
            return ApiOutcome<DbStatusResponse>.Fail(ErrorCode.InternalError);
        }
    }

    private async Task<DbStatusResponse> BuildStatusAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var isSqlServer = string.Equals(
            _apiOptions.DatabaseProvider,
            KdsApiOptions.ProviderSqlServer,
            StringComparison.OrdinalIgnoreCase);
        var (lastBackupAt, backupCount) = ScanBackups();

        if (isSqlServer)
        {
            return await BuildSqlServerAsync(now, lastBackupAt, backupCount, cancellationToken).ConfigureAwait(false);
        }

        return await BuildSqliteAsync(now, lastBackupAt, backupCount, cancellationToken).ConfigureAwait(false);
    }

    private async Task<DbStatusResponse> BuildSqliteAsync(
        DateTimeOffset now,
        DateTimeOffset? lastBackupAt,
        int backupCount,
        CancellationToken cancellationToken)
    {
        var connection = _db.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var providerVersion = (await ScalarAsync(connection, "SELECT sqlite_version();", cancellationToken).ConfigureAwait(false))?.ToString()
                ?? string.Empty;
            var pageCount = Convert.ToInt64(
                await ScalarAsync(connection, "PRAGMA page_count;", cancellationToken).ConfigureAwait(false) ?? 0L,
                CultureInfo.InvariantCulture);
            var pageSize = Convert.ToInt64(
                await ScalarAsync(connection, "PRAGMA page_size;", cancellationToken).ConfigureAwait(false) ?? 0L,
                CultureInfo.InvariantCulture);
            var freePages = Convert.ToInt64(
                await ScalarAsync(connection, "PRAGMA freelist_count;", cancellationToken).ConfigureAwait(false) ?? 0L,
                CultureInfo.InvariantCulture);
            var journalMode = (await ScalarAsync(connection, "PRAGMA journal_mode;", cancellationToken).ConfigureAwait(false))?.ToString()
                ?? string.Empty;
            var autoVacuumValue = Convert.ToInt64(
                await ScalarAsync(connection, "PRAGMA auto_vacuum;", cancellationToken).ConfigureAwait(false) ?? 0L,
                CultureInfo.InvariantCulture);

            var databasePath = ResolveSqlitePath(_apiOptions.ConnectionString);
            long fileSize = 0;
            long walSize = 0;
            if (!string.IsNullOrWhiteSpace(databasePath))
            {
                try
                {
                    var file = new FileInfo(databasePath);
                    fileSize = file.Exists ? file.Length : 0L;
                    var wal = new FileInfo(databasePath + "-wal");
                    walSize = wal.Exists ? wal.Length : 0L;
                }
                catch (IOException exception)
                {
                    _logger.LogDebug(exception, "Db/Status 读取 SQLite 文件信息失败（忽略文件大小）");
                }
            }

            var fragmentation = pageCount > 0
                ? Math.Round(100.0 * freePages / pageCount, 2)
                : 0.0;
            var databaseName = string.IsNullOrWhiteSpace(databasePath)
                ? "memory"
                : Path.GetFileNameWithoutExtension(databasePath);
            var dataFilePath = string.IsNullOrWhiteSpace(databasePath)
                ? ":memory:"
                : Path.GetFullPath(databasePath);

            return new DbStatusResponse(
                ErrorCode.Ok.ToWireName(),
                now,
                KdsApiOptions.ProviderSqlite,
                providerVersion,
                databaseName,
                dataFilePath,
                fileSize,
                pageSize,
                pageCount,
                freePages,
                fragmentation,
                journalMode.ToLowerInvariant(),
                walSize,
                (int)autoVacuumValue,
                null,
                null,
                null,
                null,
                lastBackupAt,
                backupCount,
                CurrentConnectionSummary());
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task<DbStatusResponse> BuildSqlServerAsync(
        DateTimeOffset now,
        DateTimeOffset? lastBackupAt,
        int backupCount,
        CancellationToken cancellationToken)
    {
        var connection = _db.Database.GetDbConnection();
        var openedHere = connection.State != ConnectionState.Open;
        if (openedHere)
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var providerVersion = (await ScalarAsync(
                    connection,
                    "SELECT CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(128));",
                    cancellationToken).ConfigureAwait(false))?.ToString()
                ?? string.Empty;

            long dataBytes = 0;
            long logBytes = 0;
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT CAST(size AS bigint), type FROM sys.database_files;";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var sizePages = reader.IsDBNull(0) ? 0L : Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                    var type = reader.IsDBNull(1) ? -1 : Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
                    var bytes = sizePages * SqlServerPageSizeBytes;
                    if (type == 0)
                    {
                        dataBytes += bytes;
                    }
                    else if (type == 1)
                    {
                        logBytes += bytes;
                    }
                }
            }

            double? logUsedPercent = null;
            try
            {
                await using var command = connection.CreateCommand();
                command.CommandText = "SELECT CAST(used_log_space_in_bytes AS float), CAST(total_log_size_in_bytes AS float) FROM sys.dm_db_log_space_usage;";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                    && !reader.IsDBNull(0)
                    && !reader.IsDBNull(1))
                {
                    var used = Convert.ToDouble(reader.GetValue(0), CultureInfo.InvariantCulture);
                    var total = Convert.ToDouble(reader.GetValue(1), CultureInfo.InvariantCulture);
                    if (total > 0)
                    {
                        logUsedPercent = Math.Round(100.0 * used / total, 2);
                    }
                }
            }
            catch (DbException exception)
            {
                _logger.LogDebug(exception, "Db/Status 读取 sys.dm_db_log_space_usage 失败（忽略 LDF 使用率）");
            }

            string databaseName = connection.Database;
            string? recoveryMode = null;
            string? logReuseWaitDesc = null;
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT DB_NAME(), recovery_model_desc, log_reuse_wait_desc FROM sys.databases WHERE database_id = DB_ID();";
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (!reader.IsDBNull(0))
                    {
                        databaseName = reader.GetString(0);
                    }

                    recoveryMode = reader.IsDBNull(1) ? null : reader.GetString(1);
                    logReuseWaitDesc = reader.IsDBNull(2) ? null : reader.GetString(2);
                }
            }

            return new DbStatusResponse(
                ErrorCode.Ok.ToWireName(),
                now,
                "SqlServer",
                providerVersion,
                databaseName,
                databaseName,
                dataBytes,
                SqlServerPageSizeBytes,
                null,
                null,
                null,
                null,
                null,
                null,
                recoveryMode,
                logBytes,
                logUsedPercent,
                logReuseWaitDesc,
                lastBackupAt,
                backupCount,
                CurrentConnectionSummary());
        }
        finally
        {
            if (openedHere)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>当前连接摘要（§10.8 / §10.9：只给 Provider + Source + FileStatus；不含 server/database/用户名/连接串）。</summary>
    private DbConnectionSummary CurrentConnectionSummary() => new(
        _apiOptions.DatabaseProvider,
        _apiOptions.ConnectionSource,
        _apiOptions.ConnectionFileStatus);

    private static async Task<object?> ScalarAsync(DbConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is DBNull ? null : value;
    }

    private static string? ResolveSqlitePath(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        try
        {
            var dataSource = new SqliteConnectionStringBuilder(connectionString).DataSource;
            if (string.IsNullOrWhiteSpace(dataSource)
                || string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return Path.IsPathRooted(dataSource) ? dataSource : Path.GetFullPath(dataSource);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private (DateTimeOffset? LastBackupAt, int Count) ScanBackups()
    {
        var backupRoot = _apiOptions.BackupPath;
        if (string.IsNullOrWhiteSpace(backupRoot) && !string.IsNullOrWhiteSpace(_apiOptions.DataRoot))
        {
            backupRoot = Path.Combine(_apiOptions.DataRoot, "backup");
        }

        if (string.IsNullOrWhiteSpace(backupRoot) || !Directory.Exists(backupRoot))
        {
            return (null, 0);
        }

        DateTimeOffset? latest = null;
        var count = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(backupRoot, "*", SearchOption.TopDirectoryOnly))
            {
                var extension = Path.GetExtension(file);
                if (!string.Equals(extension, ".db", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(extension, ".bak", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                count++;
                var written = File.GetLastWriteTimeUtc(file);
                var stamp = new DateTimeOffset(written);
                if (latest is null || stamp > latest.Value)
                {
                    latest = stamp;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(exception, "Db/Status 扫描备份目录失败（忽略）");
        }

        return (latest, count);
    }
}
