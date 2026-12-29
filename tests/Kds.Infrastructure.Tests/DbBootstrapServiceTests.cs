namespace Kds.Infrastructure.Tests;

using System.Diagnostics;
using System.Globalization;
using Kds.Infrastructure.Setup;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// 路由自检-卡10 / 设计 §11.4 / §11.5 / §11.8 / §13 H 组 B103–B109：
/// <c>DbBootstrapService</c> 自动建库六步 + 已有库分支 + 复检 + 重建库保护，<c>SetupServiceControl</c> 服务启停协同。
/// </summary>
/// <remarks>
/// <para>真实 SQL Server 用例走 <see cref="SqlServerFactAttribute"/>（无实例则 Skip）；纯规则/进度/日志/服务协同用注入替身。</para>
/// <para>每条断言业务结果（步骤状态 / 库真实属性 / 种子行数 / 文件内容），禁止空断言。</para>
/// </remarks>
public sealed class DbBootstrapServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "kds-dbbootstrap-" + Guid.NewGuid().ToString("N"));

    public DbBootstrapServiceTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        SqlConnection.ClearAllPools();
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
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- 六步目录（固定序）

    [Fact]
    public void B103_StepsCatalog_HasSixStepsInFixedOrder()
    {
        Assert.Equal(6, BootstrapSteps.All.Count);
        Assert.Equal([1, 2, 3, 4, 5, 6], BootstrapSteps.All.Select(x => x.StepNo).ToArray());
        Assert.Equal(
            [
                "CREATE_DATABASE", "SET_RECOVERY_SIMPLE", "SET_LOG_LIMIT",
                "ENABLE_RCSI", "RUN_MIGRATIONS", "SEED_DATA",
            ],
            BootstrapSteps.All.Select(x => x.Code).ToArray());
        Assert.Equal(
            ["创建数据库", "设置恢复模式", "设置日志上限", "开启 RCSI", "执行迁移", "写入种子数据"],
            BootstrapSteps.All.Select(x => x.Name).ToArray());
        Assert.All(BootstrapSteps.All, step => Assert.False(string.IsNullOrWhiteSpace(step.Name)));
    }

    // ---------------------------------------------------------------- 纯规则：SQL 构造 / 判定

    [Fact]
    public void Rules_BuildCreateDatabaseSql_UsesRecommendedCollationOrInstanceDefault()
    {
        Assert.Equal(
            "CREATE DATABASE [Kds_S001] COLLATE Chinese_PRC_CI_AS",
            BootstrapRules.BuildCreateDatabaseSql("Kds_S001", includeRecommendedCollation: true));
        Assert.Equal(
            "CREATE DATABASE [Kds_S001]",
            BootstrapRules.BuildCreateDatabaseSql("Kds_S001", includeRecommendedCollation: false));
    }

    [Fact]
    public void Rules_BuildModifyLogFileSql_UsesRealLogicalNameAndEscapes()
    {
        var sql = BootstrapRules.BuildModifyLogFileSql("Kds_S001", "Kds_S001_Log");

        Assert.Equal(
            "ALTER DATABASE [Kds_S001] MODIFY FILE (NAME = N'Kds_S001_Log', MAXSIZE = 4096MB, FILEGROWTH = 512MB)",
            sql);
        Assert.Contains("N'Kds_S001_Log'", sql);

        // 真实逻辑名含单引号/方括号也必须转义成合法 T-SQL，不拼坏语句
        var escaped = BootstrapRules.BuildModifyLogFileSql("Kds_S001", "odd'log]name");
        Assert.Equal(
            "ALTER DATABASE [Kds_S001] MODIFY FILE (NAME = N'odd''log]name', MAXSIZE = 4096MB, FILEGROWTH = 512MB)",
            escaped);
        Assert.Equal("[odd]]name]", BootstrapRules.QuoteIdentifier("odd]name"));
    }

    [Fact]
    public void Rules_BuildAlterStatements_SingleStatementEach_NoDrop()
    {
        Assert.Equal("ALTER DATABASE [Kds_S001] SET RECOVERY SIMPLE", BootstrapRules.BuildSetSimpleSql("Kds_S001"));
        Assert.Equal(
            "ALTER DATABASE [Kds_S001] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE",
            BootstrapRules.BuildEnableRcsiSql("Kds_S001"));
        Assert.Equal("ALTER DATABASE [Kds_S001] SET AUTO_CLOSE OFF", BootstrapRules.BuildSetAutoCloseOffSql("Kds_S001"));

        // 默认构建的六步 SQL 里绝不出现 DROP DATABASE（B105 / D24）
        var all = new[]
        {
            BootstrapRules.BuildCreateDatabaseSql("Kds_S001", true),
            BootstrapRules.BuildSetSimpleSql("Kds_S001"),
            BootstrapRules.BuildModifyLogFileSql("Kds_S001", "Kds_S001_Log"),
            BootstrapRules.BuildEnableRcsiSql("Kds_S001"),
        };
        Assert.All(all, sql => Assert.DoesNotContain("DROP DATABASE", sql, StringComparison.OrdinalIgnoreCase));

        // 显式“重来”才有的 DROP 语句（仅供受保护的重建入口使用）
        var drop = BootstrapRules.BuildDropDatabaseSql("Kds_S001");
        Assert.Contains("SINGLE_USER WITH ROLLBACK IMMEDIATE", drop);
        Assert.Contains("DROP DATABASE [Kds_S001]", drop);
    }

    [Fact]
    public void Rules_IsLogLimitConfigured_RequiresExactMaxSizeAndGrowth()
    {
        Assert.True(BootstrapRules.IsLogLimitConfigured(524288, 65536));
        Assert.False(BootstrapRules.IsLogLimitConfigured(524288, 0));
        Assert.False(BootstrapRules.IsLogLimitConfigured(-1, 65536));
        Assert.False(BootstrapRules.IsLogLimitConfigured(null, 65536));
        Assert.False(BootstrapRules.IsLogLimitConfigured(524288, null));
    }

    [Fact]
    public void Rules_EvaluateRecheck_PassesOnlySimpleAndRcsiOn()
    {
        var pass = BootstrapRules.EvaluateRecheck(rcsiOn: true, "SIMPLE");
        var rcsiOff = BootstrapRules.EvaluateRecheck(rcsiOn: false, "SIMPLE");
        var full = BootstrapRules.EvaluateRecheck(rcsiOn: true, "FULL");
        var both = BootstrapRules.EvaluateRecheck(rcsiOn: false, "FULL");

        Assert.True(pass.Passed);
        Assert.Empty(pass.Warnings);

        Assert.False(rcsiOff.Passed);
        Assert.Single(rcsiOff.Warnings);
        Assert.Contains("复检未通过", rcsiOff.Warnings[0]);
        Assert.Contains("RCSI", rcsiOff.Warnings[0]);

        Assert.False(full.Passed);
        Assert.Single(full.Warnings);
        Assert.Contains("SIMPLE", full.Warnings[0]);

        Assert.False(both.Passed);
        Assert.Equal(2, both.Warnings.Count);
        Assert.Equal("SIMPLE", pass.RecoveryModel);
    }

    [Fact]
    public void Rules_CanDropDatabase_OnlyNewEmptyAndConfirmed()
    {
        Assert.True(BootstrapRules.CanDropDatabase(createdByThisRun: true, businessTableCount: 0, userConfirmed: true));
        Assert.False(BootstrapRules.CanDropDatabase(createdByThisRun: false, businessTableCount: 0, userConfirmed: true));
        Assert.False(BootstrapRules.CanDropDatabase(createdByThisRun: true, businessTableCount: 1, userConfirmed: true));
        Assert.False(BootstrapRules.CanDropDatabase(createdByThisRun: true, businessTableCount: 0, userConfirmed: false));
    }

    // ---------------------------------------------------------------- B103：自动建库六步成功 + 复检

    [SqlServerFact]
    public async Task B103_RunAsync_AutoCreate_FreshDatabase_SixStepsSuccess_RecheckPassed_LogWritten()
    {
        var database = NewDatabaseName();
        var dataRoot = Path.Combine(_directory, "dataroot");
        var progress = new CollectingProgress();
        var service = CreateService();
        const string Sentinel = "S3cret!-never-log";
        var request = WindowsRequest(database);
        request = request with { Password = Sentinel };

        try
        {
            var result = await service.RunAsync(new BootstrapRequest
            {
                Connection = request,
                InitMode = DbProbeInitModes.AutoCreate,
                Options = new BootstrapOptions { DataRoot = dataRoot, StoreId = "S001" },
                ProgressCallback = progress,
            });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Null(result.ErrorCode);
            Assert.Equal(DbProbeInitModes.AutoCreate, result.InitMode);
            Assert.Equal("SqlServer", result.Provider);
            Assert.Equal(database, result.Database);
            Assert.Equal(12, result.Probe.Checks.Count);

            // 6 步依次 Success（非 Skipped）
            Assert.Equal(6, result.Steps.Count);
            Assert.Equal(Enumerable.Range(1, 6), result.Steps.Select(x => x.StepNo).ToArray());
            Assert.Equal(BootstrapSteps.All.Select(x => x.Code).ToArray(), result.Steps.Select(x => x.Code).ToArray());
            Assert.All(result.Steps, step =>
            {
                Assert.Equal(BootstrapStepStates.Success, step.State);
                Assert.False(string.IsNullOrWhiteSpace(step.Message));
                Assert.True(step.ElapsedMs >= 0);
            });
            Assert.Contains("CREATE DATABASE", result.Steps[0].Sql!, StringComparison.OrdinalIgnoreCase);

            // 进度回报：每步 Running → Success（12 个事件，按步序）
            Assert.Equal(12, progress.Events.Count);
            for (var stepNo = 1; stepNo <= 6; stepNo++)
            {
                Assert.Equal("Running", progress.Events[(stepNo - 1) * 2].State);
                Assert.Equal(stepNo, progress.Events[(stepNo - 1) * 2].StepNo);
                Assert.Equal("Success", progress.Events[(stepNo - 1) * 2 + 1].State);
                Assert.Equal(stepNo, progress.Events[(stepNo - 1) * 2 + 1].StepNo);
                Assert.NotNull(progress.Events[(stepNo - 1) * 2 + 1].ElapsedMs);
            }

            // 建完复检：SIMPLE + RCSI=1
            Assert.True(result.Recheck.Applicable);
            Assert.True(result.Recheck.Passed);
            Assert.True(result.Recheck.RcsiOn);
            Assert.Equal("SIMPLE", result.Recheck.RecoveryModel);
            Assert.Empty(result.Recheck.Warnings);

            // 库真实属性
            var props = await ReadDbPropertiesAsync(database);
            Assert.Equal("SIMPLE", props.RecoveryModel);
            Assert.True(props.RcsiOn);
            Assert.Equal(524288L, props.LogMaxSize);
            Assert.Equal(65536L, props.LogGrowth);
            Assert.False(string.IsNullOrWhiteSpace(props.LogLogicalName));

            // EF 迁移历史表 + 种子行数
            Assert.True(await TableExistsAsync(database, "__EFMigrationsHistory"));
            Assert.True(await CountRowsAsync(database, "__EFMigrationsHistory") > 0);
            Assert.Equal(1L, await CountRowsAsync(database, "StoreConfig"));
            Assert.Equal(5L, await CountRowsAsync(database, "VoiceTemplate"));
            Assert.Equal(3L, await CountRowsAsync(database, "PrintTemplate"));

            // 日志落盘 <DataRoot>\logs\setup\db-setup-*.log，且不含密码
            var logDirectory = Path.Combine(dataRoot, "logs", "setup");
            var files = Directory.Exists(logDirectory)
                ? Directory.GetFiles(logDirectory, "db-setup-*.log")
                : [];
            Assert.Single(files);
            Assert.Equal(Path.GetFullPath(files[0]), Path.GetFullPath(result.LogPath));
            var content = await File.ReadAllTextAsync(files[0]);
            Assert.Contains(database, content);
            Assert.Contains("CREATE_DATABASE", content);
            Assert.DoesNotContain(Sentinel, content);
            Assert.DoesNotContain("Password=", content, StringComparison.OrdinalIgnoreCase);

            // 任何执行的 SQL 都不含 DROP DATABASE
            Assert.DoesNotContain(result.ExecutedSql, sql => sql.Contains("DROP DATABASE", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await DropDatabaseAsync(database);
        }
    }

    // ---------------------------------------------------------------- B104：幂等重跑

    [SqlServerFact]
    public async Task B104_RunAsync_Twice_SecondRunAllStepsSkipped_NoNewSeeds()
    {
        var database = NewDatabaseName();
        var dataRoot = Path.Combine(_directory, "idempotent");
        var service = CreateService();

        try
        {
            var first = await service.RunAsync(new BootstrapRequest
            {
                Connection = WindowsRequest(database),
                Options = new BootstrapOptions { DataRoot = dataRoot, StoreId = "S001" },
            });
            Assert.True(first.Success, first.ErrorMessage);
            Assert.All(first.Steps, step => Assert.Equal(BootstrapStepStates.Success, step.State));
            var migrationRows = await CountRowsAsync(database, "__EFMigrationsHistory");
            var seedRows = await CountRowsAsync(database, "StoreConfig");

            var progress = new CollectingProgress();
            var second = await service.RunAsync(new BootstrapRequest
            {
                Connection = WindowsRequest(database),
                Options = new BootstrapOptions { DataRoot = dataRoot, StoreId = "S001" },
                ProgressCallback = progress,
            });

            Assert.True(second.Success, second.ErrorMessage);
            Assert.Null(second.ErrorCode);
            Assert.Equal(6, second.Steps.Count);
            Assert.All(second.Steps, step =>
            {
                Assert.Equal(BootstrapStepStates.Skipped, step.State);
                Assert.False(string.IsNullOrWhiteSpace(step.Message));
            });
            Assert.Empty(second.ExecutedSql);
            Assert.True(second.Recheck.Passed);
            Assert.True(second.Recheck.RcsiOn);
            Assert.Equal("SIMPLE", second.Recheck.RecoveryModel);

            // 无新增迁移 / 无新增种子行
            Assert.Equal(migrationRows, await CountRowsAsync(database, "__EFMigrationsHistory"));
            Assert.Equal(seedRows, await CountRowsAsync(database, "StoreConfig"));
            Assert.Equal(1L, await CountRowsAsync(database, "StoreConfig"));
            Assert.Equal(5L, await CountRowsAsync(database, "VoiceTemplate"));
            Assert.Equal(3L, await CountRowsAsync(database, "PrintTemplate"));

            // 第二次进度：Running → Skipped
            Assert.Equal(12, progress.Events.Count);
            for (var stepNo = 1; stepNo <= 6; stepNo++)
            {
                Assert.Equal("Skipped", progress.Events[(stepNo - 1) * 2 + 1].State);
            }
        }
        finally
        {
            await DropDatabaseAsync(database);
        }
    }

    // ---------------------------------------------------------------- B105：中途失败不删库，重跑幂等续做

    [SqlServerFact]
    public async Task B105_RunAsync_FailsBeforeStep3_KeepsDatabase_NoDrop_RerunContinuesFromStep3()
    {
        var database = NewDatabaseName();
        var dataRoot = Path.Combine(_directory, "failure");
        const string Sentinel = "S3cret!-in-exception";
        var service = CreateService();
        var progress = new CollectingProgress();

        try
        {
            var failing = await service.RunAsync(new BootstrapRequest
            {
                Connection = WindowsRequest(database) with { Password = Sentinel },
                Options = new BootstrapOptions
                {
                    DataRoot = dataRoot,
                    StoreId = "S001",
                    BeforeStepAsync = (stepNo, _) => stepNo == 3
                        ? Task.FromException(new InvalidOperationException($"injected failure at step 3 pwd={Sentinel}"))
                        : Task.CompletedTask,
                },
                ProgressCallback = progress,
            });

            Assert.False(failing.Success);
            Assert.Equal(BootstrapErrorCodes.SetLogLimitFailed, failing.ErrorCode);
            Assert.DoesNotContain(Sentinel, failing.ErrorMessage!);
            Assert.Equal(6, failing.Steps.Count);
            Assert.Equal(BootstrapStepStates.Success, failing.Steps[0].State);
            Assert.Equal(BootstrapStepStates.Success, failing.Steps[1].State);
            Assert.Equal(BootstrapStepStates.Failed, failing.Steps[2].State);
            Assert.Equal(BootstrapErrorCodes.SetLogLimitFailed, failing.Steps[2].ErrorCode);
            Assert.Contains("injected failure", failing.Steps[2].Message!);
            Assert.All(failing.Steps.Skip(3), step => Assert.Equal(BootstrapStepStates.Pending, step.State));

            // 进度停在失败步（不继续发后续事件）
            Assert.Equal(6, progress.Events.Count);
            Assert.Equal(3, progress.Events[^1].StepNo);
            Assert.Equal("Failed", progress.Events[^1].State);

            // 库仍存在（不 DROP）
            Assert.NotNull(await QueryDatabaseIdAsync(database));
            Assert.DoesNotContain(failing.ExecutedSql, sql => sql.Contains("DROP DATABASE", StringComparison.OrdinalIgnoreCase));
            var propsAfterFailure = await ReadDbPropertiesAsync(database);
            Assert.Equal("SIMPLE", propsAfterFailure.RecoveryModel);
            Assert.False(propsAfterFailure.RcsiOn);

            // 失败也写日志，日志不含密码
            var content = await File.ReadAllTextAsync(failing.LogPath);
            Assert.Contains("SET_LOG_LIMIT", content);
            Assert.Contains("Failed", content);
            Assert.DoesNotContain(Sentinel, content);

            // 再次运行：①跳过 ②跳过 ③重试成功，后续继续到 ⑥
            var retry = await service.RunAsync(new BootstrapRequest
            {
                Connection = WindowsRequest(database),
                Options = new BootstrapOptions { DataRoot = dataRoot, StoreId = "S001" },
            });

            Assert.True(retry.Success, retry.ErrorMessage);
            Assert.Equal(BootstrapStepStates.Skipped, retry.Steps[0].State);
            Assert.Equal(BootstrapStepStates.Skipped, retry.Steps[1].State);
            Assert.Equal(BootstrapStepStates.Success, retry.Steps[2].State);
            Assert.Equal(BootstrapStepStates.Success, retry.Steps[3].State);
            Assert.Equal(BootstrapStepStates.Success, retry.Steps[4].State);
            Assert.Equal(BootstrapStepStates.Success, retry.Steps[5].State);

            var propsAfterRetry = await ReadDbPropertiesAsync(database);
            Assert.Equal(524288L, propsAfterRetry.LogMaxSize);
            Assert.Equal(65536L, propsAfterRetry.LogGrowth);
            Assert.True(propsAfterRetry.RcsiOn);
            Assert.True(retry.Recheck.Passed);
        }
        finally
        {
            await DropDatabaseAsync(database);
        }
    }

    // ---------------------------------------------------------------- B106：使用已有库分支 + 一键 RCSI / SIMPLE

    [SqlServerFact]
    public async Task B106_RunAsync_UseExisting_SkipsSteps1To4_KeepsRecoveryAndRcsi_ThenEnableRcsiAndSetSimple()
    {
        var database = NewDatabaseName();
        var dataRoot = Path.Combine(_directory, "existing");
        await ExecuteOnLocalServerAsync(
            $"CREATE DATABASE [{database}] COLLATE SQL_Latin1_General_CP1_CI_AS; ALTER DATABASE [{database}] SET RECOVERY FULL;");
        var service = CreateService();
        var request = WindowsRequest(database);

        try
        {
            var result = await service.RunAsync(new BootstrapRequest
            {
                Connection = request,
                InitMode = DbProbeInitModes.UseExisting,
                Options = new BootstrapOptions { DataRoot = dataRoot, StoreId = "S001" },
            });

            Assert.True(result.Success, result.ErrorMessage);
            Assert.Equal(DbProbeInitModes.UseExisting, result.InitMode);
            Assert.Equal(BootstrapStepStates.Skipped, result.Steps[0].State);
            Assert.Equal(BootstrapStepStates.Skipped, result.Steps[1].State);
            Assert.Equal(BootstrapStepStates.Skipped, result.Steps[2].State);
            Assert.Equal(BootstrapStepStates.Skipped, result.Steps[3].State);
            Assert.Equal(BootstrapStepStates.Success, result.Steps[4].State);
            Assert.Equal(BootstrapStepStates.Success, result.Steps[5].State);
            Assert.Empty(result.ExecutedSql);

            // 不改恢复模式、不改 RCSI
            var props = await ReadDbPropertiesAsync(database);
            Assert.Equal("FULL", props.RecoveryModel);
            Assert.False(props.RcsiOn);

            // 检测 #11/#12 报 Warn；复检未通过只是 Warn，不算失败
            Assert.Equal(DbProbeLevels.Warn, result.Probe.Checks.Single(x => x.No == 11).Level);
            Assert.Equal(DbProbeLevels.Warn, result.Probe.Checks.Single(x => x.No == 12).Level);
            Assert.False(result.Recheck.Passed);
            Assert.False(result.Recheck.RcsiOn);
            Assert.Equal("FULL", result.Recheck.RecoveryModel);
            Assert.Equal(2, result.Recheck.Warnings.Count);

            // 迁移 + 种子已到位
            Assert.True(await TableExistsAsync(database, "__EFMigrationsHistory"));
            Assert.Equal(1L, await CountRowsAsync(database, "StoreConfig"));
            Assert.Equal(5L, await CountRowsAsync(database, "VoiceTemplate"));
            Assert.Equal(3L, await CountRowsAsync(database, "PrintTemplate"));

            // 一键开启 RCSI：返回执行记录 + 库属性变为 1；再调幂等跳过
            var rcsi = await service.EnableRcsiAsync(request);
            Assert.True(rcsi.Success);
            Assert.True(rcsi.Executed);
            Assert.Contains("READ_COMMITTED_SNAPSHOT ON", rcsi.Sql, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("RCSI", rcsi.Code);
            Assert.True((await ReadDbPropertiesAsync(database)).RcsiOn);
            var rcsiAgain = await service.EnableRcsiAsync(request);
            Assert.True(rcsiAgain.Success);
            Assert.False(rcsiAgain.Executed);

            // 改 SIMPLE：返回执行记录 + recovery_model=SIMPLE；再调幂等跳过
            var simple = await service.SetSimpleAsync(request);
            Assert.True(simple.Success);
            Assert.True(simple.Executed);
            Assert.Contains("RECOVERY SIMPLE", simple.Sql, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("SIMPLE", (await ReadDbPropertiesAsync(database)).RecoveryModel);
            var simpleAgain = await service.SetSimpleAsync(request);
            Assert.True(simpleAgain.Success);
            Assert.False(simpleAgain.Executed);
        }
        finally
        {
            await DropDatabaseAsync(database);
        }
    }

    // ---------------------------------------------------------------- B108：重建库保护（D24）

    [SqlServerFact]
    public async Task B108_ResetCreatedDatabase_OnlyDropsNewEmptyConfirmed()
    {
        var emptyDatabase = NewDatabaseName();
        var usedDatabase = NewDatabaseName();
        await ExecuteOnLocalServerAsync($"CREATE DATABASE [{emptyDatabase}];");
        await ExecuteOnLocalServerAsync($"CREATE DATABASE [{usedDatabase}];");
        await ExecuteOnLocalServerAsync(
            $"USE [{usedDatabase}]; CREATE TABLE dbo.BusinessThing (Id int NOT NULL PRIMARY KEY);");
        var service = CreateService();

        try
        {
            var emptyRequest = WindowsRequest(emptyDatabase);

            // 非本次向导新建 → 拒绝
            var notCreated = await service.ResetCreatedDatabaseAsync(emptyRequest, createdByThisRun: false, userConfirmed: true);
            Assert.False(notCreated.Dropped);
            Assert.NotNull(await QueryDatabaseIdAsync(emptyDatabase));

            // 未显式勾选 → 拒绝
            var notConfirmed = await service.ResetCreatedDatabaseAsync(emptyRequest, createdByThisRun: true, userConfirmed: false);
            Assert.False(notConfirmed.Dropped);
            Assert.NotNull(await QueryDatabaseIdAsync(emptyDatabase));

            // 空库 + 本次新建 + 显式勾选 → 才 DROP
            var dropped = await service.ResetCreatedDatabaseAsync(emptyRequest, createdByThisRun: true, userConfirmed: true);
            Assert.True(dropped.Dropped);
            Assert.Equal(0, dropped.BusinessTableCount);
            Assert.Null(await QueryDatabaseIdAsync(emptyDatabase));

            // 有业务表（1 张）→ 一律拒绝
            var used = await service.ResetCreatedDatabaseAsync(WindowsRequest(usedDatabase), createdByThisRun: true, userConfirmed: true);
            Assert.False(used.Dropped);
            Assert.True(used.BusinessTableCount >= 1);
            Assert.Contains("不会删除", used.Message);
            Assert.NotNull(await QueryDatabaseIdAsync(usedDatabase));
        }
        finally
        {
            await DropDatabaseAsync(emptyDatabase);
            await DropDatabaseAsync(usedDatabase);
        }
    }

    // ---------------------------------------------------------------- SQLite：自动建库（建库 + 迁移 + 种子）

    [Fact]
    public async Task RunAsync_Sqlite_AutoCreate_MigratesSeedsAndIsIdempotent()
    {
        var dataRoot = Path.Combine(_directory, "sqlite");
        var dbPath = Path.Combine(dataRoot, "data", "kds.db");
        var service = CreateService();
        var request = new DbProbeRequest { Provider = "Sqlite", SqlitePath = dbPath };

        var first = await service.RunAsync(new BootstrapRequest
        {
            Connection = request,
            Options = new BootstrapOptions { DataRoot = dataRoot, StoreId = "S001" },
        });

        Assert.True(first.Success, first.ErrorMessage);
        Assert.Equal("Sqlite", first.Provider);
        Assert.Equal(BootstrapStepStates.Skipped, first.Steps[0].State);
        Assert.Equal(BootstrapStepStates.Skipped, first.Steps[1].State);
        Assert.Equal(BootstrapStepStates.Skipped, first.Steps[2].State);
        Assert.Equal(BootstrapStepStates.Skipped, first.Steps[3].State);
        Assert.Equal(BootstrapStepStates.Success, first.Steps[4].State);
        Assert.Equal(BootstrapStepStates.Success, first.Steps[5].State);
        Assert.False(first.Recheck.Applicable);
        Assert.True(first.Recheck.Passed);
        Assert.True(File.Exists(dbPath));
        Assert.True(File.Exists(first.LogPath));
        Assert.StartsWith(Path.GetFullPath(Path.Combine(dataRoot, "logs", "setup")), Path.GetFullPath(first.LogPath));

        SqliteConnection.ClearAllPools();
        await using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            await connection.OpenAsync();
            Assert.Equal(1L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM StoreConfig"));
            Assert.Equal(5L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM VoiceTemplate"));
            Assert.Equal(3L, await ScalarLongAsync(connection, "SELECT COUNT(*) FROM PrintTemplate"));
        }

        var second = await service.RunAsync(new BootstrapRequest
        {
            Connection = request,
            Options = new BootstrapOptions { DataRoot = dataRoot, StoreId = "S001" },
        });

        Assert.True(second.Success, second.ErrorMessage);
        Assert.Equal(BootstrapStepStates.Skipped, second.Steps[4].State);
        Assert.Equal(BootstrapStepStates.Skipped, second.Steps[5].State);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(dataRoot, "logs", "setup"), "db-setup-*.log").Length);
    }

    // ---------------------------------------------------------------- B109：服务状态协同（注入替身）

    [Fact]
    public async Task B109_Running_StopWait_Modify_StartWait_Sequence()
    {
        var fake = new FakeServiceControl { Status = SetupServiceStates.Running };
        var coordinator = CreateCoordinator(fake);
        var connectionFile = Path.Combine(_directory, "connection.json");
        var sequence = fake.Calls;

        async Task ModifyAsync(CancellationToken _)
        {
            sequence.Add("WriteConnectionFile");
            await File.WriteAllTextAsync(connectionFile, "{\"schemaVersion\":1}");
        }

        var result = await coordinator.RunAsync("KdsMaster", ModifyAsync, NoPortProbe());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.True(result.ServiceInstalled);
        Assert.True(result.WasRunning);
        Assert.True(result.StoppedBySetup);
        Assert.True(result.StartedBack);
        Assert.True(result.ModifyExecuted);
        Assert.Equal(SetupServiceStates.Running, result.InitialState);
        Assert.Equal(SetupServiceStates.Running, result.FinalState);
        Assert.Equal(
            ["GetStatus", "Stop", "WaitStopped", "WriteConnectionFile", "Start", "WaitRunning"],
            fake.Calls.ToArray());
        Assert.True(File.Exists(connectionFile));
    }

    [Fact]
    public async Task B109_StopTimeout_Aborts_DoesNotModifyOrWriteFile()
    {
        var fake = new FakeServiceControl { Status = SetupServiceStates.Running, WaitStoppedResult = false };
        var coordinator = CreateCoordinator(fake);
        var connectionFile = Path.Combine(_directory, "connection-aborted.json");
        var modified = false;

        var result = await coordinator.RunAsync(
            "KdsMaster",
            _ =>
            {
                modified = true;
                return File.WriteAllTextAsync(connectionFile, "{}");
            },
            NoPortProbe());

        Assert.False(result.Success);
        Assert.True(result.Aborted);
        Assert.False(result.ModifyExecuted);
        Assert.False(result.StartedBack);
        Assert.False(modified);
        Assert.False(File.Exists(connectionFile));
        Assert.Contains("服务停止超时", result.ErrorMessage);
        Assert.Equal(["GetStatus", "Stop", "WaitStopped"], fake.Calls.ToArray());
    }

    [Fact]
    public async Task B109_OriginallyStopped_DoesNotAutoStart_ThenManualStartWorks()
    {
        var fake = new FakeServiceControl { Status = SetupServiceStates.Stopped };
        var coordinator = CreateCoordinator(fake);
        var connectionFile = Path.Combine(_directory, "connection-stopped.json");

        var result = await coordinator.RunAsync(
            "KdsMaster",
            async _ =>
            {
                fake.Calls.Add("WriteConnectionFile");
                await File.WriteAllTextAsync(connectionFile, "{}");
            },
            NoPortProbe());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(result.WasRunning);
        Assert.False(result.StoppedBySetup);
        Assert.False(result.StartedBack);
        Assert.True(result.ModifyExecuted);
        Assert.Contains("停止状态", result.Warning);
        Assert.Equal(["GetStatus", "WriteConnectionFile"], fake.Calls.ToArray());
        Assert.True(File.Exists(connectionFile));

        // Done 页按钮：手动启动
        var started = await coordinator.StartServiceAsync("KdsMaster");
        Assert.True(started.Success);
        Assert.False(started.AlreadyRunning);
        Assert.Equal(["GetStatus", "WriteConnectionFile", "GetStatus", "Start", "WaitRunning"], fake.Calls.ToArray());
    }

    [Fact]
    public async Task B109_NotInstalled_SkipsStopStart_AndMarksInResult()
    {
        var fake = new FakeServiceControl { Status = SetupServiceStates.NotInstalled };
        var coordinator = CreateCoordinator(fake);
        var connectionFile = Path.Combine(_directory, "connection-notinstalled.json");

        var result = await coordinator.RunAsync(
            "KdsMaster",
            async _ =>
            {
                fake.Calls.Add("WriteConnectionFile");
                await File.WriteAllTextAsync(connectionFile, "{}");
            },
            NoPortProbe());

        Assert.True(result.Success, result.ErrorMessage);
        Assert.False(result.ServiceInstalled);
        Assert.True(result.ModifyExecuted);
        Assert.False(result.StoppedBySetup);
        Assert.False(result.StartedBack);
        Assert.Contains("未检测到 KdsMaster 服务", result.Warning);
        Assert.Equal(["GetStatus", "WriteConnectionFile"], fake.Calls.ToArray());
        Assert.True(File.Exists(connectionFile));
    }

    [Fact]
    public async Task B109_NotInstalled_ButLocalKdsResponding_BlocksModify()
    {
        var fake = new FakeServiceControl { Status = SetupServiceStates.NotInstalled };
        var coordinator = CreateCoordinator(fake);
        var modified = false;

        var result = await coordinator.RunAsync(
            "KdsMaster",
            _ =>
            {
                modified = true;
                return Task.CompletedTask;
            },
            new SetupServiceCoordinationOptions { LocalPortRespondingProbe = _ => Task.FromResult(true) });

        Assert.False(result.Success);
        Assert.True(result.Aborted);
        Assert.False(result.ModifyExecuted);
        Assert.False(modified);
        Assert.Contains("检测到 Kds 正在运行", result.ErrorMessage);
        Assert.Equal(["GetStatus"], fake.Calls.ToArray());
    }

    [Fact]
    public async Task B109_StartWaitFails_ReportsStartFailed_ButKeepsModifyResult()
    {
        var fake = new FakeServiceControl { Status = SetupServiceStates.Running, WaitRunningResult = false };
        var coordinator = CreateCoordinator(fake);
        var connectionFile = Path.Combine(_directory, "connection-startfail.json");

        var result = await coordinator.RunAsync(
            "KdsMaster",
            async _ =>
            {
                fake.Calls.Add("WriteConnectionFile");
                await File.WriteAllTextAsync(connectionFile, "{}");
            },
            NoPortProbe());

        Assert.False(result.Success);
        Assert.True(result.ModifyExecuted);
        Assert.True(result.StartFailed);
        Assert.False(result.StartedBack);
        Assert.Contains("数据库已配置成功，但服务启动失败", result.ErrorMessage);
        Assert.Contains("KdsMaster", result.ErrorMessage);
        Assert.Equal(
            ["GetStatus", "Stop", "WaitStopped", "WriteConnectionFile", "Start", "WaitRunning"],
            fake.Calls.ToArray());
        Assert.True(File.Exists(connectionFile));
    }

    [Fact]
    public async Task B109_ModifyThrows_StillStartsBackService()
    {
        var fake = new FakeServiceControl { Status = SetupServiceStates.Running };
        var coordinator = CreateCoordinator(fake);

        var result = await coordinator.RunAsync(
            "KdsMaster",
            _ =>
            {
                fake.Calls.Add("Bootstrap");
                throw new InvalidOperationException("bootstrap failed");
            },
            NoPortProbe());

        Assert.False(result.Success);
        Assert.True(result.ModifyFailed);
        Assert.True(result.StartedBack);
        Assert.Contains("bootstrap failed", result.ErrorMessage);
        Assert.Equal(
            ["GetStatus", "Stop", "WaitStopped", "Bootstrap", "Start", "WaitRunning"],
            fake.Calls.ToArray());
    }

    [Fact]
    public async Task B109_RealServiceControl_UnknownService_ReturnsNotInstalled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var control = new SetupServiceControl();

        var state = await control.GetStatusAsync("KdsMaster_NoSuchService_" + Guid.NewGuid().ToString("N")[..8]);

        Assert.Equal(SetupServiceStates.NotInstalled, state);
    }

    // ---------------------------------------------------------------- 辅助

    private static DbBootstrapService CreateService() =>
        new(
            TimeProvider.System,
            NullLogger<DbBootstrapService>.Instance,
            new DbProbeService(TimeProvider.System, NullLogger<DbProbeService>.Instance));

    private static SetupServiceCoordinator CreateCoordinator(IServiceControl control) =>
        new(control, NullLogger<SetupServiceCoordinator>.Instance);

    private static SetupServiceCoordinationOptions NoPortProbe() =>
        new() { LocalPortRespondingProbe = _ => Task.FromResult(false) };

    private static DbProbeRequest WindowsRequest(string database) => new()
    {
        Provider = "SqlServer",
        Server = "localhost",
        Database = database,
        AuthMode = "Windows",
        Encrypt = true,
        TrustServerCertificate = true,
    };

    private static string NewDatabaseName() => "KdsSetupTest_" + Guid.NewGuid().ToString("N")[..10];

    private static async Task<int?> QueryDatabaseIdAsync(string database)
    {
        var value = await QueryScalarAsync("SELECT CAST(DB_ID(@db) AS int)", database);
        return value is null ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    private static async Task<(string RecoveryModel, bool RcsiOn, string? LogLogicalName, long? LogMaxSize, long? LogGrowth)> ReadDbPropertiesAsync(string database)
    {
        await using var connection = new SqlConnection(TestMasterConnectionString);
        await connection.OpenAsync();

        await using (var command = connection.CreateCommand())
        {
            command.CommandText =
                "SELECT CAST(recovery_model_desc AS nvarchar(60)), CAST(is_read_committed_snapshot_on AS int) " +
                "FROM sys.databases WHERE name = @db";
            command.Parameters.AddWithValue("@db", database);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), $"数据库 {database} 不存在");
            var recovery = reader.GetString(0);
            var rcsi = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture) == 1;
            await reader.CloseAsync();

            await using var logCommand = connection.CreateCommand();
            logCommand.CommandText =
                "SELECT CAST(name AS nvarchar(128)), CAST(max_size AS bigint), CAST(growth AS bigint) " +
                "FROM sys.master_files WHERE database_id = DB_ID(@db) AND type = 1";
            logCommand.Parameters.AddWithValue("@db", database);
            await using var logReader = await logCommand.ExecuteReaderAsync();
            Assert.True(await logReader.ReadAsync(), $"数据库 {database} 没有日志文件");
            var logName = logReader.GetString(0);
            var maxSize = logReader.GetInt64(1);
            var growth = logReader.GetInt64(2);
            return (recovery, rcsi, logName, maxSize, growth);
        }
    }

    private static async Task<bool> TableExistsAsync(string database, string table)
    {
        await using var connection = new SqlConnection(TestMasterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM [" + database + "].sys.tables WHERE name = @table";
        command.Parameters.AddWithValue("@table", table);
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt32(value, CultureInfo.InvariantCulture) > 0;
    }

    private static async Task<long> CountRowsAsync(string database, string table)
    {
        await using var connection = new SqlConnection(TestMasterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT CAST(COUNT(*) AS bigint) FROM [{database}].[dbo].[{table}]";
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    private static async Task<object?> QueryScalarAsync(string sql, string database)
    {
        await using var connection = new SqlConnection(TestMasterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@db", database);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    private static async Task ExecuteOnLocalServerAsync(string sql)
    {
        await using var connection = new SqlConnection(TestMasterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task DropDatabaseAsync(string database)
    {
        SqlConnection.ClearAllPools();
        await using var connection = new SqlConnection(TestMasterConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END";
        command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync();
    }

    private static string TestMasterConnectionString
    {
        get
        {
            var builder = new SqlConnectionStringBuilder(SqlServerArchiveProbe.ServerConnectionString)
            {
                InitialCatalog = "master",
                ConnectTimeout = 5,
                TrustServerCertificate = true,
            };
            return builder.ConnectionString;
        }
    }

    private sealed class CollectingProgress : IProgress<SetupProgress>
    {
        public List<SetupProgress> Events { get; } = [];

        public void Report(SetupProgress value) => Events.Add(value);
    }

    private sealed class FakeServiceControl : IServiceControl
    {
        public string Status { get; set; } = SetupServiceStates.Running;

        public bool WaitStoppedResult { get; set; } = true;

        public bool WaitRunningResult { get; set; } = true;

        public List<string> Calls { get; } = [];

        public Task<string> GetStatusAsync(string serviceName, CancellationToken cancellationToken = default)
        {
            Calls.Add("GetStatus");
            return Task.FromResult(Status);
        }

        public Task StopAsync(string serviceName, CancellationToken cancellationToken = default)
        {
            Calls.Add("Stop");
            Status = SetupServiceStates.Stopped;
            return Task.CompletedTask;
        }

        public Task StartAsync(string serviceName, CancellationToken cancellationToken = default)
        {
            Calls.Add("Start");
            Status = SetupServiceStates.Running;
            return Task.CompletedTask;
        }

        public Task<bool> WaitForStatusAsync(
            string serviceName, string targetState, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Calls.Add(targetState == SetupServiceStates.Stopped ? "WaitStopped" : "WaitRunning");
            if (targetState == SetupServiceStates.Stopped)
            {
                if (WaitStoppedResult)
                {
                    Status = SetupServiceStates.Stopped;
                }

                return Task.FromResult(WaitStoppedResult);
            }

            if (targetState == SetupServiceStates.Running)
            {
                if (WaitRunningResult)
                {
                    Status = SetupServiceStates.Running;
                }

                return Task.FromResult(WaitRunningResult);
            }

            return Task.FromResult(false);
        }
    }
}
