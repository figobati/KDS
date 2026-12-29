namespace Kds.Infrastructure.Setup;

using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

/// <summary><c>connection.json</c> 读取状态（字符串闭集，设计 §13 附录 B / §10.6）。</summary>
public static class ConnectionFileStatuses
{
    /// <summary>文件不存在（不是错误；走优先级 3/4）。</summary>
    public const string None = "None";

    /// <summary>文件有效（解析 + 校验 + 解密全部通过）。</summary>
    public const string Ok = "Ok";

    /// <summary>JSON 非法 / 未知 schemaVersion / 字段缺失或非法。</summary>
    public const string Invalid = "Invalid";

    /// <summary>Base64 非法 / DPAPI 解密失败（换机/换账户/被篡改）。</summary>
    public const string DecryptFailed = "DecryptFailed";

    /// <summary>文件不可读（ACL 拒绝 / 被占用）。</summary>
    public const string Unreadable = "Unreadable";
}

/// <summary>连接来源（字符串闭集，设计 §10.5 / 附录 B）。</summary>
public static class ConnectionSources
{
    /// <summary>环境变量 <c>KDS_DB_CONNECTION</c>（最高优先级；强制 SqlServer）。</summary>
    public const string Environment = "Environment";

    /// <summary><c>connection.json</c>。</summary>
    public const string ConnectionFile = "ConnectionFile";

    /// <summary><c>appsettings</c> / <c>kds.json</c> 的 <c>ConnectionStrings:Kds</c> 或 <c>Kds:ConnectionString</c>。</summary>
    public const string Config = "Config";

    /// <summary>默认 SQLite（<c>&lt;DataRoot&gt;\data\kds.db</c>）。</summary>
    public const string Default = "Default";
}

/// <summary>数据库认证方式（<c>connection.json</c> 的 <c>authMode</c>）。</summary>
public static class DbAuthModes
{
    /// <summary>SQL 登录名 + 密码（密码走 DPAPI 密文）。</summary>
    public const string SqlLogin = "SqlLogin";

    /// <summary>Windows 集成认证（<c>Integrated Security=True</c>）。</summary>
    public const string Windows = "Windows";
}

/// <summary>
/// <c>connection.json</c> 模型（设计 §10.2，PRD 10 §13.10.5 全字段）。
/// </summary>
/// <remarks>
/// 字段名 JSON 侧固定 camelCase（截图/文档示例皆为 camelCase；与 REST 契约的 PascalCase 分开，本文件不是 API 契约）。
/// 反序列化：大小写不敏感、允许注释与尾逗号、未知字段忽略（向前兼容）。
/// <c>provider=Sqlite</c> 时 <c>server/database/authMode/user/passwordProtected</c> 忽略。
/// 写时 <see cref="ConfiguredAt"/> / <see cref="ConfiguredBy"/> 必填（<see cref="ConnectionFileStore.Write"/> 校验）。
/// </remarks>
public sealed record ConnectionFile
{
    /// <summary>当前唯一认识的 <c>schemaVersion</c>（其它值 → 文件无效）。</summary>
    public const int CurrentSchemaVersion = 1;

    /// <summary>写入方标识：<c>Kds.DbSetup.exe</c>。</summary>
    public const string ConfiguredBySetupTool = "SETUP-TOOL";

    /// <summary>写入方标识：管理端 API（本期不写，留位）。</summary>
    public const string ConfiguredByApi = "API";

