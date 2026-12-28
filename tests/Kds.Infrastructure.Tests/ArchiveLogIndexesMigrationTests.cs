namespace Kds.Infrastructure.Tests;

using Kds.Core.Archive;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

/// <summary>
/// 归档/营业日/日志卡 1 数据层增量验收（设计 <c>docs/Design/archive-businessday-logs.md</c> §3.1 / §6.3）：
/// 迁移 <c>AddArchiveLogIndexes</c> 建/删两索引，且副本投影列序与实体属性声明序一致。
/// </summary>
public sealed class ArchiveLogIndexesMigrationTests
{
    /// <summary><c>AddArchiveLogIndexes</c> 之前的最后一个迁移。</summary>
    private const string PreviousMigration = "20261226203530_AddReportStatColumns";

    [Fact]
    public async Task Migrate_AddArchiveLogIndexes_CreatesBothIndexesOnExpectedTables()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();

        await migrator.MigrateAsync(PreviousMigration);
        Assert.Equal(
            0,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('IX_OperationLog_Biz_Action', 'IX_EventLog_Time');"));

        await migrator.MigrateAsync();

        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_OperationLog_Biz_Action' AND tbl_name = 'OperationLog';"));
        Assert.Equal(
            1,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'IX_EventLog_Time' AND tbl_name = 'EventLog';"));

        Assert.Equal(
            new[] { "BusinessDate", "Action" },
            await IndexColumnsAsync(context, "IX_OperationLog_Biz_Action"));
        Assert.Equal(
            new[] { "ReceivedAt" },
            await IndexColumnsAsync(context, "IX_EventLog_Time"));
    }

    [Fact]
    public async Task Migrate_AddArchiveLogIndexes_DownDropsBothIndexes_AndUpRebuilds()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();

        await migrator.MigrateAsync();
        Assert.Equal(
            2,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('IX_OperationLog_Biz_Action', 'IX_EventLog_Time');"));

        await migrator.MigrateAsync(PreviousMigration);
        Assert.Equal(
            0,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('IX_OperationLog_Biz_Action', 'IX_EventLog_Time');"));

        await migrator.MigrateAsync();
        Assert.Equal(
            2,
            await ScalarAsync(
                context,
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('IX_OperationLog_Biz_Action', 'IX_EventLog_Time');"));
    }

    [Fact]
    public async Task Model_HasNoPendingChanges_AfterArchiveLogIndexes()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        _ = context.Model;

        Assert.False(context.Database.HasPendingModelChanges(), "实体/配置改了但快照没同步（HasPendingModelChanges 必须为 false）");
    }

    [Fact]
    public void ChecksumColumns_MatchEntityPropertyDeclarationOrder()
    {
        var headerProperties = typeof(OrderHeader).GetProperties().Select(p => p.Name).ToList();
        var detailProperties = typeof(OrderDetail).GetProperties().Select(p => p.Name).ToList();

        Assert.Equal(25, headerProperties.Count);
        Assert.Equal(85, detailProperties.Count);
        Assert.Equal(headerProperties, ArchiveChecksum.OrderHeaderColumns);
        Assert.Equal(detailProperties, ArchiveChecksum.OrderDetailColumns);
    }

    private static async Task<long> ScalarAsync(KdsDbContext context, string sql)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<List<string>> IndexColumnsAsync(KdsDbContext context, string indexName)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT name FROM pragma_index_info('{indexName}') ORDER BY seqno;";
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }
}
