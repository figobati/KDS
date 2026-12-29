namespace Kds.Infrastructure.Setup;

using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

/// <summary>连接解析结果（设计 §10.5；<c>KdsApiOptions</c> 据此派生只读状态）。</summary>
public sealed record ConnectionResolution
{
    /// <summary>EF Core provider（<c>Sqlite</c> / <c>SqlServer</c>）。</summary>
    public required string Provider { get; init; }

    /// <summary>最终连接串（SqlServer 含明文口令——**不得写日志/诊断包**，需要展示时经 <c>DiagnosticsRedaction</c>）。</summary>
    public required string ConnectionString { get; init; }

    /// <summary>来源：<see cref="ConnectionSources"/> 四值之一。</summary>
    public required string Source { get; init; }

    /// <summary><c>connection.json</c> 读取状态：<see cref="ConnectionFileStatuses"/> 五值之一。</summary>
    public required string FileStatus { get; init; }

    /// <summary>解析后的 <c>connection.json</c> 绝对路径（日志/状态用）。</summary>
    public required string FilePath { get; init; }

    /// <summary>脱敏后的文件错误原因（仅 <see cref="FileStatus"/> ≠ Ok/None 时有值）。</summary>
    public string? FileError { get; init; }

    /// <summary>启动日志 Warn 行（环境变量覆盖配置文件时的冲突提示；不含密码/用户名）。</summary>
    public string? Warning { get; init; }
}

/// <summary>
/// 连接配置优先级链（唯一真值，设计 §10.5 / D18）；
/// 以及缺失 / 损坏 / 解密失败时的行为矩阵（§10.6 / D19）：<b>Console 宽松</b>（忽略文件回落优先级 3/4）、<b>Service 严格</b>（抛中文提示拒绝启动）。
/// </summary>
/// <remarks>
/// 优先级：① 环境变量 <c>KDS_DB_CONNECTION</c>（非空白；强制 <c>SqlServer</c>）→ ② <c>connection.json</c> →
/// ③ <c>appsettings</c> / <c>kds.json</c> 的 <c>ConnectionStrings:Kds</c> 或 <c>Kds:ConnectionString</c> + <c>Kds:Provider</c> →
/// ④ 默认 SQLite <c>&lt;DataRoot&gt;\data\kds.db</c>。
/// <para>
/// 环境变量<b>不经过</b> <c>IConfiguration</c>（<c>KDS_</c> 前缀映射会把它读成 <c>DB_CONNECTION</c>），直接读进程环境；
/// 测试可注入 <c>Func&lt;string,string?&gt;</c>。
/// </para>
/// </remarks>
public static class ConnectionResolver
{
    /// <summary>环境变量名（无 <c>KDS_</c> 前缀映射的独立变量，PRD 13.10.5 原文）。</summary>
    public const string EnvironmentVariableName = "KDS_DB_CONNECTION";

    /// <summary>配置键：<c>connection.json</c> 路径覆盖（绝对路径或相对 exe 目录）。</summary>
    public const string ConnectionFileConfigurationKey = "Kds:ConnectionFile";

    /// <summary>配置键：provider（<c>Sqlite</c> / <c>SqlServer</c>）。</summary>
    public const string ProviderConfigurationKey = "Kds:Provider";

    /// <summary>配置键：连接串（备选键，优先读 <c>ConnectionStrings:Kds</c>）。</summary>
    public const string ConnectionStringConfigurationKey = "Kds:ConnectionString";

    /// <summary>「尚未配置数据库连接」拒绝文案（Provider=SqlServer 无串；B97）。</summary>
    public const string MissingConnectionMessage =
        "尚未配置数据库连接。请运行 Kds.DbSetup.exe 完成数据库设置。";

    /// <summary>按 §10.5 优先级链解析连接；Console profile 遇坏文件降级，Service profile 抛 <see cref="InvalidOperationException"/>。</summary>
    /// <param name="configuration">有效配置（<c>appsettings</c> + 站点 <c>kds.json</c> + 环境变量 + 命令行）。</param>
    /// <param name="baseDirectory">exe 目录（<c>Kds:ConnectionFile</c> 相对路径的锚）。</param>
    /// <param name="dataRoot">数据根（<c>connection.json</c> 默认位置与相对 <c>sqlitePath</c> 的锚）。</param>
    /// <param name="defaultDatabasePath">默认 SQLite 库绝对路径（<c>&lt;DataRoot&gt;\data\kds.db</c>）。</param>
    /// <param name="strict"><see langword="true"/> = Service profile（拒绝启动）；<see langword="false"/> = Console profile（降级）。</param>
    /// <param name="environment">环境变量读取器；缺省 <see cref="Environment.GetEnvironmentVariable(string)"/>（测试注入用）。</param>
    /// <exception cref="InvalidOperationException">
    /// Service profile 下文件 <c>Invalid</c>/<c>DecryptFailed</c>/<c>Unreadable</c>，或（任意 profile）<c>Provider=SqlServer</c> 却无连接串。
    /// </exception>
    public static ConnectionResolution Resolve(
        IConfiguration configuration,
        string baseDirectory,
        string dataRoot,
        string defaultDatabasePath,
        bool strict,
        Func<string, string?>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultDatabasePath);

