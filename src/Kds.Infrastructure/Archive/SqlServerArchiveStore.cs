namespace Kds.Infrastructure.Archive;

using System.Data;
using System.Globalization;
using System.Reflection;
using System.Text;
using Kds.Core.Archive;
using Kds.Core.Domain;
using Kds.Core.Ports;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.Data.SqlClient;

/// <summary>
/// 卷存储能力探测（<see cref="IArchiveStore"/> 接口外的加法能力；设计 <c>docs/Design/archive-businessday-logs.md</c> §5.4）：
/// <c>MoveBatchAsync</c> 是否已在同一连接同一事务内完成「写卷 + 校验 + 删主库明细」（SQL Server 同实例跨库原子）。
/// <para>
/// 实现该接口且 <see cref="DeletesMainRowsOnMove"/> = <see langword="true"/> 时，<c>ArchiveMoveService</c> 不再对主库明细发 EF <c>ExecuteDeleteAsync</c>
/// （否则会 0 行命中导致误报 <c>ARCHIVE_ROW_MISMATCH</c>），仍继续推进 <c>ArchiveVolume</c> 水位与行数（审计/断点一致）。
/// </para>
/// </summary>
public interface IArchiveCrossDatabaseMoveStore
{
    /// <summary><see cref="IArchiveStore.MoveBatchAsync"/> 是否已在卷事务内删除主库 <c>OrderDetail</c> 行。</summary>
    bool DeletesMainRowsOnMove { get; }
}

/// <summary>
/// SQL Server 归档卷存储（设计 §3.2 / §4 / §5.4 / §11.3 / C17）：归档卷 = 同实例独立数据库 <c>KdsArchive_{yyyy}_{MM}</c>。
/// <para>
/// 卷内 4 表（<c>ArchiveMeta</c> + <c>OrderHeader</c> + <c>OrderDetail</c> + <c>OperationLog</c>）列定义 = 主库 SQL Server DDL 原样（仅主键，不复制外键/业务索引），
/// 一切访问走三部分名 <c>[KdsArchive_yyyy_MM].[dbo].[表名]</c>；<c>ArchiveVolume.FileName = FilePath = 库名</c>（C17）。
/// </para>
/// <para>
/// 写路径（§5.4）：<see cref="MoveBatchAsync"/> 在**同一连接同一事务**内读主库待迁移行 → 写归档库（<c>INSERT … SELECT … WHERE NOT EXISTS</c>，不用 <c>MERGE</c>，主键幂等）
/// → 校验行数 → <c>DELETE</c> 主库 <c>OrderDetail</c> → 提交（同实例跨库原子）；<c>ArchiveMoveService</c> 据
/// <see cref="IArchiveCrossDatabaseMoveStore"/> 跳过自己的 EF 删除，仍推进水位。
/// </para>
/// <para>
/// 封卷（§6.2）：4 个与 SQLite 同名的 <c>IX_Archive_*</c> 索引（<c>sys.indexes</c> 判存在，幂等）→ <c>UPDATE STATISTICS</c> →
/// <c>DBCC CHECKDB({库名}) WITH NO_INFOMSGS</c> 无错误行 → Checksum（与 SQLite 共用 <see cref="ArchiveChecksum"/>）→ <c>ArchiveMeta</c> UPSERT（无 VACUUM）；
/// <c>SizeBytes</c> = <c>sys.database_files</c> 数据文件字节（<c>SUM(size) * 8 * 1024 WHERE type = 0</c>）。
/// </para>
/// <para>
/// 只读（§5.4）：只读会话连接串带 <c>ApplicationIntent=ReadOnly</c>（设计与 PRD 口径：运行账号对归档库只授 <c>db_datareader</c>，
/// SQL Server 不像 SQLite <c>Mode=ReadOnly</c> 那样由引擎强制拒写）；查询 SQL 全部走三部分名 + <c>OFFSET … ROWS FETCH NEXT … ROWS ONLY</c>（§11.3）。
/// </para>
/// </summary>
public sealed class SqlServerArchiveStore : IArchiveStore, IArchiveVolumeStoreProbe, IArchiveCrossDatabaseMoveStore
{
    /// <summary>卷引擎标识（写 <c>ArchiveVolume.Engine</c>）。</summary>
    public const string EngineSqlServer = "SqlServer";

    /// <summary>归档库名前缀（C17 / §3.2）：<c>KdsArchive_{yyyy}_{MM}</c>。</summary>
    public const string DatabasePrefix = "KdsArchive_";

    /// <summary>卷内默认架构（三部分名第二段）。</summary>
    public const string SchemaName = "dbo";

    /// <summary>封卷索引名：订单头营业日+完成时间（与 SQLite 同名，B45 对齐）。</summary>
    public const string OrderTimeIndexName = "IX_Archive_Order_Time";

    /// <summary>封卷索引名：订单头 POS 单号（与 SQLite 同名，B45 对齐）。</summary>
    public const string OrderNoIndexName = "IX_Archive_Order_No";

    /// <summary>封卷索引名：明细按订单（与 SQLite 同名，B45 对齐）。</summary>
    public const string DetailOrderIndexName = "IX_Archive_Detail_Order";

    /// <summary>封卷索引名：明细营业日+明细 ID（与 SQLite 同名，B45 对齐）。</summary>
    public const string DetailTimeIndexName = "IX_Archive_Detail_Time";

    /// <summary>封卷 4 索引名（顺序与 <see cref="SqliteArchiveStore.SealIndexesSql"/> 一致）。</summary>
    public static readonly IReadOnlyList<string> SealIndexNames =
    [
        OrderTimeIndexName,
        OrderNoIndexName,
        DetailOrderIndexName,
        DetailTimeIndexName,
    ];

    /// <summary><c>OperationLog</c> 列序（29 列 = 主库 DDL 列序；与 <see cref="SqliteArchiveStore.OperationLogColumns"/> 同源）。</summary>
    public static readonly IReadOnlyList<string> OperationLogColumns = SqliteArchiveStore.OperationLogColumns;

    /// <summary>卷内 <c>ArchiveMeta</c> 建表（卷独有，单行；<c>VolumeMonth</c> 主键保证幂等）。</summary>
    public const string ArchiveMetaSchemaSql = """
IF OBJECT_ID(N'[dbo].[ArchiveMeta]', N'U') IS NULL
CREATE TABLE [dbo].[ArchiveMeta] (
    [VolumeMonth]    nvarchar(7)      NOT NULL CONSTRAINT [PK_ArchiveMeta] PRIMARY KEY,
    [SchemaVersion]  int              NOT NULL,
    [SealedAt]       datetimeoffset   NULL,
    [RowCountOrder]  int              NULL,
    [RowCountDetail] int              NULL,
    [Checksum]       nvarchar(128)    NULL,
    [KdsVersion]     nvarchar(64)     NULL
);
""";

