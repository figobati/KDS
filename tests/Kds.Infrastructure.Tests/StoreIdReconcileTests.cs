namespace Kds.Infrastructure.Tests;

using System.Data;
using System.Globalization;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 启动期 <c>StoreId</c> 值迁移（<c>docs/Design/store-id-string-migration.md</c> §3.9 / §4.4）：
/// 旧种子 Guid <c>StoreId</c> 在 25 张表里由 <see cref="StoreIdentityReconciler"/> 单事务改写为配置值，行数守恒、重复执行幂等。
/// </summary>
public sealed class StoreIdReconcileTests
{
    [Fact]
    public async Task Reconcile_rewrites_legacy_guid_store_id_across_25_tables()
    {
        using var database = new SqliteTestDatabase();
        await using (var context = database.CreateContext())
        {
            await new KdsDatabaseInitializer(context).InitializeAsync();
        }

        List<string> tables;
        Dictionary<string, long> rowCountsBefore;
        await using (var context = database.CreateContext())
        {
            tables = await ReadStoreIdTablesAsync(context);
            Assert.Equal(25, tables.Count);
            Assert.Contains("StoreConfig", tables);

            var seedStore = await context.StoreConfigs.AsNoTracking().SingleAsync();
            Assert.Equal(SeedIdentifiers.StoreId, seedStore.StoreId);

            rowCountsBefore = await ReadRowCountsAsync(context, tables);
            Assert.True(rowCountsBefore.Values.Sum() > 0);

            // 模拟旧库：25 张表全部行 StoreId 改回旧种子 Guid
            foreach (var table in tables)
            {
                var affected = await ExecuteAsync(
                    context,
                    "UPDATE \"" + table + "\" SET \"StoreId\" = $legacy WHERE \"StoreId\" = $current;",
                    ("$legacy", SeedIdentifiers.LegacyStoreId),
                    ("$current", SeedIdentifiers.StoreId));
                Assert.Equal(rowCountsBefore[table], affected);
                await AssertStoreIdCountAsync(context, table, SeedIdentifiers.LegacyStoreId, rowCountsBefore[table]);
            }
        }

        await using (var context = database.CreateContext())
        {
            var result = await new StoreIdentityReconciler(context).ReconcileAsync(SeedIdentifiers.StoreId);

            Assert.Equal(SeedIdentifiers.StoreId, result.StoreId);
            Assert.Equal(SeedIdentifiers.LegacyStoreId, result.ReboundFrom);
            Assert.Equal(rowCountsBefore.Values.Sum(), (long)result.ReboundRows);
        }

        await using (var context = database.CreateContext())
        {
            foreach (var table in tables)
            {
                await AssertStoreIdCountAsync(context, table, SeedIdentifiers.StoreId, rowCountsBefore[table]);
                Assert.Equal(rowCountsBefore[table], await CountRowsAsync(context, table));
            }

            var store = await context.StoreConfigs.AsNoTracking().SingleAsync();
            Assert.Equal(SeedIdentifiers.StoreId, store.StoreId);
            Assert.DoesNotContain(
                SeedIdentifiers.LegacyStoreId,
                await ReadDistinctStoreIdsAsync(context, tables),
                StringComparer.Ordinal);
        }
    }

