namespace Kds.Infrastructure.Archive;

using System.Globalization;
using System.Reflection;
using System.Text;
using Kds.Core.Archive;
using Kds.Core.Domain;
using Kds.Core.Ports;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Data.Sqlite;

/// <summary>
/// 归档卷路径规则（设计 <c>docs/Design/archive-businessday-logs.md</c> §3.2 / §4.1 / C17）：
/// 卷文件 <c>{卷根}/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db</c>，<c>ArchiveVolume.FilePath</c> 存相对数据根 <c>archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db</c>。
/// </summary>
public static class ArchiveVolumeLayout
{
    /// <summary>相对数据根的卷根目录名（<c>ArchiveVolume.FilePath</c> 首段）。</summary>
    public const string RootDirectoryName = "archive";

    /// <summary>卷文件名：<c>orders-{yyyy-MM}.db</c>。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>文件名。</returns>
    public static string FileName(string volumeMonth)
    {
        ValidateMonth(volumeMonth);
        return $"orders-{volumeMonth}.db";
    }

    /// <summary>卷相对数据根路径：<c>archive/{yyyy}/{yyyy-MM}/orders-{yyyy-MM}.db</c>（写 <c>ArchiveVolume.FilePath</c>，不写绝对路径）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>相对路径（<c>/</c> 分隔）。</returns>
    public static string RelativeFilePath(string volumeMonth)
    {
        ValidateMonth(volumeMonth);
        return $"{RootDirectoryName}/{volumeMonth[..4]}/{volumeMonth}/{FileName(volumeMonth)}";
    }