    /// <summary>
    /// 卷内三表建表 SQL（列定义 = <c>docs/Prd/KDS-DDL-SqlServer.sql</c> 三表原样，仅保留 PRIMARY KEY；
    /// 不复制 <c>FK_OrderDetail_Order</c> 外键与主库业务索引，避免写入期维护成本）。
    /// </summary>
    public const string SchemaSql = """
IF OBJECT_ID(N'[dbo].[OrderHeader]', N'U') IS NULL
CREATE TABLE [dbo].[OrderHeader] (
    [OrderId]                         uniqueidentifier NOT NULL CONSTRAINT [PK_OrderHeader] PRIMARY KEY,
    [StoreId]                         uniqueidentifier NOT NULL,
    [PosOrderNo]                      nvarchar(64)     NOT NULL,
    [OrderType]                       nvarchar(16)     NOT NULL CONSTRAINT [DF_OrderHeader_Ot] DEFAULT N'DineIn',
    [GuestCount]                      int              NULL,
    [TableUids]                       nvarchar(max)    NULL,
    [PosSource]                       nvarchar(64)     NULL,
    [IsSharedTable]                   bit              NOT NULL CONSTRAINT [DF_OrderHeader_Ist] DEFAULT 0,
    [IsHeld]                          bit              NOT NULL CONSTRAINT [DF_OrderHeader_Ih] DEFAULT 0,
    [OrderCreateTime]                 datetimeoffset   NOT NULL,
    [ReceivedAt]                      datetimeoffset   NOT NULL,
    [CompletedAt]                     datetimeoffset   NULL,
    [BusinessDate]                    date             NOT NULL,
    [MealPeriod]                      nvarchar(16)     NULL,
    [Remark]                          nvarchar(max)    NULL,
    [NoticeName]                      nvarchar(200)    NULL,
    [NoticeAt]                        datetimeoffset   NULL,
    [OrderStatus]                     nvarchar(32)     NOT NULL CONSTRAINT [DF_OrderHeader_Os] DEFAULT N'Normal',
    [Version]                         int              NOT NULL CONSTRAINT [DF_OrderHeader_V] DEFAULT 0,
    [HqUploadedAt]                    datetimeoffset   NULL,
    [CreatedAt]                       datetimeoffset   NOT NULL,
    [CreatedBy]                       nvarchar(64)     NULL,
    [UpdatedAt]                       datetimeoffset   NOT NULL,
    [UpdatedBy]                       nvarchar(64)     NULL,
    [IsDeleted]                       bit              NOT NULL CONSTRAINT [DF_OrderHeader_Del] DEFAULT 0
);

IF OBJECT_ID(N'[dbo].[OrderDetail]', N'U') IS NULL
CREATE TABLE [dbo].[OrderDetail] (
    [DetailId]                        uniqueidentifier NOT NULL CONSTRAINT [PK_OrderDetail] PRIMARY KEY,
    [OrderId]                         uniqueidentifier NOT NULL,
    [TableId]                         uniqueidentifier NOT NULL,
    [LineNo]                          int              NOT NULL,
    [DishItemId]                      uniqueidentifier NULL,
    [DishName]                        nvarchar(200)    NOT NULL,
    [Spec]                            nvarchar(100)    NULL,
    [Taste]                           nvarchar(200)    NULL,
    [Method]                          nvarchar(200)    NULL,
    [Qty]                             decimal(18,3)    NOT NULL CONSTRAINT [DF_OrderDetail_Qty] DEFAULT 1,
    [CompletedQty]                    decimal(18,3)    NOT NULL CONSTRAINT [DF_OrderDetail_Cq] DEFAULT 0,
    [CancelledQty]                    decimal(18,3)    NOT NULL CONSTRAINT [DF_OrderDetail_Ccq] DEFAULT 0,
    [QtyStepSnapshot]                 decimal(18,3)    NOT NULL CONSTRAINT [DF_OrderDetail_Qss] DEFAULT 1,
    [Unit]                            nvarchar(16)     NOT NULL CONSTRAINT [DF_OrderDetail_Unit] DEFAULT N'份',
    [TableNo]                         nvarchar(64)     NULL,
    [TableSortOrder]                  int              NULL,
    [IsGift]                          bit              NOT NULL CONSTRAINT [DF_OrderDetail_Ig] DEFAULT 0,
    [GiftQty]                         decimal(18,3)    NOT NULL CONSTRAINT [DF_OrderDetail_Gq] DEFAULT 0,
    [IsCancel]                        bit              NOT NULL CONSTRAINT [DF_OrderDetail_Ic] DEFAULT 0,
    [IsRush]                          bit              NOT NULL CONSTRAINT [DF_OrderDetail_Ir] DEFAULT 0,
    [IsRemind]                        bit              NOT NULL CONSTRAINT [DF_OrderDetail_Irem] DEFAULT 0,
    [IsAdded]                         bit              NOT NULL CONSTRAINT [DF_OrderDetail_Ia] DEFAULT 0,
    [IsHold]                          bit              NOT NULL CONSTRAINT [DF_OrderDetail_Iho] DEFAULT 0,
    [IsFire]                          bit              NOT NULL CONSTRAINT [DF_OrderDetail_If] DEFAULT 0,
    [SpecialFlags]                    nvarchar(max)    NULL,
    [NoticeName]                      nvarchar(200)    NULL,
    [NoticeAt]                        datetimeoffset   NULL,
    [IsComboItem]                     bit              NOT NULL CONSTRAINT [DF_OrderDetail_Ici] DEFAULT 0,
    [ComboNo]                         nvarchar(64)     NULL,
    [ComboName]                       nvarchar(200)    NULL,
    [ComboSeq]                        int              NULL,
    [ComboItemTotal]                  int              NULL,
    [WaiterName]                      nvarchar(64)     NULL,
    [UnitPrice]                       decimal(18,4)    NULL,
    [Amount]                          decimal(18,4)    NULL,
    [RemindCount]                     int              NOT NULL CONSTRAINT [DF_OrderDetail_Rc] DEFAULT 0,
    [RemindAt]                        datetimeoffset   NULL,
    [RemindBy]                        nvarchar(64)     NULL,
    [CancelAt]                        datetimeoffset   NULL,
    [CancelBy]                        nvarchar(64)     NULL,
    [CancelReason]                    nvarchar(200)    NULL,
    [VoidQty]                         decimal(18,3)    NOT NULL CONSTRAINT [DF_OrderDetail_Vq] DEFAULT 0,
    [VoidReasonCode]                  int              NULL,
    [VoidRemark]                      nvarchar(200)    NULL,
    [VoidAt]                          datetimeoffset   NULL,
    [VoidBy]                          nvarchar(64)     NULL,
    [WorkflowStage]                   nvarchar(16)     NOT NULL CONSTRAINT [DF_OrderDetail_Ws] DEFAULT N'Pending',
    [StageStatus]                     nvarchar(16)     NOT NULL CONSTRAINT [DF_OrderDetail_Ss] DEFAULT N'Waiting',
    [StagePathSnapshot]               nvarchar(50)     NOT NULL CONSTRAINT [DF_OrderDetail_Sps] DEFAULT N'Prep,Cook,Expo',
    [StageStandardSeconds]            nvarchar(max)    NULL,
    [StageBeginTime]                  datetimeoffset   NULL,
    [StageCompleteTime]               datetimeoffset   NULL,
    [StageElapsedSeconds]             int              NULL,
    [StatusUpdatedAt]                 datetimeoffset   NOT NULL,
    [LastBumpStage]                   nvarchar(16)     NULL,
    [LastBumpTerminalId]              uniqueidentifier NULL,
    [LastBumpOperator]                nvarchar(64)     NULL,
    [LastBumpAt]                      datetimeoffset   NULL,
    [CurrentStationId]                uniqueidentifier NULL,
    [SkippedStages]                   nvarchar(50)     NULL,
    [NotifyState]                     int              NOT NULL CONSTRAINT [DF_OrderDetail_Ns] DEFAULT 0,
    [NotifyFlags]                     int              NOT NULL CONSTRAINT [DF_OrderDetail_Nf] DEFAULT 0,
    [FirstFireAt]                     datetimeoffset   NULL,
    [LastFireAt]                      datetimeoffset   NULL,
    [HoldCount]                       int              NOT NULL CONSTRAINT [DF_OrderDetail_Hc] DEFAULT 0,
    [HoldAccumSeconds]                int              NOT NULL CONSTRAINT [DF_OrderDetail_Has] DEFAULT 0,
    [TotalWaitBeginTime]              datetimeoffset   NOT NULL,
    [TotalTimeoutSeconds]             int              NOT NULL,
    [TotalTimeoutSource]              nvarchar(16)     NOT NULL CONSTRAINT [DF_OrderDetail_Tts] DEFAULT N'Store',
    [ProducedAt]                      datetimeoffset   NULL,
    [ProducedSeconds]                 int              NULL,
    [IsTimeout]                       bit              NOT NULL CONSTRAINT [DF_OrderDetail_Ito] DEFAULT 0,
    [TimeoutSeconds]                  int              NULL,
    [BusinessDate]                    date             NOT NULL,
    [MealPeriod]                      nvarchar(16)     NULL,
    [IsCrossDay]                      bit              NOT NULL CONSTRAINT [DF_OrderDetail_Icd] DEFAULT 0,
    [CrossDayDays]                    int              NOT NULL CONSTRAINT [DF_OrderDetail_Cdd] DEFAULT 0,
    [ClosedAt]                        datetimeoffset   NULL,
    [ClosedReason]                    nvarchar(200)    NULL,
    [Version]                         int              NOT NULL CONSTRAINT [DF_OrderDetail_V] DEFAULT 0,
    [CreatedAt]                       datetimeoffset   NOT NULL,
    [CreatedBy]                       nvarchar(64)     NULL,
    [UpdatedAt]                       datetimeoffset   NOT NULL,
    [UpdatedBy]                       nvarchar(64)     NULL,
    [IsDeleted]                       bit              NOT NULL CONSTRAINT [DF_OrderDetail_Del] DEFAULT 0
);

IF OBJECT_ID(N'[dbo].[OperationLog]', N'U') IS NULL
CREATE TABLE [dbo].[OperationLog] (
    [Uid]                             uniqueidentifier NOT NULL CONSTRAINT [PK_OperationLog] PRIMARY KEY,
    [StoreId]                         uniqueidentifier NOT NULL,
    [TerminalId]                      uniqueidentifier NULL,
    [OperatorName]                    nvarchar(64)     NULL,
    [Action]                          nvarchar(32)     NOT NULL,
    [OrderId]                         uniqueidentifier NULL,
    [DetailId]                        uniqueidentifier NULL,
    [Stage]                           nvarchar(16)     NULL,
    [FromStage]                       nvarchar(16)     NULL,
    [ToStage]                         nvarchar(16)     NULL,
    [FromStatus]                      nvarchar(16)     NULL,
    [ToStatus]                        nvarchar(16)     NULL,
    [Qty]                             decimal(18,3)    NULL,
    [VersionAt]                       int              NULL,
    [IsUndoable]                      bit              NOT NULL CONSTRAINT [DF_OperationLog_Iu] DEFAULT 0,
    [RevertedAt]                      datetimeoffset   NULL,
    [RevertedBy]                      nvarchar(64)     NULL,
    [BatchUid]                        uniqueidentifier NULL,
    [RedoOfOperationUid]              uniqueidentifier NULL,
    [RedoAt]                          datetimeoffset   NULL,
    [ClientEventId]                   uniqueidentifier NULL,
    [BeforeState]                     nvarchar(200)    NULL,
    [AfterState]                      nvarchar(200)    NULL,
    [Result]                          nvarchar(16)     NOT NULL CONSTRAINT [DF_OperationLog_Res] DEFAULT N'Success',
    [Remark]                          nvarchar(max)    NULL,
    [WarningCodes]                    nvarchar(200)    NULL,
    [BusinessDate]                    date             NULL,
    [OccurredAt]                      datetimeoffset   NOT NULL,
    [CreatedAt]                       datetimeoffset   NOT NULL
);
""";

    /// <summary>
    /// 封卷索引（设计 §3.2 / §6.2 步 2–3）：4 条与 SQLite 同名 <c>IX_Archive_*</c>（<c>sys.indexes</c> 判存在，幂等）+
    /// <c>UPDATE STATISTICS</c>（等价 SQLite <c>ANALYZE</c>；SQL Server 无 VACUUM）。
    /// </summary>
    public const string SealIndexesSql = """
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Archive_Order_Time' AND object_id = OBJECT_ID(N'[dbo].[OrderHeader]'))
    CREATE INDEX [IX_Archive_Order_Time] ON [dbo].[OrderHeader] ([BusinessDate], [CompletedAt]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Archive_Order_No' AND object_id = OBJECT_ID(N'[dbo].[OrderHeader]'))
    CREATE INDEX [IX_Archive_Order_No] ON [dbo].[OrderHeader] ([PosOrderNo]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Archive_Detail_Order' AND object_id = OBJECT_ID(N'[dbo].[OrderDetail]'))
    CREATE INDEX [IX_Archive_Detail_Order] ON [dbo].[OrderDetail] ([OrderId]);
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_Archive_Detail_Time' AND object_id = OBJECT_ID(N'[dbo].[OrderDetail]'))
    CREATE INDEX [IX_Archive_Detail_Time] ON [dbo].[OrderDetail] ([BusinessDate], [DetailId]);
UPDATE STATISTICS [dbo].[OrderHeader];
UPDATE STATISTICS [dbo].[OrderDetail];
""";

