namespace Kds.Infrastructure.Tests;

using System.Text.RegularExpressions;
using Kds.Core.Archive;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Microsoft.Data.SqlClient;
using Xunit;

/// <summary>
/// SQL Server 归档卷存储（<see cref="SqlServerArchiveStore"/>）的编译期 / 字符串 / 方言测试（设计 <c>docs/Design/archive-businessday-logs.md</c>
/// §3.2 / §5.4 / §11.3 / §11.4 / §12 B44–B45）：**不需要 SQL Server 实例**即可跑，保证无实例环境也有覆盖。
/// 真实实例上的写/校验/封卷/查询契约测试见 <see cref="SqlServerArchiveStoreContractTests"/>（无实例时 Skip）。
/// </summary>
public sealed class SqlServerArchiveStoreDialectTests
{
    private const string MainConnectionString =
        "Server=localhost;Database=KdsMain;Integrated Security=True;TrustServerCertificate=True;";

    // ── C17：归档库名 / 三部分名 ───────────────────────────────────────────────

    [Fact]
    public void C17_DatabaseName_Is_KdsArchive_yyyy_MM_And_RejectsInvalidMonth()
    {
        Assert.Equal("KdsArchive_2026_10", SqlServerArchiveStore.DatabaseName("2026-10"));
        Assert.Equal("KdsArchive_2031_01", SqlServerArchiveStore.DatabaseName("2031-01"));

        // 非法月份（不合 yyyy-MM）→ ArgumentException（与 SQLite ArchiveVolumeLayout 同校验）。
        Assert.Throws<ArgumentException>(() => SqlServerArchiveStore.DatabaseName("2026-1"));
        Assert.Throws<ArgumentException>(() => SqlServerArchiveStore.DatabaseName("2026-13"));
        Assert.Throws<ArgumentException>(() => SqlServerArchiveStore.DatabaseName("202610"));
        Assert.Throws<ArgumentException>(() => SqlServerArchiveStore.DatabaseName("abcd-01"));
    }

    [Fact]
    public void C17_FileName_And_FilePath_Are_DatabaseName_ForSqlServer()
    {
        // C17 口径：SQL Server 卷 Engine=SqlServer / FileName=库名 / FilePath=库名；
        // 与 SQLite 相对路径（archive/yyyy/yyyy-MM/orders-yyyy-MM.db）不同。
        var dbName = SqlServerArchiveStore.DatabaseName("2026-10");
        Assert.Equal("KdsArchive_2026_10", dbName);
        Assert.NotEqual(ArchiveVolumeLayout.RelativeFilePath("2026-10"), dbName);
        Assert.Equal("orders-2026-10.db", ArchiveVolumeLayout.FileName("2026-10"));
    }

    [Fact]
    public void ThreePartNames_Are_Database_Schema_Table_ForHeaderDetailLogAndMeta()
    {
        Assert.Equal("[KdsArchive_2026_10].[dbo].[OrderHeader]", SqlServerArchiveStore.QualifiedTableName("2026-10", "OrderHeader"));
        Assert.Equal("[KdsArchive_2026_10].[dbo].[OrderDetail]", SqlServerArchiveStore.QualifiedTableName("2026-10", "OrderDetail"));
        Assert.Equal("[KdsArchive_2026_10].[dbo].[OperationLog]", SqlServerArchiveStore.QualifiedTableName("2026-10", "OperationLog"));
        Assert.Equal("[KdsArchive_2026_10].[dbo].[ArchiveMeta]", SqlServerArchiveStore.QualifiedTableName("2026-10", "ArchiveMeta"));

        // 标识符转义：] → ]]
        Assert.Equal("[a]]b]", SqlServerArchiveStore.QuoteIdentifier("a]b"));
    }

    // ── §5.4 写卷 SQL：INSERT … WHERE NOT EXISTS（不用 MERGE）+ 主键参数幂等 ────