    [Fact]
    public async Task Reconcile_is_idempotent_when_run_again()
    {
        using var database = new SqliteTestDatabase();
        await using (var context = database.CreateContext())
        {
            await new KdsDatabaseInitializer(context).InitializeAsync();
        }

        List<string> tables;
        Dictionary<string, long> rowCounts;
        await using (var context = database.CreateContext())
        {
            tables = await ReadStoreIdTablesAsync(context);
            Assert.Equal(25, tables.Count);

            // 模拟旧库
            foreach (var table in tables)
            {
                await ExecuteAsync(
                    context,
                    "UPDATE \"" + table + "\" SET \"StoreId\" = $legacy WHERE \"StoreId\" = $current;",
                    ("$legacy", SeedIdentifiers.LegacyStoreId),
                    ("$current", SeedIdentifiers.StoreId));
            }

            rowCounts = await ReadRowCountsAsync(context, tables);
        }

        await using (var context = database.CreateContext())
        {
            var first = await new StoreIdentityReconciler(context).ReconcileAsync(SeedIdentifiers.StoreId);
            Assert.Equal(SeedIdentifiers.StoreId, first.StoreId);
            Assert.Equal(SeedIdentifiers.LegacyStoreId, first.ReboundFrom);
            Assert.Equal(rowCounts.Values.Sum(), (long)first.ReboundRows);
        }

        await using (var context = database.CreateContext())
        {
            // 第二次直接跑 Reconciler：不改写、不报旧值，结果一致
            var second = await new StoreIdentityReconciler(context).ReconcileAsync(SeedIdentifiers.StoreId);
            Assert.Equal(SeedIdentifiers.StoreId, second.StoreId);
            Assert.Null(second.ReboundFrom);
            Assert.Equal(0, second.ReboundRows);
        }

        await using (var context = database.CreateContext())
        {
            // 再走完整启动路径：Reconciler no-op + 种子不重复插
            var report = await new KdsDatabaseInitializer(context).InitializeAsync();
            Assert.Equal(SeedIdentifiers.StoreId, report.StoreId);
            Assert.Null(report.StoreIdReboundFrom);
            Assert.Equal(0, report.StoreIdReboundRows);
            Assert.True(report.SeedAlreadyApplied);
            Assert.Equal(0, report.SeedInsertedRows);

            foreach (var table in tables)
            {
                await AssertStoreIdCountAsync(context, table, SeedIdentifiers.StoreId, rowCounts[table]);
                Assert.Equal(rowCounts[table], await CountRowsAsync(context, table));
            }
        }
    }

    private static async Task<List<string>> ReadStoreIdTablesAsync(KdsDbContext context)
    {
        var connection = await OpenAsync(context);
        var allTables = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '__EF%' ORDER BY name;";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                allTables.Add(reader.GetString(0));
            }
        }

        var result = new List<string>();
        foreach (var table in allTables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA table_info(\"" + table + "\");";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (string.Equals(reader.GetString(1), "StoreId", StringComparison.Ordinal))
                {
                    result.Add(table);
                    break;
                }
            }
        }

        return result;
    }

    private static async Task<Dictionary<string, long>> ReadRowCountsAsync(KdsDbContext context, IEnumerable<string> tables)
    {
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            counts[table] = await CountRowsAsync(context, table);
        }

        return counts;
    }

    private static Task<long> CountRowsAsync(KdsDbContext context, string table)
        => ScalarLongAsync(context, "SELECT COUNT(*) FROM \"" + table + "\";");

    private static Task<long> CountWithStoreIdAsync(KdsDbContext context, string table, string storeId)
        => ScalarLongAsync(
            context,
            "SELECT COUNT(*) FROM \"" + table + "\" WHERE \"StoreId\" = $storeId;",
            ("$storeId", storeId));

    private static async Task AssertStoreIdCountAsync(KdsDbContext context, string table, string storeId, long expectedRows)
    {
        Assert.Equal(expectedRows, await CountWithStoreIdAsync(context, table, storeId));
    }

    private static async Task<IReadOnlyList<string>> ReadDistinctStoreIdsAsync(KdsDbContext context, IEnumerable<string> tables)
    {
        var connection = await OpenAsync(context);
        var values = new List<string>();
        foreach (var table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT DISTINCT \"StoreId\" FROM \"" + table + "\";";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                values.Add(reader.GetString(0));
            }
        }

        return values.Distinct(StringComparer.Ordinal).ToList();
    }

    private static async Task<int> ExecuteAsync(
        KdsDbContext context,
        string sql,
        params (string Name, string Value)[] parameters)
    {
        var connection = await OpenAsync(context);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        AddParameters(command, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarLongAsync(
        KdsDbContext context,
        string sql,
        params (string Name, string Value)[] parameters)
    {
        var connection = await OpenAsync(context);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        AddParameters(command, parameters);
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? 0 : Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    private static void AddParameters(
        System.Data.Common.DbCommand command,
        (string Name, string Value)[] parameters)
    {
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    private static async Task<System.Data.Common.DbConnection> OpenAsync(KdsDbContext context)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        return connection;
    }
}