    /// <summary><c>schemaVersion</c>：当前只认 <c>1</c>；缺失/其它 → 文件无效。</summary>
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; }

    /// <summary><c>provider</c>：<c>SqlServer</c> / <c>Sqlite</c>（大小写不敏感）。</summary>
    [JsonPropertyName("provider")]
    public string? Provider { get; init; }

    /// <summary><c>server</c>：<c>主机\实例名</c> / <c>主机,端口</c> / <c>IP,端口</c>；长度 ≤ 256。</summary>
    [JsonPropertyName("server")]
    public string? Server { get; init; }

    /// <summary><c>database</c>：库名，<c>^[A-Za-z_][A-Za-z0-9_]{0,63}$</c>（防注入）。</summary>
    [JsonPropertyName("database")]
    public string? Database { get; init; }

    /// <summary><c>authMode</c>：<c>SqlLogin</c> / <c>Windows</c>。</summary>
    [JsonPropertyName("authMode")]
    public string? AuthMode { get; init; }

    /// <summary><c>user</c>：<c>authMode=SqlLogin</c> 时必填，≤ 128。</summary>
    [JsonPropertyName("user")]
    public string? User { get; init; }

    /// <summary><c>passwordProtected</c>：DPAPI LocalMachine 加密后的 Base64；空密码允许（<c>""</c>/null）。</summary>
    [JsonPropertyName("passwordProtected")]
    public string? PasswordProtected { get; init; }

    /// <summary><c>encrypt</c>：映射 SQL Server <c>Encrypt</c>；缺省 <see langword="true"/>。</summary>
    [JsonPropertyName("encrypt")]
    public bool Encrypt { get; init; } = true;

    /// <summary><c>trustServerCertificate</c>：映射 <c>TrustServerCertificate</c>；缺省 <see langword="false"/>。</summary>
    [JsonPropertyName("trustServerCertificate")]
    public bool TrustServerCertificate { get; init; }

    /// <summary><c>configuredAt</c>：ISO 8601 带时区（秒级）；写时必填，读不校验格式。</summary>
    [JsonPropertyName("configuredAt")]
    public string? ConfiguredAt { get; init; }

    /// <summary><c>configuredBy</c>：<c>SETUP-TOOL</c> / <c>API</c> / 自定义；≤ 64；写时必填。</summary>
    [JsonPropertyName("configuredBy")]
    public string? ConfiguredBy { get; init; }

    /// <summary><c>sqlitePath</c>：仅 <c>provider=Sqlite</c> 生效（§10.7 三态：null/空 = 缺省；相对 = 相对 DataRoot；绝对 = 原样）。</summary>
    [JsonPropertyName("sqlitePath")]
    public string? SqlitePath { get; init; }
}

/// <summary><c>connection.json</c> 读取结果（状态 + 模型 + 脱敏后原因 + 仅内存的明文密码）。</summary>
public sealed class ConnectionFileReadResult
{
    /// <summary>见 <see cref="ConnectionFileStatuses"/>。</summary>
    public required string Status { get; init; }

    /// <summary>仅在 <see cref="Status"/> = <see cref="ConnectionFileStatuses.Ok"/> 时有值。</summary>
    public ConnectionFile? File { get; init; }

    /// <summary>人话原因（不含密码/明文；仅 <see cref="Status"/> ≠ Ok/None 时有值）。</summary>
    public string? Error { get; init; }

    /// <summary>解密后的明文密码（只在内存里给拼连接串用；绝不写日志/不落盘）。</summary>
    internal string? PlainPassword { get; init; }
}

/// <summary>
/// <c>connection.json</c> 的路径解析 / 读（含字段校验 + DPAPI 解密）/ 原子写 / ACL（设计 §10.1–§10.4 / §10.7）。
/// </summary>
/// <remarks>
/// 只负责文件；「读到文件后选谁用」是 <see cref="ConnectionResolver"/> 的事。
/// 读是只读操作（不写、不删、不修文件）；写走临时文件 + 原子替换（避免半写坏文件，B100）。
/// </remarks>
public static class ConnectionFileStore
{
    /// <summary>文件名（固定）。</summary>
    public const string FileName = "connection.json";

    /// <summary>Master 服务名（服务默认虚拟账号为 <c>NT SERVICE\KdsMaster</c>）。</summary>
    public const string MasterServiceName = "KdsMaster";

    private static readonly Regex DatabaseNamePattern = new(
        @"\A[A-Za-z_][A-Za-z0-9_]{0,63}\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
    };

