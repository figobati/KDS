namespace Kds.Infrastructure.Tests;

using Kds.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 建库契约测试：迁移产物必须与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> 对齐（29 表 / 72 索引），且模型不漂移。
/// </summary>
public sealed class SchemaContractTests
{
    [Fact]
    public async Task Migrate_CreatesExactly29Tables_MatchingDdl()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        await context.Database.MigrateAsync();

        var actual = SqliteTestDatabase.ReadUserTableNames(context).Order(StringComparer.Ordinal).ToList();
        var expected = DdlContract.TableNames.Order(StringComparer.Ordinal).ToList();

        Assert.Equal(29, expected.Count);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Migrate_CreatesExactly72Indexes_MatchingDdl()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        await context.Database.MigrateAsync();

        var actual = SqliteTestDatabase.ReadUserIndexNames(context).Order(StringComparer.Ordinal).ToList();
        var expected = DdlContract.IndexNames.Order(StringComparer.Ordinal).ToList();

        Assert.Equal(72, expected.Count);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task Migrate_LeavesNoPendingMigrations()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        await context.Database.MigrateAsync();

        var applied = await context.Database.GetAppliedMigrationsAsync();
        var pending = await context.Database.GetPendingMigrationsAsync();

        Assert.NotEmpty(applied);
        Assert.Empty(pending);
    }

    [Fact]
    public async Task Model_HasNoPendingChanges_AgainstMigrationSnapshot()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        // 先让上下文构建模型，再比对迁移快照
        _ = context.Model;

        var hasPendingChanges = context.Database.HasPendingModelChanges();

        Assert.False(hasPendingChanges, "实体/配置改了但没生成迁移：模型已漂移（PRD 07 §8.6.3 第 4 坑）");
    }
}