    [Fact]
    public void BuildInsertSql_UsesWhereNotExists_NotMerge_WithPrimaryKeyParameter()
    {
        var headerSql = SqlServerArchiveStore.BuildInsertSql(
            "2026-10", "OrderHeader", ArchiveChecksum.OrderHeaderColumns, "OrderId");
        Assert.StartsWith("INSERT INTO [KdsArchive_2026_10].[dbo].[OrderHeader] (", headerSql, StringComparison.Ordinal);
        Assert.Contains("[OrderId], [StoreId], [PosOrderNo]", headerSql, StringComparison.Ordinal);
        Assert.Contains("WHERE NOT EXISTS (SELECT 1 FROM [KdsArchive_2026_10].[dbo].[OrderHeader] WHERE [OrderId] = @p0)", headerSql, StringComparison.Ordinal);
        Assert.Contains("SELECT @p0, @p1,", headerSql, StringComparison.Ordinal);
        Assert.DoesNotContain("MERGE", headerSql, StringComparison.OrdinalIgnoreCase);

        var detailSql = SqlServerArchiveStore.BuildInsertSql(
            "2026-10", "OrderDetail", ArchiveChecksum.OrderDetailColumns, "DetailId");
        Assert.StartsWith("INSERT INTO [KdsArchive_2026_10].[dbo].[OrderDetail] (", detailSql, StringComparison.Ordinal);
        Assert.Contains("WHERE NOT EXISTS (SELECT 1 FROM [KdsArchive_2026_10].[dbo].[OrderDetail] WHERE [DetailId] = @p0)", detailSql, StringComparison.Ordinal);
        Assert.DoesNotContain("MERGE", detailSql, StringComparison.OrdinalIgnoreCase);

        var logSql = SqlServerArchiveStore.BuildInsertSql(
            "2026-10", "OperationLog", SqlServerArchiveStore.OperationLogColumns, "Uid");
        Assert.StartsWith("INSERT INTO [KdsArchive_2026_10].[dbo].[OperationLog] (", logSql, StringComparison.Ordinal);
        Assert.Contains("WHERE NOT EXISTS (SELECT 1 FROM [KdsArchive_2026_10].[dbo].[OperationLog] WHERE [Uid] = @p0)", logSql, StringComparison.Ordinal);
        Assert.DoesNotContain("MERGE", logSql, StringComparison.OrdinalIgnoreCase);

        // 列序与主库 DDL 同源：25 / 85 / 29（OperationLog 新列 WarningCodes，设计 stage-no-station-degradation §4.5）。
        Assert.Equal(25, ArchiveChecksum.OrderHeaderColumns.Count);
        Assert.Equal(85, ArchiveChecksum.OrderDetailColumns.Count);
        Assert.Equal(29, SqlServerArchiveStore.OperationLogColumns.Count);

        // 主键不在列序 → 显式拒绝（防生成错误幂等条件）。
        Assert.Throws<ArgumentException>(() =>
            SqlServerArchiveStore.BuildInsertSql("2026-10", "OrderHeader", ArchiveChecksum.OrderHeaderColumns, "PosOrderNoX"));
    }

    // ── §11.3 方言：分页 OFFSET…FETCH（无 LIMIT）+ 三部分名 + 禁全卷扫描 ────────

