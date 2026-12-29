namespace Kds.Infrastructure.Tests;

using System.Globalization;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Voice;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

/// <summary>
/// 语音播报落点卡 1（设计 <c>docs/Design/voice-screen-playback.md</c> §4.1）：SQLite 迁移
/// <c>AddVoicePlaybackColumns</c> 只加 3 列（不动索引/表数）、存量行默认值、可写可读、Down 往返。
/// </summary>
public sealed class VoicePlaybackSchemaTests
{
    /// <summary><c>AddVoicePlaybackColumns</c> 之前的最后一个迁移。</summary>
    private const string PreviousMigration = "20261229050000_AddArchiveLogIndexes";

    [Fact]
    public async Task Migrate_AddVoicePlaybackColumns_UpAddsThreeColumnsWithDefaults_AndDownRemovesThem()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();

        // 升级前：停在上一版 schema
        await migrator.MigrateAsync(PreviousMigration);
        Assert.Equal(
            0,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('StoreConfig') WHERE name IN ('VoiceOutput', 'VoiceTerminalId');")
            + await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('CallLog') WHERE name = 'PlayTerminalId';"));

        // 存量行（建列前写入）：新列应拿到默认值 / NULL
        var legacyStoreUid = Guid.NewGuid();
        var legacyCallLogUid = Guid.NewGuid();
        await context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO StoreConfig (Uid, StoreId, StoreCode, StoreName, CreatedAt, UpdatedAt)
            VALUES ($uid, 'S-LEGACY', 'LEGACY', '存量门店', '2026-12-01T00:00:00+08:00', '2026-12-01T00:00:00+08:00');
            """,
            new SqliteParameter("$uid", legacyStoreUid));
        await context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO CallLog (Uid, StoreId, TriggerSource, SpeakResult, BusinessDate, CreatedAt)
            VALUES ($uid, 'S-LEGACY', 'Manual', 'Skipped', '2026-12-01', '2026-12-01T00:00:00+08:00');
            """,
            new SqliteParameter("$uid", legacyCallLogUid));

        // 升到本版
        await migrator.MigrateAsync();

        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('StoreConfig') WHERE name = 'VoiceOutput' AND type = 'TEXT' AND \"notnull\" = 1 AND dflt_value = '''Screen''';"));
        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('StoreConfig') WHERE name = 'VoiceTerminalId' AND type = 'TEXT' AND \"notnull\" = 0;"));
        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('CallLog') WHERE name = 'PlayTerminalId' AND type = 'TEXT' AND \"notnull\" = 0;"));
        Assert.Equal(77, SqliteTestDatabase.ReadUserIndexNames(context).Count);
        Assert.Equal(29, SqliteTestDatabase.ReadUserTableNames(context).Count);

        // 存量行：新列默认值 / NULL
        context.ChangeTracker.Clear();
        var migratedStore = await context.StoreConfigs.AsNoTracking().SingleAsync(x => x.Uid == legacyStoreUid);
        Assert.Equal("Screen", migratedStore.VoiceOutput);
        Assert.Null(migratedStore.VoiceTerminalId);

        var migratedCallLog = await context.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == legacyCallLogUid);
        Assert.Null(migratedCallLog.PlayTerminalId);

        // 新列可写可读（EF 实体属性类型/可空与 DDL 对齐）
        var targetTerminalId = Guid.NewGuid();
        migratedStore.VoiceOutput = "Master";
        migratedStore.VoiceTerminalId = targetTerminalId;
        migratedCallLog.PlayTerminalId = targetTerminalId;
        context.StoreConfigs.Update(migratedStore);
        context.CallLogs.Update(migratedCallLog);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var updatedStore = await context.StoreConfigs.AsNoTracking().SingleAsync(x => x.Uid == legacyStoreUid);
        Assert.Equal("Master", updatedStore.VoiceOutput);
        Assert.Equal(targetTerminalId, updatedStore.VoiceTerminalId);

        var updatedCallLog = await context.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == legacyCallLogUid);
        Assert.Equal(targetTerminalId, updatedCallLog.PlayTerminalId);

        // Down 可往返：三列移除，存量行保留
        await migrator.MigrateAsync(PreviousMigration);

        Assert.Equal(
            0,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('StoreConfig') WHERE name IN ('VoiceOutput', 'VoiceTerminalId');"));
        Assert.Equal(
            0,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('CallLog') WHERE name = 'PlayTerminalId';"));
        Assert.Equal(
            2,
            await ScalarAsync(
                context,
                "SELECT (SELECT COUNT(*) FROM StoreConfig WHERE Uid = $s) + (SELECT COUNT(*) FROM CallLog WHERE Uid = $c);",
                new SqliteParameter("$s", legacyStoreUid),
                new SqliteParameter("$c", legacyCallLogUid)));

        // 再升回来：终态一致
        await migrator.MigrateAsync();

        Assert.Equal(
            2,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('StoreConfig') WHERE name IN ('VoiceOutput', 'VoiceTerminalId');"));
        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM pragma_table_info('CallLog') WHERE name = 'PlayTerminalId';"));
        Assert.Equal(77, SqliteTestDatabase.ReadUserIndexNames(context).Count);
    }

    [Fact]
    public async Task Model_HasNoPendingChanges_AfterVoicePlaybackColumns()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        _ = context.Model;

        Assert.False(context.Database.HasPendingModelChanges(), "实体/配置改了但快照没同步（HasPendingModelChanges 必须为 false）");
    }

    [Fact]
    public void VoiceSkipReasons_include_VoiceTargetInvalid_column_value()
    {
        Assert.Equal("VoiceTargetInvalid", VoiceSkipReasons.VoiceTargetInvalid);
        Assert.Equal("QuietHours", VoiceSkipReasons.QuietHours);
        Assert.Equal("VoiceDisabled", VoiceSkipReasons.VoiceDisabled);
        Assert.Equal("TemplateEmpty", VoiceSkipReasons.TemplateEmpty);
        Assert.Equal("NoTts", VoiceSkipReasons.NoTts);
    }

    private static async Task<int> ScalarAsync(KdsDbContext context, string sql, params SqliteParameter[] parameters)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            command.Parameters.Add(parameter);
        }

        return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