        var readEnvironment = environment ?? Environment.GetEnvironmentVariable;
        var environmentConnectionString = readEnvironment(EnvironmentVariableName);
        var filePath = ConnectionFileStore.ResolvePath(
            baseDirectory,
            dataRoot,
            configuration[ConnectionFileConfigurationKey]);

        // 文件总是读一次（只读；即使 env 优先也读，用于冲突提示与状态展示）
        var fileResult = ConnectionFileStore.Read(filePath);

        // 优先级 1：KDS_DB_CONNECTION（非空白）→ 强制 SqlServer、原值即连接串；文件状态不参与（矩阵末行）
        if (!string.IsNullOrWhiteSpace(environmentConnectionString))
        {
            return new ConnectionResolution
            {
                Provider = KdsApiProviderNames.SqlServer,
                ConnectionString = environmentConnectionString,
                Source = ConnectionSources.Environment,
                FileStatus = fileResult.Status,
                FilePath = filePath,
                FileError = fileResult.Error,
                Warning = BuildEnvironmentOverrideWarning(fileResult, environmentConnectionString),
            };
        }

        // 优先级 2：connection.json 有效
        if (fileResult.Status == ConnectionFileStatuses.Ok && fileResult.File is not null)
        {
            return BuildFromFile(fileResult.File, fileResult.PlainPassword, dataRoot, defaultDatabasePath, filePath);
        }

        // 文件坏 / 解密失败 / 不可读（§10.6 行为矩阵）
        if (fileResult.Status is ConnectionFileStatuses.Invalid
            or ConnectionFileStatuses.DecryptFailed
            or ConnectionFileStatuses.Unreadable)
        {
            if (strict)
            {
                throw new InvalidOperationException(
                    BuildServiceRefusalMessage(fileResult.Status, fileResult.Error, filePath));
            }

            // Console 宽松：忽略坏文件 → 优先级 3/4（只读，不改/不删 connection.json；下次启动仍会尝试读它）
            var degraded = ResolveFromConfiguration(configuration, defaultDatabasePath);
            return degraded with
            {
                FileStatus = fileResult.Status,
                FilePath = filePath,
                FileError = fileResult.Error,
            };
        }

