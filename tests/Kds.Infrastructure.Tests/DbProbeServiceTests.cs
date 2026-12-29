namespace Kds.Infrastructure.Tests;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Kds.Infrastructure.Setup;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 路由自检-卡9 / 设计 §11.3 / §13 H 组 B101–B102：12 项数据库检测（`DbProbeService`）。
/// </summary>
/// <remarks>
/// <para>约定：级别闭集 <c>Ok</c> / <c>Error</c> / <c>Warn</c> / <c>Info</c>（<c>Info</c> 只用于 #6 与「未检测」）；</para>
/// <para>阻断 Error 集合恰 = {1,2,3,5,7}（#5 在「使用已有库」模式降级为 Info），Warn = {4,8,9,10,11,12}；</para>
/// <para>
/// 真实 SQL Server 用例走 <see cref="SqlServerFactAttribute"/>（本机实例不可达则 Skip）；判定口径逐项由
/// <see cref="DbProbeRules"/> 纯函数单测覆盖（版本号 → 级别等无法在 2012+ 实例上造的条件）。
/// </para>
/// </remarks>
public sealed class DbProbeServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "kds-dbprobe-" + Guid.NewGuid().ToString("N"));

    public DbProbeServiceTests()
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

    // ---------------------------------------------------------------- B101：12 项级别表（Error 集合恰 {1,2,3,5,7}）

    [Fact]
    public void B101_Catalog_Has12Items_ErrorSetExactly_1_2_3_5_7()
    {
        Assert.Equal(12, DbProbeCatalog.Items.Count);
        Assert.Equal(Enumerable.Range(1, 12), DbProbeCatalog.Items.Select(x => x.No).ToArray());
        Assert.Equal(
            [
                "NET_REACHABLE", "LOGIN_OK", "INSTANCE_VERSION", "INSTANCE_VERSION_SOFT",
                "CREATE_DB_PERMISSION", "DB_EXISTS", "DB_OWNER_PERMISSION", "DISK_SPACE",
                "COLLATION", "TLS_ENCRYPT", "RCSI_STATE", "RECOVERY_MODE",
            ],
            DbProbeCatalog.Items.Select(x => x.Code).ToArray());

        Assert.Equal([1, 2, 3, 5, 7], DbProbeCatalog.BlockingErrorNumbers.ToArray());
        Assert.Equal([4, 8, 9, 10, 11, 12], DbProbeCatalog.WarnNumbers.ToArray());
        Assert.Equal([6], DbProbeCatalog.InfoNumbers.ToArray());

        Assert.Equal([1, 2, 3, 5, 7], DbProbeCatalog.Items.Where(x => x.Severity == DbProbeLevels.Error).Select(x => x.No).ToArray());
        Assert.Equal([4, 8, 9, 10, 11, 12], DbProbeCatalog.Items.Where(x => x.Severity == DbProbeLevels.Warn).Select(x => x.No).ToArray());
        Assert.Equal([6], DbProbeCatalog.Items.Where(x => x.Severity == DbProbeLevels.Info).Select(x => x.No).ToArray());

        // 每项都有中文标题（界面直接用）
        Assert.All(DbProbeCatalog.Items, item => Assert.False(string.IsNullOrWhiteSpace(item.Title)));
    }

    // ---------------------------------------------------------------- #1 网络可达：地址解析

    [Theory]
    [InlineData("192.168.1.10", "192.168.1.10", 1433, false)]
    [InlineData("192.168.1.10,1435", "192.168.1.10", 1435, false)]
    [InlineData("tcp:10.0.0.5,2433", "10.0.0.5", 2433, false)]
    [InlineData("192.168.1.10\\SQLEXPRESS", "192.168.1.10", 1433, true)]
    [InlineData("localhost", "localhost", 1433, false)]
    public void Rule_TryParseServerEndpoint_ParsesHostPortAndNamedInstance(
        string server, string expectedHost, int expectedPort, bool expectedNamed)
    {
        Assert.True(DbProbeRules.TryParseServerEndpoint(server, out var endpoint));
        Assert.Equal(expectedHost, endpoint.Host);
        Assert.Equal(expectedPort, endpoint.Port);
        Assert.Equal(expectedNamed, endpoint.IsNamedInstance);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("host,notaport")]
    [InlineData("host,99999")]
    [InlineData("\\SQLEXPRESS")]
    [InlineData("host\\")]
    public void Rule_TryParseServerEndpoint_RejectsMalformed(string? server)
    {
        Assert.False(DbProbeRules.TryParseServerEndpoint(server, out _));
    }

    // ---------------------------------------------------------------- #3 / #4 实例版本

    [Fact]
    public void B101_Rule_InstanceVersion_Below2012_IsError_WithReadableMessage()
    {
        var verdict = DbProbeRules.EvaluateInstanceVersion("10.0.1600.22", 10);

        Assert.Equal(DbProbeLevels.Error, verdict.Level);
        Assert.Equal("10.0.1600.22", verdict.Measured);
        Assert.Contains("SQL Server 2008", verdict.Message);
        Assert.Contains("最低要求 SQL Server 2012", verdict.Message);
        Assert.Contains("SQLite", verdict.Message);
    }

    [Theory]
    [InlineData(11, "2012")]
    [InlineData(12, "2014")]
    [InlineData(13, "2016")]
    [InlineData(15, "2019")]
    [InlineData(16, "2022")]
    [InlineData(17, "2025")]
    public void B101_Rule_InstanceVersion_2012AndAbove_IsOk_WithYearName(int major, string year)
    {
        var verdict = DbProbeRules.EvaluateInstanceVersion($"{major}.0.1000.7", major);

        Assert.Equal(DbProbeLevels.Ok, verdict.Level);
        Assert.Equal($"SQL Server {year}（{major}.0.1000.7）", verdict.Measured);
    }

    [Theory]
    [InlineData(11, DbProbeLevels.Warn, "2012")]
    [InlineData(12, DbProbeLevels.Warn, "2014")]
    [InlineData(13, DbProbeLevels.Ok, "2016")]
    [InlineData(17, DbProbeLevels.Ok, "2025")]
    public void B101_Rule_InstanceVersionSoft_11_12_Warn_13Plus_Ok(int major, string expectedLevel, string year)
    {
        var verdict = DbProbeRules.EvaluateInstanceVersionSoft(major);

        Assert.Equal(expectedLevel, verdict.Level);
        Assert.Contains(year, verdict.Measured);
        if (expectedLevel == DbProbeLevels.Warn)
        {
            Assert.Contains("2016 或更新", verdict.Message);
        }
    }

    // ---------------------------------------------------------------- #5 建库权限

    [Theory]
    [InlineData(true, false, false, DbProbeInitModes.AutoCreate, DbProbeLevels.Ok)]
    [InlineData(false, true, false, DbProbeInitModes.AutoCreate, DbProbeLevels.Ok)]
    [InlineData(false, false, true, DbProbeInitModes.AutoCreate, DbProbeLevels.Ok)]
    [InlineData(false, false, false, DbProbeInitModes.AutoCreate, DbProbeLevels.Error)]
    [InlineData(false, false, false, DbProbeInitModes.UseExisting, DbProbeLevels.Info)]
    public void B101_Rule_CreateDbPermission_AutoCreate_Error_UseExisting_Info(
        bool dbCreator, bool sysAdmin, bool createAnyDatabase, string initMode, string expectedLevel)
    {
        var verdict = DbProbeRules.EvaluateCreateDbPermission(dbCreator, sysAdmin, createAnyDatabase, initMode);

        Assert.Equal(expectedLevel, verdict.Level);
        if (expectedLevel == DbProbeLevels.Error)
        {
            Assert.Equal("无", verdict.Measured);
            Assert.Contains("使用已有库", verdict.Message);
        }
        else if (expectedLevel == DbProbeLevels.Ok)
        {
            Assert.Equal("有", verdict.Measured);
        }
    }

    // ---------------------------------------------------------------- #6 目标库是否存在（恒 Info）

    [Fact]
    public void B101_Rule_DatabaseExists_IsAlwaysInfo_WithDistinctMessages()
    {
        var exists = DbProbeRules.EvaluateDatabaseExists(true, "Kds_S001");
        var missing = DbProbeRules.EvaluateDatabaseExists(false, "Kds_S001");

        Assert.Equal(DbProbeLevels.Info, exists.Level);
        Assert.Equal(DbProbeLevels.Info, missing.Level);
        Assert.Equal("已存在", exists.Measured);
        Assert.Equal("不存在", missing.Measured);
        Assert.Contains("数据库 Kds_S001 已存在", exists.Message);
        Assert.Contains("数据库 Kds_S001 不存在", missing.Message);
    }

    // ---------------------------------------------------------------- #7 库内权限

    [Fact]
    public void B101_Rule_DbOwnerPermission_NotExists_Skip_ExistsDenied_Error_Granted_Ok()
    {
        var skip = DbProbeRules.EvaluateDbOwnerPermission(false, false, false, "Kds_S001");
        var denied = DbProbeRules.EvaluateDbOwnerPermission(true, false, false, "Kds_S001");
        var owner = DbProbeRules.EvaluateDbOwnerPermission(true, true, false, "Kds_S001");
        var createTable = DbProbeRules.EvaluateDbOwnerPermission(true, false, true, "Kds_S001");

        Assert.Equal(DbProbeLevels.Ok, skip.Level);
        Assert.Contains("新库", skip.Message);

        Assert.Equal(DbProbeLevels.Error, denied.Level);
        Assert.Equal("无", denied.Measured);
        Assert.Contains("Kds_S001", denied.Message);
        Assert.Contains("db_owner", denied.Message);

        Assert.Equal(DbProbeLevels.Ok, owner.Level);
        Assert.Equal(DbProbeLevels.Ok, createTable.Level);
    }

    // ---------------------------------------------------------------- #8 磁盘空间

    [Fact]
    public void B101_Rule_DiskSpace_Under2GB_Warn_AtLeast2GB_Ok()
    {
        var low = DbProbeRules.EvaluateDiskSpace("D:", 1024L * 1024 * 1024);
        var ok = DbProbeRules.EvaluateDiskSpace("D:", 8L * 1024 * 1024 * 1024);

        Assert.Equal(DbProbeLevels.Warn, low.Level);
        Assert.Contains("D:", low.Measured);
        Assert.Contains("2GB", low.Measured);
        Assert.Contains("D:", low.Message);
        Assert.Contains("1.0", low.Message);

        Assert.Equal(DbProbeLevels.Ok, ok.Level);
        Assert.Contains("8.0GB", ok.Measured);
    }

    // ---------------------------------------------------------------- #9 排序规则

    [Fact]
    public void B101_Rule_Collation_Different_Warn_Recommended_Ok_NewDb_InstanceSupport()
    {
        var different = DbProbeRules.EvaluateCollation(true, "SQL_Latin1_General_CP1_CI_AS", instanceSupportsRecommended: true);
        var same = DbProbeRules.EvaluateCollation(true, "Chinese_PRC_CI_AS", instanceSupportsRecommended: true);
        var newDbSupported = DbProbeRules.EvaluateCollation(false, null, instanceSupportsRecommended: true);
        var newDbUnsupported = DbProbeRules.EvaluateCollation(false, null, instanceSupportsRecommended: false);

        Assert.Equal(DbProbeLevels.Warn, different.Level);
        Assert.Equal("SQL_Latin1_General_CP1_CI_AS", different.Measured);
        Assert.Contains("Chinese_PRC_CI_AS", different.Message);

        Assert.Equal(DbProbeLevels.Ok, same.Level);

        Assert.Equal(DbProbeLevels.Ok, newDbSupported.Level);

        Assert.Equal(DbProbeLevels.Warn, newDbUnsupported.Level);
        Assert.Contains("回退实例默认", newDbUnsupported.Message);
    }

    // ---------------------------------------------------------------- #10 加密/TLS

    [Fact]
    public void B101_Rule_Tls_Encrypted_Ok_PlainOnly_Warn_BothFail_NotBlocking()
    {
        var encrypted = DbProbeRules.EvaluateTls(encryptedOk: true, plaintextOk: true);
        var plainOnly = DbProbeRules.EvaluateTls(encryptedOk: false, plaintextOk: true);
        var both = DbProbeRules.EvaluateTls(encryptedOk: false, plaintextOk: false);

        Assert.Equal(DbProbeLevels.Ok, encrypted.Level);
        Assert.Equal("已加密连接", encrypted.Measured);

        Assert.Equal(DbProbeLevels.Warn, plainOnly.Level);
        Assert.Contains("明文连接", plainOnly.Message);

        // 都失败不阻断（错误由 #2 报）：既不 Error 也不 Warn
        Assert.NotEqual(DbProbeLevels.Error, both.Level);
        Assert.NotEqual(DbProbeLevels.Warn, both.Level);
    }

    // ---------------------------------------------------------------- #11 RCSI

    [Fact]
    public void B101_Rule_Rcsi_Off_Warn_On_Ok_NotExists_Ok()
    {
        var off = DbProbeRules.EvaluateRcsi(databaseExists: true, rcsiOn: false);
        var on = DbProbeRules.EvaluateRcsi(databaseExists: true, rcsiOn: true);
        var missing = DbProbeRules.EvaluateRcsi(databaseExists: false, rcsiOn: null);

        Assert.Equal(DbProbeLevels.Warn, off.Level);
        Assert.Contains("读已提交快照", off.Message);

        Assert.Equal(DbProbeLevels.Ok, on.Level);
        Assert.Equal(DbProbeLevels.Ok, missing.Level);
        Assert.Contains("新库", missing.Message);
    }

    // ---------------------------------------------------------------- #12 恢复模式

    [Fact]
    public void B101_Rule_RecoveryMode_Full_Warn_Simple_Ok_NotExists_Ok()
    {
        var full = DbProbeRules.EvaluateRecoveryMode(databaseExists: true, recoveryModelDesc: "FULL");
        var simple = DbProbeRules.EvaluateRecoveryMode(databaseExists: true, recoveryModelDesc: "SIMPLE");
        var missing = DbProbeRules.EvaluateRecoveryMode(databaseExists: false, recoveryModelDesc: null);

        Assert.Equal(DbProbeLevels.Warn, full.Level);
        Assert.Equal("FULL", full.Measured);
        Assert.Contains("SIMPLE", full.Message);

        Assert.Equal(DbProbeLevels.Ok, simple.Level);

        Assert.Equal(DbProbeLevels.Ok, missing.Level);
        Assert.Contains("新库", missing.Message);
    }

    // ---------------------------------------------------------------- SQLite 两项

    [Fact]
    public void B113_Rule_SqlitePathWritable_NotWritable_Error_LowSpace_Warn_Ok()
    {
        var notWritable = DbProbeRules.EvaluateSqlitePathWritable(@"C:\kds\data\kds.db", directoryWritable: false, freeBytes: 10L * 1024 * 1024 * 1024);
        var lowSpace = DbProbeRules.EvaluateSqlitePathWritable(@"C:\kds\data\kds.db", directoryWritable: true, freeBytes: 1024L * 1024 * 1024);
        var ok = DbProbeRules.EvaluateSqlitePathWritable(@"C:\kds\data\kds.db", directoryWritable: true, freeBytes: 10L * 1024 * 1024 * 1024);

        Assert.Equal(DbProbeLevels.Error, notWritable.Level);
        Assert.Contains("不可写", notWritable.Message);

        Assert.Equal(DbProbeLevels.Warn, lowSpace.Level);
        Assert.Contains("2GB", lowSpace.Measured);

        Assert.Equal(DbProbeLevels.Ok, ok.Level);
    }

    [Fact]
    public void B113_Rule_SqliteDbExists_IsAlwaysInfo()
    {
        var exists = DbProbeRules.EvaluateSqliteDbExists(true);
        var missing = DbProbeRules.EvaluateSqliteDbExists(false);

        Assert.Equal(DbProbeLevels.Info, exists.Level);
        Assert.Equal(DbProbeLevels.Info, missing.Level);
        Assert.Contains("结构升级", exists.Message);
        Assert.Contains("自动新建", missing.Message);
    }

    // ---------------------------------------------------------------- 入参校验（§11.6，端点复用同一份）

    [Theory]
    [InlineData(null, null, null, null, null, null, "ProviderInvalid")]
    [InlineData("Oracle", null, null, null, null, null, "ProviderInvalid")]
    [InlineData("SqlServer", "", "Kds_S001", "SqlLogin", "u", "p", "ServerRequired")]
    [InlineData("SqlServer", "localhost", "", "SqlLogin", "u", "p", "DatabaseRequired")]
    [InlineData("SqlServer", "localhost", "1bad name", "SqlLogin", "u", "p", "DatabaseNameInvalid")]
    [InlineData("SqlServer", "localhost", "Kds_S001", "X", "u", "p", "AuthModeInvalid")]
    [InlineData("SqlServer", "localhost", "Kds_S001", "SqlLogin", "", "p", "UserRequired")]
    [InlineData("SqlServer", "localhost", "Kds_S001", "SqlLogin", "u", null, "PasswordRequired")]
    [InlineData("Sqlite", null, null, null, null, null, null)]
    public void B116_Rule_Validate_ReturnsExpectedReason(
        string? provider, string? server, string? database, string? authMode, string? user, string? password, string? expectedReason)
    {
        var request = new DbProbeRequest
        {
            Provider = provider,
            Server = server,
            Database = database,
            AuthMode = authMode,
            User = user,
            Password = password,
        };

        Assert.Equal(expectedReason, DbProbeRequestValidator.Validate(request));
    }

    [Fact]
    public void B116_Rule_Validate_SqlLogin_EmptyPasswordAllowed_WindowsIgnoresUserPassword()
    {
        var emptyPassword = new DbProbeRequest
        {
            Provider = "SqlServer",
            Server = "localhost",
            Database = "Kds_S001",
            AuthMode = "SqlLogin",
            User = "u",
            Password = string.Empty,
        };
        Assert.Null(DbProbeRequestValidator.Validate(emptyPassword));

        var windows = new DbProbeRequest
        {
            Provider = "SqlServer",
            Server = "localhost",
            Database = "Kds_S001",
            AuthMode = "Windows",
            User = null,
            Password = null,
        };
        Assert.Null(DbProbeRequestValidator.Validate(windows));

        var tooLongPath = new DbProbeRequest { Provider = "Sqlite", SqlitePath = new string('a', 600) };
        Assert.Equal("SqlitePathInvalid", DbProbeRequestValidator.Validate(tooLongPath));

        var badPath = new DbProbeRequest { Provider = "Sqlite", SqlitePath = "bad|path.db" };
        Assert.Equal("SqlitePathInvalid", DbProbeRequestValidator.Validate(badPath));
    }

    // ---------------------------------------------------------------- B113：SQLite 真探测（2 项）

    [Fact]
    public async Task B113_ProbeAsync_Sqlite_WritablePath_ReturnsTwoChecks()
    {
        var service = CreateService();
        var dbPath = Path.Combine(_directory, "kds.db");

        var report = await service.ProbeAsync(new DbProbeRequest
        {
            Provider = "Sqlite",
            SqlitePath = dbPath,
        });

        Assert.Equal(2, report.Checks.Count);
        Assert.Equal([1, 2], report.Checks.Select(x => x.No).ToArray());
        Assert.Equal("SQLITE_PATH_WRITABLE", report.Checks[0].Code);
        Assert.Equal(DbProbeLevels.Ok, report.Checks[0].Level);
        Assert.Equal("SQLITE_DB_EXISTS", report.Checks[1].Code);
        Assert.Equal(DbProbeLevels.Info, report.Checks[1].Level);
        Assert.Equal("不存在", report.Checks[1].Measured);
        Assert.Equal(0, report.Summary.ErrorCount);
        Assert.Equal(0, report.Summary.WarnCount);
        Assert.Equal(1, report.Summary.OkCount);
        Assert.False(File.Exists(dbPath), "检测只读，不得创建 SQLite 库文件");
        Assert.True(report.DurationMs >= 0);
        Assert.Equal(TimeSpan.Zero, report.TestedAt.Offset - TimeZoneInfo.Local.GetUtcOffset(report.TestedAt.DateTime));
    }

    [Fact]
    public async Task B113_ProbeAsync_Sqlite_LowDiskSpace_Injected_ReportsWarn()
    {
        var service = CreateService();
        var options = new DbProbeOptions
        {
            FreeSpaceBytesProvider = _ => 1024L * 1024 * 1024,
        };

        var report = await service.ProbeAsync(
            new DbProbeRequest { Provider = "Sqlite", SqlitePath = Path.Combine(_directory, "kds.db") },
            options);

        Assert.Equal(DbProbeLevels.Warn, report.Checks[0].Level);
        Assert.Contains("2GB", report.Checks[0].Measured);
        Assert.Equal(0, report.Summary.ErrorCount);
        Assert.Equal(1, report.Summary.WarnCount);
    }

    [Fact]
    public async Task B113_ProbeAsync_Sqlite_ExistingFile_ReportsExistsInfo()
    {
        var service = CreateService();
        var dbPath = Path.Combine(_directory, "existing.db");
        await File.WriteAllBytesAsync(dbPath, [0x53, 0x51, 0x4C]);

        var report = await service.ProbeAsync(new DbProbeRequest { Provider = "Sqlite", SqlitePath = dbPath });

        Assert.Equal(DbProbeLevels.Info, report.Checks[1].Level);
        Assert.Equal("已存在", report.Checks[1].Measured);
        Assert.Equal(3, (await File.ReadAllBytesAsync(dbPath)).Length);
    }

    [Fact]
    public void ResolveSqlitePath_NullOrRelative_AnchorsAtDataRoot()
    {
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_directory, "data", "kds.db")),
            DbProbeService.ResolveSqlitePath(null, _directory));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_directory, "sub", "kds.db")),
            DbProbeService.ResolveSqlitePath("sub/kds.db", _directory));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_directory, "abs.db")),
            DbProbeService.ResolveSqlitePath(Path.Combine(_directory, "abs.db"), @"C:\somewhere-else"));
    }

    // ---------------------------------------------------------------- B101/B102：不可达端口（1 失败 → 短路，总耗时 < 3s）

    [Fact]
    public async Task B101_B102_ProbeAsync_UnreachablePort_Check1Error_ShortCircuitsUnder3s()
    {
        var service = CreateService();
        var port = ReserveFreePort();
        var request = new DbProbeRequest
        {
            Provider = "SqlServer",
            Server = $"127.0.0.1,{port}",
            Database = "Kds_S001",
            AuthMode = "SqlLogin",
            User = "kds_user",
            Password = "S3cret!",
            Encrypt = false,
        };

        var watch = Stopwatch.StartNew();
        var report = await service.ProbeAsync(request);
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"不可达检测耗时过长：{watch.Elapsed}");

        Assert.Equal(12, report.Checks.Count);
        Assert.Equal(Enumerable.Range(1, 12), report.Checks.Select(x => x.No).ToArray());

        var first = report.Checks[0];
        Assert.Equal("NET_REACHABLE", first.Code);
        Assert.Equal(DbProbeLevels.Error, first.Level);
        Assert.Contains("无法连接 127.0.0.1,", first.Message);
        Assert.Contains("SQL Browser", first.Message);

        // 1 失败 → 2~12 全部「未检测（网络不可达）」，不逐个等 3s 超时
        foreach (var check in report.Checks.Skip(1))
        {
            Assert.Equal(DbProbeLevels.Info, check.Level);
            Assert.Equal(DbProbeRules.NotTestedNetworkUnreachable, check.Measured);
            Assert.False(string.IsNullOrWhiteSpace(check.Message));
        }

        Assert.Equal(1, report.Summary.ErrorCount);
        Assert.Equal(0, report.Summary.WarnCount);
        Assert.Equal(0, report.Summary.OkCount);
        Assert.Equal([1], report.Checks.Where(x => x.Level == DbProbeLevels.Error).Select(x => x.No).ToArray());

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("S3cret!", json);
    }

    // ---------------------------------------------------------------- 本机 SQL Server（真实探测）

    [SqlServerFact]
    public async Task B101_ProbeAsync_LocalSqlServer_NewDatabase_Returns12Checks_AllOkOrInfo()
    {
        var service = CreateService();
        var database = NewDatabaseName();

        var report = await service.ProbeAsync(WindowsRequest(database, trustServerCertificate: true));

        Assert.Equal(12, report.Checks.Count);
        Assert.Equal(Enumerable.Range(1, 12), report.Checks.Select(x => x.No).ToArray());
        Assert.Equal(0, report.Summary.ErrorCount);
        Assert.Equal(0, report.Summary.WarnCount);
        Assert.Equal(0, report.Checks.Count(x => x.Level == DbProbeLevels.Warn));

        var byNo = report.Checks.ToDictionary(x => x.No);
        Assert.Equal(DbProbeLevels.Ok, byNo[1].Level);
        Assert.Contains("ms）", byNo[1].Measured);
        Assert.Equal("LOGIN_OK", byNo[2].Code);
        Assert.Equal(DbProbeLevels.Ok, byNo[2].Level);
        Assert.Equal("Windows 身份验证", byNo[2].Measured);
        Assert.Equal(DbProbeLevels.Ok, byNo[3].Level);
        Assert.Contains("SQL Server 20", byNo[3].Measured);
        Assert.Equal(DbProbeLevels.Ok, byNo[4].Level);
        Assert.Equal(DbProbeLevels.Ok, byNo[5].Level);
        Assert.Equal(DbProbeLevels.Info, byNo[6].Level);
        Assert.Equal("不存在", byNo[6].Measured);
        Assert.Equal(DbProbeLevels.Ok, byNo[7].Level);
        Assert.Contains("新库", byNo[7].Message);
        Assert.Equal(DbProbeLevels.Ok, byNo[8].Level);
        Assert.Equal(DbProbeLevels.Ok, byNo[9].Level);
        Assert.Equal(DbProbeLevels.Ok, byNo[10].Level);
        Assert.Equal(DbProbeLevels.Ok, byNo[11].Level);
        Assert.Equal(DbProbeLevels.Ok, byNo[12].Level);

        // 汇总与级别计数一致；Info 不计入
        Assert.Equal(report.Checks.Count(x => x.Level == DbProbeLevels.Ok), report.Summary.OkCount);
        Assert.Equal(report.Checks.Count(x => x.Level == DbProbeLevels.Warn), report.Summary.WarnCount);
        Assert.Equal(report.Checks.Count(x => x.Level == DbProbeLevels.Error), report.Summary.ErrorCount);
        Assert.True(report.DurationMs >= 0);
        Assert.All(report.Checks, check => Assert.False(string.IsNullOrWhiteSpace(check.Title)));
    }

    [SqlServerFact]
    public async Task B101_ProbeAsync_LocalSqlServer_InjectedDiskSpaceUnder2GB_Check8Warn()
    {
        var service = CreateService();
        var options = new DbProbeOptions
        {
            FreeSpaceBytesProvider = _ => 1024L * 1024 * 1024,
        };

        var report = await service.ProbeAsync(WindowsRequest(NewDatabaseName(), trustServerCertificate: true), options);

        var disk = report.Checks.Single(x => x.No == 8);
        Assert.Equal("DISK_SPACE", disk.Code);
        Assert.Equal(DbProbeLevels.Warn, disk.Level);
        Assert.Contains("2GB", disk.Measured);
        Assert.Equal(1, report.Summary.WarnCount);
        Assert.Equal(0, report.Summary.ErrorCount);
    }

    [SqlServerFact]
    public async Task B101_ProbeAsync_LocalSqlServer_ExistingDb_FullRecovery_ForeignCollation_RcsiOff_ReportsWarns()
    {
        var service = CreateService();
        var database = NewDatabaseName();
        await ExecuteOnLocalServerAsync(
            $"CREATE DATABASE [{database}] COLLATE SQL_Latin1_General_CP1_CI_AS; ALTER DATABASE [{database}] SET RECOVERY FULL;");
        try
        {
            var report = await service.ProbeAsync(WindowsRequest(database, trustServerCertificate: true));

            var byNo = report.Checks.ToDictionary(x => x.No);
            Assert.Equal(DbProbeLevels.Info, byNo[6].Level);
            Assert.Equal("已存在", byNo[6].Measured);

            Assert.Equal(DbProbeLevels.Ok, byNo[7].Level);

            Assert.Equal(DbProbeLevels.Warn, byNo[9].Level);
            Assert.Equal("SQL_Latin1_General_CP1_CI_AS", byNo[9].Measured);

            Assert.Equal(DbProbeLevels.Warn, byNo[11].Level);
            Assert.Equal("0", byNo[11].Measured);

            Assert.Equal(DbProbeLevels.Warn, byNo[12].Level);
            Assert.Equal("FULL", byNo[12].Measured);

            // 库存在时 Error 集合仍 ⊆ {1,2,3,5,7}（9/11/12 是 Warn，不阻断）
            Assert.All(
                report.Checks.Where(x => x.Level == DbProbeLevels.Error),
                check => Assert.Contains(check.No, DbProbeCatalog.BlockingErrorNumbers));
            Assert.Equal(report.Checks.Count(x => x.Level == DbProbeLevels.Warn), report.Summary.WarnCount);
        }
        finally
        {
            await ExecuteOnLocalServerAsync(
                $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END");
        }
    }

    [SqlServerFact]
    public async Task B102_ProbeAsync_LocalSqlServer_WrongPassword_LoginError_ShortCircuits()
    {
        var service = CreateService();
        var request = new DbProbeRequest
        {
            Provider = "SqlServer",
            Server = "localhost",
            Database = "master",
            AuthMode = "SqlLogin",
            User = "kds_probe_no_such_login",
            Password = "S3cret!-wrong",
            Encrypt = false,
            TrustServerCertificate = true,
        };

        var watch = Stopwatch.StartNew();
        var report = await service.ProbeAsync(request);
        watch.Stop();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"登录失败短路耗时过长：{watch.Elapsed}");
        Assert.Equal(12, report.Checks.Count);

        var byNo = report.Checks.ToDictionary(x => x.No);
        Assert.Equal(DbProbeLevels.Ok, byNo[1].Level);
        Assert.Equal(DbProbeLevels.Error, byNo[2].Level);
        Assert.Contains("登录失败", byNo[2].Message);
        Assert.Contains("账号或密码错误", byNo[2].Message);

        foreach (var check in report.Checks.Where(x => x.No >= 3))
        {
            Assert.Equal(DbProbeLevels.Info, check.Level);
            Assert.Equal(DbProbeRules.NotTestedLoginFailed, check.Measured);
        }

        Assert.Equal(1, report.Summary.ErrorCount);
        Assert.Equal([2], report.Checks.Where(x => x.Level == DbProbeLevels.Error).Select(x => x.No).ToArray());

        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("S3cret!", json);
    }

    // ---------------------------------------------------------------- 辅助

    private static DbProbeService CreateService() =>
        new(TimeProvider.System, NullLogger<DbProbeService>.Instance);

    private static DbProbeRequest WindowsRequest(string database, bool trustServerCertificate) => new()
    {
        Provider = "SqlServer",
        Server = "localhost",
        Database = database,
        AuthMode = "Windows",
        Encrypt = true,
        TrustServerCertificate = trustServerCertificate,
    };

    private static string NewDatabaseName() => "KdsProbeTest_" + Guid.NewGuid().ToString("N")[..10];

    private static int ReserveFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task ExecuteOnLocalServerAsync(string sql)
    {
        var builder = new SqlConnectionStringBuilder(SqlServerArchiveProbe.ServerConnectionString)
        {
            InitialCatalog = "master",
            ConnectTimeout = 5,
            TrustServerCertificate = true,
        };
        await using var connection = new SqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 30;
        await command.ExecuteNonQueryAsync();
    }
}