    /// <summary>
    /// 卷内 <c>OrderDetail</c> 只读投影列（列序 = <see cref="ArchiveDetailRow"/> 构造序；与 SQLite 同口径，标识符换 <c>[]</c>）。
    /// </summary>
    public const string DetailSelectColumnsSql =
        "d.[DetailId], d.[OrderId], h.[PosOrderNo], d.[LineNo], d.[DishItemId], d.[DishName], d.[Spec], d.[Taste], "
        + "d.[Method], d.[Qty], d.[CompletedQty], d.[CancelledQty], d.[VoidQty], d.[QtyStepSnapshot], d.[Unit], "
        + "d.[WorkflowStage], d.[StageStatus], d.[IsGift], d.[GiftQty], d.[IsRush], d.[IsRemind], d.[RemindCount], "
        + "d.[IsTimeout], d.[TotalTimeoutSeconds], d.[TimeoutSeconds], d.[ProducedSeconds], d.[ProducedAt], h.[OrderCreateTime], "
        + "d.[CancelAt], d.[CancelBy], d.[CancelReason], d.[VoidAt], d.[VoidReasonCode], d.[VoidRemark], d.[VoidBy], "
        + "d.[RemindAt], d.[RemindBy], d.[BusinessDate], d.[MealPeriod], d.[TableNo], d.[WaiterName], d.[UnitPrice], "
        + "d.[Amount], d.[StageElapsedSeconds], d.[IsCrossDay], d.[CrossDayDays], d.[Version], d.[IsDeleted]";

    /// <summary>卷内 <c>OrderHeader</c> 全 25 列（列序 = 主库 DDL；NDJSON 导出「OrderHeader 25 列」用）。</summary>
    public const string OrderHeaderSelectColumnsSql =
        "h.[OrderId], h.[StoreId], h.[PosOrderNo], h.[OrderType], h.[GuestCount], h.[TableUids], h.[PosSource], "
        + "h.[IsSharedTable], h.[IsHeld], h.[OrderCreateTime], h.[ReceivedAt], h.[CompletedAt], h.[BusinessDate], "
        + "h.[MealPeriod], h.[Remark], h.[NoticeName], h.[NoticeAt], h.[OrderStatus], h.[Version], h.[HqUploadedAt], "
        + "h.[CreatedAt], h.[CreatedBy], h.[UpdatedAt], h.[UpdatedBy], h.[IsDeleted]";

    private const int InChunkSize = 400;

    private readonly string _mainConnectionString;
    private readonly string _mainDatabaseName;
    private readonly string _kdsVersion;

    /// <summary>以主库连接串构造（归档库与主库同实例跨库；<c>InitialCatalog</c> 必填）。</summary>
    /// <param name="mainConnectionString">主库 SQL Server 连接串（<c>KdsApiOptions.ConnectionString</c>）。</param>
    /// <param name="kdsVersion">写 <c>ArchiveMeta.KdsVersion</c> 的程序版本（缺省取程序集信息版本）。</param>
    public SqlServerArchiveStore(string mainConnectionString, string? kdsVersion = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mainConnectionString);
        _mainConnectionString = mainConnectionString;
        var builder = new SqlConnectionStringBuilder(mainConnectionString);
        if (string.IsNullOrWhiteSpace(builder.InitialCatalog))
        {
            throw new ArgumentException(
                "SQL Server 主库连接串必须指定 Database / Initial Catalog（归档库同实例跨库，三部分名依赖主库名）",
                nameof(mainConnectionString));
        }

