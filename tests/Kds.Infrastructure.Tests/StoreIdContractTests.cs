namespace Kds.Infrastructure.Tests;

using System.Text.Json;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// <c>StoreId</c> 契约比对：schema 的 <c>maxLength</c>、<see cref="StoreIdRules"/> 常量、EF 配置 <c>HasMaxLength</c> 三者一致。
/// </summary>
public sealed class StoreIdContractTests
{
    [Fact]
    public void Common_schema_StoreId_maxLength_matches_contract_rule()
    {
        Assert.Equal(32, StoreIdRules.ContractMaxLength);

        using var document = JsonDocument.Parse(File.ReadAllText(CommonSchemaPath));
        var storeId = document.RootElement.GetProperty("$defs").GetProperty("StoreId");

        Assert.Equal("string", storeId.GetProperty("type").GetString());
        Assert.Equal(1, storeId.GetProperty("minLength").GetInt32());
        Assert.Equal(StoreIdRules.ContractMaxLength, storeId.GetProperty("maxLength").GetInt32());
        Assert.False(storeId.TryGetProperty("pattern", out _));
    }

    [Fact]
    public async Task Ef_configurations_StoreId_maxLength_matches_db_rule()
    {
        Assert.Equal(32, StoreIdRules.DbMaxLength);

        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        var storeIdProperties = context.Model
            .GetEntityTypes()
            .Select(entityType => entityType.FindProperty("StoreId"))
            .Where(property => property is not null)
            .Select(property => property!)
            .ToList();

        Assert.Equal(25, storeIdProperties.Count);
        Assert.All(storeIdProperties, property =>
        {
            Assert.Equal(StoreIdRules.DbMaxLength, property.GetMaxLength());
            Assert.False(property.IsNullable);
        });
    }

    private static string CommonSchemaPath
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                var candidate = Path.Combine(directory.FullName, "docs", "Prd", "schema", "common.schema.json");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            throw new FileNotFoundException("找不到 docs/Prd/schema/common.schema.json（测试需在仓库内运行）");
        }
    }
}
