namespace Kds.Infrastructure.Tests;

using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Kds.Infrastructure.Setup;
using Xunit;

/// <summary>
/// 路由自检-卡8 / 设计 §10.2 / §10.4 / §10.7 / §13 G 组：connection.json 读写、校验、原子写与 ACL（B88 / B90 / B91 / B100）。
/// </summary>
public sealed class ConnectionFileStoreTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "kds-connfile-" + Guid.NewGuid().ToString("N"));

    public ConnectionFileStoreTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ── 读取状态：缺失 / 损坏 / 解密失败 / 不可读（§10.6 矩阵的文件侧）────────────

    /// <summary>文件不存在 → <c>None</c>（不是 Invalid；由调用方走优先级 3/4）。</summary>
    [Fact]
    public void Read_MissingFile_ReturnsNone()
    {
        var result = ConnectionFileStore.Read(Path.Combine(_directory, "missing.json"));

        Assert.Equal(ConnectionFileStatuses.None, result.Status);
        Assert.Null(result.File);
        Assert.Null(result.Error);
    }

    /// <summary>合法 SqlServer 文件（SqlLogin + DPAPI 密码）→ Ok，密码解密回明文。</summary>
    [Fact]
    public void Read_ValidSqlServer_WithProtectedPassword_ReturnsOk_AndDecrypts()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_directory, "connection.json");
        var file = SqlServerFile() with { PasswordProtected = DbConnectionProtection.Protect("p@ss") };
        ConnectionFileStore.Write(path, file, applyAcl: false);

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.Ok, result.Status);
        Assert.Null(result.Error);
        Assert.NotNull(result.File);
        Assert.Equal(1, result.File!.SchemaVersion);
        Assert.Equal("SqlServer", result.File.Provider);
        Assert.Equal(@"192.168.1.10\SQLEXPRESS", result.File.Server);
        Assert.Equal("Kds_S001", result.File.Database);
        Assert.Equal("SqlLogin", result.File.AuthMode);
        Assert.Equal("kds_user", result.File.User);
        Assert.True(result.File.Encrypt);
        Assert.False(result.File.TrustServerCertificate);
        Assert.Equal("SETUP-TOOL", result.File.ConfiguredBy);
        Assert.False(string.IsNullOrWhiteSpace(result.File.ConfiguredAt));
        Assert.Equal("p@ss", result.PlainPassword);
    }

    /// <summary>SqlLogin + 空密码（<c>passwordProtected</c> 为 "" / null）允许 → Ok + 空明文。</summary>
    [Fact]
    public void Read_SqlLogin_EmptyPassword_IsAllowed()
    {
        var path = Path.Combine(_directory, "connection.json");
        ConnectionFileStore.Write(path, SqlServerFile() with { PasswordProtected = string.Empty }, applyAcl: false);

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.Ok, result.Status);
        Assert.Equal(string.Empty, result.PlainPassword);
    }

    /// <summary>Windows 认证：不需要 user / passwordProtected。</summary>
    [Fact]
    public void Read_SqlServer_WindowsAuth_NoUserOrPasswordRequired()
    {
        var path = Path.Combine(_directory, "connection.json");
        var file = SqlServerFile() with { AuthMode = "Windows", User = null, PasswordProtected = null };
        ConnectionFileStore.Write(path, file, applyAcl: false);

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.Ok, result.Status);
        Assert.Equal("Windows", result.File!.AuthMode);
        Assert.Equal(string.Empty, result.PlainPassword);
    }

    /// <summary>provider=Sqlite 时 server/database/authMode/user/passwordProtected 一律忽略（§10.2）。</summary>
    [Fact]
    public void Read_Sqlite_IgnoresSqlServerFields()
    {
        var path = Path.Combine(_directory, "connection.json");
        var json = """
            {
              "schemaVersion": 1,
              "provider": "sqlite",
              "server": "",
              "database": "a;drop",
              "authMode": "Kerberos",
              "sqlitePath": "custom\\k.db"
            }
            """;
        File.WriteAllText(path, json, new UTF8Encoding(false));

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.Ok, result.Status);
        Assert.Equal("custom\\k.db", result.File!.SqlitePath);
        Assert.Equal(string.Empty, result.PlainPassword);
    }

    /// <summary>坏 JSON → Invalid（带人话原因）。</summary>
    [Fact]
    public void Read_BadJson_ReturnsInvalid()
    {
        var path = Path.Combine(_directory, "connection.json");
        File.WriteAllText(path, "{bad", new UTF8Encoding(false));

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.Invalid, result.Status);
        Assert.Null(result.File);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Contains("JSON", result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>未知 schemaVersion（2）→ Invalid，指明 schemaVersion。</summary>
    [Fact]
    public void Read_UnknownSchemaVersion_ReturnsInvalid_MentioningSchemaVersion()
    {
        var path = Path.Combine(_directory, "connection.json");
        File.WriteAllText(path, """{ "schemaVersion": 2, "provider": "SqlServer" }""", new UTF8Encoding(false));

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.Invalid, result.Status);
        Assert.Contains("schemaVersion", result.Error!, StringComparison.Ordinal);
    }

    /// <summary>B88：字段非法 → Invalid，原因指明哪个字段。</summary>
    /// <param name="json">非法文件内容。</param>
    /// <param name="expectedField">错误消息里应出现的字段名。</param>
    [Theory]
    [InlineData("""{ "schemaVersion": 1, "provider": "Oracle" }""", "provider")]
    [InlineData("""{ "schemaVersion": 1, "provider": "SqlServer", "server": "h", "database": "a;drop", "authMode": "SqlLogin", "user": "u" }""", "database")]
    [InlineData("""{ "schemaVersion": 1, "provider": "SqlServer", "server": "h", "database": "kds", "authMode": "Kerberos" }""", "authMode")]
    [InlineData("""{ "schemaVersion": 1, "provider": "SqlServer", "server": "h", "database": "kds", "authMode": "SqlLogin", "user": "" }""", "user")]
    [InlineData("""{ "schemaVersion": 1, "provider": "SqlServer", "server": "", "database": "kds", "authMode": "Windows" }""", "server")]
    [InlineData("""{ "schemaVersion": 1, "provider": "SqlServer", "server": "h", "database": "", "authMode": "Windows" }""", "database")]
    [InlineData("""{ "schemaVersion": 1, "provider": "" }""", "provider")]
    public void Read_IllegalFields_ReturnsInvalid_NamingTheField(string json, string expectedField)
    {
        var path = Path.Combine(_directory, "connection.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.Invalid, result.Status);
        Assert.Null(result.File);
        Assert.Contains(expectedField, result.Error!, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>server 超过 256 字符 / database 超过 64 字符 → Invalid。</summary>
    [Fact]
    public void Read_LengthLimits_ReturnsInvalid()
    {
        var longServer = Path.Combine(_directory, "s.json");
        File.WriteAllText(
            longServer,
            $$"""{ "schemaVersion": 1, "provider": "SqlServer", "server": "{{new string('h', 257)}}", "database": "kds", "authMode": "Windows" }""",
            new UTF8Encoding(false));
        Assert.Equal(ConnectionFileStatuses.Invalid, ConnectionFileStore.Read(longServer).Status);

        var longDatabase = Path.Combine(_directory, "d.json");
        File.WriteAllText(
            longDatabase,
            $$"""{ "schemaVersion": 1, "provider": "SqlServer", "server": "h", "database": "{{new string('d', 65)}}", "authMode": "Windows" }""",
            new UTF8Encoding(false));
        Assert.Equal(ConnectionFileStatuses.Invalid, ConnectionFileStore.Read(longDatabase).Status);

        var longUser = Path.Combine(_directory, "u.json");
        File.WriteAllText(
            longUser,
            $$"""{ "schemaVersion": 1, "provider": "SqlServer", "server": "h", "database": "kds", "authMode": "SqlLogin", "user": "{{new string('u', 129)}}", "passwordProtected": "" }""",
            new UTF8Encoding(false));
        Assert.Equal(ConnectionFileStatuses.Invalid, ConnectionFileStore.Read(longUser).Status);
    }

    /// <summary>B89：passwordProtected 非法 Base64 → DecryptFailed（不是 Invalid）。</summary>
    [Fact]
    public void Read_IllegalBase64Password_ReturnsDecryptFailed()
    {
        var path = Path.Combine(_directory, "connection.json");
        ConnectionFileStore.Write(path, SqlServerFile() with { PasswordProtected = "AAAA" }, applyAcl: false);

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.DecryptFailed, result.Status);
        Assert.Null(result.File);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
        Assert.Contains("解密", result.Error!, StringComparison.Ordinal);
    }

    /// <summary>B89：密文被篡改（换机/改文件）→ DecryptFailed。</summary>
    [Fact]
    public void Read_TamperedCiphertext_ReturnsDecryptFailed()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var protectedBase64 = DbConnectionProtection.Protect("p@ss");
        var bytes = Convert.FromBase64String(protectedBase64);
        bytes[^1] ^= 0xFF;

        var path = Path.Combine(_directory, "connection.json");
        ConnectionFileStore.Write(
            path,
            SqlServerFile() with { PasswordProtected = Convert.ToBase64String(bytes) },
            applyAcl: false);

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.DecryptFailed, result.Status);
        Assert.Contains("Win32", result.Error!, StringComparison.Ordinal);
    }

    /// <summary>B92 文件侧：文件被独占锁住（读不了）→ Unreadable（不抛异常）。</summary>
    [Fact]
    public void Read_UnreadableFile_ReturnsUnreadable()
    {
        var path = Path.Combine(_directory, "connection.json");
        ConnectionFileStore.Write(path, SqlServerFile() with { PasswordProtected = string.Empty }, applyAcl: false);

        using var exclusive = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);

        var result = ConnectionFileStore.Read(path);

        Assert.Equal(ConnectionFileStatuses.Unreadable, result.Status);
        Assert.Null(result.File);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    // ── 写入：schema / 原子写 / 覆盖（§10.2 / B100）──────────────────────────────

    /// <summary>写出的 JSON 是 camelCase、带缩进、不含注释；未知字段读取时忽略。</summary>
    [Fact]
    public void Write_ProducesCamelCaseJson_AndReadIgnoresUnknownFields()
    {
        var path = Path.Combine(_directory, "connection.json");

        ConnectionFileStore.Write(path, SqlServerFile() with { PasswordProtected = string.Empty }, applyAcl: false);

        var text = File.ReadAllText(path);
        Assert.Contains("\"schemaVersion\": 1", text, StringComparison.Ordinal);
        Assert.Contains("\"provider\": \"SqlServer\"", text, StringComparison.Ordinal);
        Assert.Contains("\"trustServerCertificate\": false", text, StringComparison.Ordinal);
        Assert.Contains("\"configuredAt\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("//", text, StringComparison.Ordinal);

        // 向前兼容：未知字段忽略
        var withUnknown = text.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 1, \"futureField\": { \"a\": 1 }", StringComparison.Ordinal);
        File.WriteAllText(path, withUnknown, new UTF8Encoding(false));
        var result = ConnectionFileStore.Read(path);
        Assert.Equal(ConnectionFileStatuses.Ok, result.Status);
    }

    /// <summary>写时缺 configuredAt / configuredBy → 拒绝写（§10.2 「写时必填」），不落文件。</summary>
    [Fact]
    public void Write_MissingConfiguredAtOrBy_Throws_AndWritesNothing()
    {
        var path = Path.Combine(_directory, "connection.json");

        Assert.Throws<InvalidOperationException>(() =>
            ConnectionFileStore.Write(path, SqlServerFile() with { ConfiguredBy = "" }, applyAcl: false));
        Assert.Throws<InvalidOperationException>(() =>
            ConnectionFileStore.Write(path, SqlServerFile() with { ConfiguredAt = null }, applyAcl: false));

        Assert.False(File.Exists(path));
    }

    /// <summary>写前校验：非法文件不落盘（不留半截）。</summary>
    [Fact]
    public void Write_InvalidFile_Throws_AndWritesNothing()
    {
        var path = Path.Combine(_directory, "connection.json");

        Assert.Throws<InvalidOperationException>(() =>
            ConnectionFileStore.Write(path, SqlServerFile() with { Provider = "Oracle" }, applyAcl: false));

        Assert.False(File.Exists(path));
    }

    /// <summary>写到尚不存在的父目录 → 自动建目录。</summary>
    [Fact]
    public void Write_CreatesParentDirectory()
    {
        var path = Path.Combine(_directory, "nested", "dir", "connection.json");

        ConnectionFileStore.Write(path, SqlServerFile() with { PasswordProtected = string.Empty }, applyAcl: false);

        Assert.True(File.Exists(path));
    }

    /// <summary>B100：写中断（临时文件写好但 Move 前失败）→ 原 connection.json 不变、无半截文件、无 .tmp 残留。</summary>
    [Fact]
    public void Write_InterruptedBeforeCommit_KeepsOriginal_AndRemovesTemp()
    {
        var path = Path.Combine(_directory, "connection.json");
        var original = SqlServerFile() with { Database = "Kds_Original", PasswordProtected = string.Empty };
        ConnectionFileStore.Write(path, original, applyAcl: false);
        var originalText = File.ReadAllText(path);

        var failure = Assert.Throws<IOException>(() =>
            ConnectionFileStore.WriteCore(
                path,
                SqlServerFile() with { Database = "Kds_New", PasswordProtected = string.Empty },
                applyAcl: false,
                beforeCommit: _ => throw new IOException("simulated power loss")));

        Assert.Contains("simulated power loss", failure.Message, StringComparison.Ordinal);
        Assert.Equal(originalText, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
        Assert.DoesNotContain(
            Directory.EnumerateFiles(_directory),
            file => file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Kds_Original", ConnectionFileStore.Read(path).File!.Database);
    }

    /// <summary>Write 替换已有文件（原子覆盖）。</summary>
    [Fact]
    public void Write_OverwritesExistingFile()
    {
        var path = Path.Combine(_directory, "connection.json");
        ConnectionFileStore.Write(path, SqlServerFile() with { Database = "Kds_A", PasswordProtected = string.Empty }, applyAcl: false);
        ConnectionFileStore.Write(path, SqlServerFile() with { Database = "Kds_B", PasswordProtected = string.Empty }, applyAcl: false);

        Assert.Equal("Kds_B", ConnectionFileStore.Read(path).File!.Database);
    }

    // ── 路径解析（§10.1 / B99）──────────────────────────────────────────────────

    /// <summary>缺省 = <c>&lt;DataRoot&gt;\connection.json</c>；Kds:ConnectionFile 覆盖时相对 exe 目录 / 绝对原样。</summary>
    [Fact]
    public void ResolvePath_Default_UsesDataRoot_OverrideResolvesAgainstBaseDir()
    {
        var baseDir = Path.Combine(_directory, "exe");
        var dataRoot = Path.Combine(_directory, "root");
        Directory.CreateDirectory(baseDir);

        Assert.Equal(
            Path.Combine(dataRoot, "connection.json"),
            ConnectionFileStore.ResolvePath(baseDir, dataRoot, null));
        Assert.Equal(
            Path.Combine(dataRoot, "connection.json"),
            ConnectionFileStore.ResolvePath(baseDir, dataRoot, "   "));
        Assert.Equal(
            Path.Combine(baseDir, "c.json"),
            ConnectionFileStore.ResolvePath(baseDir, dataRoot, "c.json"));

        var absolute = Path.Combine(_directory, "other", "x.json");
        Assert.Equal(absolute, ConnectionFileStore.ResolvePath(baseDir, dataRoot, absolute));
    }

    // ── B91：ACL（§10.4）─────────────────────────────────────────────────────────

    /// <summary>
    /// B91：Write 后 DACL 关继承，只留 Administrators:F、SYSTEM:F、NT SERVICE\KdsMaster:R，
    /// 不含 Users / Authenticated Users / Everyone。
    /// </summary>
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void Write_AppliesProtectedAcl_AdministratorsSystemKdsMasterOnly()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var path = Path.Combine(_directory, "connection.json");
        ConnectionFileStore.Write(path, SqlServerFile() with { PasswordProtected = string.Empty }, applyAcl: true);

        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);

        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();

        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var kdsMaster = KdsMasterServiceSid();

        Assert.Equal(3, rules.Count);

        var adminRule = Assert.Single(rules, rule => rule.IdentityReference.Equals(administrators));
        Assert.Equal(AccessControlType.Allow, adminRule.AccessControlType);
        Assert.True(adminRule.FileSystemRights.HasFlag(FileSystemRights.FullControl));

        var systemRule = Assert.Single(rules, rule => rule.IdentityReference.Equals(system));
        Assert.Equal(AccessControlType.Allow, systemRule.AccessControlType);
        Assert.True(systemRule.FileSystemRights.HasFlag(FileSystemRights.FullControl));

        var serviceRule = Assert.Single(rules, rule => rule.IdentityReference.Equals(kdsMaster));
        Assert.Equal(AccessControlType.Allow, serviceRule.AccessControlType);
        Assert.True(serviceRule.FileSystemRights.HasFlag(FileSystemRights.ReadData));
        Assert.False(serviceRule.FileSystemRights.HasFlag(FileSystemRights.WriteData));
        Assert.False(serviceRule.FileSystemRights.HasFlag(FileSystemRights.Delete));
        Assert.True(serviceRule.FileSystemRights.HasFlag(FileSystemRights.Read));

        foreach (var forbidden in new[]
                 {
                     new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                     new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                     new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                 })
        {
            Assert.DoesNotContain(rules, rule => rule.IdentityReference.Equals(forbidden));
        }

        // 当前读文件账号：提权（Administrators/SYSTEM）会话可读且内容完整；
        // 非提权开发账号按 §10.4 被拒 → 即 §13 B92 的现场（读侧走 Unreadable 分支）。
        try
        {
            var content = File.ReadAllText(path);
            Assert.Contains("\"schemaVersion\": 1", content, StringComparison.Ordinal);
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>NT SERVICE\KdsMaster 的服务 SID 由服务名（大写 UTF-16LE）SHA1 前 20 字节的 5 个小端 DWORD 组成（S-1-5-80-…）。</summary>
    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void KdsMasterServiceSid_MatchesDocumentedAlgorithm()
    {
        var sid = KdsMasterServiceSid();

        Assert.Equal(
            "S-1-5-80-1814083571-1019405941-333378860-1966570404-3785910854",
            sid.Value);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static SecurityIdentifier KdsMasterServiceSid()
    {
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes("KDSMASTER"));
        var subAuthorities = new uint[5];
        for (var index = 0; index < 5; index++)
        {
            subAuthorities[index] = BitConverter.ToUInt32(hash, index * 4);
        }

        return new SecurityIdentifier(
            $"S-1-5-80-{subAuthorities[0]}-{subAuthorities[1]}-{subAuthorities[2]}-{subAuthorities[3]}-{subAuthorities[4]}");
    }

    private static ConnectionFile SqlServerFile() => new()
    {
        SchemaVersion = 1,
        Provider = "SqlServer",
        Server = @"192.168.1.10\SQLEXPRESS",
        Database = "Kds_S001",
        AuthMode = "SqlLogin",
        User = "kds_user",
        PasswordProtected = string.Empty,
        Encrypt = true,
        TrustServerCertificate = false,
        ConfiguredAt = "2026-10-21T09:12:33+08:00",
        ConfiguredBy = "SETUP-TOOL",
        SqlitePath = null,
    };
}
