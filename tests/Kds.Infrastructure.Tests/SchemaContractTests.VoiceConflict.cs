namespace Kds.Infrastructure.Tests;

using System.Globalization;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

/// <summary>
/// 语音冲突策略卡 1（设计 <c>docs/Design/voice-playback-conflict-policy.md</c> §4.1）：两份 DDL 新库段 + 升级段
/// 逐列对齐（<c>TerminalConfig.VoiceConflictPolicy</c>），29 表 / 77 索引不变，SQLite 迁移 Up/Down 往返。
/// </summary>
public sealed partial class SchemaContractTests
{
    /// <summary><c>AddVoiceConflictPolicy</c> 之前的最后一个迁移。</summary>
    private const string VoiceConflictPreviousMigration = "20261229111117_AddVoicePlaybackColumns";

    [Fact]
    public void Ddl_VoiceConflict_AddsOneColumnOnBothEngines()
    {
        var sqlite = ParseDdlTables(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"), isSqlServer: false);
        var sqlServer = ParseDdlTables(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"), isSqlServer: true);

        Assert.Equal(29, sqlite.Count);
        Assert.Equal(29, sqlServer.Count);
        Assert.Equal(29, DdlContract.TableNames.Count);
        Assert.Equal(77, DdlContract.IndexNames.Count);

        Assert.True(sqlite["TerminalConfig"].ContainsKey("VoiceConflictPolicy"), "KDS-DDL-SQLite.sql 缺 TerminalConfig.VoiceConflictPolicy");
        Assert.True(sqlServer["TerminalConfig"].ContainsKey("VoiceConflictPolicy"), "KDS-DDL-SqlServer.sql 缺 TerminalConfig.VoiceConflictPolicy");

        // 非空（NOT NULL）+ 类型族 text
        Assert.False(sqlite["TerminalConfig"]["VoiceConflictPolicy"].Nullable);
        Assert.False(sqlServer["TerminalConfig"]["VoiceConflictPolicy"].Nullable);
        Assert.Equal("text", sqlite["TerminalConfig"]["VoiceConflictPolicy"].TypeClass);
        Assert.Equal("text", sqlServer["TerminalConfig"]["VoiceConflictPolicy"].TypeClass);

        // 新库段逐字：SQLite TEXT NOT NULL DEFAULT 'Queue'；SQL Server nvarchar(16) NOT NULL CONSTRAINT ... DEFAULT N'Queue'
        var sqliteLine = FindColumnLine(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"), "VoiceConflictPolicy");
        Assert.Contains("TEXT", sqliteLine);
        Assert.Contains("NOT NULL", sqliteLine);
        Assert.Contains("DEFAULT 'Queue'", sqliteLine);

        var sqlServerLine = FindColumnLine(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"), "VoiceConflictPolicy");
        Assert.Contains("nvarchar(16)", sqlServerLine);
        Assert.Contains("NOT NULL", sqlServerLine);
        Assert.Contains("DF_TerminalConfig_Vcp", sqlServerLine);
        Assert.Contains("DEFAULT N'Queue'", sqlServerLine);
    }

    [Fact]
    public void Ddl_UpgradeScripts_ContainVoiceConflictAlterStatements()
    {
        var sqliteLegacy = NormalizeUpgradeLines(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"));
        var sqlServerLegacy = NormalizeUpgradeLines(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"));

        Assert.Contains("ALTER TABLE TerminalConfig ADD COLUMN VoiceConflictPolicy TEXT NOT NULL DEFAULT 'Queue';", sqliteLegacy);
        Assert.Contains("ALTER TABLE TerminalConfig ADD VoiceConflictPolicy nvarchar(16) NOT NULL CONSTRAINT DF_TerminalConfig_Vcp DEFAULT N'Queue';", sqlServerLegacy);
    }

    [Fact]
    public async Task Migrate_AddVoiceConflictPolicy_UpAddsColumnWithDefault_AndDownRemovesIt()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();

        // 升级前：停在上一版 schema
        await migrator.MigrateAsync(VoiceConflictPreviousMigration);
        Assert.Equal(
            0,
            await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('TerminalConfig') WHERE name = 'VoiceConflictPolicy';"));

        // 存量行（建列前写入）：升级后新列应拿到默认值 Queue
        var legacyTerminalUid = Guid.NewGuid();
        await context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO TerminalConfig (Uid, StoreId, TerminalCode, TerminalName, CreatedAt, UpdatedAt)
            VALUES ($uid, 'S-LEGACY', 'LEGACY-01', '存量屏', '2026-12-01T00:00:00+08:00', '2026-12-01T00:00:00+08:00');
            """,
            new SqliteParameter("$uid", legacyTerminalUid));

        // 升到本版
        await migrator.MigrateAsync();

        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('TerminalConfig') WHERE name = 'VoiceConflictPolicy' AND type = 'TEXT' AND \"notnull\" = 1 AND dflt_value = '''Queue''';"));
        Assert.Equal(29, SqliteTestDatabase.ReadUserTableNames(context).Count);
        Assert.Equal(77, SqliteTestDatabase.ReadUserIndexNames(context).Count);

        // 存量行：新列默认值 Queue（行为与现状逐字一致）
        context.ChangeTracker.Clear();
        var migrated = await context.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == legacyTerminalUid);
        Assert.Equal("Queue", migrated.VoiceConflictPolicy);

        // 新列可写可读
        migrated.VoiceConflictPolicy = "Preempt";
        context.TerminalConfigs.Update(migrated);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var updated = await context.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == legacyTerminalUid);
        Assert.Equal("Preempt", updated.VoiceConflictPolicy);

        // Down 可往返：列移除，存量行保留
        await migrator.MigrateAsync(VoiceConflictPreviousMigration);

        Assert.Equal(
            0,
            await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('TerminalConfig') WHERE name = 'VoiceConflictPolicy';"));
        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM TerminalConfig WHERE Uid = $uid;",
                new SqliteParameter("$uid", legacyTerminalUid)));

        // 再升回来：终态一致
        await migrator.MigrateAsync();

        Assert.Equal(
            1,
            await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('TerminalConfig') WHERE name = 'VoiceConflictPolicy';"));
        Assert.Equal(77, SqliteTestDatabase.ReadUserIndexNames(context).Count);
    }

    private static string FindColumnLine(string path, string column)
    {
        var line = File.ReadAllLines(path)
            .FirstOrDefault(l => l.TrimStart().StartsWith(column + " ", StringComparison.Ordinal));
        Assert.NotNull(line);
        return line!;
    }
}
