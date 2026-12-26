namespace Kds.Infrastructure.Tests;

using System.Globalization;
using System.Text.RegularExpressions;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

/// <summary>
/// 建库契约测试：迁移产物必须与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> 对齐（29 表 / 75 索引）、双引擎 DDL 逐表对齐，且模型不漂移。
/// </summary>
public sealed partial class SchemaContractTests
{
    /// <summary>语音叫号数据层增量（设计 §7.3）之前的最后一个迁移。</summary>
    private const string PreviousMigration = "20261226063509_MovePrintLangToPrintRule";

    /// <summary>语音叫号增量新增的三列（表名 → 列名，设计 §7.1）。</summary>
    private static readonly (string Table, string Column)[] VoiceCallColumns =
    [
        ("VoiceTemplate", "PreviousBody"),
        ("VoiceTemplate", "PreviousIsEnabled"),
        ("CallLog", "SkipReason"),
    ];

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
    public async Task Migrate_CreatesExactly75Indexes_MatchingDdl()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();

        await context.Database.MigrateAsync();

        var actual = SqliteTestDatabase.ReadUserIndexNames(context).Order(StringComparer.Ordinal).ToList();
        var expected = DdlContract.IndexNames.Order(StringComparer.Ordinal).ToList();

        Assert.Equal(75, expected.Count);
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

