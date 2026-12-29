namespace Kds.Api.Tests;

using System.Text;
using Kds.Api;
using Kds.Api.Configuration;
using Kds.Api.Hosting;
using Kds.Infrastructure.Setup;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Xunit;

/// <summary>
/// 路由自检-卡8 / 设计 §10.5–§10.7 / §13 G 组 B84–B99：连接解析优先级链与降级矩阵（Console 宽松 / Service 严格）。
/// </summary>
/// <remarks>
/// 全部走 <see cref="KdsApiOptions.FromConfiguration"/> 真路径：环境变量用注入的 <c>Func&lt;string,string?&gt;</c>（不改进程环境变量，避免并行用例互相污染），
/// 文件落在每个用例自己的临时 DataRoot 里。
/// </remarks>
public sealed class ConnectionResolutionTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "kds-connres-" + Guid.NewGuid().ToString("N"));

    private readonly string _dataRoot;

    public ConnectionResolutionTests()
    {
        _dataRoot = Path.Combine(_root, "root");
        Directory.CreateDirectory(_dataRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ── B84：文件不存在 + 无 env → 默认 SQLite ───────────────────────────────────

    /// <summary>B84 Console：无 connection.json、无 env → 启动成功、Source=Default、FileStatus=None、默认 SQLite。</summary>
    [Fact]
    public void B84_NoFileNoEnv_Console_ResolvesDefaultSqlite()
    {
        var options = Resolve(console: true);

        Assert.Equal(ConnectionSources.Default, options.ConnectionSource);
        Assert.Equal(ConnectionFileStatuses.None, options.ConnectionFileStatus);
        Assert.Equal(KdsApiOptions.ProviderSqlite, options.DatabaseProvider);
        Assert.Equal($"Data Source={Path.Combine(_dataRoot, "data", "kds.db")}", options.ConnectionString);
        Assert.Equal(Path.Combine(_dataRoot, "connection.json"), options.ConnectionFilePath);
        Assert.Null(options.ConnectionFileError);
        Assert.Null(options.ConnectionWarning);
        Assert.Equal(KdsRuntimeProfileKind.Console, options.RuntimeProfile);
        Assert.False(File.Exists(Path.Combine(_dataRoot, "connection.json")));
    }

    /// <summary>B84 Service：无文件无 env 且 Provider=Sqlite → 同样走默认 SQLite（不拒绝启动）。</summary>
    [Fact]
    public void B84_NoFileNoEnv_Service_ResolvesDefaultSqlite()
    {
        var options = Resolve(console: false, settings: new() { ["Kds:RuntimeProfile"] = "Service" });

        Assert.Equal(KdsRuntimeProfileKind.Service, options.RuntimeProfile);
        Assert.Equal(ConnectionSources.Default, options.ConnectionSource);
        Assert.Equal(ConnectionFileStatuses.None, options.ConnectionFileStatus);
        Assert.Equal(KdsApiOptions.ProviderSqlite, options.DatabaseProvider);
        Assert.Equal($"Data Source={Path.Combine(_dataRoot, "data", "kds.db")}", options.ConnectionString);
    }

    // ── B85：坏 JSON → Console 降级 ───────────────────────────────────────────────

    /// <summary>B85：坏 JSON → Console 降级：Invalid + Error 带路径/原因 + 回落默认 SQLite，文件未被改写/删除。</summary>
    [Fact]
    public void B85_BadJson_Console_DegradesToDefaultSqlite_FileUntouched()
    {
        var file = WriteRaw("{bad");

        var options = Resolve(console: true);

        Assert.Equal(ConnectionFileStatuses.Invalid, options.ConnectionFileStatus);
        Assert.Equal(ConnectionSources.Default, options.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlite, options.DatabaseProvider);
        Assert.Equal($"Data Source={Path.Combine(_dataRoot, "data", "kds.db")}", options.ConnectionString);
        Assert.Equal(file, options.ConnectionFilePath);
        Assert.False(string.IsNullOrWhiteSpace(options.ConnectionFileError));
        Assert.Contains("{bad", File.ReadAllText(file), StringComparison.Ordinal);
        Assert.False(File.Exists(file + ".tmp"));
    }

    /// <summary>B85 端到端：坏 JSON + Console → 真宿主起得来，回落 SQLite 默认库（<c>&lt;DataRoot&gt;\data\kds.db</c>）；启动日志 Error 含文件路径。</summary>
    [Fact]
    public async Task B85_BadJson_Console_HostStarts_OnFallbackSqlite()
    {
        var badFile = WriteRaw("{bad");
        var logsPath = Path.Combine(_dataRoot, "logs");
        var configuration = BuildConfiguration(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Kds:RuntimeProfile"] = "Console",
            ["Kds:DataRoot"] = _dataRoot,
            ["Kds:LogsPath"] = logsPath,
            ["Kds:Logging:FileEnabled"] = "true",
            ["Kds:Port"] = "0",
            ["Kds:UseWindowsService"] = "false",
            ["Kds:SeedDemoOrders"] = "false",
            ["Kds:ServeStaticFiles"] = "false",
            ["Kds:RunOutboxPump"] = "false",
        });
        var options = KdsApiOptions.FromConfiguration(
            configuration,
            AppContext.BaseDirectory,
            isWindowsService: false,
            environment: _ => null);

        Assert.Equal(ConnectionFileStatuses.Invalid, options.ConnectionFileStatus);

        await using var app = KdsApiHost.Build(options, configuration);
        await KdsApiHost.InitializeAsync(app);
        await app.StartAsync();

        Assert.True(File.Exists(Path.Combine(_dataRoot, "data", "kds.db")));

        // 启动日志（JSON 行；非 ASCII 会被 JSON 转义，断言只用 ASCII 片段）：
        // ① Info 连接摘要 source=Default/fileStatus=Invalid；② Error「忽略损坏的 connection.json」带文件路径。
        var logText = await WaitForLogAsync(logsPath, "\"lvl\":\"Error\"");
        Assert.Contains("\"lvl\":\"Info\"", logText, StringComparison.Ordinal);
        Assert.Contains("source=Default", logText, StringComparison.Ordinal);
        Assert.Contains("fileStatus=Invalid", logText, StringComparison.Ordinal);
        Assert.Contains("\"lvl\":\"Error\"", logText, StringComparison.Ordinal);
        Assert.Contains(badFile.Replace("\\", "\\\\", StringComparison.Ordinal), logText, StringComparison.Ordinal);

        await app.StopAsync();
    }

    private static async Task<string> WaitForLogAsync(string logsPath, string marker)
    {
        var lastText = string.Empty;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            if (Directory.Exists(logsPath))
            {
                var builder = new StringBuilder();
                foreach (var file in Directory.EnumerateFiles(logsPath, "*.log", SearchOption.AllDirectories))
                {
                    builder.AppendLine(ReadShared(file));
                }

                lastText = builder.ToString();
                if (lastText.Contains(marker, StringComparison.Ordinal))
                {
                    return lastText;
                }
            }

            await Task.Delay(250);
        }

        return lastText;
    }

    /// <summary>文件日志被写者独占打开 → 以 FileShare.ReadWrite 共享读。</summary>
    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    // ── B86 / B87 / B88 / B89 / B92：Service 严格 ────────────────────────────────

    /// <summary>B86：坏 JSON + Service profile → FromConfiguration 抛 InvalidOperationException（中文提示重新配置）。</summary>
    [Fact]
    public void B86_BadJson_Service_Throws_ChineseHint()
    {
        var file = WriteRaw("{bad");

        var exception = Assert.Throws<InvalidOperationException>(() => Resolve(console: false, settings: ServiceSettings()));

        Assert.Contains("connection.json", exception.Message, StringComparison.Ordinal);
        Assert.Contains("损坏", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Kds.DbSetup.exe", exception.Message, StringComparison.Ordinal);
        Assert.Contains("重新配置", exception.Message, StringComparison.Ordinal);
        // 不落任何新库 / 不改文件
        Assert.False(File.Exists(Path.Combine(_dataRoot, "data", "kds.db")));
        Assert.Equal("{bad", File.ReadAllText(file));
    }

    /// <summary>B87：未知 schemaVersion=2 → 同坏文件（Console 降级 Invalid / Service 拒绝）。</summary>
    [Fact]
    public void B87_UnknownSchemaVersion_TreatedAsInvalid()
    {
        var path = Path.Combine(_dataRoot, "connection.json");
        File.WriteAllText(path, """{ "schemaVersion": 2, "provider": "SqlServer", "server": "h", "database": "kds", "authMode": "Windows" }""", new UTF8Encoding(false));

        var console = Resolve(console: true);
        Assert.Equal(ConnectionFileStatuses.Invalid, console.ConnectionFileStatus);
        Assert.Equal(ConnectionSources.Default, console.ConnectionSource);
        Assert.Contains("schemaVersion", console.ConnectionFileError!, StringComparison.Ordinal);

        var service = Assert.Throws<InvalidOperationException>(() => Resolve(console: false, settings: ServiceSettings()));
        Assert.Contains("connection.json", service.Message, StringComparison.Ordinal);
    }

    /// <summary>B88：字段非法（provider/database/authMode/user）→ Console 降级且原因指明字段；Service 拒绝。</summary>
    /// <param name="json">非法文件内容。</param>
    /// <param name="expectedField">错误原因里应出现的字段名。</param>
    [Theory]
    [InlineData("""{ "schemaVersion": 1, "provider": "Oracle" }""", "provider")]
    [InlineData("""{ "schemaVersion": 1, "provider": "SqlServer", "server": "h", "database": "a;drop", "authMode": "SqlLogin", "user": "u" }""", "database")]
    [InlineData("""{ "schemaVersion": 1, "provider": "SqlServer", "server": "h", "database": "kds", "authMode": "Kerberos" }""", "authMode")]
    [InlineData("""{ "schemaVersion": 1, "provider": "SqlServer", "server": "h", "database": "kds", "authMode": "SqlLogin", "user": " " }""", "user")]
    public void B88_IllegalFields_ConsoleDegrades_ServiceRejects(string json, string expectedField)
    {
        var path = Path.Combine(_dataRoot, "connection.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));

        var console = Resolve(console: true);
        Assert.Equal(ConnectionFileStatuses.Invalid, console.ConnectionFileStatus);
        Assert.Equal(ConnectionSources.Default, console.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlite, console.DatabaseProvider);
        Assert.Contains(expectedField, console.ConnectionFileError!, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<InvalidOperationException>(() => Resolve(console: false, settings: ServiceSettings()));
    }

    /// <summary>B89：DPAPI 解密失败（passwordProtected="AAAA"）→ Console 降级 DecryptFailed；Service 拒绝且提示「无法解密…DbSetup」。</summary>
    [Fact]
    public void B89_DecryptFailed_ConsoleDegrades_ServiceRejects()
    {
        var path = Path.Combine(_dataRoot, "connection.json");
        File.WriteAllText(
            path,
            """
            {
              "schemaVersion": 1,
              "provider": "SqlServer",
              "server": "192.168.1.10",
              "database": "Kds_S001",
              "authMode": "SqlLogin",
              "user": "kds_user",
              "passwordProtected": "AAAA"
            }
            """,
            new UTF8Encoding(false));

        var console = Resolve(console: true);
        Assert.Equal(ConnectionFileStatuses.DecryptFailed, console.ConnectionFileStatus);
        Assert.Equal(ConnectionSources.Default, console.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlite, console.DatabaseProvider);

        var service = Assert.Throws<InvalidOperationException>(() => Resolve(console: false, settings: ServiceSettings()));
        Assert.Contains("无法解密", service.Message, StringComparison.Ordinal);
        Assert.Contains("Kds.DbSetup.exe", service.Message, StringComparison.Ordinal);
        Assert.Contains("重新配置", service.Message, StringComparison.Ordinal);
    }

    /// <summary>B92：文件不可读（被独占锁住）→ Console 降级 Unreadable；Service 拒绝且提示「无法读取…权限不足…重新保存」。</summary>
    [Fact]
    public void B92_Unreadable_ConsoleDegrades_ServiceRejects()
    {
        var path = Path.Combine(_dataRoot, "connection.json");
        File.WriteAllText(
            path,
            """{ "schemaVersion": 1, "provider": "Sqlite", "sqlitePath": "custom\\k.db" }""",
            new UTF8Encoding(false));

        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        var console = Resolve(console: true);
        Assert.Equal(ConnectionFileStatuses.Unreadable, console.ConnectionFileStatus);
        Assert.Equal(ConnectionSources.Default, console.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlite, console.DatabaseProvider);

        var service = Assert.Throws<InvalidOperationException>(() => Resolve(console: false, settings: ServiceSettings()));
        Assert.Contains("无法读取", service.Message, StringComparison.Ordinal);
        Assert.Contains("Kds.DbSetup.exe", service.Message, StringComparison.Ordinal);
        Assert.Contains("重新保存", service.Message, StringComparison.Ordinal);
    }

    // ── B93 / B94：环境变量优先级最高 ───────────────────────────────────────────

    /// <summary>B93：KDS_DB_CONNECTION 覆盖 connection.json → Source=Environment、Provider 强制 SqlServer、连接串取原值；Warn 不含密码/用户名。</summary>
    [Fact]
    public void B93_EnvironmentOverridesFile_SourceEnvironment_RawConnectionString_WarningHasNoSecrets()
    {
        const string envConnection = "Server=x;Database=y;User Id=envuser;Password=EnvS3cret!;TrustServerCertificate=True";
        var file = WriteRaw("""
            {
              "schemaVersion": 1,
              "provider": "Sqlite",
              "sqlitePath": "custom\\k.db",
              "configuredAt": "2026-10-21T09:12:33+08:00",
              "configuredBy": "SETUP-TOOL"
            }
            """);
        var fileBefore = File.ReadAllText(file);

        var options = Resolve(console: true, envConnectionString: envConnection);

        Assert.Equal(ConnectionSources.Environment, options.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlServer, options.DatabaseProvider);
        Assert.Equal(envConnection, options.ConnectionString);
        Assert.Equal(file, options.ConnectionFilePath);

        Assert.False(string.IsNullOrWhiteSpace(options.ConnectionWarning));
        Assert.Contains("环境变量", options.ConnectionWarning!, StringComparison.Ordinal);
        Assert.Contains("connection.json", options.ConnectionWarning!, StringComparison.Ordinal);
        Assert.DoesNotContain("EnvS3cret!", options.ConnectionWarning!, StringComparison.Ordinal);
        Assert.DoesNotContain("envuser", options.ConnectionWarning!, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(fileBefore, File.ReadAllText(file));
    }

    /// <summary>B93 冲突提示：env 覆盖有效 SqlServer 文件 → 日志 Warning 带配置文件 server/database（不含密码/用户名）。</summary>
    [Fact]
    public void B93_EnvironmentOverridesValidSqlServerFile_WarningNamesFileServerAndDatabase()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_dataRoot, "connection.json");
        ConnectionFileStore.Write(
            path,
            new ConnectionFile
            {
                SchemaVersion = 1,
                Provider = "SqlServer",
                Server = "192.168.1.10",
                Database = "Kds_S001",
                AuthMode = "SqlLogin",
                User = "kds_user",
                PasswordProtected = DbConnectionProtection.Protect("file-secret"),
                ConfiguredAt = "2026-10-21T09:12:33+08:00",
                ConfiguredBy = "SETUP-TOOL",
            },
            applyAcl: false);

        var options = Resolve(
            console: true,
            envConnectionString: "Server=10.0.0.9;Database=Kds_Other;Integrated Security=True");

        Assert.Equal(ConnectionSources.Environment, options.ConnectionSource);
        Assert.Equal(ConnectionFileStatuses.Ok, options.ConnectionFileStatus);
        Assert.NotNull(options.ConnectionWarning);
        Assert.Contains("192.168.1.10", options.ConnectionWarning!, StringComparison.Ordinal);
        Assert.Contains("Kds_S001", options.ConnectionWarning!, StringComparison.Ordinal);
        Assert.DoesNotContain("file-secret", options.ConnectionWarning!, StringComparison.Ordinal);
    }

    /// <summary>B94：env 设置时忽略配置里的 Kds:Provider=Sqlite → 仍强制 SqlServer（D18）。</summary>
    [Fact]
    public void B94_EnvironmentForcesSqlServer_IgnoresConfiguredSqliteProvider()
    {
        var options = Resolve(
            console: true,
            settings: new() { ["Kds:Provider"] = "Sqlite", ["Kds:ConnectionString"] = "Data Source=ignored.db" },
            envConnectionString: "Server=x;Database=y;Integrated Security=True");

        Assert.Equal(KdsApiOptions.ProviderSqlServer, options.DatabaseProvider);
        Assert.Equal(ConnectionSources.Environment, options.ConnectionSource);
        Assert.Equal("Server=x;Database=y;Integrated Security=True", options.ConnectionString);
    }

    /// <summary>矩阵末行：env 存在时文件状态不参与——坏文件 + Service profile 也不拒绝启动。</summary>
    [Fact]
    public void Env_WithBrokenFile_ServiceProfile_DoesNotReject()
    {
        WriteRaw("{bad");

        var options = Resolve(
            console: false,
            settings: ServiceSettings(),
            envConnectionString: "Server=x;Database=y;Integrated Security=True");

        Assert.Equal(ConnectionSources.Environment, options.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlServer, options.DatabaseProvider);
        Assert.Equal(ConnectionFileStatuses.Invalid, options.ConnectionFileStatus);
    }

    /// <summary>env 为空白 → 视为未设置（走文件/配置/默认）。</summary>
    [Fact]
    public void Env_WhitespaceOnly_IsTreatedAsAbsent()
    {
        var options = Resolve(console: true, envConnectionString: "   ");

        Assert.Equal(ConnectionSources.Default, options.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlite, options.DatabaseProvider);
    }

    // ── B95：优先级 3/4 ──────────────────────────────────────────────────────────

    /// <summary>B95：无 env、无文件，appsettings 有 <c>ConnectionStrings:Kds</c> → Source=Config。</summary>
    [Fact]
    public void B95_NoEnvNoFile_ConfiguredConnectionString_ResolvesConfig()
    {
        var options = Resolve(
            console: true,
            settings: new()
            {
                ["ConnectionStrings:Kds"] = "Data Source=from-config.db",
                ["Kds:Provider"] = "Sqlite",
            });

        Assert.Equal(ConnectionSources.Config, options.ConnectionSource);
        Assert.Equal(ConnectionFileStatuses.None, options.ConnectionFileStatus);
        Assert.Equal(KdsApiOptions.ProviderSqlite, options.DatabaseProvider);
        Assert.Equal("Data Source=from-config.db", options.ConnectionString);
    }

    /// <summary>B95：<c>Kds:ConnectionString</c>（备选键）同样走 Config。</summary>
    [Fact]
    public void B95_KdsConnectionStringKey_ResolvesConfig()
    {
        var options = Resolve(
            console: true,
            settings: new()
            {
                ["Kds:ConnectionString"] = "Data Source=from-kds-key.db",
                ["Kds:Provider"] = "Sqlite",
            });

        Assert.Equal(ConnectionSources.Config, options.ConnectionSource);
        Assert.Equal("Data Source=from-kds-key.db", options.ConnectionString);
    }

    /// <summary>B95：有配置串 + Provider=SqlServer → Provider=SqlServer、Source=Config。</summary>
    [Fact]
    public void B95_ConfiguredSqlServerConnectionString_ResolvesSqlServer()
    {
        const string configured = "Server=10.0.0.5;Database=Kds;User Id=sa;Password=abc;TrustServerCertificate=True";

        var options = Resolve(
            console: true,
            settings: new()
            {
                ["ConnectionStrings:Kds"] = configured,
                ["Kds:Provider"] = "SqlServer",
            });

        Assert.Equal(ConnectionSources.Config, options.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlServer, options.DatabaseProvider);
        Assert.Equal(configured, options.ConnectionString);
    }

    // ── B96：connection.json = Sqlite ────────────────────────────────────────────

    /// <summary>B96：文件 provider=Sqlite、sqlitePath 相对 → 按 DataRoot 解析。</summary>
    [Fact]
    public void B96_FileSqlite_RelativePath_ResolvesAgainstDataRoot()
    {
        WriteRaw("""
            {
              "schemaVersion": 1,
              "provider": "Sqlite",
              "sqlitePath": "custom\\k.db",
              "configuredAt": "2026-10-21T09:12:33+08:00",
              "configuredBy": "SETUP-TOOL"
            }
            """);

        var options = Resolve(console: true);

        Assert.Equal(ConnectionSources.ConnectionFile, options.ConnectionSource);
        Assert.Equal(ConnectionFileStatuses.Ok, options.ConnectionFileStatus);
        Assert.Equal(KdsApiOptions.ProviderSqlite, options.DatabaseProvider);
        Assert.Equal($"Data Source={Path.Combine(_dataRoot, "custom", "k.db")}", options.ConnectionString);
        Assert.Null(options.ConnectionFileError);
    }

    /// <summary>B96：文件 provider=Sqlite、sqlitePath=null → 默认 <c>&lt;DataRoot&gt;\data\kds.db</c>。</summary>
    [Fact]
    public void B96_FileSqlite_NullPath_UsesDefaultDatabasePath()
    {
        WriteRaw("""
            {
              "schemaVersion": 1,
              "provider": "Sqlite",
              "sqlitePath": null,
              "configuredAt": "2026-10-21T09:12:33+08:00",
              "configuredBy": "SETUP-TOOL"
            }
            """);

        var options = Resolve(console: true);

        Assert.Equal(ConnectionSources.ConnectionFile, options.ConnectionSource);
        Assert.Equal($"Data Source={Path.Combine(_dataRoot, "data", "kds.db")}", options.ConnectionString);
    }

    /// <summary>B96：文件 provider=Sqlite、sqlitePath 绝对路径 → 原样规范化。</summary>
    [Fact]
    public void B96_FileSqlite_AbsolutePath_Preserved()
    {
        var absolute = Path.Combine(_root, "elsewhere", "k.db");
        WriteRaw($$"""
            {
              "schemaVersion": 1,
              "provider": "Sqlite",
              "sqlitePath": "{{absolute.Replace("\\", "\\\\", StringComparison.Ordinal)}}",
              "configuredAt": "2026-10-21T09:12:33+08:00",
              "configuredBy": "SETUP-TOOL"
            }
            """);

        var options = Resolve(console: true);

        Assert.Equal(ConnectionSources.ConnectionFile, options.ConnectionSource);
        Assert.Equal($"Data Source={Path.GetFullPath(absolute)}", options.ConnectionString);
        Assert.True(Directory.Exists(Path.GetDirectoryName(absolute)!));
    }

    /// <summary>B96：文件 provider=Sqlite 覆盖 appsettings 的 Kds:Provider=SqlServer（切回 SQLite，不抛「尚未配置」）。</summary>
    [Fact]
    public void B96_FileSqlite_OverridesConfiguredSqlServerProvider()
    {
        WriteRaw("""
            {
              "schemaVersion": 1,
              "provider": "Sqlite",
              "configuredAt": "2026-10-21T09:12:33+08:00",
              "configuredBy": "SETUP-TOOL"
            }
            """);

        var options = Resolve(console: true, settings: new() { ["Kds:Provider"] = "SqlServer" });

        Assert.Equal(ConnectionSources.ConnectionFile, options.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlite, options.DatabaseProvider);
    }

    // ── B97：Provider=SqlServer 无串 → 拒绝（中文提示）──────────────────────────

    /// <summary>B97：无 env、无文件、Kds:Provider=SqlServer 且无连接串 → 抛（Console / Service 都拒绝），消息含中文指引。</summary>
    [Fact]
    public void B97_ProviderSqlServerWithoutConnectionString_Throws_ChineseHint()
    {
        var settings = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Kds:Provider"] = "SqlServer",
        };

        foreach (var console in new[] { true, false })
        {
            var exception = Assert.Throws<InvalidOperationException>(() =>
                Resolve(console: console, settings: console ? settings : Merge(ServiceSettings(), settings)));

            Assert.Contains("尚未配置数据库连接", exception.Message, StringComparison.Ordinal);
            Assert.Contains("Kds.DbSetup.exe", exception.Message, StringComparison.Ordinal);
        }
    }

    // ── B98：文件有效但库连不上 → 不降级 ────────────────────────────────────────

    /// <summary>B98：有效 SqlServer 文件 → FileStatus=Ok、Source=ConnectionFile、不回落 SQLite；连接串由 SqlConnectionStringBuilder 构造并含解密后的密码。</summary>
    [Fact]
    public void B98_ValidSqlServerFile_ResolvesSqlServer_NoFallback()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_dataRoot, "connection.json");
        ConnectionFileStore.Write(
            path,
            new ConnectionFile
            {
                SchemaVersion = 1,
                Provider = "SqlServer",
                Server = @"192.168.1.10\SQLEXPRESS",
                Database = "Kds_S001",
                AuthMode = "SqlLogin",
                User = "kds_user",
                PasswordProtected = DbConnectionProtection.Protect("p@ss"),
                Encrypt = true,
                TrustServerCertificate = false,
                ConfiguredAt = "2026-10-21T09:12:33+08:00",
                ConfiguredBy = "SETUP-TOOL",
            },
            applyAcl: false);

        var options = Resolve(console: true);

        Assert.Equal(ConnectionSources.ConnectionFile, options.ConnectionSource);
        Assert.Equal(ConnectionFileStatuses.Ok, options.ConnectionFileStatus);
        Assert.Equal(KdsApiOptions.ProviderSqlServer, options.DatabaseProvider);
        Assert.Null(options.ConnectionFileError);

        var builder = new SqlConnectionStringBuilder(options.ConnectionString);
        Assert.Equal(@"192.168.1.10\SQLEXPRESS", builder.DataSource);
        Assert.Equal("Kds_S001", builder.InitialCatalog);
        Assert.Equal("kds_user", builder.UserID);
        Assert.Equal("p@ss", builder.Password);
        Assert.False(builder.IntegratedSecurity);
        Assert.False(builder.MultipleActiveResultSets);
        Assert.False(builder.TrustServerCertificate);
        Assert.Equal(SqlConnectionEncryptOption.Mandatory, builder.Encrypt);
    }

    /// <summary>B98 变体：Windows 认证 → Integrated Security=True，连接串不含 User/Password。</summary>
    [Fact]
    public void B98_ValidSqlServerFile_WindowsAuth_UsesIntegratedSecurity()
    {
        WriteRaw("""
            {
              "schemaVersion": 1,
              "provider": "SqlServer",
              "server": "192.168.1.10,1433",
              "database": "Kds_S001",
              "authMode": "Windows",
              "encrypt": false,
              "trustServerCertificate": true,
              "configuredAt": "2026-10-21T09:12:33+08:00",
              "configuredBy": "SETUP-TOOL"
            }
            """);

        var options = Resolve(console: true);

        Assert.Equal(ConnectionSources.ConnectionFile, options.ConnectionSource);
        Assert.Equal(KdsApiOptions.ProviderSqlServer, options.DatabaseProvider);

        var builder = new SqlConnectionStringBuilder(options.ConnectionString);
        Assert.True(builder.IntegratedSecurity);
        Assert.Equal("192.168.1.10,1433", builder.DataSource);
        Assert.Equal("Kds_S001", builder.InitialCatalog);
        Assert.True(builder.TrustServerCertificate);
        Assert.Equal(SqlConnectionEncryptOption.Optional, builder.Encrypt);
        Assert.DoesNotContain("Password=", options.ConnectionString, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("User Id=", options.ConnectionString, StringComparison.OrdinalIgnoreCase);
    }

    // ── B99：Kds:ConnectionFile 覆盖位置 ─────────────────────────────────────────

    /// <summary>B99：配了 Kds:ConnectionFile → 读该文件、ConnectionFilePath 为该绝对路径、默认 <c>&lt;DataRoot&gt;\connection.json</c> 被忽略。</summary>
    [Fact]
    public void B99_ConnectionFileOverride_ReadsOverrideFile_IgnoresDefaultFile()
    {
        // 默认位置放坏文件（若被读到会 Invalid）；覆盖位置放有效文件
        WriteRaw("{bad");
        var overridePath = Path.Combine(_root, "override", "c.json");
        Directory.CreateDirectory(Path.GetDirectoryName(overridePath)!);
        File.WriteAllText(
            overridePath,
            """
            {
              "schemaVersion": 1,
              "provider": "Sqlite",
              "sqlitePath": "override.db",
              "configuredAt": "2026-10-21T09:12:33+08:00",
              "configuredBy": "SETUP-TOOL"
            }
            """,
            new UTF8Encoding(false));

        var options = Resolve(
            console: true,
            settings: new() { ["Kds:ConnectionFile"] = overridePath });

        Assert.Equal(ConnectionSources.ConnectionFile, options.ConnectionSource);
        Assert.Equal(ConnectionFileStatuses.Ok, options.ConnectionFileStatus);
        Assert.Equal(overridePath, options.ConnectionFilePath);
        Assert.Equal(overridePath, options.ConnectionFile);
        Assert.Equal($"Data Source={Path.Combine(_dataRoot, "override.db")}", options.ConnectionString);
    }

    /// <summary>B99：Kds:ConnectionFile 相对路径按 exe 目录解析；覆盖文件不存在 → FileStatus=None、ConnectionFilePath 仍指向覆盖路径。</summary>
    [Fact]
    public void B99_ConnectionFileOverride_RelativeToBaseDirectory_MissingFileIsNone()
    {
        var baseDir = Path.Combine(_root, "exe");
        Directory.CreateDirectory(baseDir);

        var missing = Resolve(
            console: true,
            baseDirectory: baseDir,
            settings: new() { ["Kds:ConnectionFile"] = "config\\c.json" });

        var expected = Path.Combine(baseDir, "config", "c.json");
        Assert.Equal(expected, missing.ConnectionFilePath);
        Assert.Equal(ConnectionFileStatuses.None, missing.ConnectionFileStatus);
        Assert.Equal(ConnectionSources.Default, missing.ConnectionSource);

        Directory.CreateDirectory(Path.GetDirectoryName(expected)!);
        File.WriteAllText(
            expected,
            """{ "schemaVersion": 1, "provider": "Sqlite", "sqlitePath": "k.db", "configuredAt": "2026-10-21T09:12:33+08:00", "configuredBy": "SETUP-TOOL" }""",
            new UTF8Encoding(false));

        var found = Resolve(
            console: true,
            baseDirectory: baseDir,
            settings: new() { ["Kds:ConnectionFile"] = "config\\c.json" });

        Assert.Equal(expected, found.ConnectionFilePath);
        Assert.Equal(ConnectionFileStatuses.Ok, found.ConnectionFileStatus);
        Assert.Equal(ConnectionSources.ConnectionFile, found.ConnectionSource);
    }

    // ── KdsApiOptions additive 默认值（§10.10）─────────────────────────────────

    /// <summary>直接构造 KdsApiOptions（测试/冒烟路径）→ 连接状态与 §10.10 各增补成员保持默认值。</summary>
    [Fact]
    public void DirectConstruction_ConnectionAndSetupDefaults_AreStable()
    {
        var options = new KdsApiOptions { ConnectionString = "Data Source=:memory:" };

        Assert.Equal(ConnectionSources.Default, options.ConnectionSource);
        Assert.Equal(ConnectionFileStatuses.None, options.ConnectionFileStatus);
        Assert.Null(options.ConnectionFilePath);
        Assert.Null(options.ConnectionFileError);
        Assert.Null(options.ConnectionWarning);
        Assert.Null(options.ConnectionFile);
        Assert.Null(options.I18nPackDir);
        Assert.Equal(3000, options.ProbeTimeoutMs);
        Assert.Equal(1500, options.PrintProbeTimeoutMs);
        Assert.Equal(30, options.PrintProbeCacheSeconds);
        Assert.Equal(50, options.PrintQueueBacklogThreshold);
        Assert.Equal(50, options.RoutingSelfCheckMaxItemsPerCode);
    }

    /// <summary>§10.10 配置键读取：Kds:I18n:PackDir、Kds:Setup:ProbeTimeoutMs、Kds:Printing:*、Kds:Routing:SelfCheckMaxItemsPerCode。</summary>
    [Fact]
    public void ConfigurationOverrides_ReadAdditiveKeys()
    {
        var options = Resolve(
            console: true,
            settings: new()
            {
                ["Kds:I18n:PackDir"] = @"C:\lang",
                ["Kds:Setup:ProbeTimeoutMs"] = "4500",
                ["Kds:Printing:ProbeTimeoutMs"] = "2000",
                ["Kds:Printing:ProbeCacheSeconds"] = "45",
                ["Kds:Printing:QueueBacklogThreshold"] = "80",
                ["Kds:Routing:SelfCheckMaxItemsPerCode"] = "20",
            });

        Assert.Equal(@"C:\lang", options.I18nPackDir);
        Assert.Equal(4500, options.ProbeTimeoutMs);
        Assert.Equal(2000, options.PrintProbeTimeoutMs);
        Assert.Equal(45, options.PrintProbeCacheSeconds);
        Assert.Equal(80, options.PrintQueueBacklogThreshold);
        Assert.Equal(20, options.RoutingSelfCheckMaxItemsPerCode);
    }

    // ── 工具 ──────────────────────────────────────────────────────────────────────

    private Dictionary<string, string?> ServiceSettings() => new(StringComparer.OrdinalIgnoreCase)
    {
        ["Kds:RuntimeProfile"] = "Service",
        ["Kds:DataRoot"] = _dataRoot,
    };

    private static Dictionary<string, string?> Merge(
        Dictionary<string, string?> first,
        Dictionary<string, string?> second)
    {
        var merged = new Dictionary<string, string?>(first, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in second)
        {
            merged[pair.Key] = pair.Value;
        }

        return merged;
    }

    private string WriteRaw(string json)
    {
        var path = Path.Combine(_dataRoot, "connection.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return path;
    }

    private IConfiguration BuildConfiguration(Dictionary<string, string?> settings) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

    private KdsApiOptions Resolve(
        bool console,
        Dictionary<string, string?>? settings = null,
        string? envConnectionString = null,
        string? baseDirectory = null)
    {
        var effective = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Kds:RuntimeProfile"] = console ? "Console" : "Service",
            ["Kds:DataRoot"] = _dataRoot,
        };
        if (settings is not null)
        {
            foreach (var pair in settings)
            {
                effective[pair.Key] = pair.Value;
            }
        }

        var configuration = BuildConfiguration(effective);
        return KdsApiOptions.FromConfiguration(
            configuration,
            baseDirectory ?? AppContext.BaseDirectory,
            isWindowsService: !console,
            environment: name => string.Equals(name, "KDS_DB_CONNECTION", StringComparison.Ordinal)
                ? envConnectionString
                : null);
    }
}
