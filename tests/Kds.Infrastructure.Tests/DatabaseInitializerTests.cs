namespace Kds.Infrastructure.Tests;

using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 自动建库（PRD 10 §13.10.1）：建目录 → 建库（page_size / auto_vacuum 定死）→ 迁移 → 种子，且幂等。
/// </summary>
public sealed class DatabaseInitializerTests
{
    [Fact]
    public async Task Initialize_OnFreshDatabase_CreatesFileAndAppliesMigrations()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        var report = await new KdsDatabaseInitializer(context).InitializeAsync();

        Assert.True(report.DatabaseCreated);
        Assert.True(File.Exists(database.DatabasePath));
        Assert.Equal(Path.GetFullPath(database.DatabasePath), report.DatabasePath);
        Assert.Equal(0, report.AppliedMigrationCountBefore);
        Assert.True(report.AppliedMigrationCount >= 1);
        Assert.Equal(0, report.PendingMigrationCount);
        Assert.True(report.IsReady);
        Assert.Equal("Microsoft.EntityFrameworkCore.Sqlite", report.Provider);
    }

    [Fact]
    public async Task Initialize_SetsCreationPragmas_PageSize4096AndIncrementalAutoVacuum()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        var report = await new KdsDatabaseInitializer(context).InitializeAsync();

        // 建库参数创建后不可改，必须在建表前定死（PRD 10 §13.10.1）
        Assert.Equal(4096, report.SqlitePageSize);
        Assert.Equal(SqliteAutoVacuumMode.Incremental, report.SqliteAutoVacuum);
    }

    [Fact]
    public async Task Initialize_Twice_IsIdempotent()
    {
        using var database = new SqliteTestDatabase();

        int firstTables;
        int firstMigrationCount;
        int firstSeedRows;
        await using (var context = database.CreateContext())
        {
            var first = await new KdsDatabaseInitializer(context).InitializeAsync();
            firstSeedRows = first.SeedInsertedRows;
            firstMigrationCount = first.AppliedMigrationCount;
            firstTables = SqliteTestDatabase.ReadUserTableNames(context).Count;

            Assert.True(firstSeedRows > 0);
            Assert.False(first.SeedAlreadyApplied);
        }

        await using (var context = database.CreateContext())
        {
            var second = await new KdsDatabaseInitializer(context).InitializeAsync();

            Assert.False(second.DatabaseCreated);
            Assert.Equal(firstMigrationCount, second.AppliedMigrationCountBefore);
            Assert.Equal(firstMigrationCount, second.AppliedMigrationCount);
            Assert.Equal(0, second.SeedInsertedRows);
            Assert.True(second.SeedAlreadyApplied);
            Assert.Equal(firstTables, SqliteTestDatabase.ReadUserTableNames(context).Count);
            Assert.Equal(0, second.PendingMigrationCount);
        }
    }

    [Fact]
    public async Task Initialize_CreatesDataDirectoryWhenMissing()
    {
        using var database = new SqliteTestDatabase();
        var nestedPath = Path.Combine(Path.GetDirectoryName(database.DatabasePath)!, "data", "kds.db");

        await using var context = new KdsDbContext(
            new DbContextOptionsBuilder<KdsDbContext>()
                .UseSqlite($"Data Source={nestedPath};Pooling=False")
                .Options);

        var report = await new KdsDatabaseInitializer(context).InitializeAsync();

        Assert.True(File.Exists(nestedPath));
        Assert.Equal(Path.GetFullPath(nestedPath), report.DatabasePath);
        Assert.True(report.DatabaseCreated);
        Assert.True(report.SeedInsertedRows > 0);

        SqliteConnection.ClearAllPools();
    }
}