    [Fact]
    public void Ddl_SqliteAndSqlServer_MatchPerTableColumns_NullabilityAndTypeClass()
    {
        var sqlite = ParseDdlTables(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"), isSqlServer: false);
        var sqlServer = ParseDdlTables(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"), isSqlServer: true);

        Assert.Equal(29, sqlite.Count);
        Assert.Equal(29, sqlServer.Count);
        Assert.Equal(sqlite.Keys.Order(StringComparer.Ordinal), sqlServer.Keys.Order(StringComparer.Ordinal));

        foreach (var table in sqlite.Keys.Order(StringComparer.Ordinal))
        {
            var left = sqlite[table];
            var right = sqlServer[table];

            Assert.Equal(left.Keys.Order(StringComparer.Ordinal), right.Keys.Order(StringComparer.Ordinal));

            foreach (var column in left.Keys.Order(StringComparer.Ordinal))
            {
                Assert.True(left[column].Nullable == right[column].Nullable, $"{table}.{column} 可空性两侧不一致");
                Assert.True(
                    left[column].TypeClass == right[column].TypeClass,
                    $"{table}.{column} 类型族两侧不一致：SQLite={left[column].TypeClass}，SqlServer={right[column].TypeClass}");
            }
        }

        // 语音叫号增量（设计 §7.1）：三列两侧都存在且可空
        foreach (var (table, column) in VoiceCallColumns)
        {
            Assert.True(sqlite[table].ContainsKey(column), $"KDS-DDL-SQLite.sql 缺 {table}.{column}");
            Assert.True(sqlServer[table].ContainsKey(column), $"KDS-DDL-SqlServer.sql 缺 {table}.{column}");
            Assert.True(sqlite[table][column].Nullable, $"KDS-DDL-SQLite.sql 的 {table}.{column} 须可空");
            Assert.True(sqlServer[table][column].Nullable, $"KDS-DDL-SqlServer.sql 的 {table}.{column} 须可空");
        }
    }

    [Fact]
    public void Ddl_UpgradeScripts_ContainVoiceCallAlterStatements()
    {
        var sqliteLegacy = NormalizeUpgradeLines(RepoFile("docs/Prd/KDS-DDL-SQLite.sql"));
        var sqlServerLegacy = NormalizeUpgradeLines(RepoFile("docs/Prd/KDS-DDL-SqlServer.sql"));

        Assert.Contains("ALTER TABLE VoiceTemplate ADD COLUMN PreviousBody TEXT;", sqliteLegacy);
        Assert.Contains("ALTER TABLE VoiceTemplate ADD COLUMN PreviousIsEnabled INTEGER;", sqliteLegacy);
        Assert.Contains("ALTER TABLE CallLog ADD COLUMN SkipReason TEXT;", sqliteLegacy);

        Assert.Contains("ALTER TABLE VoiceTemplate ADD PreviousBody nvarchar(500) NULL;", sqlServerLegacy);
        Assert.Contains("ALTER TABLE VoiceTemplate ADD PreviousIsEnabled bit NULL;", sqlServerLegacy);
        Assert.Contains("ALTER TABLE CallLog ADD SkipReason nvarchar(32) NULL;", sqlServerLegacy);
    }

    [Fact]
    public async Task Migrate_AddVoiceCallColumns_UpAddsThreeColumnsDownRemovesThem()
    {
        using var database = new SqliteTestDatabase();
        await using var context = database.CreateContext();
        var migrator = context.GetService<IMigrator>();

        // 升级前：停在上一版 schema
        await migrator.MigrateAsync(PreviousMigration);

        var legacyTemplateUid = Guid.NewGuid();
        var legacyCallLogUid = Guid.NewGuid();
        await context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO VoiceTemplate (Uid, StoreId, TemplateKind, Lang, Body, Variables, Version, IsEnabled, CreatedAt, UpdatedAt, UpdatedBy)
            VALUES ($uid, 's1', 'Call', 'zh-CN', '请取餐', NULL, 1, 1, '2026-12-01T00:00:00+08:00', '2026-12-01T00:00:00+08:00', 'seed');
            """,
            new SqliteParameter("$uid", legacyTemplateUid));
        await context.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO CallLog (Uid, StoreId, TriggerSource, SpeakResult, BusinessDate, CreatedAt)
            VALUES ($uid, 's1', 'Manual', 'Skipped', '2026-12-01', '2026-12-01T00:00:00+08:00');
            """,
            new SqliteParameter("$uid", legacyCallLogUid));

        // 升到本版：只 AddColumn × 3
        await migrator.MigrateAsync();

        Assert.Equal(1, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('VoiceTemplate') WHERE name = 'PreviousBody' AND type = 'TEXT' AND \"notnull\" = 0;"));
        Assert.Equal(1, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('VoiceTemplate') WHERE name = 'PreviousIsEnabled' AND type = 'INTEGER' AND \"notnull\" = 0;"));
        Assert.Equal(1, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('CallLog') WHERE name = 'SkipReason' AND type = 'TEXT' AND \"notnull\" = 0;"));
        Assert.Equal(75, SqliteTestDatabase.ReadUserIndexNames(context).Count);
        Assert.Equal(29, SqliteTestDatabase.ReadUserTableNames(context).Count);

        // 存量行保留，新列默认 NULL
        context.ChangeTracker.Clear();
        var migratedTemplate = await context.VoiceTemplates.SingleAsync(x => x.Uid == legacyTemplateUid);
        Assert.Equal("请取餐", migratedTemplate.Body);
        Assert.Null(migratedTemplate.PreviousBody);
        Assert.Null(migratedTemplate.PreviousIsEnabled);

        var migratedCallLog = await context.CallLogs.SingleAsync(x => x.Uid == legacyCallLogUid);
        Assert.Null(migratedCallLog.SkipReason);

        // 新列可写可读（回滚源 / SkipReason）
        migratedTemplate.PreviousBody = "请取餐（上一版）";
        migratedTemplate.PreviousIsEnabled = false;
        migratedCallLog.SkipReason = "QuietHours";
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var updatedTemplate = await context.VoiceTemplates.AsNoTracking().SingleAsync(x => x.Uid == legacyTemplateUid);
        Assert.Equal("请取餐（上一版）", updatedTemplate.PreviousBody);
        Assert.False(updatedTemplate.PreviousIsEnabled);

        var updatedCallLog = await context.CallLogs.AsNoTracking().SingleAsync(x => x.Uid == legacyCallLogUid);
        Assert.Equal("QuietHours", updatedCallLog.SkipReason);

        // Down 可往返：三列移除，存量行保留
        await migrator.MigrateAsync(PreviousMigration);

        Assert.Equal(0, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('VoiceTemplate') WHERE name IN ('PreviousBody', 'PreviousIsEnabled');"));
        Assert.Equal(0, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('CallLog') WHERE name = 'SkipReason';"));
        Assert.Equal(
            2,
            await ScalarAsync(
                context,
                "SELECT (SELECT COUNT(*) FROM VoiceTemplate WHERE Uid = $t) + (SELECT COUNT(*) FROM CallLog WHERE Uid = $c);",
                new SqliteParameter("$t", legacyTemplateUid),
                new SqliteParameter("$c", legacyCallLogUid)));

        // 再升回来：终态一致
        await migrator.MigrateAsync();

        Assert.Equal(2, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('VoiceTemplate') WHERE name IN ('PreviousBody', 'PreviousIsEnabled');"));
        Assert.Equal(1, await ScalarAsync(context, "SELECT COUNT(*) FROM pragma_table_info('CallLog') WHERE name = 'SkipReason';"));
        Assert.Equal(75, SqliteTestDatabase.ReadUserIndexNames(context).Count);
    }

    private static string RepoFile(string relativePath)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"找不到 {relativePath}（测试需在仓库内运行）");
    }

    /// <summary>解析 DDL「新库建表契约」段（到升级脚本起始标记为止）：表 → 列 → 可空 / 类型族。</summary>
    private static Dictionary<string, Dictionary<string, DdlColumn>> ParseDdlTables(string path, bool isSqlServer)
    {
        var tables = new Dictionary<string, Dictionary<string, DdlColumn>>(StringComparer.Ordinal);
        Dictionary<string, DdlColumn>? current = null;

        foreach (var line in File.ReadAllLines(path))
        {
            if (line.Contains("KDS-UPGRADE-SCRIPT-BEGIN", StringComparison.Ordinal))
            {
                break;
            }

            var trimmed = line.Trim();
            const string createTablePrefix = "CREATE TABLE ";
            if (trimmed.StartsWith(createTablePrefix, StringComparison.Ordinal))
            {
                var rest = trimmed[createTablePrefix.Length..];
                var end = rest.IndexOfAny([' ', '(']);
                var name = (end < 0 ? rest : rest[..end]).Trim('"');
                current = new Dictionary<string, DdlColumn>(StringComparer.Ordinal);
                tables[name] = current;
                continue;
            }

            if (current is null)
            {
                continue;
            }

            if (trimmed.StartsWith(");", StringComparison.Ordinal))
            {
                current = null;
                continue;
            }

            var comment = trimmed.IndexOf("--", StringComparison.Ordinal);
            if (comment >= 0)
            {
                trimmed = trimmed[..comment];
            }

            trimmed = trimmed.Trim().TrimEnd(',').Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            var tokenEnd = trimmed.IndexOfAny([' ', '\t']);
            if (tokenEnd < 0)
            {
                continue;
            }

            var columnName = trimmed[..tokenEnd].Trim('"');
            if (columnName.Equals("CONSTRAINT", StringComparison.OrdinalIgnoreCase)
                || columnName.Equals("PRIMARY", StringComparison.OrdinalIgnoreCase)
                || columnName.Equals("FOREIGN", StringComparison.OrdinalIgnoreCase)
                || columnName.Equals("UNIQUE", StringComparison.OrdinalIgnoreCase)
                || columnName.Equals("CHECK", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var restText = trimmed[tokenEnd..].Trim();
            var nullable = !restText.Contains("NOT NULL", StringComparison.OrdinalIgnoreCase);
            var typeMatch = TypeTokenRegex().Match(restText);
            var typeClass = ClassifyType(typeMatch.Success ? typeMatch.Groups[1].Value : restText, isSqlServer);
            current[columnName] = new DdlColumn(nullable, typeClass);
        }

        return tables;
    }

    private static string ClassifyType(string type, bool isSqlServer)
    {
        var lowered = type.ToLowerInvariant();
        if (isSqlServer)
        {
            if (lowered.StartsWith("nvarchar", StringComparison.Ordinal)
                || lowered.StartsWith("varchar", StringComparison.Ordinal)
                || lowered.StartsWith("nchar", StringComparison.Ordinal)
                || lowered == "uniqueidentifier"
                || lowered == "datetimeoffset"
                || lowered == "date")
            {
                return "text";
            }

            if (lowered is "int" or "bigint" or "smallint" or "tinyint" or "bit")
            {
                return "int";
            }

            if (lowered.StartsWith("decimal", StringComparison.Ordinal) || lowered.StartsWith("numeric", StringComparison.Ordinal) || lowered == "float")
            {
                return "real";
            }

            if (lowered.StartsWith("varbinary", StringComparison.Ordinal))
            {
                return "blob";
            }

            return "?" + lowered;
        }

        if (lowered.StartsWith("text", StringComparison.Ordinal))
        {
            return "text";
        }

        if (lowered.StartsWith("integer", StringComparison.Ordinal))
        {
            return "int";
        }

        if (lowered.StartsWith("real", StringComparison.Ordinal))
        {
            return "real";
        }

        if (lowered.StartsWith("blob", StringComparison.Ordinal))
        {
            return "blob";
        }

        return "?" + lowered;
    }

    /// <summary>取升级脚本段的语句行（去注释、空白归一）。</summary>
    private static List<string> NormalizeUpgradeLines(string path)
    {
        var lines = new List<string>();
        var inUpgrade = false;
        foreach (var line in File.ReadAllLines(path))
        {
            if (line.Contains("KDS-UPGRADE-SCRIPT-BEGIN", StringComparison.Ordinal))
            {
                inUpgrade = true;
                continue;
            }

            if (line.Contains("KDS-UPGRADE-SCRIPT-END", StringComparison.Ordinal))
            {
                break;
            }

            if (!inUpgrade)
            {
                continue;
            }

            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            lines.Add(Regex.Replace(trimmed, @"\s+", " "));
        }

        return lines;
    }

    [GeneratedRegex(@"^([A-Za-z]+(?:\([^)]*\))?)")]
    private static partial Regex TypeTokenRegex();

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

    private sealed record DdlColumn(bool Nullable, string TypeClass);
}
