namespace Kds.Infrastructure.Tests;

using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

/// <summary>
/// STAGE_NO_STATION 有痕降级 · 卡A（设计 <c>docs/Design/stage-no-station-degradation.md</c> §4.5）：
/// <c>OperationLog.WarningCodes</c> 两份 DDL（新库建表段 + 存量升级段）逐列对齐，SQLite 迁移 Up/Down 往返，
/// 29 表 / 77 索引不变。
/// </summary>
public sealed partial class SchemaContractTests
{
    /// <summary><c>AddOperationLogWarningCodes</c> 之前的最后一个迁移。</summary>
    private const string WarningCodesPreviousMigration = "20261230100000_AddVoiceConflictPolicy";

    [Fact]
    public void Ddl_OperationLogWarningCodes_AddsOneNullableTextColumnOnBothEngines()
    {
        var sqlite = ParseDdlTables(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"), isSqlServer: false);
        var sqlServer = ParseDdlTables(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"), isSqlServer: true);

        Assert.Equal(29, sqlite.Count);
        Assert.Equal(29, sqlServer.Count);
        Assert.Equal(29, DdlContract.TableNames.Count);
        Assert.Equal(77, DdlContract.IndexNames.Count);

        Assert.True(sqlite["OperationLog"].ContainsKey("WarningCodes"), "KDS-DDL-SQLite.sql 缺 OperationLog.WarningCodes");
        Assert.True(sqlServer["OperationLog"].ContainsKey("WarningCodes"), "KDS-DDL-SqlServer.sql 缺 OperationLog.WarningCodes");
        Assert.True(sqlite["OperationLog"]["WarningCodes"].Nullable, "SQLite OperationLog.WarningCodes 须可空");
        Assert.True(sqlServer["OperationLog"]["WarningCodes"].Nullable, "SqlServer OperationLog.WarningCodes 须可空");
        Assert.Equal("text", sqlite["OperationLog"]["WarningCodes"].TypeClass);
        Assert.Equal("text", sqlServer["OperationLog"]["WarningCodes"].TypeClass);

        var sqliteLine = FindColumnLine(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"), "WarningCodes");
        Assert.Contains("TEXT", sqliteLine);

        var sqlServerLine = FindColumnLine(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"), "WarningCodes");
        Assert.Contains("nvarchar(200)", sqlServerLine);
        Assert.Contains("NULL", sqlServerLine);
    }

    [Fact]
    public void Ddl_UpgradeScripts_ContainOperationLogWarningCodesAlterStatements()
    {
        var sqliteLegacy = NormalizeUpgradeLines(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"));
        var sqlServerLegacy = NormalizeUpgradeLines(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"));

        Assert.Contains("ALTER TABLE OperationLog ADD COLUMN WarningCodes TEXT NULL;", sqliteLegacy);
        Assert.Contains("ALTER TABLE OperationLog ADD WarningCodes nvarchar(200) NULL;", sqlServerLegacy);
    }

    [Fact]
    public async Task Migrate_AddOperationLogWarningCodes_UpAddsNullableColumn_AndDownRemovesIt()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();

        await migrator.MigrateAsync(WarningCodesPreviousMigration);
        Assert.Equal(
            0,
            await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('OperationLog') WHERE name = 'WarningCodes';"));

        // 存量行（建列前写入）：升级后新列为 NULL、其余列保留
        var legacyUid = Guid.NewGuid();
        await context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO OperationLog (Uid, StoreId, Action, Result, Remark, BusinessDate, OccurredAt, CreatedAt)
            VALUES ($uid, 'S1', 'StageComplete', 'Success', NULL, '2026-12-30', '2026-12-30T10:00:00+08:00', '2026-12-30T10:00:00+08:00');
            """,
            new SqliteParameter("$uid", legacyUid));

        await migrator.MigrateAsync();

        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('OperationLog') WHERE name = 'WarningCodes' AND type = 'TEXT' AND \"notnull\" = 0;"));
        Assert.Equal(29, SqliteTestDatabase.ReadUserTableNames(context).Count);
        Assert.Equal(77, SqliteTestDatabase.ReadUserIndexNames(context).Count);

        context.ChangeTracker.Clear();
        var migrated = await context.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == legacyUid);
        Assert.Null(migrated.WarningCodes);
        Assert.Equal("Success", migrated.Result);

        // 新列可写可读
        migrated.WarningCodes = "STAGE_NO_STATION";
        context.OperationLogs.Update(migrated);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var updated = await context.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == legacyUid);
        Assert.Equal("STAGE_NO_STATION", updated.WarningCodes);

        // Down 可往返：列移除，存量行保留
        await migrator.MigrateAsync(WarningCodesPreviousMigration);

        Assert.Equal(
            0,
            await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('OperationLog') WHERE name = 'WarningCodes';"));
        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM OperationLog WHERE Uid = $uid;",
                new SqliteParameter("$uid", legacyUid)));

        // 再升回来：终态一致
        await migrator.MigrateAsync();

        Assert.Equal(
            1,
            await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('OperationLog') WHERE name = 'WarningCodes';"));
        Assert.Equal(77, SqliteTestDatabase.ReadUserIndexNames(context).Count);
    }
}