    /// <summary>卷绝对路径（由卷根解析）。</summary>
    /// <param name="archiveRootPath">卷根绝对路径。</param>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>卷文件绝对路径。</returns>
    public static string AbsoluteFilePath(string archiveRootPath, string volumeMonth)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveRootPath);
        ValidateMonth(volumeMonth);
        return Path.Combine(archiveRootPath, volumeMonth[..4], volumeMonth, FileName(volumeMonth));
    }

    /// <summary>校验卷月份格式 <c>yyyy-MM</c>（不合规抛 <see cref="ArgumentException"/>）。</summary>
    /// <param name="volumeMonth">待校验月份。</param>
    public static void ValidateMonth(string volumeMonth)
    {
        if (!IsValidMonth(volumeMonth))
        {
            throw new ArgumentException($"卷月份非法（要求 yyyy-MM）：'{volumeMonth}'", nameof(volumeMonth));
        }
    }

    /// <summary>判定卷月份是否合法 <c>yyyy-MM</c>（年份 2000..9999，月份 1..12）。</summary>
    /// <param name="volumeMonth">待判定文本。</param>
    /// <returns>合法返回 <see langword="true"/>。</returns>
    public static bool IsValidMonth(string? volumeMonth)
        => volumeMonth is { Length: 7 }
            && volumeMonth[4] == '-'
            && int.TryParse(volumeMonth.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            && year is >= 2000 and <= 9999
            && int.TryParse(volumeMonth.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            && month is >= 1 and <= 12;

    /// <summary>由营业日取卷月份 <c>yyyy-MM</c>。</summary>
    /// <param name="businessDate">营业日。</param>
    /// <returns>卷月份。</returns>
    public static string MonthOf(DateOnly businessDate)
        => businessDate.ToString("yyyy-MM", CultureInfo.InvariantCulture);
}

/// <summary>
/// 封卷附加原语（<see cref="IArchiveStore"/> 接口外的加法能力；设计 §6.2）：由卷存储实现提供，
/// 供 <c>ArchiveSealService</c> 在封卷时传入 Master 时钟、并回填 <c>ArchiveVolume.BusinessDateFrom/To</c>（卷内 <c>MIN/MAX</c>）。
/// <para>接口保持 <see cref="IArchiveStore"/> 不变（卡 1 定稿）；业务层用 <c>is IArchiveVolumeStoreProbe</c> 探测并回退到接口方法。</para>
/// </summary>
public interface IArchiveVolumeStoreProbe
{
    /// <summary>封卷（使用调用方提供的 Master 时钟写 <c>ArchiveMeta.SealedAt</c>）。</summary>
    /// <param name="volume">卷描述。</param>
    /// <param name="sealedAt">封卷时刻（秒级；调用方 = Master 时钟）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>封卷结果。</returns>
    Task<SealResult> SealAsync(ArchiveVolumeDescriptor volume, DateTimeOffset sealedAt, CancellationToken ct);

    /// <summary>卷内 <c>OrderHeader.BusinessDate</c> 的 MIN / MAX（空卷返回 null）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>营业日边界；卷内无订单头时为 null。</returns>
    Task<ArchiveBusinessDateBounds?> ReadBusinessDateBoundsAsync(string volumeMonth, CancellationToken ct);
}

/// <summary>卷内订单头营业日边界（<c>MIN/MAX(BusinessDate)</c>，设计 §3.3 / §6.2 步 6）。</summary>
/// <param name="From">最小营业日。</param>
/// <param name="To">最大营业日。</param>
public sealed record ArchiveBusinessDateBounds(DateOnly From, DateOnly To);

/// <summary>
/// SQLite 归档卷存储（设计 §4 / §4.3 / D2 / D3 / D23）。
/// <para>
/// 卷 = 与主库同结构的三表子集 SQLite 文件（<c>ArchiveMeta</c> + <c>OrderHeader</c> + <c>OrderDetail</c> + <c>OperationLog</c>）；
/// 卷连接独立（<c>Pooling=False</c>，<c>journal_mode=DELETE</c> + <c>synchronous=FULL</c>，无 <c>-wal/-shm</c>），不是主库连接的 <c>ATTACH</c>。
/// 写路径：读主库（短连接）→ 卷单事务 <c>INSERT OR IGNORE</c>（主键幂等）→ 提交；主库删除由 <c>ArchiveMoveService</c> 走 EF <c>ExecuteDeleteAsync</c>（两段事务）。
/// </para>
/// </summary>
public sealed class SqliteArchiveStore : IArchiveStore, IArchiveVolumeStoreProbe
{
    /// <summary>卷引擎标识（写 <c>ArchiveVolume.Engine</c>）。</summary>
    public const string EngineSqlite = "Sqlite";

    /// <summary>卷内 <c>ArchiveMeta</c> 表结构（卷独有，单行；<c>VolumeMonth</c> 主键保证 <c>INSERT OR IGNORE</c> 幂等）。</summary>
    public const string ArchiveMetaSchemaSql = """
CREATE TABLE IF NOT EXISTS ArchiveMeta (
    VolumeMonth    TEXT    NOT NULL PRIMARY KEY,
    SchemaVersion  INTEGER NOT NULL,
    SealedAt       TEXT,
    RowCountOrder  INTEGER,
    RowCountDetail INTEGER,
    Checksum       TEXT,
    KdsVersion     TEXT
);
""";

    /// <summary><c>OperationLog</c> 列序（29 列 = 主库 DDL 列序）。</summary>
    public static readonly IReadOnlyList<string> OperationLogColumns =
    [
        "Uid", "StoreId", "TerminalId", "OperatorName", "Action", "OrderId", "DetailId", "Stage", "FromStage", "ToStage",
        "FromStatus", "ToStatus", "Qty", "VersionAt", "IsUndoable", "RevertedAt", "RevertedBy", "BatchUid",
        "RedoOfOperationUid", "RedoAt", "ClientEventId", "BeforeState", "AfterState", "Result", "Remark", "WarningCodes",
        "BusinessDate", "OccurredAt", "CreatedAt",
    ];

    /// <summary>封卷时建的 4 个索引（幂等 <c>IF NOT EXISTS</c>，设计 §3.2）。</summary>
    public const string SealIndexesSql = """
CREATE INDEX IF NOT EXISTS IX_Archive_Order_Time   ON OrderHeader (BusinessDate, CompletedAt);
CREATE INDEX IF NOT EXISTS IX_Archive_Order_No     ON OrderHeader (PosOrderNo);
CREATE INDEX IF NOT EXISTS IX_Archive_Detail_Order ON OrderDetail (OrderId);
CREATE INDEX IF NOT EXISTS IX_Archive_Detail_Time  ON OrderDetail (BusinessDate, DetailId);
ANALYZE;
""";

    /// <summary>
    /// 卷内 <c>OrderDetail</c> 只读投影列（<c>Archive/Query</c> Lines / 导出明细共用；列序 = <see cref="ArchiveDetailRow"/> 构造序）。
    /// </summary>
    public const string DetailSelectColumnsSql =
        "d.\"DetailId\", d.\"OrderId\", h.\"PosOrderNo\", d.\"LineNo\", d.\"DishItemId\", d.\"DishName\", d.\"Spec\", d.\"Taste\", "
        + "d.\"Method\", d.\"Qty\", d.\"CompletedQty\", d.\"CancelledQty\", d.\"VoidQty\", d.\"QtyStepSnapshot\", d.\"Unit\", "
        + "d.\"WorkflowStage\", d.\"StageStatus\", d.\"IsGift\", d.\"GiftQty\", d.\"IsRush\", d.\"IsRemind\", d.\"RemindCount\", "
        + "d.\"IsTimeout\", d.\"TotalTimeoutSeconds\", d.\"TimeoutSeconds\", d.\"ProducedSeconds\", d.\"ProducedAt\", h.\"OrderCreateTime\", "
        + "d.\"CancelAt\", d.\"CancelBy\", d.\"CancelReason\", d.\"VoidAt\", d.\"VoidReasonCode\", d.\"VoidRemark\", d.\"VoidBy\", "
        + "d.\"RemindAt\", d.\"RemindBy\", d.\"BusinessDate\", d.\"MealPeriod\", d.\"TableNo\", d.\"WaiterName\", d.\"UnitPrice\", "
        + "d.\"Amount\", d.\"StageElapsedSeconds\", d.\"IsCrossDay\", d.\"CrossDayDays\", d.\"Version\", d.\"IsDeleted\"";

    /// <summary>
    /// 导出流式明细 SQL（营业日区间升序；走 <c>IX_Archive_Detail_Time</c>，B23；设计与 <c>ArchiveExportService</c> 的 CSV/NDJSON 排序同口径：
    /// <c>BusinessDate ASC, PosOrderNo ASC, LineNo ASC, DetailId ASC</c>）。
    /// </summary>
    public const string DetailsAscSql =
        "SELECT " + DetailSelectColumnsSql + " FROM \"OrderDetail\" d INNER JOIN \"OrderHeader\" h ON h.\"OrderId\" = d.\"OrderId\""
        + " WHERE d.\"BusinessDate\" >= $from AND d.\"BusinessDate\" <= $to"
        + " ORDER BY d.\"BusinessDate\" ASC, h.\"PosOrderNo\" ASC, d.\"LineNo\" ASC, d.\"DetailId\" ASC;";

    /// <summary>按订单取该单明细（<c>Archive/Query</c> Lines；走 <c>IX_Archive_Detail_Order</c>）。</summary>
    public const string DetailsByOrderIdSql =
        "SELECT " + DetailSelectColumnsSql + " FROM \"OrderDetail\" d INNER JOIN \"OrderHeader\" h ON h.\"OrderId\" = d.\"OrderId\""
        + " WHERE d.\"OrderId\" = $orderId"
        + " ORDER BY d.\"LineNo\" ASC, d.\"DetailId\" ASC;";

    /// <summary>卷内 <c>OrderHeader</c> 全 25 列（列序 = 主库 DDL；NDJSON 导出「OrderHeader 25 列」用）。</summary>
    public const string OrderHeaderSelectColumnsSql =
        "h.\"OrderId\", h.\"StoreId\", h.\"PosOrderNo\", h.\"OrderType\", h.\"GuestCount\", h.\"TableUids\", h.\"PosSource\", "
        + "h.\"IsSharedTable\", h.\"IsHeld\", h.\"OrderCreateTime\", h.\"ReceivedAt\", h.\"CompletedAt\", h.\"BusinessDate\", "
        + "h.\"MealPeriod\", h.\"Remark\", h.\"NoticeName\", h.\"NoticeAt\", h.\"OrderStatus\", h.\"Version\", h.\"HqUploadedAt\", "
        + "h.\"CreatedAt\", h.\"CreatedBy\", h.\"UpdatedAt\", h.\"UpdatedBy\", h.\"IsDeleted\"";

    /// <summary>导出流式订单头 SQL（营业日区间升序；NDJSON 每订单一行）。</summary>
    public const string OrderHeadersAscSql =
        "SELECT " + OrderHeaderSelectColumnsSql + " FROM \"OrderHeader\" h"
        + " WHERE h.\"BusinessDate\" >= $from AND h.\"BusinessDate\" <= $to"
        + " ORDER BY h.\"BusinessDate\" ASC, h.\"PosOrderNo\" ASC, h.\"OrderId\" ASC;";

    /// <summary>
    /// 卷内订单头查询 SQL（<see cref="ArchiveQuerySession.QueryOrdersAsync"/>；B23 禁全卷扫描）：
    /// 必须至少带 <paramref name="hasDateRange"/>（<c>$from</c>/<c>$to</c>）或 <paramref name="hasPosOrderNo"/>（<c>$posOrderNo</c>）之一；
    /// 按单号查（无日期区间）走 <c>IX_Archive_Order_No</c>；带日期区间走 <c>IX_Archive_Order_Time</c>。
    /// </summary>
    /// <param name="hasDateRange">是否带营业日区间条件。</param>
    /// <param name="hasPosOrderNo">是否带 <c>PosOrderNo</c> 精确条件。</param>
    /// <param name="hasLimit">是否带 <c>LIMIT $limit</c>。</param>
    /// <returns>参数化 SQL（<c>$from</c> / <c>$to</c> / <c>$posOrderNo</c> / <c>$limit</c>）。</returns>
    public static string BuildOrdersQuerySql(bool hasDateRange, bool hasPosOrderNo, bool hasLimit)
    {
        if (!hasDateRange && !hasPosOrderNo)
        {
            throw new ArgumentException("卷查询必须带 PosOrderNo 或营业日区间（禁止全卷扫描）");
        }

        var sql = new StringBuilder(
            "SELECT h.\"OrderId\", h.\"PosOrderNo\", h.\"OrderType\", h.\"GuestCount\", h.\"TableUids\", h.\"OrderCreateTime\", "
            + "h.\"CompletedAt\", h.\"BusinessDate\", h.\"MealPeriod\", h.\"OrderStatus\", h.\"Version\", h.\"Remark\", "
            + "h.\"NoticeName\", h.\"NoticeAt\", "
            + "(SELECT COUNT(*) FROM \"OrderDetail\" d WHERE d.\"OrderId\" = h.\"OrderId\"), "
            + "(SELECT COALESCE(SUM(d.\"Qty\"), 0) FROM \"OrderDetail\" d WHERE d.\"OrderId\" = h.\"OrderId\") "
            + "FROM \"OrderHeader\" h WHERE ");
        var clauses = new List<string>(2);
        if (hasDateRange)
        {
            clauses.Add("h.\"BusinessDate\" >= $from AND h.\"BusinessDate\" <= $to");
        }

        if (hasPosOrderNo)
        {
            clauses.Add("h.\"PosOrderNo\" = $posOrderNo");
        }

        sql.Append(string.Join(" AND ", clauses));
        sql.Append(" ORDER BY h.\"BusinessDate\" ASC, h.\"PosOrderNo\" ASC, h.\"OrderId\" ASC");
        if (hasLimit)
        {
            sql.Append(" LIMIT $limit");
        }

        sql.Append(';');
        return sql.ToString();
    }

    private const int InChunkSize = 400;

    private readonly string _archiveRootPath;
    private readonly string _mainConnectionString;
    private readonly bool _vacuumOnSeal;
    private readonly string _kdsVersion;

    /// <summary>以卷根 + 主库连接串构造。</summary>
    /// <param name="archiveRootPath">卷根目录（绝对或相对；默认 <c>{主库目录}/archive</c>，由 <c>ArchivePaths</c> 解析）。</param>
    /// <param name="mainConnectionString">主库 SQLite 连接串（MOVE 写卷时读主库原行）。</param>
    /// <param name="vacuumOnSeal">封卷时是否 <c>VACUUM</c>（<c>Kds:Archive:VacuumOnSeal</c>，缺省 true）。</param>
    /// <param name="kdsVersion">写 <c>ArchiveMeta.KdsVersion</c> 的程序版本（缺省取程序集信息版本）。</param>
    public SqliteArchiveStore(
        string archiveRootPath,
        string mainConnectionString,
        bool vacuumOnSeal = true,
        string? kdsVersion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archiveRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(mainConnectionString);
        _archiveRootPath = Path.GetFullPath(archiveRootPath);
        _mainConnectionString = mainConnectionString;
        _vacuumOnSeal = vacuumOnSeal;
        _kdsVersion = string.IsNullOrWhiteSpace(kdsVersion) ? ResolveKdsVersion() : kdsVersion;
    }

    /// <summary>卷根绝对路径。</summary>
    public string ArchiveRootPath => _archiveRootPath;

    /// <inheritdoc />
    public string Engine => EngineSqlite;

    /// <summary>卷内三表建表 SQL（列定义 = <c>docs/Prd/KDS-DDL-SQLite.sql</c> 三表原样，仅保留 PRIMARY KEY，不复制主库业务索引与唯一约束）。</summary>
    public const string SchemaSql = """
CREATE TABLE IF NOT EXISTS OrderHeader (
    OrderId                         TEXT    NOT NULL PRIMARY KEY,
    StoreId                         TEXT    NOT NULL,
    PosOrderNo                      TEXT    NOT NULL,
    OrderType                       TEXT    NOT NULL DEFAULT 'DineIn',
    GuestCount                      INTEGER,
    TableUids                       TEXT,
    PosSource                       TEXT,
    IsSharedTable                   INTEGER NOT NULL DEFAULT 0,
    IsHeld                          INTEGER NOT NULL DEFAULT 0,
    OrderCreateTime                 TEXT    NOT NULL,
    ReceivedAt                      TEXT    NOT NULL,
    CompletedAt                     TEXT,
    BusinessDate                    TEXT    NOT NULL,
    MealPeriod                      TEXT,
    Remark                          TEXT,
    NoticeName                      TEXT,
    NoticeAt                        TEXT,
    OrderStatus                     TEXT    NOT NULL DEFAULT 'Normal',
    Version                         INTEGER NOT NULL DEFAULT 0,
    HqUploadedAt                    TEXT,
    CreatedAt                       TEXT    NOT NULL,
    CreatedBy                       TEXT,
    UpdatedAt                       TEXT    NOT NULL,
    UpdatedBy                       TEXT,
    IsDeleted                       INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS OrderDetail (
    DetailId                        TEXT    NOT NULL PRIMARY KEY,
    OrderId                         TEXT    NOT NULL,
    TableId                         TEXT    NOT NULL,
    LineNo                          INTEGER NOT NULL,
    DishItemId                      TEXT,
    DishName                        TEXT    NOT NULL,
    Spec                            TEXT,
    Taste                           TEXT,
    Method                          TEXT,
    Qty                             REAL    NOT NULL DEFAULT 1,
    CompletedQty                    REAL    NOT NULL DEFAULT 0,
    CancelledQty                    REAL    NOT NULL DEFAULT 0,
    QtyStepSnapshot                 REAL    NOT NULL DEFAULT 1,
    Unit                            TEXT    NOT NULL DEFAULT '份',
    TableNo                         TEXT,
    TableSortOrder                  INTEGER,
    IsGift                          INTEGER NOT NULL DEFAULT 0,
    GiftQty                         REAL    NOT NULL DEFAULT 0,
    IsCancel                        INTEGER NOT NULL DEFAULT 0,
    IsRush                          INTEGER NOT NULL DEFAULT 0,
    IsRemind                        INTEGER NOT NULL DEFAULT 0,
    IsAdded                         INTEGER NOT NULL DEFAULT 0,
    IsHold                          INTEGER NOT NULL DEFAULT 0,
    IsFire                          INTEGER NOT NULL DEFAULT 0,
    SpecialFlags                    TEXT,
    NoticeName                      TEXT,
    NoticeAt                        TEXT,
    IsComboItem                     INTEGER NOT NULL DEFAULT 0,
    ComboNo                         TEXT,
    ComboName                       TEXT,
    ComboSeq                        INTEGER,
    ComboItemTotal                  INTEGER,
    WaiterName                      TEXT,
    UnitPrice                       REAL,
    Amount                          REAL,
    RemindCount                     INTEGER NOT NULL DEFAULT 0,
    RemindAt                        TEXT,
    RemindBy                        TEXT,
    CancelAt                        TEXT,
    CancelBy                        TEXT,
    CancelReason                    TEXT,
    VoidQty                         REAL    NOT NULL DEFAULT 0,
    VoidReasonCode                  INTEGER,
    VoidRemark                      TEXT,
    VoidAt                          TEXT,
    VoidBy                          TEXT,
    WorkflowStage                   TEXT    NOT NULL DEFAULT 'Pending',
    StageStatus                     TEXT    NOT NULL DEFAULT 'Waiting',
    StagePathSnapshot               TEXT    NOT NULL DEFAULT 'Prep,Cook,Expo',
    StageStandardSeconds            TEXT,
    StageBeginTime                  TEXT,
    StageCompleteTime               TEXT,
    StageElapsedSeconds             INTEGER,
    StatusUpdatedAt                 TEXT    NOT NULL,
    LastBumpStage                   TEXT,
    LastBumpTerminalId              TEXT,
    LastBumpOperator                TEXT,
    LastBumpAt                      TEXT,
    CurrentStationId                TEXT,
    SkippedStages                   TEXT,
    NotifyState                     INTEGER NOT NULL DEFAULT 0,
    NotifyFlags                     INTEGER NOT NULL DEFAULT 0,
    FirstFireAt                     TEXT,
    LastFireAt                      TEXT,
    HoldCount                       INTEGER NOT NULL DEFAULT 0,
    HoldAccumSeconds                INTEGER NOT NULL DEFAULT 0,
    TotalWaitBeginTime              TEXT    NOT NULL,
    TotalTimeoutSeconds             INTEGER NOT NULL,
    TotalTimeoutSource              TEXT    NOT NULL DEFAULT 'Store',
    ProducedAt                      TEXT,
    ProducedSeconds                 INTEGER,
    IsTimeout                       INTEGER NOT NULL DEFAULT 0,
    TimeoutSeconds                  INTEGER,
    BusinessDate                    TEXT    NOT NULL,
    MealPeriod                      TEXT,
    IsCrossDay                      INTEGER NOT NULL DEFAULT 0,
    CrossDayDays                    INTEGER NOT NULL DEFAULT 0,
    ClosedAt                        TEXT,
    ClosedReason                    TEXT,
    Version                         INTEGER NOT NULL DEFAULT 0,
    CreatedAt                       TEXT    NOT NULL,
    CreatedBy                       TEXT,
    UpdatedAt                       TEXT    NOT NULL,
    UpdatedBy                       TEXT,
    IsDeleted                       INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS OperationLog (
    Uid                             TEXT    NOT NULL PRIMARY KEY,
    StoreId                         TEXT    NOT NULL,
    TerminalId                      TEXT,
    OperatorName                    TEXT,
    Action                          TEXT    NOT NULL,
    OrderId                         TEXT,
    DetailId                        TEXT,
    Stage                           TEXT,
    FromStage                       TEXT,
    ToStage                         TEXT,
    FromStatus                      TEXT,
    ToStatus                        TEXT,
    Qty                             REAL,
    VersionAt                       INTEGER,
    IsUndoable                      INTEGER NOT NULL DEFAULT 0,
    RevertedAt                      TEXT,
    RevertedBy                      TEXT,
    BatchUid                        TEXT,
    RedoOfOperationUid              TEXT,
    RedoAt                          TEXT,
    ClientEventId                   TEXT,
    BeforeState                     TEXT,
    AfterState                      TEXT,
    Result                          TEXT    NOT NULL DEFAULT 'Success',
    Remark                          TEXT,
    WarningCodes                    TEXT,
    BusinessDate                    TEXT,
    OccurredAt                      TEXT    NOT NULL,
    CreatedAt                       TEXT    NOT NULL
);
""";

    /// <inheritdoc />
    public async Task<ArchiveVolumeInfo> OpenOrCreateAsync(string volumeMonth, CancellationToken ct)
    {
        ArchiveVolumeLayout.ValidateMonth(volumeMonth);
        var absolutePath = ArchiveVolumeLayout.AbsoluteFilePath(_archiveRootPath, volumeMonth);
        var existed = File.Exists(absolutePath);

        try
        {
            var directory = Path.GetDirectoryName(absolutePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var connection = new SqliteConnection(BuildConnectionString(volumeMonth, SqliteOpenMode.ReadWriteCreate));
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await ConfigureWriteConnectionAsync(connection, ct).ConfigureAwait(false);

            // B13 封卷后写保护：已封卷的卷（ArchiveMeta.SealedAt 非空）不再走写入路径（只读连接仍可用）。
            if (existed)
            {
                await EnsureNotSealedForWriteAsync(connection, volumeMonth, ct).ConfigureAwait(false);
            }

            await using (var schema = connection.CreateCommand())
            {
                schema.CommandText = SchemaSql + "\n" + ArchiveMetaSchemaSql;
                await schema.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var meta = connection.CreateCommand())
            {
                meta.CommandText =
                    "INSERT OR IGNORE INTO ArchiveMeta (VolumeMonth, SchemaVersion, SealedAt, RowCountOrder, RowCountDetail, Checksum, KdsVersion) "
                    + "VALUES ($month, $schema, NULL, NULL, NULL, NULL, $kds);";
                meta.Parameters.AddWithValue("$month", volumeMonth);
                meta.Parameters.AddWithValue("$schema", ArchiveSchemaVersion.Current);
                meta.Parameters.AddWithValue("$kds", _kdsVersion);
                await meta.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        catch (ArchiveStoreException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqliteException exception)
        {
            throw new ArchiveStoreException(ClassifySqliteError(exception), $"建卷失败：{volumeMonth}", exception);
        }
        catch (IOException exception)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.WriteFailed, $"建卷失败（IO）：{volumeMonth}", exception);
        }
        catch (UnauthorizedAccessException exception)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.WriteFailed, $"建卷失败（无权限）：{volumeMonth}", exception);
        }

        return new ArchiveVolumeInfo(volumeMonth, ArchiveVolumeLayout.RelativeFilePath(volumeMonth), Engine, !existed);
    }

    /// <inheritdoc />
    public async Task<MoveBatchResult> MoveBatchAsync(MoveBatchRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        ArchiveVolumeLayout.ValidateMonth(req.VolumeMonth);
        if (req.OrderIds is null || req.OrderIds.Count == 0)
        {
            return new MoveBatchResult(req.VolumeMonth, 0, 0, 0, 0, 0);
        }

        var absolutePath = ArchiveVolumeLayout.AbsoluteFilePath(_archiveRootPath, req.VolumeMonth);
        if (!File.Exists(absolutePath))
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"归档卷文件不存在：{req.VolumeMonth}");
        }

        // ① 读主库该批原行（短连接，写完即关；卷写入时主库连接已释放）。
        MainBatchRows rows;
        try
        {
            rows = await ReadMainRowsAsync(req.OrderIds, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqliteException exception)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.WriteFailed, $"读取主库待迁移行失败：{req.VolumeMonth}", exception);
        }

        // ② 卷单事务 INSERT OR IGNORE（不 ATTACH，不依赖跨库原子；主键幂等）。
        try
        {
            await using var connection = new SqliteConnection(BuildConnectionString(req.VolumeMonth, SqliteOpenMode.ReadWrite));
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await ConfigureWriteConnectionAsync(connection, ct).ConfigureAwait(false);

            await using var transaction = connection.BeginTransaction(deferred: false);

            var sealedAt = await ExecuteScalarAsync(
                connection,
                transaction,
                "SELECT SealedAt FROM ArchiveMeta LIMIT 1;",
                ct).ConfigureAwait(false);
            if (sealedAt is not null and not DBNull)
            {
                throw new ArchiveStoreException(ArchiveStoreErrorCodes.Sealed, $"卷已封卷，禁止写入：{req.VolumeMonth}");
            }

            var headerInserted = 0;
            var headerExisting = 0;
            foreach (var row in rows.Headers)
            {
                var affected = await InsertRowAsync(connection, transaction, "OrderHeader", ArchiveChecksum.OrderHeaderColumns, row, ct)
                    .ConfigureAwait(false);
                if (affected > 0)
                {
                    headerInserted++;
                }
                else
                {
                    headerExisting++;
                }
            }

            var detailInserted = 0;
            var detailExisting = 0;
            foreach (var row in rows.Details)
            {
                var affected = await InsertRowAsync(connection, transaction, "OrderDetail", ArchiveChecksum.OrderDetailColumns, row, ct)
                    .ConfigureAwait(false);
                if (affected > 0)
                {
                    detailInserted++;
                }
                else
                {
                    detailExisting++;
                }
            }

            var logInserted = 0;
            foreach (var row in rows.Logs)
            {
                logInserted += await InsertRowAsync(connection, transaction, "OperationLog", OperationLogColumns, row, ct)
                    .ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);

            return new MoveBatchResult(
                req.VolumeMonth,
                headerInserted,
                headerExisting,
                detailInserted,
                detailExisting,
                logInserted);
        }
        catch (ArchiveStoreException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqliteException exception)
        {
            throw new ArchiveStoreException(ClassifySqliteError(exception), $"写卷失败：{req.VolumeMonth}", exception);
        }
        catch (IOException exception)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.WriteFailed, $"写卷失败（IO）：{req.VolumeMonth}", exception);
        }
    }

    /// <inheritdoc />
    public async Task<ArchiveCounts> CountBatchAsync(string volumeMonth, IReadOnlyList<Guid> orderIds, CancellationToken ct)
    {
        ArchiveVolumeLayout.ValidateMonth(volumeMonth);
        ArgumentNullException.ThrowIfNull(orderIds);
        var absolutePath = ArchiveVolumeLayout.AbsoluteFilePath(_archiveRootPath, volumeMonth);
        if (!File.Exists(absolutePath))
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"归档卷文件不存在：{volumeMonth}");
        }

        if (orderIds.Count == 0)
        {
            return new ArchiveCounts(0, 0);
        }

        try
        {
            await using var connection = new SqliteConnection(BuildConnectionString(volumeMonth, SqliteOpenMode.ReadOnly));
            await connection.OpenAsync(ct).ConfigureAwait(false);
            var headerCount = await CountByIdsAsync(connection, "OrderHeader", orderIds, ct).ConfigureAwait(false);
            var detailCount = await CountByIdsAsync(connection, "OrderDetail", orderIds, ct).ConfigureAwait(false);
            return new ArchiveCounts(headerCount, detailCount);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqliteException exception)
        {
            throw new ArchiveStoreException(ClassifySqliteError(exception), $"计数卷内行失败：{volumeMonth}", exception);
        }
    }

    /// <summary>
    /// SQLite 实现不删主库：主库删除由 <c>ArchiveMoveService</c> 走 EF <c>ExecuteDeleteAsync</c>（D3 / D23 写路径纪律）。
    /// </summary>
    /// <param name="req">批次请求。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>不会返回。</returns>
    /// <exception cref="NotSupportedException">始终抛出。</exception>
    public Task<int> DeleteBatchAsync(MoveBatchRequest req, CancellationToken ct)
        => throw new NotSupportedException("SqliteArchiveStore.DeleteBatchAsync：主库删除由 ArchiveMoveService 走 EF ExecuteDeleteAsync（D3 / D23）");

    /// <inheritdoc />
    public Task<SealResult> SealAsync(ArchiveVolumeDescriptor volume, CancellationToken ct)
        => SealAsync(volume, DateTimeOffset.Now, ct);

    /// <inheritdoc />
    public async Task<SealResult> SealAsync(ArchiveVolumeDescriptor volume, DateTimeOffset sealedAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArchiveVolumeLayout.ValidateMonth(volume.VolumeMonth);
        var absolutePath = ArchiveVolumeLayout.AbsoluteFilePath(_archiveRootPath, volume.VolumeMonth);
        if (!File.Exists(absolutePath))
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"归档卷文件不存在：{volume.VolumeMonth}");
        }

        var normalizedSealedAt = TruncateToSecond(sealedAt);
        try
        {
            int headerCount;
            int detailCount;
            string checksum;

            await using (var connection = new SqliteConnection(BuildConnectionString(volume.VolumeMonth, SqliteOpenMode.ReadWrite)))
            {
                await connection.OpenAsync(ct).ConfigureAwait(false);
                await ConfigureWriteConnectionAsync(connection, ct).ConfigureAwait(false);

                await using (var indexes = connection.CreateCommand())
                {
                    indexes.CommandText = SealIndexesSql;
                    await indexes.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var integrity = connection.CreateCommand())
                {
                    integrity.CommandText = "PRAGMA integrity_check;";
                    var result = await integrity.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (!string.Equals(Convert.ToString(result, CultureInfo.InvariantCulture), "ok", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ArchiveStoreException(
                            ArchiveStoreErrorCodes.Corrupted,
                            $"封卷完整性校验失败：{volume.VolumeMonth}（{Convert.ToString(result, CultureInfo.InvariantCulture)}）");
                    }
                }

                var headers = await ReadCanonicalHeadersAsync(connection, ct).ConfigureAwait(false);
                var details = await ReadCanonicalDetailsAsync(connection, ct).ConfigureAwait(false);
                headerCount = headers.Count;
                detailCount = details.Count;
                checksum = ArchiveChecksum.Compute(headers, details);

                await using (var meta = connection.CreateCommand())
                {
                    meta.CommandText =
                        "INSERT OR REPLACE INTO ArchiveMeta (VolumeMonth, SchemaVersion, SealedAt, RowCountOrder, RowCountDetail, Checksum, KdsVersion) "
                        + "VALUES ($month, $schema, $sealedAt, $headers, $details, $checksum, $kds);";
                    meta.Parameters.AddWithValue("$month", volume.VolumeMonth);
                    meta.Parameters.AddWithValue("$schema", ArchiveSchemaVersion.Current);
                    meta.Parameters.AddWithValue("$sealedAt", normalizedSealedAt.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture));
                    meta.Parameters.AddWithValue("$headers", headerCount);
                    meta.Parameters.AddWithValue("$details", detailCount);
                    meta.Parameters.AddWithValue("$checksum", checksum);
                    meta.Parameters.AddWithValue("$kds", _kdsVersion);
                    await meta.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                if (_vacuumOnSeal)
                {
                    await using var vacuum = connection.CreateCommand();
                    vacuum.CommandText = "VACUUM;";
                    await vacuum.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            var sizeBytes = new FileInfo(absolutePath).Length;
            return new SealResult(
                volume.VolumeMonth,
                headerCount,
                detailCount,
                sizeBytes,
                checksum,
                normalizedSealedAt);
        }
        catch (ArchiveStoreException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqliteException exception)
        {
            throw new ArchiveStoreException(ClassifySqliteError(exception), $"封卷失败：{volume.VolumeMonth}", exception);
        }
        catch (IOException exception)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.WriteFailed, $"封卷失败（IO）：{volume.VolumeMonth}", exception);
        }
    }

    /// <inheritdoc />
    public async Task<ArchiveVerifyResult> VerifyAsync(ArchiveVolumeDescriptor volume, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArchiveVolumeLayout.ValidateMonth(volume.VolumeMonth);
        var absolutePath = ArchiveVolumeLayout.AbsoluteFilePath(_archiveRootPath, volume.VolumeMonth);
        if (!File.Exists(absolutePath))
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"归档卷文件不存在：{volume.VolumeMonth}");
        }

        try
        {
            await using var connection = new SqliteConnection(BuildConnectionString(volume.VolumeMonth, SqliteOpenMode.ReadOnly));
            await connection.OpenAsync(ct).ConfigureAwait(false);

            string? integrity;
            await using (var check = connection.CreateCommand())
            {
                check.CommandText = "PRAGMA integrity_check;";
                integrity = Convert.ToString(await check.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
            }

            if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
            {
                return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.IntegrityCheckFailed, $"integrity_check={integrity}");
            }

            ArchiveMetaRow? meta;
            await using (var cmd = connection.CreateCommand())
            {
                cmd.CommandText = "SELECT VolumeMonth, SchemaVersion, SealedAt, RowCountOrder, RowCountDetail, Checksum, KdsVersion FROM ArchiveMeta LIMIT 1;";
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                meta = await reader.ReadAsync(ct).ConfigureAwait(false) ? ReadMeta(reader) : null;
            }

            if (meta is null || meta.SchemaVersion is null or < 1)
            {
                return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.MetaMissing, "ArchiveMeta 缺失或 SchemaVersion 非法");
            }

            if (ArchiveSchemaVersion.IsTooNew(meta.SchemaVersion.Value))
            {
                return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.SchemaTooNew, ArchiveSchemaVersion.FormatUnsupportedMessage(meta.SchemaVersion.Value));
            }

            if (string.IsNullOrWhiteSpace(meta.Checksum))
            {
                return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.MetaMissing, "ArchiveMeta.Checksum 缺失（卷尚未封卷）");
            }

            var headers = await ReadCanonicalHeadersAsync(connection, ct).ConfigureAwait(false);
            var details = await ReadCanonicalDetailsAsync(connection, ct).ConfigureAwait(false);
            var actual = ArchiveChecksum.Compute(headers, details);
            if (!string.Equals(actual, meta.Checksum, StringComparison.Ordinal))
            {
                return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.ChecksumMismatch, $"meta={meta.Checksum};actual={actual}");
            }

            if (meta.RowCountOrder is { } expectedHeaders && expectedHeaders != headers.Count)
            {
                return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.ChecksumMismatch, $"RowCountOrder meta={expectedHeaders};actual={headers.Count}");
            }

            if (meta.RowCountDetail is { } expectedDetails && expectedDetails != details.Count)
            {
                return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.ChecksumMismatch, $"RowCountDetail meta={expectedDetails};actual={details.Count}");
            }

            return new ArchiveVerifyResult(true, null, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqliteException exception)
        {
            return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.IntegrityCheckFailed, exception.Message);
        }
    }

    /// <inheritdoc />
    public async Task<ArchiveBusinessDateBounds?> ReadBusinessDateBoundsAsync(string volumeMonth, CancellationToken ct)
    {
        ArchiveVolumeLayout.ValidateMonth(volumeMonth);
        var absolutePath = ArchiveVolumeLayout.AbsoluteFilePath(_archiveRootPath, volumeMonth);
        if (!File.Exists(absolutePath))
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"归档卷文件不存在：{volumeMonth}");
        }

        try
        {
            await using var connection = new SqliteConnection(BuildConnectionString(volumeMonth, SqliteOpenMode.ReadOnly));
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT MIN(\"BusinessDate\"), MAX(\"BusinessDate\") FROM \"OrderHeader\";";
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                return null;
            }

            var from = DateOnly.Parse(reader.GetString(0), CultureInfo.InvariantCulture);
            var to = DateOnly.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
            return new ArchiveBusinessDateBounds(from, to);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqliteException exception)
        {
            throw new ArchiveStoreException(ClassifySqliteError(exception), $"读取卷内营业日边界失败：{volumeMonth}", exception);
        }
    }

    /// <inheritdoc />
    public async Task<ArchiveQuerySession> OpenReadSessionAsync(IReadOnlyList<string> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(months);
        if (months.Count == 0 || months.Count > 3)
        {
            throw new ArgumentException("归档只读会话需挂载 1..3 个卷", nameof(months));
        }

        foreach (var month in months)
        {
            ArchiveVolumeLayout.ValidateMonth(month);
        }

        var connections = new Dictionary<string, SqliteConnection>(StringComparer.Ordinal);
        try
        {
            foreach (var month in months.Distinct(StringComparer.Ordinal))
            {
                var absolutePath = ArchiveVolumeLayout.AbsoluteFilePath(_archiveRootPath, month);
                if (!File.Exists(absolutePath))
                {
                    throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"归档卷文件不存在：{month}");
                }

                var connection = new SqliteConnection(BuildConnectionString(month, SqliteOpenMode.ReadOnly));
                try
                {
                    await connection.OpenAsync(ct).ConfigureAwait(false);
                    await EnsureReadableMetaAsync(connection, month, ct).ConfigureAwait(false);
                    connections[month] = connection;
                }
                catch (SqliteException exception)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    throw new ArchiveStoreException(ClassifySqliteError(exception), $"卷损坏或无法打开：{month}", exception);
                }
                catch
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }

            return new SqliteArchiveQuerySession(months, connections);
        }
        catch
        {
            foreach (var connection in connections.Values)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<T> QueryAsync<T>(
        ArchiveQueryRequest request,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var session = (SqliteArchiveQuerySession)await OpenReadSessionAsync([request.VolumeMonth], ct).ConfigureAwait(false);

        if (typeof(T) == typeof(ArchiveOrderRow))
        {
            var rows = await session.QueryOrdersAsync(request, ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                yield return (T)(object)row;
            }

            yield break;
        }

        if (typeof(T) == typeof(ArchiveDetailRow))
        {
            var limit = request.Limit > 0 ? request.Limit : 1000;
            var query = new ArchiveDetailQuery(
                request.FromBusinessDate,
                request.ToBusinessDate,
                new ArchiveDetailFilter("All"),
                0,
                limit);
            var rows = await session.QueryDetailsAsync(query, ct).ConfigureAwait(false);
            var filtered = request.LineNo is { } lineNo ? rows.Where(row => row.LineNo == lineNo) : rows;
            foreach (var row in filtered)
            {
                yield return (T)(object)row;
            }

            yield break;
        }

        throw new NotSupportedException($"SqliteArchiveStore.QueryAsync 不支持的投影类型：{typeof(T).Name}");
    }

    private static string ResolveKdsVersion()
    {
        var assembly = typeof(SqliteArchiveStore).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "1.0.0";
    }

    private static DateTimeOffset TruncateToSecond(DateTimeOffset value)
        => new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), value.Offset);

    /// <summary>SQLite 主库里 Guid 由 EF / Microsoft.Data.Sqlite 按大写 <c>"D"</c> 文本存储（<c>ToString().ToUpperInvariant()</c>），参数化查询须同形才能命中。</summary>
    private static string FormatDatabaseGuid(Guid id) => id.ToString("D").ToUpperInvariant();

    private string BuildConnectionString(string volumeMonth, SqliteOpenMode mode)
    {
        var absolutePath = ArchiveVolumeLayout.AbsoluteFilePath(_archiveRootPath, volumeMonth);
        return new SqliteConnectionStringBuilder
        {
            DataSource = absolutePath,
            Mode = mode,
            Pooling = false,
            ForeignKeys = false,
        }.ToString();
    }

    /// <summary>卷库写连接固定参数（D2）：<c>journal_mode=DELETE</c> + <c>synchronous=FULL</c>（避免 <c>-wal/-shm</c> 破坏卷自包含）。</summary>
    private static async Task ConfigureWriteConnectionAsync(SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=DELETE; PRAGMA synchronous=FULL;";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 封卷后写保护（B13 / 设计 §6.2）：已封卷的卷（<c>ArchiveMeta.SealedAt</c> 非空）拒绝任何写入路径。
    /// 表不存在/未建（旧卷半成品）视为未封卷，交给后续建表逻辑。
    /// </summary>
    private static async Task EnsureNotSealedForWriteAsync(SqliteConnection connection, string volumeMonth, CancellationToken ct)
    {
        object? sealedAt;
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT SealedAt FROM ArchiveMeta LIMIT 1;";
            sealedAt = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
        {
            return;
        }

        if (sealedAt is not null and not DBNull)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.Sealed, $"卷已封卷，禁止写入：{volumeMonth}");
        }
    }

    private static string ClassifySqliteError(SqliteException exception)
    {
        return exception.SqliteErrorCode switch
        {
            11 or 26 => ArchiveStoreErrorCodes.Corrupted, // SQLITE_CORRUPT / SQLITE_NOTADB
            14 => ArchiveStoreErrorCodes.VolumeMissing,   // SQLITE_CANTOPEN
            _ => ArchiveStoreErrorCodes.WriteFailed,
        };
    }

    private async Task<MainBatchRows> ReadMainRowsAsync(IReadOnlyList<Guid> orderIds, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(_mainConnectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);

        var orderIdValues = orderIds.Select(id => (object?)FormatDatabaseGuid(id)).ToList();
        var headers = await SelectRowsAsync(connection, "OrderHeader", ArchiveChecksum.OrderHeaderColumns, "OrderId", orderIdValues, ct)
            .ConfigureAwait(false);
        var details = await SelectRowsAsync(connection, "OrderDetail", ArchiveChecksum.OrderDetailColumns, "OrderId", orderIdValues, ct)
            .ConfigureAwait(false);

        var detailIdValues = details.Select(row => row[0]).ToList();
        var logs = new List<object?[]>();
        var seenLogUids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in await SelectRowsAsync(connection, "OperationLog", OperationLogColumns, "OrderId", orderIdValues, ct).ConfigureAwait(false))
        {
            if (seenLogUids.Add(Convert.ToString(row[0], CultureInfo.InvariantCulture) ?? string.Empty))
            {
                logs.Add(row);
            }
        }

        if (detailIdValues.Count > 0)
        {
            foreach (var row in await SelectRowsAsync(connection, "OperationLog", OperationLogColumns, "DetailId", detailIdValues, ct).ConfigureAwait(false))
            {
                if (seenLogUids.Add(Convert.ToString(row[0], CultureInfo.InvariantCulture) ?? string.Empty))
                {
                    logs.Add(row);
                }
            }
        }

        return new MainBatchRows(headers, details, logs);
    }

    private static async Task<List<object?[]>> SelectRowsAsync(
        SqliteConnection connection,
        string table,
        IReadOnlyList<string> columns,
        string keyColumn,
        IReadOnlyList<object?> keyValues,
        CancellationToken ct)
    {
        var rows = new List<object?[]>();
        var columnSql = string.Join(", ", columns.Select(column => $"\"{column}\""));

        foreach (var chunk in Chunk(keyValues, InChunkSize))
        {
            await using var command = connection.CreateCommand();
            var keyParameters = new List<string>(chunk.Count);
            for (var index = 0; index < chunk.Count; index++)
            {
                var parameterName = $"$k{index}";
                keyParameters.Add(parameterName);
                command.Parameters.AddWithValue(parameterName, chunk[index] ?? DBNull.Value);
            }

            command.CommandText =
                $"SELECT {columnSql} FROM \"{table}\" WHERE \"{keyColumn}\" IN ({string.Join(", ", keyParameters)});";

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var values = new object?[reader.FieldCount];
                for (var index = 0; index < reader.FieldCount; index++)
                {
                    values[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                }

                rows.Add(values);
            }
        }

        return rows;
    }

    private static IEnumerable<List<T>> Chunk<T>(IReadOnlyList<T> items, int size)
    {
        for (var offset = 0; offset < items.Count; offset += size)
        {
            var chunk = new List<T>(Math.Min(size, items.Count - offset));
            for (var index = offset; index < Math.Min(offset + size, items.Count); index++)
            {
                chunk.Add(items[index]);
            }

            yield return chunk;
        }
    }

    private static async Task<int> InsertRowAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        IReadOnlyList<string> columns,
        object?[] values,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var columnSql = string.Join(", ", columns.Select(column => $"\"{column}\""));
        var parameterSql = string.Join(", ", columns.Select((_, index) => $"$p{index}"));
        command.CommandText = $"INSERT OR IGNORE INTO \"{table}\" ({columnSql}) VALUES ({parameterSql});";
        for (var index = 0; index < columns.Count; index++)
        {
            command.Parameters.AddWithValue($"$p{index}", index < values.Length ? values[index] ?? DBNull.Value : DBNull.Value);
        }

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<object?> ExecuteScalarAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> CountByIdsAsync(
        SqliteConnection connection,
        string table,
        IReadOnlyList<Guid> orderIds,
        CancellationToken ct)
    {
        var total = 0;
        var idValues = orderIds.Select(id => (object?)FormatDatabaseGuid(id)).ToList();
        foreach (var chunk in Chunk(idValues, InChunkSize))
        {
            await using var command = connection.CreateCommand();
            var parameters = new List<string>(chunk.Count);
            for (var index = 0; index < chunk.Count; index++)
            {
                var parameterName = $"$id{index}";
                parameters.Add(parameterName);
                command.Parameters.AddWithValue(parameterName, chunk[index]);
            }

            command.CommandText = $"SELECT COUNT(*) FROM \"{table}\" WHERE \"OrderId\" IN ({string.Join(", ", parameters)});";
            var count = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            total += Convert.ToInt32(count, CultureInfo.InvariantCulture);
        }

        return total;
    }

    private static async Task EnsureReadableMetaAsync(SqliteConnection connection, string volumeMonth, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT SchemaVersion FROM ArchiveMeta LIMIT 1;";
        object? value;
        try
        {
            value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException exception)
        {
            throw new ArchiveStoreException(ClassifySqliteError(exception), $"卷损坏或 ArchiveMeta 缺失：{volumeMonth}", exception);
        }

        if (value is null or DBNull)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.Corrupted, $"ArchiveMeta 缺失：{volumeMonth}");
        }

        var version = Convert.ToInt32(value, CultureInfo.InvariantCulture);
        if (version < 1)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.Corrupted, $"ArchiveMeta.SchemaVersion 非法：{volumeMonth}（{version}）");
        }

        if (ArchiveSchemaVersion.IsTooNew(version))
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.SchemaTooNew, ArchiveSchemaVersion.FormatUnsupportedMessage(version));
        }
    }

    private static async Task<List<ArchiveHeaderCanonical>> ReadCanonicalHeadersAsync(SqliteConnection connection, CancellationToken ct)
    {
        var columns = ArchiveChecksum.OrderHeaderColumns;
        var propertyTypes = ResolvePropertyTypes<OrderHeader>(columns);
        var rows = new List<ArchiveHeaderCanonical>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {string.Join(", ", columns.Select(column => $"\"{column}\""))} FROM \"OrderHeader\";";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var values = new object?[columns.Count];
            for (var index = 0; index < columns.Count; index++)
            {
                values[index] = ToCanonicalValue(propertyTypes[index], reader.IsDBNull(index) ? null : reader.GetValue(index));
            }

            rows.Add(new ArchiveHeaderCanonical((Guid)values[0]!, values));
        }

        return rows;
    }

    private static async Task<List<ArchiveDetailCanonical>> ReadCanonicalDetailsAsync(SqliteConnection connection, CancellationToken ct)
    {
        var columns = ArchiveChecksum.OrderDetailColumns;
        var propertyTypes = ResolvePropertyTypes<OrderDetail>(columns);
        var rows = new List<ArchiveDetailCanonical>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {string.Join(", ", columns.Select(column => $"\"{column}\""))} FROM \"OrderDetail\";";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var values = new object?[columns.Count];
            for (var index = 0; index < columns.Count; index++)
            {
                values[index] = ToCanonicalValue(propertyTypes[index], reader.IsDBNull(index) ? null : reader.GetValue(index));
            }

            rows.Add(new ArchiveDetailCanonical((Guid)values[0]!, values));
        }

        return rows;
    }

    internal static Type[] ResolvePropertyTypes<TEntity>(IReadOnlyList<string> columns)
    {
        var entityType = typeof(TEntity);
        var types = new Type[columns.Count];
        for (var index = 0; index < columns.Count; index++)
        {
            var property = entityType.GetProperty(columns[index], BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"{entityType.Name} 缺少列属性：{columns[index]}");
            types[index] = property.PropertyType;
        }

        return types;
    }

    /// <summary>把卷内 DB 值按实体属性 CLR 类型投影为 <see cref="ArchiveChecksum"/> 可规范化的 CLR 值（null/bool/decimal/DateOnly/DateTimeOffset/Guid/枚举名/字符串）。</summary>
    internal static object? ToCanonicalValue(Type propertyType, object? dbValue)
    {
        if (dbValue is null or DBNull)
        {
            return null;
        }

        var type = Nullable.GetUnderlyingType(propertyType) ?? propertyType;
        if (type == typeof(string))
        {
            return Convert.ToString(dbValue, CultureInfo.InvariantCulture);
        }

        if (type == typeof(Guid))
        {
            return dbValue is Guid guid ? guid : Guid.Parse(Convert.ToString(dbValue, CultureInfo.InvariantCulture)!);
        }

        if (type == typeof(bool))
        {
            return Convert.ToInt64(dbValue, CultureInfo.InvariantCulture) != 0;
        }

        if (type == typeof(int))
        {
            return Convert.ToInt32(dbValue, CultureInfo.InvariantCulture);
        }

        if (type == typeof(long))
        {
            return Convert.ToInt64(dbValue, CultureInfo.InvariantCulture);
        }

        if (type == typeof(decimal))
        {
            return Convert.ToDecimal(dbValue, CultureInfo.InvariantCulture);
        }

        if (type == typeof(DateTimeOffset))
        {
            return dbValue is DateTimeOffset time
                ? time
                : DateTimeOffset.Parse(Convert.ToString(dbValue, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture);
        }

        if (type == typeof(DateOnly))
        {
            // SQLite 卷按文本存日期；SQL Server 卷的 date 列由 SqlDataReader 读成 DateTime（卡 11 共用投影，不改 SQLite 行为）。
            return dbValue switch
            {
                DateOnly date => date,
                DateTime dateTime => DateOnly.FromDateTime(dateTime),
                _ => DateOnly.Parse(Convert.ToString(dbValue, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture),
            };
        }

        if (type.IsEnum)
        {
            return Convert.ToString(dbValue, CultureInfo.InvariantCulture);
        }

        return dbValue;
    }

    private static ArchiveMetaRow ReadMeta(SqliteDataReader reader)
    {
        return new ArchiveMetaRow(
            reader.IsDBNull(0) ? null : reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetInt32(3),
            reader.IsDBNull(4) ? null : reader.GetInt32(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6));
    }

    private sealed record MainBatchRows(
        IReadOnlyList<object?[]> Headers,
        IReadOnlyList<object?[]> Details,
        IReadOnlyList<object?[]> Logs);

    private sealed record ArchiveMetaRow(
        string? VolumeMonth,
        int? SchemaVersion,
        string? SealedAt,
        int? RowCountOrder,
        int? RowCountDetail,
        string? Checksum,
        string? KdsVersion);
}

/// <summary>
/// 归档只读查询会话的加法能力（<see cref="ArchiveQuerySession"/> 接口外的读取原语；设计与卡 4 收口）：
/// <c>Archive/Query</c> 的按单明细、导出流式明细/订单头、以及只读安全探针（B22）。
/// <para>
/// 由 <c>SqliteArchiveQuerySession</c> 实现（卡 1 定型的 <see cref="ArchiveQuerySession"/> 抽象不改签名），
/// 业务层用 <c>session is IArchiveReadExtras</c> 探测；所有方法都在 <c>Mode=ReadOnly</c> 连接上执行，且禁止无过滤全卷扫描。
/// </para>
/// </summary>
public interface IArchiveReadExtras
{
    /// <summary>按订单 ID 取卷内该单全部明细（<c>WHERE d.OrderId = @id</c>，走 <c>IX_Archive_Detail_Order</c>；含 <c>IsDeleted=1</c> 行，归档保真）。</summary>
    /// <param name="volumeMonth">已挂载的卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="orderId">订单 ID。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>明细行（<c>LineNo ASC, DetailId ASC</c>）。</returns>
    Task<IReadOnlyList<ArchiveDetailRow>> QueryDetailsByOrderIdAsync(string volumeMonth, Guid orderId, CancellationToken ct);

    /// <summary>流式读营业日区间内明细（升序：<c>BusinessDate, PosOrderNo, LineNo, DetailId</c>；走 <c>IX_Archive_Detail_Time</c>；导出用）。</summary>
    /// <param name="volumeMonth">已挂载的卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="from">营业日起（含）。</param>
    /// <param name="to">营业日止（含）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>明细行流。</returns>
    IAsyncEnumerable<ArchiveDetailRow> StreamDetailsAscAsync(string volumeMonth, DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>流式读营业日区间内订单头全 25 列（升序：<c>BusinessDate, PosOrderNo, OrderId</c>；NDJSON 导出用）。</summary>
    /// <param name="volumeMonth">已挂载的卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="from">营业日起（含）。</param>
    /// <param name="to">营业日止（含）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>列名 → 规范 CLR 值（顺序 = <see cref="ArchiveChecksum.OrderHeaderColumns"/>）。</returns>
    IAsyncEnumerable<IReadOnlyDictionary<string, object?>> StreamOrderHeadersAsync(string volumeMonth, DateOnly from, DateOnly to, CancellationToken ct);

    /// <summary>
    /// 在只读连接上执行一条非查询 SQL（只读安全探针 / B22）：连接以 <c>Mode=ReadOnly</c> 打开，
    /// 任何 INSERT/UPDATE/DDL 由 SQLite 自然抛 <c>SqliteException</c>（<c>SQLITE_READONLY</c>=8），本类不包装、不重试。
    /// </summary>
    /// <param name="sql">要执行的 SQL（无参数）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>影响行数（只读连接上写语句不会返回正常值）。</returns>
    Task<int> ExecuteNonQueryAsync(string sql, CancellationToken ct);
}

/// <summary>
/// SQLite 卷只读查询会话（设计 §4.2 / §7.1 / D13）：每卷一条 <c>Mode=ReadOnly</c> 连接（≤ 3 卷，<c>Pooling=False</c>），
/// <see cref="DisposeAsync"/> 立即关闭全部连接；**不在主库连接上 ATTACH**。
/// <para>卡 2 提供只读会话骨架与卷读查询原语；卡 4 补 <see cref="IArchiveReadExtras"/>（按单明细 / 导出流式 / 只读探针）供三端点接入。</para>
/// </summary>
public sealed class SqliteArchiveQuerySession : ArchiveQuerySession, IArchiveReadExtras
{
    private readonly IReadOnlyList<string> _months;
    private readonly Dictionary<string, SqliteConnection> _connections;
    private bool _disposed;

    internal SqliteArchiveQuerySession(IReadOnlyList<string> months, Dictionary<string, SqliteConnection> connections)
    {
        _months = months;
        _connections = connections;
    }

    public override IReadOnlyList<string> Months => _months;

    public override async Task<ArchiveCounts> CountByBusinessDateAsync(
        DateOnly from,
        DateOnly to,
        ArchiveDetailFilter filter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        EnsureNotDisposed();

        var detailCount = 0;
        var headerCount = 0;
        foreach (var month in _months.Distinct(StringComparer.Ordinal))
        {
            await using var command = _connections[month].CreateCommand();
            var sql = new StringBuilder(
                "SELECT COUNT(*), COUNT(DISTINCT d.\"OrderId\") FROM \"OrderDetail\" d INNER JOIN \"OrderHeader\" h ON h.\"OrderId\" = d.\"OrderId\"");
            AppendDetailFilter(sql, command, from, to, filter);
            sql.Append(';');
            command.CommandText = sql.ToString();

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                detailCount += reader.GetInt32(0);
                headerCount += reader.GetInt32(1);
            }
        }

        return new ArchiveCounts(headerCount, detailCount);
    }

    public override async Task<ArchiveDetailSummary> SumByBusinessDateAsync(
        DateOnly from,
        DateOnly to,
        ArchiveDetailFilter filter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        EnsureNotDisposed();

        var qtyColumn = string.Equals(filter.Type, "Cancel", StringComparison.OrdinalIgnoreCase)
            ? "CancelledQty"
            : string.Equals(filter.Type, "Void", StringComparison.OrdinalIgnoreCase)
                ? "VoidQty"
                : "Qty";

        var count = 0;
        var qty = 0m;
        decimal? amount = null;
        var amountCount = 0;

        foreach (var month in _months.Distinct(StringComparer.Ordinal))
        {
            await using var command = _connections[month].CreateCommand();
            var sql = new StringBuilder(
                $"SELECT COUNT(*), COALESCE(SUM(d.\"{qtyColumn}\"), 0), SUM(d.\"Amount\"), COUNT(d.\"Amount\") FROM \"OrderDetail\" d INNER JOIN \"OrderHeader\" h ON h.\"OrderId\" = d.\"OrderId\"");
            AppendDetailFilter(sql, command, from, to, filter);
            sql.Append(';');
            command.CommandText = sql.ToString();

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                count += reader.GetInt32(0);
                qty += Convert.ToDecimal(reader.GetValue(1), CultureInfo.InvariantCulture);
                if (!reader.IsDBNull(2))
                {
                    amount = (amount ?? 0m) + Convert.ToDecimal(reader.GetValue(2), CultureInfo.InvariantCulture);
                }

                amountCount += reader.GetInt32(3);
            }
        }

        return new ArchiveDetailSummary(count, qty, amountCount == 0 ? null : amount, amountCount);
    }

    public override async Task<IReadOnlyList<ArchiveOrderRow>> QueryOrdersAsync(ArchiveQueryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureNotDisposed();
        if (!_connections.TryGetValue(request.VolumeMonth, out var connection))
        {
            throw new ArgumentException($"卷未挂载：{request.VolumeMonth}", nameof(request));
        }

        // 禁全卷扫描（设计 §7.5 ④ / B23）：按单号查可不带日期区间（走 IX_Archive_Order_No）；否则必须带营业日区间。
        var hasDateRange = !(request.FromBusinessDate == default && request.ToBusinessDate == default);
        var hasPosOrderNo = !string.IsNullOrWhiteSpace(request.PosOrderNo);
        if (!hasDateRange && !hasPosOrderNo)
        {
            throw new ArgumentException("卷查询必须带 PosOrderNo 或营业日区间（禁止全卷扫描）", nameof(request));
        }

        await using var command = connection.CreateCommand();
        command.CommandText = SqliteArchiveStore.BuildOrdersQuerySql(hasDateRange, hasPosOrderNo, request.Limit > 0);
        if (hasDateRange)
        {
            command.Parameters.AddWithValue("$from", request.FromBusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("$to", request.ToBusinessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        }

        if (hasPosOrderNo)
        {
            command.Parameters.AddWithValue("$posOrderNo", request.PosOrderNo);
        }

        if (request.Limit > 0)
        {
            command.Parameters.AddWithValue("$limit", request.Limit);
        }

        var rows = new List<ArchiveOrderRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new ArchiveOrderRow(
                Guid.Parse(Text(reader, 0)!),
                Text(reader, 1)!,
                Text(reader, 2),
                NullableInt(reader, 3),
                Text(reader, 4),
                Time(reader, 5),
                Time(reader, 6),
                Date(reader, 7),
                Text(reader, 8),
                Text(reader, 9),
                reader.IsDBNull(10) ? 0 : Convert.ToInt32(reader.GetValue(10), CultureInfo.InvariantCulture),
                Text(reader, 11),
                Text(reader, 12),
                Time(reader, 13),
                reader.IsDBNull(14) ? 0 : Convert.ToInt32(reader.GetValue(14), CultureInfo.InvariantCulture),
                reader.IsDBNull(15) ? 0m : Convert.ToDecimal(reader.GetValue(15), CultureInfo.InvariantCulture)));
        }

        return rows;
    }

    public override async Task<IReadOnlyList<ArchiveDetailRow>> QueryDetailsAsync(ArchiveDetailQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(query.Filter);
        EnsureNotDisposed();

        var take = query.Take <= 0 ? 0 : query.Take;
        if (take <= 0)
        {
            return [];
        }

        var perVolumeLimit = query.Skip + take;
        var merged = new List<ArchiveDetailRow>();
        foreach (var month in _months.Distinct(StringComparer.Ordinal))
        {
            merged.AddRange(await QueryDetailsOnVolumeAsync(_connections[month], query, perVolumeLimit, ct).ConfigureAwait(false));
        }

        return merged
            .OrderByDescending(row => row.BusinessDate)
            .ThenBy(row => row.PosOrderNo, StringComparer.Ordinal)
            .ThenBy(row => row.LineNo)
            .ThenBy(row => row.DetailId.ToString("D"), StringComparer.Ordinal)
            .Skip(query.Skip)
            .Take(take)
            .ToList();
    }

    public override async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var connection in _connections.Values)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }

        _connections.Clear();
    }

    // ── IArchiveReadExtras（卡 4：按单明细 / 导出流式 / 只读探针）───────────────────────────

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArchiveDetailRow>> QueryDetailsByOrderIdAsync(string volumeMonth, Guid orderId, CancellationToken ct)
    {
        EnsureNotDisposed();
        if (!_connections.TryGetValue(volumeMonth, out var connection))
        {
            throw new ArgumentException($"卷未挂载：{volumeMonth}", nameof(volumeMonth));
        }

        await using var command = connection.CreateCommand();
        command.CommandText = SqliteArchiveStore.DetailsByOrderIdSql;
        // 卷内 Guid 由 Microsoft.Data.Sqlite 存大写 "D" 文本（与主库同口径），参数须同形才能命中 IX_Archive_Detail_Order。
        command.Parameters.AddWithValue("$orderId", orderId.ToString("D").ToUpperInvariant());
        return await ReadDetailRowsAsync(command, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ArchiveDetailRow> StreamDetailsAscAsync(
        string volumeMonth,
        DateOnly from,
        DateOnly to,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        EnsureNotDisposed();
        if (!_connections.TryGetValue(volumeMonth, out var connection))
        {
            throw new ArgumentException($"卷未挂载：{volumeMonth}", nameof(volumeMonth));
        }

        await using var command = connection.CreateCommand();
        command.CommandText = SqliteArchiveStore.DetailsAscSql;
        command.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            yield return ReadDetailRow(reader);
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<IReadOnlyDictionary<string, object?>> StreamOrderHeadersAsync(
        string volumeMonth,
        DateOnly from,
        DateOnly to,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        EnsureNotDisposed();
        if (!_connections.TryGetValue(volumeMonth, out var connection))
        {
            throw new ArgumentException($"卷未挂载：{volumeMonth}", nameof(volumeMonth));
        }

        var columns = ArchiveChecksum.OrderHeaderColumns;
        var propertyTypes = SqliteArchiveStore.ResolvePropertyTypes<OrderHeader>(columns);
        await using var command = connection.CreateCommand();
        command.CommandText = SqliteArchiveStore.OrderHeadersAscSql;
        command.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var values = new Dictionary<string, object?>(columns.Count, StringComparer.Ordinal);
            for (var index = 0; index < columns.Count; index++)
            {
                values[columns[index]] = SqliteArchiveStore.ToCanonicalValue(
                    propertyTypes[index],
                    reader.IsDBNull(index) ? null : reader.GetValue(index));
            }

            yield return values;
        }
    }

    /// <inheritdoc />
    public async Task<int> ExecuteNonQueryAsync(string sql, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        EnsureNotDisposed();
        var first = _connections.Values.FirstOrDefault()
            ?? throw new InvalidOperationException("只读会话未挂载任何卷");
        await using var command = first.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ArchiveDetailRow>> QueryDetailsOnVolumeAsync(
        SqliteConnection connection,
        ArchiveDetailQuery query,
        int limit,
        CancellationToken ct)
    {
        var sql = new StringBuilder("SELECT " + SqliteArchiveStore.DetailSelectColumnsSql
            + " FROM \"OrderDetail\" d INNER JOIN \"OrderHeader\" h ON h.\"OrderId\" = d.\"OrderId\"");

        await using var command = connection.CreateCommand();
        AppendDetailFilter(sql, command, query.FromBusinessDate, query.ToBusinessDate, query.Filter);
        sql.Append(" ORDER BY d.\"BusinessDate\" DESC, h.\"PosOrderNo\" ASC, d.\"LineNo\" ASC, d.\"DetailId\" ASC LIMIT $limit;");
        command.CommandText = sql.ToString();
        command.Parameters.AddWithValue("$limit", limit);
        return await ReadDetailRowsAsync(command, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ArchiveDetailRow>> ReadDetailRowsAsync(SqliteCommand command, CancellationToken ct)
    {
        var rows = new List<ArchiveDetailRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadDetailRow(reader));
        }

        return rows;
    }

    private static ArchiveDetailRow ReadDetailRow(SqliteDataReader reader)
    {
        return new ArchiveDetailRow(
            Guid.Parse(Text(reader, 0)!),
            Guid.Parse(Text(reader, 1)!),
            Text(reader, 2)!,
            reader.IsDBNull(3) ? 0 : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
            reader.IsDBNull(4) ? null : Guid.Parse(Text(reader, 4)!),
            Text(reader, 5)!,
            Text(reader, 6),
            Text(reader, 7),
            Text(reader, 8),
            reader.IsDBNull(9) ? 0m : Convert.ToDecimal(reader.GetValue(9), CultureInfo.InvariantCulture),
            reader.IsDBNull(10) ? 0m : Convert.ToDecimal(reader.GetValue(10), CultureInfo.InvariantCulture),
            reader.IsDBNull(11) ? 0m : Convert.ToDecimal(reader.GetValue(11), CultureInfo.InvariantCulture),
            reader.IsDBNull(12) ? 0m : Convert.ToDecimal(reader.GetValue(12), CultureInfo.InvariantCulture),
            reader.IsDBNull(13) ? 0m : Convert.ToDecimal(reader.GetValue(13), CultureInfo.InvariantCulture),
            Text(reader, 14)!,
            Text(reader, 15),
            Text(reader, 16),
            Bool(reader, 17),
            reader.IsDBNull(18) ? 0m : Convert.ToDecimal(reader.GetValue(18), CultureInfo.InvariantCulture),
            Bool(reader, 19),
            Bool(reader, 20),
            reader.IsDBNull(21) ? 0 : Convert.ToInt32(reader.GetValue(21), CultureInfo.InvariantCulture),
            Bool(reader, 22),
            reader.IsDBNull(23) ? 0 : Convert.ToInt32(reader.GetValue(23), CultureInfo.InvariantCulture),
            NullableInt(reader, 24),
            NullableInt(reader, 25),
            Time(reader, 26),
            Time(reader, 27),
            Time(reader, 28),
            Text(reader, 29),
            Text(reader, 30),
            Time(reader, 31),
            NullableInt(reader, 32),
            Text(reader, 33),
            Text(reader, 34),
            Time(reader, 35),
            Text(reader, 36),
            Date(reader, 37),
            Text(reader, 38),
            Text(reader, 39),
            Text(reader, 40),
            NullableDecimal(reader, 41),
            NullableDecimal(reader, 42),
            NullableInt(reader, 43),
            Bool(reader, 44),
            reader.IsDBNull(45) ? 0 : Convert.ToInt32(reader.GetValue(45), CultureInfo.InvariantCulture),
            reader.IsDBNull(46) ? 0 : Convert.ToInt32(reader.GetValue(46), CultureInfo.InvariantCulture),
            Bool(reader, 47));
    }

    private static void AppendDetailFilter(
        StringBuilder sql,
        SqliteCommand command,
        DateOnly from,
        DateOnly to,
        ArchiveDetailFilter filter)
    {
        sql.Append(" WHERE d.\"BusinessDate\" >= $from AND d.\"BusinessDate\" <= $to");
        command.Parameters.AddWithValue("$from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

        var type = filter.Type ?? "All";
        if (string.Equals(type, "Cancel", StringComparison.OrdinalIgnoreCase))
        {
            sql.Append(" AND d.\"CancelAt\" IS NOT NULL");
        }
        else if (string.Equals(type, "Remind", StringComparison.OrdinalIgnoreCase))
        {
            sql.Append(" AND d.\"RemindAt\" IS NOT NULL");
        }
        else if (string.Equals(type, "Timeout", StringComparison.OrdinalIgnoreCase))
        {
            sql.Append(" AND d.\"IsTimeout\" <> 0");
        }
        else if (string.Equals(type, "Void", StringComparison.OrdinalIgnoreCase))
        {
            sql.Append(" AND d.\"VoidAt\" IS NOT NULL");
        }

        if (!string.IsNullOrWhiteSpace(filter.MealPeriod))
        {
            sql.Append(" AND d.\"MealPeriod\" = $mealPeriod");
            command.Parameters.AddWithValue("$mealPeriod", filter.MealPeriod);
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            sql.Append(" AND d.\"DishName\" LIKE $keyword ESCAPE '\\'");
            var escaped = filter.Keyword
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
            command.Parameters.AddWithValue("$keyword", $"%{escaped}%");
        }
    }

    private void EnsureNotDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SqliteArchiveQuerySession));
        }
    }

    private static string? Text(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static int? NullableInt(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static decimal? NullableDecimal(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToDecimal(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static bool Bool(SqliteDataReader reader, int ordinal)
        => !reader.IsDBNull(ordinal) && Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture) != 0;

    private static DateTimeOffset? Time(SqliteDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal)
            ? null
            : DateTimeOffset.Parse(Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture);

    private static DateOnly Date(SqliteDataReader reader, int ordinal)
        => DateOnly.Parse(Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture);
}