        // 文件不存在（None）→ 优先级 3/4
        var fallback = ResolveFromConfiguration(configuration, defaultDatabasePath);
        return fallback with { FilePath = filePath };
    }

    /// <summary>Service profile 拒绝启动的中文提示（§10.6 写死文案）。</summary>
    /// <param name="status">文件状态（Invalid / DecryptFailed / Unreadable）。</param>
    /// <param name="error">文件侧原因（脱敏）。</param>
    /// <param name="filePath">文件路径。</param>
    public static string BuildServiceRefusalMessage(string status, string? error, string filePath) => status switch
    {
        ConnectionFileStatuses.DecryptFailed =>
            "数据库连接密码无法解密（配置文件可能来自其他电脑或被修改）。请以管理员身份运行 Kds.DbSetup.exe 重新配置。",
        ConnectionFileStatuses.Unreadable =>
            "无法读取数据库配置文件（权限不足）。请以管理员身份运行 Kds.DbSetup.exe 重新保存。",
        _ => $"数据库配置文件（connection.json）损坏：{error}（文件：{filePath}）。请以管理员身份运行 Kds.DbSetup.exe 重新配置。",
    };

    private static ConnectionResolution BuildFromFile(
        ConnectionFile file,
        string? plainPassword,
        string dataRoot,
        string defaultDatabasePath,
        string filePath)
    {
        if (!IsSqlite(file.Provider))
        {
            return new ConnectionResolution
            {
                Provider = KdsApiProviderNames.SqlServer,
                ConnectionString = DbConnectionStringFactory.BuildSqlServer(file, plainPassword),
                Source = ConnectionSources.ConnectionFile,
                FileStatus = ConnectionFileStatuses.Ok,
                FilePath = filePath,
            };
        }

        var sqliteFullPath = ResolveSqlitePath(file.SqlitePath, dataRoot, defaultDatabasePath);
        EnsureSqliteDirectory(sqliteFullPath);
        return new ConnectionResolution
        {
            Provider = KdsApiProviderNames.Sqlite,
            ConnectionString = DbConnectionStringFactory.BuildSqlite(sqliteFullPath),
            Source = ConnectionSources.ConnectionFile,
            FileStatus = ConnectionFileStatuses.Ok,
            FilePath = filePath,
        };
    }

    /// <summary>优先级 3/4：配置串 → Config；否则 Provider=SqlServer 拒绝、Sqlite 走默认库。</summary>
    private static ConnectionResolution ResolveFromConfiguration(IConfiguration configuration, string defaultDatabasePath)
    {
        var configuredProvider = configuration[ProviderConfigurationKey];
        var provider = string.IsNullOrWhiteSpace(configuredProvider)
            ? KdsApiProviderNames.Sqlite
            : configuredProvider.Trim();

        var configuredConnectionString = configuration.GetConnectionString("Kds")
            ?? configuration[ConnectionStringConfigurationKey];
        if (!string.IsNullOrWhiteSpace(configuredConnectionString))
        {
            return new ConnectionResolution
            {
                Provider = provider,
                ConnectionString = configuredConnectionString,
                Source = ConnectionSources.Config,
                FileStatus = ConnectionFileStatuses.None,
                FilePath = string.Empty,
            };
        }

        if (string.Equals(provider, KdsApiProviderNames.SqlServer, StringComparison.OrdinalIgnoreCase))
        {
            // SQL Server 不自动建库（PRD §13.10.2 图形化向导）；无连接串 = 尚未配置
            throw new InvalidOperationException(MissingConnectionMessage);
        }

        EnsureSqliteDirectory(defaultDatabasePath);
        return new ConnectionResolution
        {
            Provider = KdsApiProviderNames.Sqlite,
            ConnectionString = DbConnectionStringFactory.BuildSqlite(Path.GetFullPath(defaultDatabasePath)),
            Source = ConnectionSources.Default,
            FileStatus = ConnectionFileStatuses.None,
            FilePath = string.Empty,
        };
    }

    /// <summary>§10.7 三态：null/空 → 默认库；相对 → 按 DataRoot 解析；绝对 → 原样规范化。</summary>
    private static string ResolveSqlitePath(string? configuredPath, string dataRoot, string defaultDatabasePath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return Path.GetFullPath(defaultDatabasePath);
        }

        var value = configuredPath.Trim();
        return Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : Path.GetFullPath(Path.Combine(dataRoot, value));
    }

    private static void EnsureSqliteDirectory(string databaseFullPath)
    {
        if (string.Equals(databaseFullPath, ":memory:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var directory = Path.GetDirectoryName(databaseFullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }
    }

    /// <summary>§10.5 冲突提示：env 存在且文件也有效并指向不同的 server/database（或 SQLite）→ 返回 Warn 文案（不含用户名/密码）。</summary>
    private static string? BuildEnvironmentOverrideWarning(ConnectionFileReadResult fileResult, string environmentConnectionString)
    {
        if (fileResult.Status != ConnectionFileStatuses.Ok || fileResult.File is null)
        {
            return null;
        }

        var file = fileResult.File;
        if (IsSqlite(file.Provider))
        {
            return "环境变量连接串覆盖了配置文件（connection.json 指向 SQLite）";
        }

        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(environmentConnectionString);
        }
        catch (ArgumentException)
        {
            // 环境变量本身不是合法连接串：不比较，交给 SqlClient 启动时报错
            return null;
        }

        var sameServer = string.Equals(builder.DataSource, file.Server?.Trim(), StringComparison.OrdinalIgnoreCase);
        var sameDatabase = string.Equals(builder.InitialCatalog, file.Database?.Trim(), StringComparison.OrdinalIgnoreCase);
        if (sameServer && sameDatabase)
        {
            return null;
        }

        return $"环境变量连接串覆盖了配置文件（server={file.Server};database={file.Database}）";
    }

    private static bool IsSqlite(string? provider)
        => string.Equals(provider?.Trim(), KdsApiProviderNames.Sqlite, StringComparison.OrdinalIgnoreCase);
}