        _mainDatabaseName = builder.InitialCatalog;
        _kdsVersion = Truncate(string.IsNullOrWhiteSpace(kdsVersion) ? ResolveKdsVersion() : kdsVersion, 64);
    }

    /// <inheritdoc />
    public string Engine => EngineSqlServer;

    /// <inheritdoc />
    public bool DeletesMainRowsOnMove => true;

    /// <summary>主库库名（连接串 <c>InitialCatalog</c>）。</summary>
    public string MainDatabaseName => _mainDatabaseName;

    /// <summary>卷月对应的归档库名 <c>KdsArchive_{yyyy}_{MM}</c>（C17：<c>ArchiveVolume.FileName = FilePath = 库名</c>）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>归档库名。</returns>
    public static string DatabaseName(string volumeMonth)
    {
        ArchiveVolumeLayout.ValidateMonth(volumeMonth);
        return $"{DatabasePrefix}{volumeMonth[..4]}_{volumeMonth[5..7]}";
    }

    /// <summary>三部分名 <c>[KdsArchive_{yyyy}_{MM}].[dbo].[{table}]</c>（设计 §3.2 / §5.4）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="table">卷内表名（<c>OrderHeader</c> / <c>OrderDetail</c> / <c>OperationLog</c> / <c>ArchiveMeta</c>）。</param>
    /// <returns>三部分名。</returns>
    public static string QualifiedTableName(string volumeMonth, string table)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        return $"{QuoteIdentifier(DatabaseName(volumeMonth))}.[{SchemaName}].{QuoteIdentifier(table)}";
    }

    /// <summary>标识符转义 <c>[x]</c>（<c>]</c> → <c>]]</c>）。</summary>
    /// <param name="identifier">原始标识符。</param>
    /// <returns>方括号包裹的安全标识符。</returns>
    public static string QuoteIdentifier(string identifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(identifier);
        return "[" + identifier.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    /// <summary>
    /// 幂等写卷 SQL（设计 §5.4）：<c>INSERT INTO [归档库].[dbo].[表] (列…) SELECT @p0, … WHERE NOT EXISTS (SELECT 1 FROM … WHERE 主键 = @pN)</c>；
    /// **不用 <c>MERGE</c>**（避免已知并发坑）。
    /// </summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="table">卷内表名。</param>
    /// <param name="columns">列序（与 <c>@p{i}</c> 一一对应）。</param>
    /// <param name="keyColumn">主键列名（须在 <paramref name="columns"/> 中）。</param>
    /// <returns>参数化 SQL。</returns>
    public static string BuildInsertSql(string volumeMonth, string table, IReadOnlyList<string> columns, string keyColumn)
    {
        ArgumentNullException.ThrowIfNull(columns);
        var keyIndex = -1;
        for (var index = 0; index < columns.Count; index++)
        {
            if (string.Equals(columns[index], keyColumn, StringComparison.Ordinal))
            {
                keyIndex = index;
                break;
            }
        }

        if (keyIndex < 0)
        {
            throw new ArgumentException($"主键列 {keyColumn} 不在列序中（表 {table}）", nameof(keyColumn));
        }

        var target = QualifiedTableName(volumeMonth, table);
        var columnSql = string.Join(", ", columns.Select(QuoteIdentifier));
        var parameterSql = string.Join(", ", columns.Select((_, index) => $"@p{index}"));
        return $"INSERT INTO {target} ({columnSql}) SELECT {parameterSql} "
            + $"WHERE NOT EXISTS (SELECT 1 FROM {target} WHERE {QuoteIdentifier(keyColumn)} = @p{keyIndex});";
    }

    /// <summary>
    /// 卷内订单头查询 SQL（<see cref="ArchiveQuerySession.QueryOrdersAsync"/>；禁全卷扫描，B23 同口径）：
    /// 必须至少带营业日区间或 <c>PosOrderNo</c> 之一；带 <c>LIMIT</c> 时用 <c>OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY</c>（§11.3）。
    /// </summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="hasDateRange">是否带营业日区间条件（<c>@from</c>/<c>@to</c>）。</param>
    /// <param name="hasPosOrderNo">是否带 <c>PosOrderNo</c> 精确条件（<c>@posOrderNo</c>）。</param>
    /// <param name="hasLimit">是否带 <c>FETCH NEXT @limit ROWS ONLY</c>。</param>
    /// <returns>参数化 SQL。</returns>
    public static string BuildOrdersQuerySql(string volumeMonth, bool hasDateRange, bool hasPosOrderNo, bool hasLimit)
    {
        if (!hasDateRange && !hasPosOrderNo)
        {
            throw new ArgumentException("卷查询必须带 PosOrderNo 或营业日区间（禁止全卷扫描）");
        }

        var header = QualifiedTableName(volumeMonth, "OrderHeader");
        var detail = QualifiedTableName(volumeMonth, "OrderDetail");
        var sql = new StringBuilder(
            "SELECT h.[OrderId], h.[PosOrderNo], h.[OrderType], h.[GuestCount], h.[TableUids], h.[OrderCreateTime], "
            + "h.[CompletedAt], h.[BusinessDate], h.[MealPeriod], h.[OrderStatus], h.[Version], h.[Remark], "
            + "h.[NoticeName], h.[NoticeAt], "
            + $"(SELECT COUNT(*) FROM {detail} d WHERE d.[OrderId] = h.[OrderId]), "
            + $"(SELECT COALESCE(SUM(d.[Qty]), 0) FROM {detail} d WHERE d.[OrderId] = h.[OrderId]) "
            + $"FROM {header} h WHERE ");

        var clauses = new List<string>(2);
        if (hasDateRange)
        {
            clauses.Add("h.[BusinessDate] >= @from AND h.[BusinessDate] <= @to");
        }

        if (hasPosOrderNo)
        {
            clauses.Add("h.[PosOrderNo] = @posOrderNo");
        }

        sql.Append(string.Join(" AND ", clauses));
        sql.Append(" ORDER BY h.[BusinessDate] ASC, h.[PosOrderNo] ASC, h.[OrderId] ASC");
        if (hasLimit)
        {
            sql.Append(" OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY");
        }

        sql.Append(';');
        return sql.ToString();
    }

    /// <summary>导出流式明细 SQL（营业日区间升序；排序口径与 SQLite 一致：<c>BusinessDate, PosOrderNo, LineNo, DetailId</c>）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>参数化 SQL（<c>@from</c>/<c>@to</c>）。</returns>
    public static string BuildDetailsAscSql(string volumeMonth)
        => "SELECT " + DetailSelectColumnsSql
            + $" FROM {QualifiedTableName(volumeMonth, "OrderDetail")} d INNER JOIN {QualifiedTableName(volumeMonth, "OrderHeader")} h ON h.[OrderId] = d.[OrderId]"
            + " WHERE d.[BusinessDate] >= @from AND d.[BusinessDate] <= @to"
            + " ORDER BY d.[BusinessDate] ASC, h.[PosOrderNo] ASC, d.[LineNo] ASC, d.[DetailId] ASC;";

    /// <summary>按订单取该单明细（<c>Archive/Query</c> Lines；走 <c>IX_Archive_Detail_Order</c>）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>参数化 SQL（<c>@orderId</c>）。</returns>
    public static string BuildDetailsByOrderIdSql(string volumeMonth)
        => "SELECT " + DetailSelectColumnsSql
            + $" FROM {QualifiedTableName(volumeMonth, "OrderDetail")} d INNER JOIN {QualifiedTableName(volumeMonth, "OrderHeader")} h ON h.[OrderId] = d.[OrderId]"
            + " WHERE d.[OrderId] = @orderId"
            + " ORDER BY d.[LineNo] ASC, d.[DetailId] ASC;";

    /// <summary>导出流式订单头 SQL（营业日区间升序；NDJSON 每订单一行）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <returns>参数化 SQL（<c>@from</c>/<c>@to</c>）。</returns>
    public static string BuildOrderHeadersAscSql(string volumeMonth)
        => "SELECT " + OrderHeaderSelectColumnsSql + $" FROM {QualifiedTableName(volumeMonth, "OrderHeader")} h"
            + " WHERE h.[BusinessDate] >= @from AND h.[BusinessDate] <= @to"
            + " ORDER BY h.[BusinessDate] ASC, h.[PosOrderNo] ASC, h.[OrderId] ASC;";

    /// <summary>全列 SELECT（Checksum 规范化读全表；按主键排序，与 SQLite 的 canonical 排序口径一致）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="table"><c>OrderHeader</c> / <c>OrderDetail</c>。</param>
    /// <param name="columns">列序。</param>
    /// <param name="keyColumn">排序主键列。</param>
    /// <returns>参数化 SQL（无参数）。</returns>
    public static string BuildCanonicalSelectSql(string volumeMonth, string table, IReadOnlyList<string> columns, string keyColumn)
        => $"SELECT {string.Join(", ", columns.Select(QuoteIdentifier))} FROM {QualifiedTableName(volumeMonth, table)} ORDER BY {QuoteIdentifier(keyColumn)} ASC;";

    /// <inheritdoc />
    public async Task<ArchiveVolumeInfo> OpenOrCreateAsync(string volumeMonth, CancellationToken ct)
    {
        ArchiveVolumeLayout.ValidateMonth(volumeMonth);
        var dbName = DatabaseName(volumeMonth);
        var created = false;
        try
        {
            await using var main = new SqlConnection(_mainConnectionString);
            await main.OpenAsync(ct).ConfigureAwait(false);
            var dbId = await ScalarAsync(main, null, "SELECT DB_ID(@name);", ct, ("@name", dbName)).ConfigureAwait(false);
            if (dbId is null or DBNull)
            {
                try
                {
                    // CREATE DATABASE 不能在显式事务内执行；与主库同实例建独立归档库（§5.4：需 CREATE DATABASE 权限）。
                    await ExecuteAsync(main, null, $"CREATE DATABASE {QuoteIdentifier(dbName)};", ct).ConfigureAwait(false);
                    created = true;
                }
                catch (SqlException exception) when (exception.Number == 1801)
                {
                    // 并发建库：其他连接已建同名库 → 视为已存在（幂等）。
                }
            }

            await using var archive = new SqlConnection(BuildArchiveConnectionString(dbName, readOnly: false));
            await archive.OpenAsync(ct).ConfigureAwait(false);
            if (!created)
            {
                await EnsureNotSealedForWriteAsync(archive, volumeMonth, ct).ConfigureAwait(false);
            }

            await ExecuteAsync(archive, null, SchemaSql + "\n" + ArchiveMetaSchemaSql, ct).ConfigureAwait(false);

            await using var meta = archive.CreateCommand();
            meta.CommandText =
                "IF NOT EXISTS (SELECT 1 FROM [dbo].[ArchiveMeta] WHERE [VolumeMonth] = @month) "
                + "INSERT INTO [dbo].[ArchiveMeta] ([VolumeMonth], [SchemaVersion], [SealedAt], [RowCountOrder], [RowCountDetail], [Checksum], [KdsVersion]) "
                + "VALUES (@month, @schema, NULL, NULL, NULL, NULL, @kds);";
            meta.Parameters.Add(new SqlParameter("@month", SqlDbType.NVarChar, 7) { Value = volumeMonth });
            meta.Parameters.Add(new SqlParameter("@schema", SqlDbType.Int) { Value = ArchiveSchemaVersion.Current });
            meta.Parameters.Add(new SqlParameter("@kds", SqlDbType.NVarChar, 64) { Value = _kdsVersion });
            await meta.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch (ArchiveStoreException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException exception)
        {
            throw new ArchiveStoreException(ClassifySqlError(exception), $"建卷失败：{dbName}", exception);
        }

        return new ArchiveVolumeInfo(volumeMonth, dbName, Engine, created);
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

        var month = req.VolumeMonth;
        var dbName = DatabaseName(month);
        var metaTable = QualifiedTableName(month, "ArchiveMeta");
        var headerTypes = SqliteArchiveStore.ResolvePropertyTypes<OrderHeader>(ArchiveChecksum.OrderHeaderColumns);
        var detailTypes = SqliteArchiveStore.ResolvePropertyTypes<OrderDetail>(ArchiveChecksum.OrderDetailColumns);
        var logTypes = SqliteArchiveStore.ResolvePropertyTypes<OperationLog>(OperationLogColumns);

        try
        {
            await using var connection = new SqlConnection(_mainConnectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);

            // 归档库必须已存在（不静默建库：缺失 → VolumeMissing，调用方显式报错）。
            var dbId = await ScalarAsync(connection, transaction, "SELECT DB_ID(@name);", ct, ("@name", dbName)).ConfigureAwait(false);
            if (dbId is null or DBNull)
            {
                throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"归档库不存在：{dbName}");
            }

            var sealedAt = await ScalarAsync(connection, transaction, $"SELECT TOP (1) [SealedAt] FROM {metaTable};", ct).ConfigureAwait(false);
            if (sealedAt is not null and not DBNull)
            {
                throw new ArchiveStoreException(ArchiveStoreErrorCodes.Sealed, $"卷已封卷，禁止写入：{month}");
            }

            var orderIds = req.OrderIds.Distinct().ToList();
            var keyValues = orderIds.Select(id => (object?)id).ToList();

            // ① 同事务内读主库原行（主库此刻仍存在，读到的即写卷口径）。
            var headers = await SelectRowsAsync(
                connection, transaction, MainTable("OrderHeader"), ArchiveChecksum.OrderHeaderColumns, headerTypes, "OrderId", keyValues, ct).ConfigureAwait(false);
            var details = await SelectRowsAsync(
                connection, transaction, MainTable("OrderDetail"), ArchiveChecksum.OrderDetailColumns, detailTypes, "OrderId", keyValues, ct).ConfigureAwait(false);

            var detailKeyValues = details.Select(row => row[0]).Where(value => value is not null).ToList();
            var logs = new List<object?[]>();
            var seenLogUids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var row in await SelectRowsAsync(
                connection, transaction, MainTable("OperationLog"), OperationLogColumns, logTypes, "OrderId", keyValues, ct).ConfigureAwait(false))
            {
                if (seenLogUids.Add(Convert.ToString(row[0], CultureInfo.InvariantCulture) ?? string.Empty))
                {
                    logs.Add(row);
                }
            }

            if (detailKeyValues.Count > 0)
            {
                foreach (var row in await SelectRowsAsync(
                    connection, transaction, MainTable("OperationLog"), OperationLogColumns, logTypes, "DetailId", detailKeyValues, ct).ConfigureAwait(false))
                {
                    if (seenLogUids.Add(Convert.ToString(row[0], CultureInfo.InvariantCulture) ?? string.Empty))
                    {
                        logs.Add(row);
                    }
                }
            }

            // ② 写归档库（INSERT … SELECT … WHERE NOT EXISTS，主键幂等，不用 MERGE）。
            var headerInsertSql = BuildInsertSql(month, "OrderHeader", ArchiveChecksum.OrderHeaderColumns, "OrderId");
            var headerInserted = 0;
            var headerExisting = 0;
            foreach (var row in headers)
            {
                var affected = await InsertRowAsync(connection, transaction, headerInsertSql, ArchiveChecksum.OrderHeaderColumns, headerTypes, row, ct).ConfigureAwait(false);
                if (affected > 0)
                {
                    headerInserted++;
                }
                else
                {
                    headerExisting++;
                }
            }

            var detailInsertSql = BuildInsertSql(month, "OrderDetail", ArchiveChecksum.OrderDetailColumns, "DetailId");
            var detailInserted = 0;
            var detailExisting = 0;
            foreach (var row in details)
            {
                var affected = await InsertRowAsync(connection, transaction, detailInsertSql, ArchiveChecksum.OrderDetailColumns, detailTypes, row, ct).ConfigureAwait(false);
                if (affected > 0)
                {
                    detailInserted++;
                }
                else
                {
                    detailExisting++;
                }
            }

            var logInsertSql = BuildInsertSql(month, "OperationLog", OperationLogColumns, "Uid");
            var logInserted = 0;
            foreach (var row in logs)
            {
                logInserted += await InsertRowAsync(connection, transaction, logInsertSql, OperationLogColumns, logTypes, row, ct).ConfigureAwait(false);
            }

            // ③ 校验 + 删主库明细并入同一事务（设计 §5.4：同实例跨库原子；水位仍由 ArchiveMoveService 推进）。
            var deleted = await DeleteMainDetailsAsync(connection, transaction, orderIds, ct).ConfigureAwait(false);
            if (deleted != details.Count)
            {
                throw new ArchiveStoreException(
                    ArchiveStoreErrorCodes.WriteFailed,
                    $"主库明细删除行数 {deleted} != 本批明细数 {details.Count}（事务回滚）：{month}");
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return new MoveBatchResult(month, headerInserted, headerExisting, detailInserted, detailExisting, logInserted);
        }
        catch (ArchiveStoreException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException exception)
        {
            throw new ArchiveStoreException(ClassifySqlError(exception), $"写卷失败：{dbName}", exception);
        }
    }

    /// <inheritdoc />
    public async Task<ArchiveCounts> CountBatchAsync(string volumeMonth, IReadOnlyList<Guid> orderIds, CancellationToken ct)
    {
        ArchiveVolumeLayout.ValidateMonth(volumeMonth);
        ArgumentNullException.ThrowIfNull(orderIds);
        var dbName = DatabaseName(volumeMonth);
        await EnsureDatabaseExistsAsync(dbName, ct).ConfigureAwait(false);
        if (orderIds.Count == 0)
        {
            return new ArchiveCounts(0, 0);
        }

        try
        {
            await using var connection = new SqlConnection(BuildArchiveConnectionString(dbName, readOnly: true));
            await connection.OpenAsync(ct).ConfigureAwait(false);
            var headerCount = await CountByIdsAsync(connection, QualifiedTableName(volumeMonth, "OrderHeader"), orderIds, ct).ConfigureAwait(false);
            var detailCount = await CountByIdsAsync(connection, QualifiedTableName(volumeMonth, "OrderDetail"), orderIds, ct).ConfigureAwait(false);
            return new ArchiveCounts(headerCount, detailCount);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException exception)
        {
            throw new ArchiveStoreException(ClassifySqlError(exception), $"计数卷内行失败：{dbName}", exception);
        }
    }

    /// <summary>
    /// 删除主库 <c>OrderDetail</c>（单事务）。<see cref="MoveBatchAsync"/> 已把「写卷 + 校验 + 删主库」并入同一跨库事务，
    /// 本方法保留给外部/显式清理调用（接口契约，§4.2）。
    /// </summary>
    /// <param name="req">批次请求。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>主库删除的明细行数。</returns>
    public async Task<int> DeleteBatchAsync(MoveBatchRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        ArchiveVolumeLayout.ValidateMonth(req.VolumeMonth);
        if (req.OrderIds is null || req.OrderIds.Count == 0)
        {
            return 0;
        }

        try
        {
            await using var connection = new SqlConnection(_mainConnectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            var deleted = await DeleteMainDetailsAsync(connection, transaction, req.OrderIds.Distinct().ToList(), ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return deleted;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException exception)
        {
            throw new ArchiveStoreException(ClassifySqlError(exception), $"删除主库明细失败：{req.VolumeMonth}", exception);
        }
    }

    /// <inheritdoc />
    public Task<SealResult> SealAsync(ArchiveVolumeDescriptor volume, CancellationToken ct)
        => SealAsync(volume, DateTimeOffset.Now, ct);

    /// <inheritdoc />
    public async Task<SealResult> SealAsync(ArchiveVolumeDescriptor volume, DateTimeOffset sealedAt, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArchiveVolumeLayout.ValidateMonth(volume.VolumeMonth);
        var dbName = DatabaseName(volume.VolumeMonth);
        var normalizedSealedAt = ArchiveChecksum.TruncateToSecond(sealedAt);
        await EnsureDatabaseExistsAsync(dbName, ct).ConfigureAwait(false);

        try
        {
            int headerCount;
            int detailCount;
            string checksum;
            long sizeBytes;

            await using (var connection = new SqlConnection(BuildArchiveConnectionString(dbName, readOnly: false)))
            {
                await connection.OpenAsync(ct).ConfigureAwait(false);

                // 步 2–3：4 个 IX_Archive_* 索引（幂等）+ UPDATE STATISTICS（等价 SQLite ANALYZE）。
                await ExecuteAsync(connection, null, SealIndexesSql, ct).ConfigureAwait(false);

                // 步 4：DBCC CHECKDB 等价 integrity_check；有错误行 → Corrupted。
                await RunDbccCheckDbAsync(connection, dbName, ct).ConfigureAwait(false);

                // 步 5：Checksum（与 SQLite 共用 ArchiveChecksum）+ ArchiveMeta UPSERT（UPDATE … IF @@ROWCOUNT=0 INSERT）。
                var headers = await ReadCanonicalHeadersAsync(connection, null, volume.VolumeMonth, ct).ConfigureAwait(false);
                var details = await ReadCanonicalDetailsAsync(connection, null, volume.VolumeMonth, ct).ConfigureAwait(false);
                headerCount = headers.Count;
                detailCount = details.Count;
                checksum = ArchiveChecksum.Compute(headers, details);

                await using (var meta = connection.CreateCommand())
                {
                    meta.CommandText =
                        "UPDATE [dbo].[ArchiveMeta] SET [SchemaVersion] = @schema, [SealedAt] = @sealedAt, [RowCountOrder] = @headers, "
                        + "[RowCountDetail] = @details, [Checksum] = @checksum, [KdsVersion] = @kds WHERE [VolumeMonth] = @month; "
                        + "IF @@ROWCOUNT = 0 "
                        + "INSERT INTO [dbo].[ArchiveMeta] ([VolumeMonth], [SchemaVersion], [SealedAt], [RowCountOrder], [RowCountDetail], [Checksum], [KdsVersion]) "
                        + "VALUES (@month, @schema, @sealedAt, @headers, @details, @checksum, @kds);";
                    meta.Parameters.Add(new SqlParameter("@month", SqlDbType.NVarChar, 7) { Value = volume.VolumeMonth });
                    meta.Parameters.Add(new SqlParameter("@schema", SqlDbType.Int) { Value = ArchiveSchemaVersion.Current });
                    meta.Parameters.Add(new SqlParameter("@sealedAt", SqlDbType.DateTimeOffset) { Value = normalizedSealedAt });
                    meta.Parameters.Add(new SqlParameter("@headers", SqlDbType.Int) { Value = headerCount });
                    meta.Parameters.Add(new SqlParameter("@details", SqlDbType.Int) { Value = detailCount });
                    meta.Parameters.Add(new SqlParameter("@checksum", SqlDbType.NVarChar, 64) { Value = checksum });
                    meta.Parameters.Add(new SqlParameter("@kds", SqlDbType.NVarChar, 64) { Value = _kdsVersion });
                    await meta.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                // 步 6：SizeBytes = 数据文件字节（SQL Server 无 VACUUM；sys.database_files.size 单位 8KB 页）。
                sizeBytes = await ReadDatabaseSizeBytesAsync(connection, ct).ConfigureAwait(false);
            }

            return new SealResult(volume.VolumeMonth, headerCount, detailCount, sizeBytes, checksum, normalizedSealedAt);
        }
        catch (ArchiveStoreException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException exception)
        {
            throw new ArchiveStoreException(ClassifySqlError(exception), $"封卷失败：{dbName}", exception);
        }
    }

    /// <inheritdoc />
    public async Task<ArchiveVerifyResult> VerifyAsync(ArchiveVolumeDescriptor volume, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(volume);
        ArchiveVolumeLayout.ValidateMonth(volume.VolumeMonth);
        var dbName = DatabaseName(volume.VolumeMonth);
        await EnsureDatabaseExistsAsync(dbName, ct).ConfigureAwait(false);

        try
        {
            await using var connection = new SqlConnection(BuildArchiveConnectionString(dbName, readOnly: true));
            await connection.OpenAsync(ct).ConfigureAwait(false);

            string? dbccError;
            try
            {
                dbccError = await TryReadDbccErrorAsync(connection, dbName, ct).ConfigureAwait(false);
            }
            catch (SqlException exception)
            {
                return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.IntegrityCheckFailed, exception.Message);
            }

            if (dbccError is not null)
            {
                return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.IntegrityCheckFailed, $"DBCC CHECKDB={dbccError}");
            }

            var meta = await ReadMetaAsync(connection, volume.VolumeMonth, ct).ConfigureAwait(false);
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

            var headers = await ReadCanonicalHeadersAsync(connection, null, volume.VolumeMonth, ct).ConfigureAwait(false);
            var details = await ReadCanonicalDetailsAsync(connection, null, volume.VolumeMonth, ct).ConfigureAwait(false);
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
        catch (SqlException exception)
        {
            return new ArchiveVerifyResult(false, ArchiveVerifyFailureCodes.IntegrityCheckFailed, exception.Message);
        }
    }

    /// <inheritdoc />
    public async Task<ArchiveBusinessDateBounds?> ReadBusinessDateBoundsAsync(string volumeMonth, CancellationToken ct)
    {
        ArchiveVolumeLayout.ValidateMonth(volumeMonth);
        var dbName = DatabaseName(volumeMonth);
        await EnsureDatabaseExistsAsync(dbName, ct).ConfigureAwait(false);

        try
        {
            await using var connection = new SqlConnection(BuildArchiveConnectionString(dbName, readOnly: true));
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT MIN([BusinessDate]), MAX([BusinessDate]) FROM {QualifiedTableName(volumeMonth, "OrderHeader")};";
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                return null;
            }

            return new ArchiveBusinessDateBounds(ReadDate(reader, 0), ReadDate(reader, 1));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SqlException exception)
        {
            throw new ArchiveStoreException(ClassifySqlError(exception), $"读取卷内营业日边界失败：{dbName}", exception);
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

        var connections = new Dictionary<string, SqlConnection>(StringComparer.Ordinal);
        try
        {
            await using var probe = new SqlConnection(_mainConnectionString);
            try
            {
                await probe.OpenAsync(ct).ConfigureAwait(false);
                foreach (var month in months.Distinct(StringComparer.Ordinal))
                {
                    var dbName = DatabaseName(month);
                    var dbId = await ScalarAsync(probe, null, "SELECT DB_ID(@name);", ct, ("@name", dbName)).ConfigureAwait(false);
                    if (dbId is null or DBNull)
                    {
                        throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"归档库不存在：{dbName}");
                    }

                    var connection = new SqlConnection(BuildArchiveConnectionString(dbName, readOnly: true));
                    try
                    {
                        await connection.OpenAsync(ct).ConfigureAwait(false);
                        await EnsureReadableMetaAsync(connection, month, ct).ConfigureAwait(false);
                        connections[month] = connection;
                    }
                    catch (SqlException exception)
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                        throw new ArchiveStoreException(ClassifySqlError(exception), $"卷损坏或无法打开：{dbName}", exception);
                    }
                    catch
                    {
                        await connection.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }
                }
            }
            catch (SqlException exception)
            {
                throw new ArchiveStoreException(ClassifySqlError(exception), "打开归档只读会话失败", exception);
            }

            return new SqlServerArchiveQuerySession(months, connections);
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
        await using var session = (SqlServerArchiveQuerySession)await OpenReadSessionAsync([request.VolumeMonth], ct).ConfigureAwait(false);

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

        throw new NotSupportedException($"SqlServerArchiveStore.QueryAsync 不支持的投影类型：{typeof(T).Name}");
    }

    /// <summary>参数构造（按 CLR 值选强类型（DateOnly → date、DateTimeOffset、uniqueidentifier、decimal 精度保留、bit…）；字符串走 nvarchar(max) 防截断）。</summary>
    /// <param name="name">参数名（含 <c>@</c>）。</param>
    /// <param name="value">规范化 CLR 值（可空）。</param>
    /// <param name="propertyType">目标列/属性 CLR 类型（值 null 时用于给 NULL 参数定强类型，避免唯一标识符/日期列的隐式转换冲突）。</param>
    /// <returns>SQL 参数。</returns>
    internal static SqlParameter CreateParameter(string name, object? value, Type? propertyType = null)
    {
        if (value is null)
        {
            var targetType = propertyType is null ? null : Nullable.GetUnderlyingType(propertyType) ?? propertyType;
            if (targetType is null)
            {
                return new SqlParameter(name, SqlDbType.Variant) { Value = DBNull.Value };
            }

            if (targetType == typeof(Guid))
            {
                return new SqlParameter(name, SqlDbType.UniqueIdentifier) { Value = DBNull.Value };
            }

            if (targetType == typeof(DateOnly))
            {
                return new SqlParameter(name, SqlDbType.Date) { Value = DBNull.Value };
            }

            if (targetType == typeof(DateTimeOffset))
            {
                return new SqlParameter(name, SqlDbType.DateTimeOffset) { Value = DBNull.Value };
            }

            if (targetType == typeof(bool))
            {
                return new SqlParameter(name, SqlDbType.Bit) { Value = DBNull.Value };
            }

            if (targetType == typeof(decimal))
            {
                return new SqlParameter(name, SqlDbType.Decimal) { Value = DBNull.Value };
            }

            if (targetType == typeof(int))
            {
                return new SqlParameter(name, SqlDbType.Int) { Value = DBNull.Value };
            }

            if (targetType == typeof(long))
            {
                return new SqlParameter(name, SqlDbType.BigInt) { Value = DBNull.Value };
            }

            return new SqlParameter(name, SqlDbType.NVarChar) { Value = DBNull.Value };
        }

        return value switch
        {
            DateOnly date => new SqlParameter(name, SqlDbType.Date) { Value = date.ToDateTime(TimeOnly.MinValue) },
            DateTimeOffset time => new SqlParameter(name, SqlDbType.DateTimeOffset) { Value = time },
            Guid guid => new SqlParameter(name, SqlDbType.UniqueIdentifier) { Value = guid },
            bool flag => new SqlParameter(name, SqlDbType.Bit) { Value = flag },
            decimal number => new SqlParameter(name, SqlDbType.Decimal)
            {
                Value = number,
                Precision = 18,
                Scale = (byte)Math.Clamp(ExtractScale(number), 0, 4),
            },
            int integer => new SqlParameter(name, SqlDbType.Int) { Value = integer },
            long longValue => new SqlParameter(name, SqlDbType.BigInt) { Value = longValue },
            Enum enumValue => new SqlParameter(name, SqlDbType.NVarChar, 32) { Value = enumValue.ToString() },
            string text => new SqlParameter(name, SqlDbType.NVarChar, -1) { Value = text },
            _ => new SqlParameter(name, value),
        };
    }

    /// <summary>加 date 参数（<c>@from</c>/<c>@to</c> 等；按日期类型绑定，不走文本隐式转换）。</summary>
    /// <param name="command">目标命令。</param>
    /// <param name="name">参数名（含 <c>@</c>）。</param>
    /// <param name="value">日期值。</param>
    internal static void AddDateParameter(SqlCommand command, string name, DateOnly value)
        => command.Parameters.Add(new SqlParameter(name, SqlDbType.Date) { Value = value.ToDateTime(TimeOnly.MinValue) });

    private static int ExtractScale(decimal value)
    {
        var bits = decimal.GetBits(value);
        return (bits[3] >> 16) & 0xFF;
    }

    private static string ResolveKdsVersion()
    {
        var assembly = typeof(SqlServerArchiveStore).Assembly;
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString()
            ?? "1.0.0";
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    private string MainTable(string table)
        => $"{QuoteIdentifier(_mainDatabaseName)}.[{SchemaName}].{QuoteIdentifier(table)}";

    /// <summary>
    /// 归档库连接串（同实例克隆主库连接串，仅换 <c>InitialCatalog</c> = 归档库名；<c>Pooling=False</c> 短开短关；
    /// 只读会话附加 <c>ApplicationIntent=ReadOnly</c>，设计 §5.4）。
    /// </summary>
    /// <param name="mainConnectionString">主库连接串（提供实例/认证/加密参数）。</param>
    /// <param name="databaseName">归档库名（<see cref="DatabaseName"/>）。</param>
    /// <param name="readOnly">是否只读意图（<c>ApplicationIntent=ReadOnly</c>）。</param>
    /// <returns>归档库连接串。</returns>
    public static string BuildArchiveConnectionString(string mainConnectionString, string databaseName, bool readOnly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mainConnectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        var builder = new SqlConnectionStringBuilder(mainConnectionString)
        {
            InitialCatalog = databaseName,
            Pooling = false,
        };
        builder.ApplicationIntent = readOnly ? ApplicationIntent.ReadOnly : ApplicationIntent.ReadWrite;
        return builder.ToString();
    }

    private string BuildArchiveConnectionString(string databaseName, bool readOnly)
        => BuildArchiveConnectionString(_mainConnectionString, databaseName, readOnly);

    private static async Task<object?> ScalarAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string sql,
        CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.Add(CreateParameter(name, value));
        }

        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task EnsureDatabaseExistsAsync(string databaseName, CancellationToken ct)
    {
        try
        {
            await using var connection = new SqlConnection(_mainConnectionString);
            await connection.OpenAsync(ct).ConfigureAwait(false);
            var dbId = await ScalarAsync(connection, null, "SELECT DB_ID(@name);", ct, ("@name", databaseName)).ConfigureAwait(false);
            if (dbId is null or DBNull)
            {
                throw new ArchiveStoreException(ArchiveStoreErrorCodes.VolumeMissing, $"归档库不存在：{databaseName}");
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
        catch (SqlException exception)
        {
            throw new ArchiveStoreException(ClassifySqlError(exception), $"检测归档库失败：{databaseName}", exception);
        }
    }

    /// <summary>封卷后写保护（B13）：<c>ArchiveMeta.SealedAt</c> 非空 → 拒绝任何写入路径；表尚未建（208）视为未封卷。</summary>
    private static async Task EnsureNotSealedForWriteAsync(SqlConnection connection, string volumeMonth, CancellationToken ct)
    {
        object? sealedAt;
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT TOP (1) [SealedAt] FROM [dbo].[ArchiveMeta];";
            sealedAt = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        catch (SqlException exception) when (exception.Number == 208)
        {
            return;
        }

        if (sealedAt is not null and not DBNull)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.Sealed, $"卷已封卷，禁止写入：{volumeMonth}");
        }
    }

    private static async Task EnsureReadableMetaAsync(SqlConnection connection, string volumeMonth, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT TOP (1) [SchemaVersion] FROM [dbo].[ArchiveMeta];";
        object? value;
        try
        {
            value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
        catch (SqlException exception)
        {
            throw new ArchiveStoreException(ClassifySqlError(exception), $"卷损坏或 ArchiveMeta 缺失：{volumeMonth}", exception);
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

    private static string ClassifySqlError(SqlException exception)
    {
        return exception.Number switch
        {
            4060 or 911 or 53 or 40615 or 40613 => ArchiveStoreErrorCodes.VolumeMissing,
            208 or 207 or 605 or 823 or 824 or 825 or 8909 => ArchiveStoreErrorCodes.Corrupted,
            229 or 262 or 15247 or 5011 => ArchiveStoreErrorCodes.WriteFailed,
            _ => ArchiveStoreErrorCodes.WriteFailed,
        };
    }

    private static async Task RunDbccCheckDbAsync(SqlConnection connection, string databaseName, CancellationToken ct)
    {
        var error = await TryReadDbccErrorAsync(connection, databaseName, ct).ConfigureAwait(false);
        if (error is not null)
        {
            throw new ArchiveStoreException(ArchiveStoreErrorCodes.Corrupted, $"DBCC CHECKDB 失败：{databaseName}（{error}）");
        }
    }

    /// <summary>执行 <c>DBCC CHECKDB(N'{库}) WITH NO_INFOMSGS</c>：无事返回 null；有错误行返首行文本（设计 §5.4 / §6.2 步 4）。</summary>
    private static async Task<string?> TryReadDbccErrorAsync(SqlConnection connection, string databaseName, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        var safeName = databaseName.Replace("'", "''", StringComparison.Ordinal);
        command.CommandText = $"DBCC CHECKDB (N'{safeName}') WITH NO_INFOMSGS;";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        string? first = null;
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (first is not null)
            {
                continue;
            }

            var parts = new List<string>(reader.FieldCount);
            for (var index = 0; index < reader.FieldCount; index++)
            {
                parts.Add(reader.IsDBNull(index) ? string.Empty : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? string.Empty);
            }

            first = string.Join(" | ", parts);
        }

        return first;
    }

    private static async Task<long> ReadDatabaseSizeBytesAsync(SqlConnection connection, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        // sys.database_files：size 为 8KB 页数；type = 0 数据文件（不含日志）。
        command.CommandText = "SELECT COALESCE(SUM(CAST([size] AS bigint)) * 8 * 1024, 0) FROM sys.database_files WHERE [type] = 0;";
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private async Task<List<object?[]>> SelectRowsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string qualifiedTable,
        IReadOnlyList<string> columns,
        Type[] propertyTypes,
        string keyColumn,
        IReadOnlyList<object?> keyValues,
        CancellationToken ct)
    {
        var rows = new List<object?[]>();
        if (keyValues.Count == 0)
        {
            return rows;
        }

        var columnSql = string.Join(", ", columns.Select(QuoteIdentifier));
        foreach (var chunk in Chunk(keyValues, InChunkSize))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var names = new List<string>(chunk.Count);
            for (var index = 0; index < chunk.Count; index++)
            {
                var name = $"@k{index}";
                names.Add(name);
                command.Parameters.Add(CreateParameter(name, chunk[index]));
            }

            command.CommandText = $"SELECT {columnSql} FROM {qualifiedTable} WHERE {QuoteIdentifier(keyColumn)} IN ({string.Join(", ", names)});";
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var values = new object?[columns.Count];
                for (var index = 0; index < columns.Count; index++)
                {
                    values[index] = SqliteArchiveStore.ToCanonicalValue(propertyTypes[index], reader.IsDBNull(index) ? null : reader.GetValue(index));
                }

                rows.Add(values);
            }
        }

        return rows;
    }

    private static async Task<int> InsertRowAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string insertSql,
        IReadOnlyList<string> columns,
        Type[] propertyTypes,
        object?[] values,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = insertSql;
        for (var index = 0; index < columns.Count; index++)
        {
            command.Parameters.Add(CreateParameter(
                $"@p{index}",
                index < values.Length ? values[index] : null,
                propertyTypes[index]));
        }

        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task<int> DeleteMainDetailsAsync(SqlConnection connection, SqlTransaction transaction, IReadOnlyList<Guid> orderIds, CancellationToken ct)
    {
        var deleted = 0;
        var idValues = orderIds.Select(id => (object?)id).ToList();
        foreach (var chunk in Chunk(idValues, InChunkSize))
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            var names = new List<string>(chunk.Count);
            for (var index = 0; index < chunk.Count; index++)
            {
                var name = $"@id{index}";
                names.Add(name);
                command.Parameters.Add(new SqlParameter(name, SqlDbType.UniqueIdentifier) { Value = (Guid)chunk[index]! });
            }

            command.CommandText = $"DELETE FROM {MainTable("OrderDetail")} WHERE [OrderId] IN ({string.Join(", ", names)});";
            deleted += await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return deleted;
    }

    private static async Task<int> CountByIdsAsync(SqlConnection connection, string qualifiedTable, IReadOnlyList<Guid> orderIds, CancellationToken ct)
    {
        var total = 0;
        var idValues = orderIds.Select(id => (object?)id).ToList();
        foreach (var chunk in Chunk(idValues, InChunkSize))
        {
            await using var command = connection.CreateCommand();
            var names = new List<string>(chunk.Count);
            for (var index = 0; index < chunk.Count; index++)
            {
                var name = $"@id{index}";
                names.Add(name);
                command.Parameters.Add(new SqlParameter(name, SqlDbType.UniqueIdentifier) { Value = (Guid)chunk[index]! });
            }

            command.CommandText = $"SELECT COUNT(*) FROM {qualifiedTable} WHERE [OrderId] IN ({string.Join(", ", names)});";
            var count = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            total += Convert.ToInt32(count, CultureInfo.InvariantCulture);
        }

        return total;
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

    private static async Task<List<ArchiveHeaderCanonical>> ReadCanonicalHeadersAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string volumeMonth,
        CancellationToken ct)
    {
        var columns = ArchiveChecksum.OrderHeaderColumns;
        var propertyTypes = SqliteArchiveStore.ResolvePropertyTypes<OrderHeader>(columns);
        var rows = new List<ArchiveHeaderCanonical>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = BuildCanonicalSelectSql(volumeMonth, "OrderHeader", columns, "OrderId");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var values = new object?[columns.Count];
            for (var index = 0; index < columns.Count; index++)
            {
                values[index] = SqliteArchiveStore.ToCanonicalValue(propertyTypes[index], reader.IsDBNull(index) ? null : reader.GetValue(index));
            }

            rows.Add(new ArchiveHeaderCanonical((Guid)values[0]!, values));
        }

        return rows;
    }

    private static async Task<List<ArchiveDetailCanonical>> ReadCanonicalDetailsAsync(
        SqlConnection connection,
        SqlTransaction? transaction,
        string volumeMonth,
        CancellationToken ct)
    {
        var columns = ArchiveChecksum.OrderDetailColumns;
        var propertyTypes = SqliteArchiveStore.ResolvePropertyTypes<OrderDetail>(columns);
        var rows = new List<ArchiveDetailCanonical>();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = BuildCanonicalSelectSql(volumeMonth, "OrderDetail", columns, "DetailId");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var values = new object?[columns.Count];
            for (var index = 0; index < columns.Count; index++)
            {
                values[index] = SqliteArchiveStore.ToCanonicalValue(propertyTypes[index], reader.IsDBNull(index) ? null : reader.GetValue(index));
            }

            rows.Add(new ArchiveDetailCanonical((Guid)values[0]!, values));
        }

        return rows;
    }

    private static async Task<ArchiveMetaRow?> ReadMetaAsync(SqlConnection connection, string volumeMonth, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT TOP (1) [VolumeMonth], [SchemaVersion], [SealedAt], [RowCountOrder], [RowCountDetail], [Checksum], [KdsVersion] "
            + $"FROM {QualifiedTableName(volumeMonth, "ArchiveMeta")};";
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        string? sealedAt = null;
        if (!reader.IsDBNull(2))
        {
            var value = reader.GetValue(2);
            sealedAt = value is DateTimeOffset time
                ? time.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture)
                : Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        return new ArchiveMetaRow(
            reader.IsDBNull(0) ? null : Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture),
            reader.IsDBNull(1) ? null : Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
            sealedAt,
            reader.IsDBNull(3) ? null : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
            reader.IsDBNull(4) ? null : Convert.ToInt32(reader.GetValue(4), CultureInfo.InvariantCulture),
            reader.IsDBNull(5) ? null : Convert.ToString(reader.GetValue(5), CultureInfo.InvariantCulture),
            reader.IsDBNull(6) ? null : Convert.ToString(reader.GetValue(6), CultureInfo.InvariantCulture));
    }

    internal static DateOnly ReadDate(SqlDataReader reader, int ordinal)
        => reader.GetValue(ordinal) switch
        {
            DateOnly date => date,
            DateTime dateTime => DateOnly.FromDateTime(dateTime),
            var other => DateOnly.Parse(Convert.ToString(other, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture),
        };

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
/// SQL Server 卷只读查询会话（设计 §4.2 / §7.1 / §11.3）：每卷一条 <c>ApplicationIntent=ReadOnly</c> 连接（≤ 3 卷，<c>Pooling=False</c>），
/// <see cref="DisposeAsync"/> 立即关闭全部连接；不连主库、不跨库 <c>ATTACH</c>；全部查询走三部分名 + <c>OFFSET … FETCH NEXT</c>。
/// </summary>
public sealed class SqlServerArchiveQuerySession : ArchiveQuerySession, IArchiveReadExtras
{
    private readonly IReadOnlyList<string> _months;
    private readonly Dictionary<string, SqlConnection> _connections;
    private bool _disposed;

    internal SqlServerArchiveQuerySession(IReadOnlyList<string> months, Dictionary<string, SqlConnection> connections)
    {
        _months = months;
        _connections = connections;
    }

    /// <inheritdoc />
    public override IReadOnlyList<string> Months => _months;

    /// <inheritdoc />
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
                "SELECT COUNT(*), COUNT(DISTINCT d.[OrderId]) "
                + $"FROM {SqlServerArchiveStore.QualifiedTableName(month, "OrderDetail")} d "
                + $"INNER JOIN {SqlServerArchiveStore.QualifiedTableName(month, "OrderHeader")} h ON h.[OrderId] = d.[OrderId]");
            AppendDetailFilter(sql, command, from, to, filter);
            sql.Append(';');
            command.CommandText = sql.ToString();

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                detailCount += Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                headerCount += Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
            }
        }

        return new ArchiveCounts(headerCount, detailCount);
    }

    /// <inheritdoc />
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
                $"SELECT COUNT(*), COALESCE(SUM(d.[{qtyColumn}]), 0), SUM(d.[Amount]), COUNT(d.[Amount]) "
                + $"FROM {SqlServerArchiveStore.QualifiedTableName(month, "OrderDetail")} d "
                + $"INNER JOIN {SqlServerArchiveStore.QualifiedTableName(month, "OrderHeader")} h ON h.[OrderId] = d.[OrderId]");
            AppendDetailFilter(sql, command, from, to, filter);
            sql.Append(';');
            command.CommandText = sql.ToString();

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                count += Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
                qty += reader.IsDBNull(1) ? 0m : Convert.ToDecimal(reader.GetValue(1), CultureInfo.InvariantCulture);
                if (!reader.IsDBNull(2))
                {
                    amount = (amount ?? 0m) + Convert.ToDecimal(reader.GetValue(2), CultureInfo.InvariantCulture);
                }

                amountCount += Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture);
            }
        }

        return new ArchiveDetailSummary(count, qty, amountCount == 0 ? null : amount, amountCount);
    }

    /// <inheritdoc />
    public override async Task<IReadOnlyList<ArchiveOrderRow>> QueryOrdersAsync(ArchiveQueryRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureNotDisposed();
        if (!_connections.TryGetValue(request.VolumeMonth, out var connection))
        {
            throw new ArgumentException($"卷未挂载：{request.VolumeMonth}", nameof(request));
        }

        var hasDateRange = !(request.FromBusinessDate == default && request.ToBusinessDate == default);
        var hasPosOrderNo = !string.IsNullOrWhiteSpace(request.PosOrderNo);
        if (!hasDateRange && !hasPosOrderNo)
        {
            throw new ArgumentException("卷查询必须带 PosOrderNo 或营业日区间（禁止全卷扫描）", nameof(request));
        }

        await using var command = connection.CreateCommand();
        command.CommandText = SqlServerArchiveStore.BuildOrdersQuerySql(request.VolumeMonth, hasDateRange, hasPosOrderNo, request.Limit > 0);
        if (hasDateRange)
        {
            SqlServerArchiveStore.AddDateParameter(command, "@from", request.FromBusinessDate);
            SqlServerArchiveStore.AddDateParameter(command, "@to", request.ToBusinessDate);
        }

        if (hasPosOrderNo)
        {
            command.Parameters.Add(new SqlParameter("@posOrderNo", SqlDbType.NVarChar, 64) { Value = request.PosOrderNo });
        }

        if (request.Limit > 0)
        {
            command.Parameters.Add(new SqlParameter("@limit", SqlDbType.Int) { Value = request.Limit });
        }

        var rows = new List<ArchiveOrderRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(new ArchiveOrderRow(
                GuidValue(reader, 0),
                Text(reader, 1)!,
                Text(reader, 2),
                NullableInt(reader, 3),
                Text(reader, 4),
                Time(reader, 5),
                Time(reader, 6),
                SqlServerArchiveStore.ReadDate(reader, 7),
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

    /// <inheritdoc />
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
            merged.AddRange(await QueryDetailsOnVolumeAsync(month, _connections[month], query, perVolumeLimit, ct).ConfigureAwait(false));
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

    /// <inheritdoc />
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

    /// <inheritdoc />
    public async Task<IReadOnlyList<ArchiveDetailRow>> QueryDetailsByOrderIdAsync(string volumeMonth, Guid orderId, CancellationToken ct)
    {
        EnsureNotDisposed();
        if (!_connections.TryGetValue(volumeMonth, out var connection))
        {
            throw new ArgumentException($"卷未挂载：{volumeMonth}", nameof(volumeMonth));
        }

        await using var command = connection.CreateCommand();
        command.CommandText = SqlServerArchiveStore.BuildDetailsByOrderIdSql(volumeMonth);
        command.Parameters.Add(new SqlParameter("@orderId", SqlDbType.UniqueIdentifier) { Value = orderId });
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
        command.CommandText = SqlServerArchiveStore.BuildDetailsAscSql(volumeMonth);
        SqlServerArchiveStore.AddDateParameter(command, "@from", from);
        SqlServerArchiveStore.AddDateParameter(command, "@to", to);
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
        command.CommandText = SqlServerArchiveStore.BuildOrderHeadersAscSql(volumeMonth);
        SqlServerArchiveStore.AddDateParameter(command, "@from", from);
        SqlServerArchiveStore.AddDateParameter(command, "@to", to);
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

    /// <summary>
    /// 只读安全探针（B22 口径）：在 <c>ApplicationIntent=ReadOnly</c> 连接上执行给定 SQL。
    /// 与 SQLite <c>Mode=ReadOnly</c> 不同，SQL Server 的 <c>ApplicationIntent</c> 不阻止写；只读约束由归档库权限（运行账号仅 <c>db_datareader</c>）保证（设计 §5.4）。
    /// </summary>
    /// <param name="sql">要执行的 SQL（无参数）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>影响行数。</returns>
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
        string volumeMonth,
        SqlConnection connection,
        ArchiveDetailQuery query,
        int limit,
        CancellationToken ct)
    {
        var sql = new StringBuilder("SELECT " + SqlServerArchiveStore.DetailSelectColumnsSql
            + $" FROM {SqlServerArchiveStore.QualifiedTableName(volumeMonth, "OrderDetail")} d "
            + $"INNER JOIN {SqlServerArchiveStore.QualifiedTableName(volumeMonth, "OrderHeader")} h ON h.[OrderId] = d.[OrderId]");

        await using var command = connection.CreateCommand();
        AppendDetailFilter(sql, command, query.FromBusinessDate, query.ToBusinessDate, query.Filter);
        sql.Append(" ORDER BY d.[BusinessDate] DESC, h.[PosOrderNo] ASC, d.[LineNo] ASC, d.[DetailId] ASC OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY;");
        command.CommandText = sql.ToString();
        command.Parameters.Add(new SqlParameter("@limit", SqlDbType.Int) { Value = limit });
        return await ReadDetailRowsAsync(command, ct).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ArchiveDetailRow>> ReadDetailRowsAsync(SqlCommand command, CancellationToken ct)
    {
        var rows = new List<ArchiveDetailRow>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(ReadDetailRow(reader));
        }

        return rows;
    }

    private static ArchiveDetailRow ReadDetailRow(SqlDataReader reader)
    {
        return new ArchiveDetailRow(
            GuidValue(reader, 0),
            GuidValue(reader, 1),
            Text(reader, 2)!,
            reader.IsDBNull(3) ? 0 : Convert.ToInt32(reader.GetValue(3), CultureInfo.InvariantCulture),
            NullableGuid(reader, 4),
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
            SqlServerArchiveStore.ReadDate(reader, 37),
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
        SqlCommand command,
        DateOnly from,
        DateOnly to,
        ArchiveDetailFilter filter)
    {
        sql.Append(" WHERE d.[BusinessDate] >= @from AND d.[BusinessDate] <= @to");
        SqlServerArchiveStore.AddDateParameter(command, "@from", from);
        SqlServerArchiveStore.AddDateParameter(command, "@to", to);

        var type = filter.Type ?? "All";
        if (string.Equals(type, "Cancel", StringComparison.OrdinalIgnoreCase))
        {
            sql.Append(" AND d.[CancelAt] IS NOT NULL");
        }
        else if (string.Equals(type, "Remind", StringComparison.OrdinalIgnoreCase))
        {
            sql.Append(" AND d.[RemindAt] IS NOT NULL");
        }
        else if (string.Equals(type, "Timeout", StringComparison.OrdinalIgnoreCase))
        {
            sql.Append(" AND d.[IsTimeout] <> 0");
        }
        else if (string.Equals(type, "Void", StringComparison.OrdinalIgnoreCase))
        {
            sql.Append(" AND d.[VoidAt] IS NOT NULL");
        }

        if (!string.IsNullOrWhiteSpace(filter.MealPeriod))
        {
            sql.Append(" AND d.[MealPeriod] = @mealPeriod");
            command.Parameters.Add(new SqlParameter("@mealPeriod", SqlDbType.NVarChar, 16) { Value = filter.MealPeriod });
        }

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            sql.Append(" AND d.[DishName] LIKE @keyword ESCAPE '\\'");
            var escaped = filter.Keyword
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
            command.Parameters.Add(new SqlParameter("@keyword", SqlDbType.NVarChar, -1) { Value = $"%{escaped}%" });
        }
    }

    private void EnsureNotDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SqlServerArchiveQuerySession));
        }
    }

    private static string? Text(SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static int? NullableInt(SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToInt32(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static decimal? NullableDecimal(SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : Convert.ToDecimal(reader.GetValue(ordinal), CultureInfo.InvariantCulture);

    private static bool Bool(SqlDataReader reader, int ordinal)
        => !reader.IsDBNull(ordinal) && Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture) != 0;

    private static DateTimeOffset? Time(SqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return null;
        }

        var value = reader.GetValue(ordinal);
        return value is DateTimeOffset time
            ? time
            : DateTimeOffset.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture);
    }

    private static Guid GuidValue(SqlDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);
        return value is Guid guid ? guid : Guid.Parse(Convert.ToString(value, CultureInfo.InvariantCulture)!);
    }

    private static Guid? NullableGuid(SqlDataReader reader, int ordinal)
        => reader.IsDBNull(ordinal) ? null : GuidValue(reader, ordinal);
}