    [Fact]
    public void BuildOrdersQuerySql_UsesOffsetFetch_AndThreePartNames_AndRejectsFullScan()
    {
        var sql = SqlServerArchiveStore.BuildOrdersQuerySql("2026-10", hasDateRange: true, hasPosOrderNo: false, hasLimit: true);
        Assert.Contains("FROM [KdsArchive_2026_10].[dbo].[OrderHeader] h WHERE ", sql, StringComparison.Ordinal);
        Assert.Contains("(SELECT COUNT(*) FROM [KdsArchive_2026_10].[dbo].[OrderDetail] d WHERE d.[OrderId] = h.[OrderId])", sql, StringComparison.Ordinal);
        Assert.Contains("h.[BusinessDate] >= @from AND h.[BusinessDate] <= @to", sql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY h.[BusinessDate] ASC, h.[PosOrderNo] ASC, h.[OrderId] ASC", sql, StringComparison.Ordinal);
        Assert.Contains("OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY", sql, StringComparison.Ordinal);
        Assert.DoesNotContain(" LIMIT @", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(" LIMIT ", sql, StringComparison.OrdinalIgnoreCase);

        // 按单号查（无日期区间）：走 IX_Archive_Order_No，无 ORDER BY 分页子句时无 OFFSET/FETCH。
        var byNo = SqlServerArchiveStore.BuildOrdersQuerySql("2026-10", hasDateRange: false, hasPosOrderNo: true, hasLimit: false);
        Assert.Contains("h.[PosOrderNo] = @posOrderNo", byNo, StringComparison.Ordinal);
        Assert.DoesNotContain("@from", byNo, StringComparison.Ordinal);
        Assert.DoesNotContain("OFFSET", byNo, StringComparison.OrdinalIgnoreCase);

        // 两者都无 → 拒绝（B23 禁全卷扫描口径）。
        Assert.Throws<ArgumentException>(() =>
            SqlServerArchiveStore.BuildOrdersQuerySql("2026-10", hasDateRange: false, hasPosOrderNo: false, hasLimit: true));
    }

    [Fact]
    public void ExportAndDetailSql_UseThreePartNames_DateRangeParams_AndNoLimit()
    {
        var detailsAsc = SqlServerArchiveStore.BuildDetailsAscSql("2026-10");
        Assert.Contains("FROM [KdsArchive_2026_10].[dbo].[OrderDetail] d INNER JOIN [KdsArchive_2026_10].[dbo].[OrderHeader] h", detailsAsc, StringComparison.Ordinal);
        Assert.Contains("WHERE d.[BusinessDate] >= @from AND d.[BusinessDate] <= @to", detailsAsc, StringComparison.Ordinal);
        Assert.Contains("ORDER BY d.[BusinessDate] ASC, h.[PosOrderNo] ASC, d.[LineNo] ASC, d.[DetailId] ASC;", detailsAsc, StringComparison.Ordinal);
        Assert.DoesNotContain(" LIMIT ", detailsAsc, StringComparison.OrdinalIgnoreCase);

        var byOrder = SqlServerArchiveStore.BuildDetailsByOrderIdSql("2026-10");
        Assert.Contains("WHERE d.[OrderId] = @orderId", byOrder, StringComparison.Ordinal);
        Assert.Contains("ORDER BY d.[LineNo] ASC, d.[DetailId] ASC;", byOrder, StringComparison.Ordinal);

        var headersAsc = SqlServerArchiveStore.BuildOrderHeadersAscSql("2026-10");
        Assert.Contains("FROM [KdsArchive_2026_10].[dbo].[OrderHeader] h", headersAsc, StringComparison.Ordinal);
        Assert.Contains("h.[IsDeleted]", headersAsc, StringComparison.Ordinal);
        Assert.Contains("ORDER BY h.[BusinessDate] ASC, h.[PosOrderNo] ASC, h.[OrderId] ASC;", headersAsc, StringComparison.Ordinal);

        // 明细投影列数与 SQLite 同口径（48 列 = ArchiveDetailRow 构造序）。
        var detailColumns = SqlServerArchiveStore.DetailSelectColumnsSql.Split(',').Length;
        Assert.Equal(48, detailColumns);
    }

    // ── B45：双引擎索引名逐名对齐 + 封卷 SQL 幂等 ──────────────────────────────

    [Fact]
    public void B45_SealIndexNames_MatchSqliteStore_AndSqlIsIdempotent_WithoutVacuum()
    {
        Assert.Equal(
            ["IX_Archive_Order_Time", "IX_Archive_Order_No", "IX_Archive_Detail_Order", "IX_Archive_Detail_Time"],
            SqlServerArchiveStore.SealIndexNames);

        // 与 SQLite 卷封卷索引逐名对齐（B45 建议项：双引擎 DDL 索引名对齐）。
        foreach (var indexName in SqlServerArchiveStore.SealIndexNames)
        {
            Assert.Contains(indexName, SqliteArchiveStore.SealIndexesSql, StringComparison.Ordinal);
            Assert.Contains($"name = N'{indexName}'", SqlServerArchiveStore.SealIndexesSql, StringComparison.Ordinal);
            Assert.Contains($"CREATE INDEX [{indexName}]", SqlServerArchiveStore.SealIndexesSql, StringComparison.Ordinal);
        }

        Assert.Contains("IF NOT EXISTS (SELECT 1 FROM sys.indexes", SqlServerArchiveStore.SealIndexesSql, StringComparison.Ordinal);
        Assert.Contains("UPDATE STATISTICS [dbo].[OrderHeader];", SqlServerArchiveStore.SealIndexesSql, StringComparison.Ordinal);
        Assert.Contains("UPDATE STATISTICS [dbo].[OrderDetail];", SqlServerArchiveStore.SealIndexesSql, StringComparison.Ordinal);
        // SQL Server 无 VACUUM；SQLite 封卷才有 VACUUM（执行期判 _vacuumOnSeal）。
        Assert.DoesNotContain("VACUUM", SqlServerArchiveStore.SealIndexesSql, StringComparison.OrdinalIgnoreCase);

        // 封卷索引列口径与 SQLite 一致：同一组列（(BusinessDate, CompletedAt)/(PosOrderNo)/(OrderId)/(BusinessDate, DetailId)）。
        Assert.Contains("ON [dbo].[OrderHeader] ([BusinessDate], [CompletedAt])", SqlServerArchiveStore.SealIndexesSql, StringComparison.Ordinal);
        Assert.Contains("ON [dbo].[OrderHeader] ([PosOrderNo])", SqlServerArchiveStore.SealIndexesSql, StringComparison.Ordinal);
        Assert.Contains("ON [dbo].[OrderDetail] ([OrderId])", SqlServerArchiveStore.SealIndexesSql, StringComparison.Ordinal);
        Assert.Contains("ON [dbo].[OrderDetail] ([BusinessDate], [DetailId])", SqlServerArchiveStore.SealIndexesSql, StringComparison.Ordinal);
    }

    // ── B44（DDL 部分）：卷内三表列序/类型 = 主库 SQL Server DDL 原样；ArchiveMeta 7 列 ──

    [Fact]
    public void SchemaSql_ColumnNamesAndTypes_MatchSqlServerMainDdl_AndMetaHas7Columns()
    {
        var mainDdl = LoadSqlServerDdl();
        foreach (var table in new[] { "OrderHeader", "OrderDetail", "OperationLog" })
        {
            var volumeColumns = ParseArchiveSchemaColumns(SqlServerArchiveStore.SchemaSql, table);
            var mainColumns = ParseMainDdlColumns(mainDdl, table);

            Assert.Equal(mainColumns.Count, volumeColumns.Count);
            Assert.Equal(mainColumns.Select(column => column.Name).ToArray(), volumeColumns.Select(column => column.Name).ToArray());
            Assert.Equal(mainColumns.Select(column => column.Type).ToArray(), volumeColumns.Select(column => column.Type).ToArray());
        }

        // 卷内不复制主库外键/业务索引（仅主键）。
        Assert.DoesNotContain("REFERENCES", SqlServerArchiveStore.SchemaSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FOREIGN KEY", SqlServerArchiveStore.SchemaSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CREATE INDEX", SqlServerArchiveStore.SchemaSql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CREATE UNIQUE INDEX", SqlServerArchiveStore.SchemaSql, StringComparison.OrdinalIgnoreCase);

        var metaColumns = ParseArchiveSchemaColumns(SqlServerArchiveStore.ArchiveMetaSchemaSql, "ArchiveMeta");
        Assert.Equal(
            ["VolumeMonth", "SchemaVersion", "SealedAt", "RowCountOrder", "RowCountDetail", "Checksum", "KdsVersion"],
            metaColumns.Select(column => column.Name).ToArray());
    }

    // ── 只读连接串：ApplicationIntent=ReadOnly（§5.4） ─────────────────────────

    [Fact]
    public void ReadOnlyArchiveConnectionString_UsesApplicationIntentReadOnly_AndClonesInstanceSettings()
    {
        var readOnly = SqlServerArchiveStore.BuildArchiveConnectionString(MainConnectionString, "KdsArchive_2026_10", readOnly: true);
        var builder = new SqlConnectionStringBuilder(readOnly);
        Assert.Equal("KdsArchive_2026_10", builder.InitialCatalog);
        Assert.Equal(ApplicationIntent.ReadOnly, builder.ApplicationIntent);
        Assert.False(builder.Pooling);
        // 实例/认证/加密参数沿用主库连接串（SqlConnectionStringBuilder.DataSource 主机部分）。
        Assert.Contains("localhost", builder.DataSource, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ReadOnly", readOnly, StringComparison.Ordinal);

        var readWrite = SqlServerArchiveStore.BuildArchiveConnectionString(MainConnectionString, "KdsArchive_2026_10", readOnly: false);
        Assert.Equal(ApplicationIntent.ReadWrite, new SqlConnectionStringBuilder(readWrite).ApplicationIntent);
    }

    // ── 契约测试骨架/工厂：provider → 实现（DI 分支口径，卡 11 目标 2） ──────────

    [Fact]
    public void ArchiveStoreFactory_SelectsImplementationByProvider()
    {
        var sqlite = ArchiveStoreFactory.Create("Sqlite", "/tmp/archive", "Data Source=/tmp/kds.db", vacuumOnSeal: false, kdsVersion: "tests");
        Assert.IsType<SqliteArchiveStore>(sqlite);
        Assert.Equal("Sqlite", sqlite.Engine);
        Assert.False(sqlite is IArchiveCrossDatabaseMoveStore);

        var sqlServer = ArchiveStoreFactory.Create("SqlServer", "/tmp/archive-ignored", MainConnectionString, vacuumOnSeal: true, kdsVersion: "tests");
        var serverStore = Assert.IsType<SqlServerArchiveStore>(sqlServer);
        Assert.Equal("SqlServer", serverStore.Engine);
        Assert.Equal("KdsMain", serverStore.MainDatabaseName);
        // SQL Server 同实例跨库单事务：写卷 + 校验 + 删主库 → ArchiveMoveService 跳过自己的 EF DELETE（仍推水位）。
        var crossDb = Assert.IsAssignableFrom<IArchiveCrossDatabaseMoveStore>(sqlServer);
        Assert.True(crossDb.DeletesMainRowsOnMove);
        // 封卷附加原语（Master 时钟 / 营业日边界）两套实现都提供。
        Assert.IsAssignableFrom<IArchiveVolumeStoreProbe>(sqlServer);

        // provider 大小写不敏感（与 KdsApiOptions 解析口径一致）；未知值按 SQLite。
        Assert.IsType<SqlServerArchiveStore>(ArchiveStoreFactory.Create("sqlserver", "/tmp/a", MainConnectionString));
        Assert.IsType<SqliteArchiveStore>(ArchiveStoreFactory.Create(null, "/tmp/a", "Data Source=/tmp/kds.db"));

        // 主库连接串缺 Database → 显式拒绝（三部分名与跨库依赖主库名）。
        Assert.Throws<ArgumentException>(() =>
            new SqlServerArchiveStore("Server=localhost;Integrated Security=True;TrustServerCertificate=True;"));
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static List<DdlColumn> ParseArchiveSchemaColumns(string schemaSql, string table)
    {
        var pattern = @"CREATE TABLE \[dbo\]\.\[" + Regex.Escape(table) + @"\]\s*\((.*?)\n\);";
        var match = Regex.Match(schemaSql, pattern, RegexOptions.Singleline);
        Assert.True(match.Success, $"SqlServerArchiveStore.SchemaSql 缺少 {table}");
        return ParseColumns(match.Groups[1].Value, bracketed: true);
    }

    private static List<DdlColumn> ParseMainDdlColumns(string ddl, string table)
    {
        var pattern = @"CREATE TABLE\s+" + Regex.Escape(table) + @"\s*\((.*?)\n\);";
        var match = Regex.Match(ddl, pattern, RegexOptions.Singleline);
        Assert.True(match.Success, $"主库 SQL Server DDL 缺少 {table}");
        return ParseColumns(match.Groups[1].Value, bracketed: false);
    }

    private static List<DdlColumn> ParseColumns(string body, bool bracketed)
    {
        var columns = new List<DdlColumn>();
        foreach (var rawLine in body.Split('\n'))
        {
            var commentIndex = rawLine.IndexOf("--", StringComparison.Ordinal);
            var line = (commentIndex >= 0 ? rawLine[..commentIndex] : rawLine).Trim().TrimEnd(',');
            if (line.Length == 0)
            {
                continue;
            }

            var tokens = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var name = bracketed ? tokens[0].Trim('[', ']') : tokens[0];
            var type = tokens[1].ToLowerInvariant();
            columns.Add(new DdlColumn(name, type));
        }

        return columns;
    }

    private static string LoadSqlServerDdl()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "docs", "Prd", "KDS-DDL-SqlServer.sql");
            if (File.Exists(candidate))
            {
                var raw = File.ReadAllText(candidate);
                var marker = raw.IndexOf("KDS-UPGRADE-SCRIPT-BEGIN", StringComparison.Ordinal);
                return marker < 0 ? raw : raw[..marker];
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("找不到 docs/Prd/KDS-DDL-SqlServer.sql（测试需在仓库内运行）");
    }

    private sealed record DdlColumn(string Name, string Type);
}