    /// <summary>
    /// 解析 <c>connection.json</c> 绝对路径（§10.1 统一公式）：
    /// 配了 <c>Kds:ConnectionFile</c>（<paramref name="connectionFileOverride"/>）→ 按 exe 目录解析/绝对原样；
    /// 否则 <c>&lt;DataRoot&gt;\connection.json</c>。
    /// </summary>
    /// <param name="baseDirectory">exe 目录（相对覆盖路径的锚）。</param>
    /// <param name="dataRoot">数据根（Console=exe 目录；Service=<c>%ProgramData%\Kds</c>）。</param>
    /// <param name="connectionFileOverride">配置键 <c>Kds:ConnectionFile</c> 原值（可空）。</param>
    public static string ResolvePath(string baseDirectory, string dataRoot, string? connectionFileOverride)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);

        if (!string.IsNullOrWhiteSpace(connectionFileOverride))
        {
            var configured = connectionFileOverride.Trim();
            var full = Path.IsPathRooted(configured) ? configured : Path.Combine(baseDirectory, configured);
            return Path.GetFullPath(full);
        }

        return Path.GetFullPath(Path.Combine(dataRoot, FileName));
    }

    /// <summary>
    /// 读 <c>connection.json</c>：缺失 → <c>None</c>；不可读（ACL/占用）→ <c>Unreadable</c>；
    /// JSON/字段非法 → <c>Invalid</c>；密码解密失败 → <c>DecryptFailed</c>；否则 <c>Ok</c>。**绝不抛异常**。
    /// </summary>
    /// <param name="path">文件绝对路径。</param>
    public static ConnectionFileReadResult Read(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new ConnectionFileReadResult { Status = ConnectionFileStatuses.None };
        }

        bool exists;
        try
        {
            exists = File.Exists(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Unreadable($"无法读取数据库配置文件（{path}）：{exception.Message}");
        }

        if (!exists)
        {
            return new ConnectionFileReadResult { Status = ConnectionFileStatuses.None };
        }

        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (UnauthorizedAccessException)
        {
            return Unreadable("无法读取数据库配置文件（权限不足）：请以管理员身份运行 Kds.DbSetup.exe 重新保存。");
        }
        catch (IOException exception)
        {
            return Unreadable($"无法读取数据库配置文件（文件被占用或不可访问）：{exception.Message}");
        }

        return Parse(text);
    }

    /// <summary>解析并校验 <c>connection.json</c> 文本（不触碰文件系统；测试/复用入口）。</summary>
    /// <param name="json">文件文本。</param>
    public static ConnectionFileReadResult Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Invalid("文件内容为空");
        }

        ConnectionFile? file;
        try
        {
            file = JsonSerializer.Deserialize<ConnectionFile>(json, ReadOptions);
        }
        catch (JsonException exception)
        {
            return Invalid($"JSON 格式非法：{exception.Message}");
        }

        if (file is null)
        {
            return Invalid("JSON 内容不是对象");
        }

        var fieldError = ValidateFields(file);
        if (fieldError is not null)
        {
            return Invalid(fieldError);
        }

        // provider=Sqlite：server/database/authMode/user/passwordProtected 一律忽略，不碰 DPAPI
        if (IsSqlite(file.Provider))
        {
            return new ConnectionFileReadResult
            {
                Status = ConnectionFileStatuses.Ok,
                File = file,
                PlainPassword = string.Empty,
            };
        }

        var authMode = file.AuthMode!.Trim();
        if (string.Equals(authMode, DbAuthModes.Windows, StringComparison.OrdinalIgnoreCase))
        {
            return new ConnectionFileReadResult
            {
                Status = ConnectionFileStatuses.Ok,
                File = file,
                PlainPassword = string.Empty,
            };
        }

        if (string.IsNullOrWhiteSpace(file.PasswordProtected))
        {
            // 空密码允许（§10.2：SqlLogin 且密码为空时 passwordProtected 可为 ""/null）
            return new ConnectionFileReadResult
            {
                Status = ConnectionFileStatuses.Ok,
                File = file,
                PlainPassword = string.Empty,
            };
        }

        if (!DbConnectionProtection.TryUnprotect(file.PasswordProtected, out var plainPassword, out var decryptError))
        {
            return new ConnectionFileReadResult
            {
                Status = ConnectionFileStatuses.DecryptFailed,
                Error = $"数据库连接密码无法解密：{decryptError}",
            };
        }

        return new ConnectionFileReadResult
        {
            Status = ConnectionFileStatuses.Ok,
            File = file,
            PlainPassword = plainPassword,
        };
    }

    /// <summary>
    /// 原子写 <c>connection.json</c>：校验 → 写 <c>connection.json.tmp</c> → <see cref="File.Move(string, string, bool)"/> 覆盖 →
    /// （Windows）设置 ACL。任何一步失败：清理临时文件后原样抛出，原文件内容不变。
    /// </summary>
    /// <param name="path">目标文件绝对路径。</param>
    /// <param name="file">文件模型（<c>passwordProtected</c> 需由调用方先用 <see cref="DbConnectionProtection.Protect"/> 加密）。</param>
    /// <param name="applyAcl">是否写后收紧 ACL（§10.4；真实调用为 <see langword="true"/>，测试读回场景可关）。</param>
    /// <exception cref="InvalidOperationException">模型不合法或写时必填字段缺失（不落盘）。</exception>
    public static void Write(string path, ConnectionFile file, bool applyAcl = true)
        => WriteCore(path, file, applyAcl, beforeCommit: null);

    /// <summary>写实现；<paramref name="beforeCommit"/> 是测试钩子（临时文件写好后、原子替换前调用，用来模拟写中断 B100）。</summary>
    internal static void WriteCore(string path, ConnectionFile file, bool applyAcl, Action<string>? beforeCommit)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(file);

        var writeError = ValidateForWrite(file);
        if (writeError is not null)
        {
            throw new InvalidOperationException($"connection.json 写入被拒绝：{writeError}");
        }

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = fullPath + ".tmp";
        var json = JsonSerializer.Serialize(file, WriteOptions);
        try
        {
            File.WriteAllText(tempPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            beforeCommit?.Invoke(tempPath);
            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // 清临时文件失败不吞原异常
            }

            throw;
        }

        if (applyAcl && OperatingSystem.IsWindows())
        {
            ApplyAcl(fullPath);
        }
    }

    /// <summary>
    /// 收紧 <c>connection.json</c> ACL（§10.4）：关闭继承，只留
    /// <c>BUILTIN\Administrators</c> 全控、<c>NT AUTHORITY\SYSTEM</c> 全控、<c>NT SERVICE\KdsMaster</c> 只读。
    /// </summary>
    /// <remarks>
    /// 等价 <c>icacls "…\connection.json" /inheritance:r /grant:r "BUILTIN\Administrators:(F)" "NT AUTHORITY\SYSTEM:(F)" "NT SERVICE\KdsMaster:(R)"</c>。
    /// 服务 SID 按「服务名（大写 UTF-16LE）的 SHA-1 拆成 5 个小端 DWORD」<b>本地计算</b>，
    /// 不依赖 <c>NT SERVICE\KdsMaster</c> 本机已安装（未装服务的开发机/安装前也能写对 ACE）。
    /// </remarks>
    /// <param name="path">文件绝对路径。</param>
    public static void ApplyAcl(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var info = new FileInfo(path);
        if (!info.Exists)
        {
            throw new FileNotFoundException("connection.json 不存在，无法设置文件权限。", path);
        }

        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            GetMasterServiceSid(),
            FileSystemRights.Read,
            AccessControlType.Allow));

        info.SetAccessControl(security);
    }

    /// <summary>
    /// <c>NT SERVICE\KdsMaster</c> 的服务 SID（<c>S-1-5-80-…</c>）：服务名大写 UTF-16LE 的 SHA-1 拆成 5 个小端 DWORD。
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static SecurityIdentifier GetMasterServiceSid() => new(BuildServiceSid(MasterServiceName));

    /// <summary>按服务名计算服务 SID 的 SDDL 字符串（<c>S-1-5-80-…</c>）。</summary>
    /// <param name="serviceName">服务名（大小写不敏感，按大写计算）。</param>
    public static string BuildServiceSid(string serviceName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant()));
        var subAuthorities = new uint[5];
        for (var index = 0; index < subAuthorities.Length; index++)
        {
            subAuthorities[index] = BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(index * 4, 4));
        }

        return $"S-1-5-80-{subAuthorities[0]}-{subAuthorities[1]}-{subAuthorities[2]}-{subAuthorities[3]}-{subAuthorities[4]}";
    }

    private static string? ValidateForWrite(ConnectionFile file)
    {
        if (string.IsNullOrWhiteSpace(file.ConfiguredAt))
        {
            return "configuredAt 必填（ISO 8601 带时区，秒级）";
        }

        if (string.IsNullOrWhiteSpace(file.ConfiguredBy))
        {
            return "configuredBy 必填";
        }

        if (file.ConfiguredBy.Trim().Length > 64)
        {
            return "configuredBy 长度不能超过 64";
        }

        return ValidateFields(file);
    }

    private static string? ValidateFields(ConnectionFile file)
    {
        if (file.SchemaVersion != ConnectionFile.CurrentSchemaVersion)
        {
            return $"未知的 schemaVersion：{file.SchemaVersion}（仅支持 {ConnectionFile.CurrentSchemaVersion}）";
        }

        var provider = file.Provider?.Trim();
        if (string.IsNullOrEmpty(provider))
        {
            return "provider 缺失（允许 SqlServer | Sqlite）";
        }

        if (!IsSqlite(provider) && !IsSqlServer(provider))
        {
            return $"provider 非法：'{file.Provider}'（允许 SqlServer | Sqlite）";
        }

        if (IsSqlite(provider))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(file.Server))
        {
            return "server 缺失（主机\\实例名 / 主机,端口）";
        }

        if (file.Server.Trim().Length > 256)
        {
            return "server 长度不能超过 256";
        }

        if (string.IsNullOrWhiteSpace(file.Database))
        {
            return "database 缺失";
        }

        if (!DatabaseNamePattern.IsMatch(file.Database.Trim()))
        {
            return $"database 名非法：'{file.Database}'（只允许字母/数字/下划线，不以数字开头，最长 64）";
        }

        var authMode = file.AuthMode?.Trim();
        if (string.IsNullOrEmpty(authMode))
        {
            return "authMode 缺失（允许 SqlLogin | Windows）";
        }

        if (!string.Equals(authMode, DbAuthModes.SqlLogin, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(authMode, DbAuthModes.Windows, StringComparison.OrdinalIgnoreCase))
        {
            return $"authMode 非法：'{file.AuthMode}'（允许 SqlLogin | Windows）";
        }

        if (string.Equals(authMode, DbAuthModes.SqlLogin, StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(file.User))
            {
                return "authMode=SqlLogin 时 user 必填";
            }

            if (file.User.Trim().Length > 128)
            {
                return "user 长度不能超过 128";
            }
        }

        return null;
    }

    private static bool IsSqlite(string? provider)
        => string.Equals(provider?.Trim(), KdsApiProviderNames.Sqlite, StringComparison.OrdinalIgnoreCase);

    private static bool IsSqlServer(string? provider)
        => string.Equals(provider?.Trim(), KdsApiProviderNames.SqlServer, StringComparison.OrdinalIgnoreCase);

    private static ConnectionFileReadResult Invalid(string error)
        => new() { Status = ConnectionFileStatuses.Invalid, Error = error };

    private static ConnectionFileReadResult Unreadable(string error)
        => new() { Status = ConnectionFileStatuses.Unreadable, Error = error };
}

/// <summary>provider 名称常量（与 <c>KdsApiOptions.ProviderSqlite/ProviderSqlServer</c> 同值；Infrastructure 不引 Api，故在此常量类）。</summary>
public static class KdsApiProviderNames
{
    /// <summary>SQLite。</summary>
    public const string Sqlite = "Sqlite";

    /// <summary>SQL Server。</summary>
    public const string SqlServer = "SqlServer";
}
