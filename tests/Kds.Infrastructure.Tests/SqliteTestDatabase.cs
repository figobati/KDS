namespace Kds.Infrastructure.Tests;

using System.Globalization;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 隔离的临时 SQLite 库（AGENTS.md：测试用临时库快照，禁止连真实/生产库）。
/// 每个测试一个独立目录，用完连目录一起删。
/// </summary>
internal sealed class SqliteTestDatabase : IDisposable
{
    private readonly string _directory;

    /// <summary>建一个临时库（尚未创建文件）。</summary>
    public SqliteTestDatabase()
    {
        _directory = Path.Combine(Path.GetTempPath(), "kds-it-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        DatabasePath = Path.Combine(_directory, "kds.db");
    }

    /// <summary>库文件绝对路径。</summary>
    public string DatabasePath { get; }

    /// <summary>新建一个指向该库文件的上下文。</summary>
    /// <returns>上下文（调用方负责释放）。</returns>
    public KdsDbContext CreateContext()
    {
        // Pooling=False：避免连接池持有文件句柄导致临时目录删不掉
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = false,
        }.ToString();

        var options = new DbContextOptionsBuilder<KdsDbContext>()
            .UseSqlite(connectionString)
            .Options;

        return new KdsDbContext(options);
    }

    /// <summary>读出库内全部表名（排除 SQLite 内部表与 EF 迁移历史表）。</summary>
    /// <param name="context">指向该库的上下文。</param>
    /// <returns>表名集合。</returns>
    public static IReadOnlyList<string> ReadUserTableNames(KdsDbContext context)
        => ReadNames(context, "table");

    /// <summary>读出库内全部索引名（排除 SQLite 自动索引）。</summary>
    /// <param name="context">指向该库的上下文。</param>
    /// <returns>索引名集合。</returns>
    public static IReadOnlyList<string> ReadUserIndexNames(KdsDbContext context)
        => ReadNames(context, "index");

    /// <inheritdoc />
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结果
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static IReadOnlyList<string> ReadNames(KdsDbContext context, string objectType)
    {
        ArgumentNullException.ThrowIfNull(context);

        var names = new List<string>();
        var connection = context.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            connection.Open();
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = $type AND name NOT LIKE 'sqlite_%' ORDER BY name;";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "$type";
        parameter.Value = objectType;
        command.Parameters.Add(parameter);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var name = reader.GetString(0);

            // 排除 SQLite 内部对象与 EF 自身的簿记表（__EFMigrationsHistory / __EFMigrationsLock）
            if (!name.StartsWith("__", StringComparison.Ordinal))
            {
                names.Add(name);
            }
        }

        return names;
    }
}

/// <summary>DDL 契约来源：直接读 <c>docs/Prd/KDS-DDL-SQLite.sql</c>，避免在测试里重复抄一份 29 表 / 75 索引清单。</summary>
internal static class DdlContract
{
    /// <summary>升级脚本起始标记：本行之下是存量库 ALTER 脚本，不属于新库建表契约（不参与表/索引计数）。</summary>
    private const string UpgradeScriptMarker = "KDS-UPGRADE-SCRIPT-BEGIN";

    private static readonly Lazy<IReadOnlyList<string>> TableNamesLazy = new(() => Parse("CREATE TABLE "));
    private static readonly Lazy<IReadOnlyList<string>> IndexNamesLazy = new(() => ParseIndexes());

    /// <summary>DDL 里的表名清单。</summary>
    public static IReadOnlyList<string> TableNames => TableNamesLazy.Value;

    /// <summary>DDL 里的索引名清单。</summary>
    public static IReadOnlyList<string> IndexNames => IndexNamesLazy.Value;

    private static string DdlPath
    {
        get
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory is not null)
            {
                var candidate = Path.Combine(directory.FullName, "docs", "Prd", "KDS-DDL-SQLite.sql");
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }

            throw new FileNotFoundException("找不到 docs/Prd/KDS-DDL-SQLite.sql（测试需在仓库内运行）");
        }
    }

    private static IReadOnlyList<string> Parse(string prefix)
    {
        var names = new List<string>();
        foreach (var line in ReadSchemaLines())
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = trimmed[prefix.Length..];
            var end = rest.IndexOfAny([' ', '(']);
            names.Add((end < 0 ? rest : rest[..end]).Trim('"'));
        }

        return names;
    }

    private static IReadOnlyList<string> ParseIndexes()
    {
        var names = new List<string>();
        foreach (var line in ReadSchemaLines())
        {
            var trimmed = line.Trim();
            var index = trimmed.IndexOf(" INDEX ", StringComparison.Ordinal);
            if (!trimmed.StartsWith("CREATE ", StringComparison.Ordinal) || index < 0)
            {
                continue;
            }

            var rest = trimmed[(index + " INDEX ".Length)..];
            var end = rest.IndexOf(" ON ", StringComparison.Ordinal);
            names.Add((end < 0 ? rest : rest[..end]).Trim());
        }

        return names;
    }

    /// <summary>读 DDL 的「新库建表契约」段：到升级脚本起始标记行为止（之后是存量库 ALTER 脚本）。</summary>
    private static IEnumerable<string> ReadSchemaLines()
        => File.ReadAllLines(DdlPath).TakeWhile(line => !line.Contains(UpgradeScriptMarker, StringComparison.Ordinal));
}
