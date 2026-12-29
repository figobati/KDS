namespace Kds.Infrastructure.Setup;

using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

/// <summary>
/// PRD 10 §13.10.3 / 设计 §11.3 的 <b>12 项数据库检测</b>（<c>DbProbeService</c>，检测代码只此一份：卡 10 自动建库 / 卡 11 WPF 工具 / 管理端 <c>POST Setup/TestDb</c> 复用）。
/// </summary>
/// <remarks>
/// <para>
/// 统一约束：每项<b>独立 try-catch</b>（一项异常只影响该项，不让整页失败）；每项单次探测超时 3s（<see cref="DbProbeOptions.TimeoutMs"/> / <c>Connect Timeout=3</c>）。
/// </para>
/// <para>
/// 检测顺序（§11.3 末注）：<c>1 → 2</c>（1 失败则 2~12 标「未检测（网络不可达）」；2 失败则 3~12 标「未检测（登录失败）」，不逐个等 3s 超时）→
/// <c>3,4 → 6 → 5,7,9,11,12 → 8 → 10</c>；返回前按 No 1..12 排序。
/// </para>
/// <para>
/// <b>只读</b>：本服务只发 <c>SELECT</c> / 只读连接探测（不建库、不改 RCSI/恢复模式、不写 <c>connection.json</c>、不建 SQLite 库文件）；
/// #11 / #12 的「一键开启 RCSI」「改 SIMPLE」属写动作，只在 <c>Kds.DbSetup.exe</c> 里做（卡 10/11），本服务只报现状。
/// </para>
/// <para>
/// <b>#2 登录到 <c>master</c></b>（不指定目标库）：自动建库场景下目标库还不存在，用 <c>InitialCatalog=目标库</c> 登录会先撞 4060 → 误报登录失败，
/// 导致 #3~#12 全部无法检测。目标库存在性由 #6 <c>DB_ID(@db)</c> 单独判定；#7 才连进目标库。<c>4060</c> 仍按登录类错误映射（§11.3 #2 表）。
/// </para>
/// <para>
/// 密码只在内存里（拼连接串 / 比对脱敏）；<b>不进日志、不进异常消息、不进 <c>Detail</c></b>。
/// </para>
/// </remarks>
public sealed class DbProbeService(TimeProvider clock, ILogger<DbProbeService> logger)
{
    private const string MasterCatalog = "master";

    /// <summary>#3/#4 实例版本查询（§11.3 表）。</summary>
    private const string VersionSql =
        "SELECT CAST(SERVERPROPERTY('ProductVersion') AS varchar(64)) AS ProductVersion, " +
        "CAST(CAST(SERVERPROPERTY('ProductMajorVersion') AS varchar(10)) AS int) AS ProductMajorVersion";

    /// <summary>#6 目标库是否存在（§11.3 表）。</summary>
    private const string DatabaseExistsSql = "SELECT CAST(DB_ID(@db) AS int) AS DbId";

    /// <summary>#5 建库权限（§11.3 表）。</summary>
    private const string CreateDbPermissionSql =
        "SELECT CAST(IS_SRVROLEMEMBER('dbcreator') AS int) AS IsDbCreator, " +
        "CAST(IS_SRVROLEMEMBER('sysadmin') AS int) AS IsSysAdmin, " +
        "CAST(HAS_PERMS_BY_NAME(NULL, NULL, 'CREATE ANY DATABASE') AS int) AS CanCreateAnyDatabase";

    /// <summary>#7 库内权限（目标库上下文；§11.3 表）。</summary>
    private const string DatabaseOwnerPermissionSql =
        "SELECT CAST(IS_MEMBER('db_owner') AS int) AS IsDbOwner, " +
        "CAST(HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'CREATE TABLE') AS int) AS CanCreateTable";

    /// <summary>#9 目标库排序规则（库存在时；§11.3 表）。</summary>
    private const string DatabaseCollationSql =
        "SELECT CONVERT(nvarchar(128), DATABASEPROPERTYEX(@db, 'Collation')) AS Collation";

    /// <summary>#9 实例是否支持推荐排序规则（库不存在时；§11.3 表）。</summary>
    private const string CollationSupportedSql =
        "SELECT COUNT(*) AS Supported FROM sys.fn_helpcollations() WHERE name = 'Chinese_PRC_CI_AS'";

    /// <summary>#11 RCSI 现状（§11.3 表）。</summary>
    private const string RcsiSql =
        "SELECT CAST(is_read_committed_snapshot_on AS int) AS RcsiOn FROM sys.databases WHERE name = @db";

    /// <summary>#12 恢复模式现状（§11.3 表）。</summary>
    private const string RecoveryModeSql =
        "SELECT CAST(recovery_model_desc AS nvarchar(60)) AS RecoveryModel FROM sys.databases WHERE name = @db";

    /// <summary>#8 默认数据目录（§11.3 表：<c>DB_DEFAULT_DATA_PATH</c> = <c>InstanceDefaultDataPath</c>）。</summary>
    private const string DefaultDataPathSql =
        "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(260)) AS DataPath";

    /// <summary>运行 12 项检测（Provider=SqlServer 恒 12 项；Provider=Sqlite 2 项，不跑 SQL 探测，§11.6）。</summary>
    /// <param name="request">连接参数（§11.6 请求体；密码只在内存）。</param>
    /// <param name="options">超时 / 模式 / SQLite 根 / 盘容量注入；缺省 3s、自动建库模式。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<DbProbeReport> ProbeAsync(
        DbProbeRequest request,
        DbProbeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        options ??= new DbProbeOptions();

        var started = Stopwatch.GetTimestamp();
        var testedAt = TruncateToSeconds(clock.GetLocalNow());
        var isSqlite = IsSqlite(request);

        var checks = isSqlite
            ? ProbeSqlite(request, options)
            : await ProbeSqlServerAsync(request, options, cancellationToken).ConfigureAwait(false);

        var ordered = checks.OrderBy(x => x.No).ToList();
        var report = new DbProbeReport
        {
            TestedAt = testedAt,
            DurationMs = (long)Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds),
            Summary = new DbProbeSummary(
                ordered.Count(x => x.Level == DbProbeLevels.Error),
                ordered.Count(x => x.Level == DbProbeLevels.Warn),
                ordered.Count(x => x.Level == DbProbeLevels.Ok)),
            Checks = ordered,
        };

        logger.LogInformation(
            "数据库只读检测完成：provider={Provider} errorCount={ErrorCount} warnCount={WarnCount} okCount={OkCount} durationMs={DurationMs}",
            isSqlite ? KdsApiProviderNames.Sqlite : KdsApiProviderNames.SqlServer,
            report.Summary.ErrorCount,
            report.Summary.WarnCount,
            report.Summary.OkCount,
            report.DurationMs);

        return report;
    }

    /// <summary>
    /// 解析 SQLite 库文件完整路径（§10.7）：null/空白 = <c>&lt;DataRoot&gt;\data\kds.db</c>；相对 = 相对 <c>DataRoot</c>；绝对 = 原样。
    /// </summary>
    /// <param name="sqlitePath">请求里的 <c>SqlitePath</c>（可空）。</param>
    /// <param name="dataRoot">数据根（缺省 exe 目录）。</param>
    public static string ResolveSqlitePath(string? sqlitePath, string? dataRoot)
    {
        var root = string.IsNullOrWhiteSpace(dataRoot) ? AppContext.BaseDirectory : dataRoot!;
        if (string.IsNullOrWhiteSpace(sqlitePath))
        {
            return Path.GetFullPath(Path.Combine(root, "data", "kds.db"));
        }

        var trimmed = sqlitePath.Trim();
        return Path.IsPathRooted(trimmed)
            ? Path.GetFullPath(trimmed)
            : Path.GetFullPath(Path.Combine(root, trimmed));
    }

    // ------------------------------------------------------------------ SqlServer：12 项

    private async Task<List<DbProbeCheck>> ProbeSqlServerAsync(
        DbProbeRequest request,
        DbProbeOptions options,
        CancellationToken cancellationToken)
    {
        var timeoutMs = NormalizeTimeout(options.TimeoutMs);
        var password = request.Password;
        var checks = new List<DbProbeCheck>(12);

        // #1 网络可达（失败 → 2..12 未检测，不逐个等 3s）
        DbProbeVerdict netVerdict;
        try
        {
            netVerdict = await CheckNetReachableAsync(request, timeoutMs, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            netVerdict = UnexpectedFailure(1, "网络可达检测失败", exception, password);
        }

        checks.Add(DbProbeCatalog.CreateCheck(1, netVerdict));
        if (netVerdict.Level == DbProbeLevels.Error)
        {
            AddNotTested(checks, 2, 12, DbProbeRules.NotTestedNetworkUnreachable, "前序检测未通过（网络不可达），本项未检测");
            return checks;
        }

        // #2 登录成功（失败 → 3..12 未检测）
        var login = await CheckLoginAsync(request, timeoutMs, cancellationToken).ConfigureAwait(false);
        checks.Add(DbProbeCatalog.CreateCheck(2, login.Verdict));
        if (!login.Success)
        {
            AddNotTested(checks, 3, 12, DbProbeRules.NotTestedLoginFailed, "前序检测未通过（登录失败），本项未检测");
            return checks;
        }

        // #3 / #4 实例版本（同一条查询）
        var versionOutcome = await QueryAsync(
                request,
                MasterCatalog,
                VersionSql,
                parameters: null,
                encrypt: request.Encrypt,
                trustServerCertificate: request.TrustServerCertificate,
                timeoutMs,
                cancellationToken)
            .ConfigureAwait(false);
        if (versionOutcome.Success && versionOutcome.Row is { Length: >= 2 } row)
        {
            var productVersion = Convert.ToString(row[0], CultureInfo.InvariantCulture);
            var majorVersion = ToInt(row[1]) ?? ParseMajorVersion(productVersion);
            checks.Add(DbProbeCatalog.CreateCheck(3, DbProbeRules.EvaluateInstanceVersion(productVersion, majorVersion)));
            checks.Add(DbProbeCatalog.CreateCheck(4, DbProbeRules.EvaluateInstanceVersionSoft(majorVersion)));
        }
        else
        {
            checks.Add(DbProbeCatalog.CreateCheck(3, QueryFailureVerdict(3, "实例版本查询失败", versionOutcome, password)));
            checks.Add(DbProbeCatalog.CreateCheck(4, new DbProbeVerdict(
                DbProbeLevels.Warn,
                "未检测",
                "未检测（实例版本查询失败）",
                versionOutcome.ErrorText)));
        }

        // #6 目标库是否已存在（恒 Info；#7/#9/#11/#12 依赖它）
        var database = request.Database?.Trim() ?? string.Empty;
        var existsOutcome = await QueryAsync(
                request,
                MasterCatalog,
                DatabaseExistsSql,
                parameters: [("@db", database)],
                encrypt: request.Encrypt,
                trustServerCertificate: request.TrustServerCertificate,
                timeoutMs,
                cancellationToken)
            .ConfigureAwait(false);

        bool? databaseExists = null;
        if (existsOutcome.Success && existsOutcome.Row is { Length: >= 1 } existsRow)
        {
            databaseExists = existsRow[0] is not null && ToInt(existsRow[0]) is not null;
            checks.Add(DbProbeCatalog.CreateCheck(
                6,
                DbProbeRules.EvaluateDatabaseExists(databaseExists.Value, database)));
        }
        else
        {
            checks.Add(DbProbeCatalog.CreateCheck(6, QueryFailureVerdict(6, "目标库存在性查询失败", existsOutcome, password)));
        }

        // #5 建库权限
        var permissionOutcome = await QueryAsync(
                request,
                MasterCatalog,
                CreateDbPermissionSql,
                parameters: null,
                encrypt: request.Encrypt,
                trustServerCertificate: request.TrustServerCertificate,
                timeoutMs,
                cancellationToken)
            .ConfigureAwait(false);
        if (permissionOutcome.Success && permissionOutcome.Row is { Length: >= 3 } permissionRow)
        {
            checks.Add(DbProbeCatalog.CreateCheck(
                5,
                DbProbeRules.EvaluateCreateDbPermission(
                    ToBool(permissionRow[0]),
                    ToBool(permissionRow[1]),
                    ToBool(permissionRow[2]),
                    options.InitMode)));
        }
        else
        {
            checks.Add(DbProbeCatalog.CreateCheck(5, QueryFailureVerdict(5, "建库权限查询失败", permissionOutcome, password)));
        }

        // #7 库内权限（仅库已存在时检查；不存在 → Ok 跳过）
        checks.Add(DbProbeCatalog.CreateCheck(
            7,
            await CheckDatabaseOwnerPermissionAsync(request, database, databaseExists, timeoutMs, cancellationToken)
                .ConfigureAwait(false)));

        // #9 排序规则
        checks.Add(DbProbeCatalog.CreateCheck(
            9,
            await CheckCollationAsync(request, database, databaseExists, timeoutMs, password, cancellationToken)
                .ConfigureAwait(false)));

        // #11 RCSI 现状
        checks.Add(DbProbeCatalog.CreateCheck(
            11,
            await CheckRcsiAsync(request, database, databaseExists, timeoutMs, password, cancellationToken)
                .ConfigureAwait(false)));

        // #12 恢复模式现状
        checks.Add(DbProbeCatalog.CreateCheck(
            12,
            await CheckRecoveryModeAsync(request, database, databaseExists, timeoutMs, password, cancellationToken)
                .ConfigureAwait(false)));

        // #8 磁盘空间
        checks.Add(DbProbeCatalog.CreateCheck(8, await CheckDiskSpaceAsync(request, options, timeoutMs, password, cancellationToken).ConfigureAwait(false)));

        // #10 加密/TLS
        var encryptedOk = (await TryOpenAsync(request, MasterCatalog, encrypt: true, trustServerCertificate: true, timeoutMs, cancellationToken).ConfigureAwait(false)).Success;
        var plaintextOk = false;
        if (!encryptedOk)
        {
            plaintextOk = (await TryOpenAsync(request, MasterCatalog, encrypt: false, trustServerCertificate: true, timeoutMs, cancellationToken).ConfigureAwait(false)).Success;
        }

        checks.Add(DbProbeCatalog.CreateCheck(10, DbProbeRules.EvaluateTls(encryptedOk, plaintextOk)));

        return checks;
    }

    // #1 网络可达
    private async Task<DbProbeVerdict> CheckNetReachableAsync(
        DbProbeRequest request,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var server = request.Server?.Trim() ?? string.Empty;
        if (!DbProbeRules.TryParseServerEndpoint(server, out var endpoint))
        {
            return new DbProbeVerdict(
                DbProbeLevels.Error,
                "无法解析",
                $"无法连接 {server}（地址格式不正确）。请按“主机名\\实例名”或“主机,端口”填写。",
                "Server 地址无法解析为 主机[\\实例名] 或 主机,端口");
        }

        var started = Stopwatch.GetTimestamp();
        var timeoutSeconds = TimeoutSeconds(timeoutMs);

        if (endpoint.IsNamedInstance)
        {
            // 命名实例（含 \）：先 SqlConnection 直连（由 SQL Browser UDP 1434 解析端口）
            try
            {
                var connectionString = BuildConnectionString(
                    request, MasterCatalog, request.Encrypt, request.TrustServerCertificate, timeoutMs);
                await using var connection = new SqlConnection(connectionString);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(timeoutMs);
                await connection.OpenAsync(timeoutCts.Token).ConfigureAwait(false);
                await connection.CloseAsync().ConfigureAwait(false);
                return new DbProbeVerdict(DbProbeLevels.Ok, $"{server}（{ElapsedMs(started)}ms）", "连接正常");
            }
            catch (SqlException exception) when (DbProbeRules.IsLoginErrorNumber(exception.Number))
            {
                // 已连上服务器、只是登录被拒 → 网络可达
                return new DbProbeVerdict(DbProbeLevels.Ok, $"{server}（{ElapsedMs(started)}ms）", "连接正常");
            }
            catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
            {
                return Unreachable(endpoint.Port, server, timeoutSeconds, exception, request.Password);
            }
        }

        try
        {
            using var tcp = new TcpClient();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(endpoint.Host, endpoint.Port, timeoutCts.Token).ConfigureAwait(false);
            return new DbProbeVerdict(
                DbProbeLevels.Ok,
                $"{endpoint.Host}:{endpoint.Port}（{ElapsedMs(started)}ms）",
                "连接正常");
        }
        catch (Exception exception) when (!IsCallerCancellation(exception, cancellationToken))
        {
            return Unreachable(endpoint.Port, server, timeoutSeconds, exception, request.Password);
        }
    }

    private DbProbeVerdict Unreachable(int port, string server, int timeoutSeconds, Exception exception, string? password) =>
        new(
            DbProbeLevels.Error,
            "连接失败",
            DbProbeRules.BuildUnreachableMessage(server, port, timeoutSeconds),
            Sanitize(DescribeException(exception), password));

    // #2 登录成功
    private async Task<LoginProbe> CheckLoginAsync(
        DbProbeRequest request,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        var password = request.Password;
        var isWindows = string.Equals(request.AuthMode?.Trim(), DbAuthModes.Windows, StringComparison.OrdinalIgnoreCase);
        try
        {
            var connectionString = BuildConnectionString(
                request, MasterCatalog, request.Encrypt, request.TrustServerCertificate, timeoutMs);
            await using var connection = new SqlConnection(connectionString);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);
            await connection.OpenAsync(timeoutCts.Token).ConfigureAwait(false);
            await connection.CloseAsync().ConfigureAwait(false);

            var measured = isWindows
                ? "Windows 身份验证"
                : $"账号 {(string.IsNullOrWhiteSpace(request.User) ? "(未填)" : request.User!.Trim())}";
            return new LoginProbe(true, new DbProbeVerdict(DbProbeLevels.Ok, measured, "登录成功"));
        }
        catch (SqlException exception)
        {
            var detail = $"SqlException {exception.Number}：{DbProbeRules.DescribeLoginFailure(exception.Number)}；{Sanitize(exception.Message, password)}";
            return new LoginProbe(
                false,
                new DbProbeVerdict(DbProbeLevels.Error, "登录失败", DbProbeRules.LoginFailureMessage, detail));
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new LoginProbe(
                false,
                new DbProbeVerdict(
                    DbProbeLevels.Error,
                    "登录超时",
                    $"登录失败：连接超时（{TimeoutSeconds(timeoutMs)} 秒）。请检查网络与数据库服务状态。",
                    DescribeException(exception)));
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new LoginProbe(
                false,
                new DbProbeVerdict(
                    DbProbeLevels.Error,
                    "登录失败",
                    DbProbeRules.LoginFailureMessage,
                    Sanitize(DescribeException(exception), password)));
        }
    }

    // #7 库内权限
    private async Task<DbProbeVerdict> CheckDatabaseOwnerPermissionAsync(
        DbProbeRequest request,
        string database,
        bool? databaseExists,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        if (databaseExists is null)
        {
            return new DbProbeVerdict(DbProbeLevels.Warn, "未检测", "未检测（目标库存在性查询失败）");
        }

        if (!databaseExists.Value)
        {
            return DbProbeRules.EvaluateDbOwnerPermission(databaseExists: false, dbOwner: false, canCreateTable: false, database);
        }

        var outcome = await QueryAsync(
                request,
                database,
                DatabaseOwnerPermissionSql,
                parameters: null,
                encrypt: request.Encrypt,
                trustServerCertificate: request.TrustServerCertificate,
                timeoutMs,
                cancellationToken)
            .ConfigureAwait(false);
        if (outcome.Success && outcome.Row is { Length: >= 2 } row)
        {
            return DbProbeRules.EvaluateDbOwnerPermission(true, ToBool(row[0]), ToBool(row[1]), database);
        }

        // 连不进目标库（4060 无访问权限等）：库内权限不足 → Error（与 §11.3 #7 同口径）
        return new DbProbeVerdict(
            DbProbeLevels.Error,
            "无",
            $"当前账号对数据库 {database} 的权限不足，结构升级会失败。请授予该账号此库的完整管理权限（db_owner）。",
            Sanitize(outcome.ErrorText ?? "无法连接目标库", request.Password));
    }

    // #9 排序规则
    private async Task<DbProbeVerdict> CheckCollationAsync(
        DbProbeRequest request,
        string database,
        bool? databaseExists,
        int timeoutMs,
        string? password,
        CancellationToken cancellationToken)
    {
        if (databaseExists is null)
        {
            return new DbProbeVerdict(DbProbeLevels.Warn, "未检测", "未检测（目标库存在性查询失败）");
        }

        if (databaseExists.Value)
        {
            var outcome = await QueryAsync(
                    request,
                    MasterCatalog,
                    DatabaseCollationSql,
                    parameters: [("@db", database)],
                    encrypt: request.Encrypt,
                    trustServerCertificate: request.TrustServerCertificate,
                    timeoutMs,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!outcome.Success || outcome.Row is not { Length: >= 1 })
            {
                return QueryFailureVerdict(9, "排序规则查询失败", outcome, password);
            }

            var actual = Convert.ToString(outcome.Row[0], CultureInfo.InvariantCulture);
            return DbProbeRules.EvaluateCollation(true, actual, instanceSupportsRecommended: false);
        }

        var supportedOutcome = await QueryAsync(
                request,
                MasterCatalog,
                CollationSupportedSql,
                parameters: null,
                encrypt: request.Encrypt,
                trustServerCertificate: request.TrustServerCertificate,
                timeoutMs,
                cancellationToken)
            .ConfigureAwait(false);
        if (!supportedOutcome.Success || supportedOutcome.Row is not { Length: >= 1 })
        {
            return QueryFailureVerdict(9, "排序规则支持情况查询失败", supportedOutcome, password);
        }

        return DbProbeRules.EvaluateCollation(false, null, ToBool(supportedOutcome.Row[0]));
    }

    // #11 RCSI 现状
    private async Task<DbProbeVerdict> CheckRcsiAsync(
        DbProbeRequest request,
        string database,
        bool? databaseExists,
        int timeoutMs,
        string? password,
        CancellationToken cancellationToken)
    {
        if (databaseExists is null)
        {
            return new DbProbeVerdict(DbProbeLevels.Warn, "未检测", "未检测（目标库存在性查询失败）");
        }

        if (!databaseExists.Value)
        {
            return DbProbeRules.EvaluateRcsi(databaseExists: false, rcsiOn: null);
        }

        var outcome = await QueryAsync(
                request,
                MasterCatalog,
                RcsiSql,
                parameters: [("@db", database)],
                encrypt: request.Encrypt,
                trustServerCertificate: request.TrustServerCertificate,
                timeoutMs,
                cancellationToken)
            .ConfigureAwait(false);
        if (!outcome.Success || outcome.Row is not { Length: >= 1 })
        {
            return QueryFailureVerdict(11, "RCSI 现状查询失败", outcome, password);
        }

        return DbProbeRules.EvaluateRcsi(true, ToBool(outcome.Row[0]));
    }

    // #12 恢复模式现状
    private async Task<DbProbeVerdict> CheckRecoveryModeAsync(
        DbProbeRequest request,
        string database,
        bool? databaseExists,
        int timeoutMs,
        string? password,
        CancellationToken cancellationToken)
    {
        if (databaseExists is null)
        {
            return new DbProbeVerdict(DbProbeLevels.Warn, "未检测", "未检测（目标库存在性查询失败）");
        }

        if (!databaseExists.Value)
        {
            return DbProbeRules.EvaluateRecoveryMode(databaseExists: false, recoveryModelDesc: null);
        }

        var outcome = await QueryAsync(
                request,
                MasterCatalog,
                RecoveryModeSql,
                parameters: [("@db", database)],
                encrypt: request.Encrypt,
                trustServerCertificate: request.TrustServerCertificate,
                timeoutMs,
                cancellationToken)
            .ConfigureAwait(false);
        if (!outcome.Success || outcome.Row is not { Length: >= 1 })
        {
            return QueryFailureVerdict(12, "恢复模式查询失败", outcome, password);
        }

        var recoveryModel = Convert.ToString(outcome.Row[0], CultureInfo.InvariantCulture);
        return DbProbeRules.EvaluateRecoveryMode(true, recoveryModel);
    }

    // #8 磁盘空间
    private async Task<DbProbeVerdict> CheckDiskSpaceAsync(
        DbProbeRequest request,
        DbProbeOptions options,
        int timeoutMs,
        string? password,
        CancellationToken cancellationToken)
    {
        var outcome = await QueryAsync(
                request,
                MasterCatalog,
                DefaultDataPathSql,
                parameters: null,
                encrypt: request.Encrypt,
                trustServerCertificate: request.TrustServerCertificate,
                timeoutMs,
                cancellationToken)
            .ConfigureAwait(false);
        if (!outcome.Success || outcome.Row is not { Length: >= 1 })
        {
            return QueryFailureVerdict(8, "数据目录查询失败", outcome, password);
        }

        var dataPath = Convert.ToString(outcome.Row[0], CultureInfo.InvariantCulture);
        var driveRoot = string.IsNullOrWhiteSpace(dataPath) ? null : Path.GetPathRoot(dataPath);
        if (string.IsNullOrWhiteSpace(driveRoot))
        {
            return new DbProbeVerdict(DbProbeLevels.Warn, "未检测", "无法读取数据目录所在磁盘（InstanceDefaultDataPath 为空）");
        }

        var freeBytes = options.FreeSpaceBytesProvider is { } provider
            ? provider(driveRoot)
            : TryGetFreeSpace(driveRoot);
        if (freeBytes is null)
        {
            return new DbProbeVerdict(DbProbeLevels.Warn, "未检测", $"无法读取磁盘 {driveRoot} 的剩余空间");
        }

        return DbProbeRules.EvaluateDiskSpace(driveRoot.TrimEnd('\\', '/'), freeBytes.Value);
    }

    // ------------------------------------------------------------------ Sqlite：2 项（不跑 SQL 探测）

    private List<DbProbeCheck> ProbeSqlite(DbProbeRequest request, DbProbeOptions options)
    {
        var fullPath = ResolveSqlitePath(request.SqlitePath, options.DataRoot);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            directory = string.IsNullOrWhiteSpace(options.DataRoot) ? AppContext.BaseDirectory : options.DataRoot!;
        }

        var directoryWritable = ProbeDirectoryWritable(directory);
        var driveRoot = Path.GetPathRoot(fullPath) ?? string.Empty;
        var freeBytes = string.IsNullOrEmpty(driveRoot)
            ? null
            : options.FreeSpaceBytesProvider is { } provider ? provider(driveRoot) : TryGetFreeSpace(driveRoot);

        var pathVerdict = DbProbeRules.EvaluateSqlitePathWritable(fullPath, directoryWritable, freeBytes);
        var existsVerdict = DbProbeRules.EvaluateSqliteDbExists(File.Exists(fullPath));

        return
        [
            new DbProbeCheck
            {
                No = 1,
                Code = DbProbeCodes.SqlitePathWritable,
                Level = pathVerdict.Level,
                Title = DbProbeCatalog.SqlitePathWritableTitle,
                Measured = pathVerdict.Measured,
                Message = pathVerdict.Message,
                Detail = pathVerdict.Detail,
            },
            new DbProbeCheck
            {
                No = 2,
                Code = DbProbeCodes.SqliteDbExists,
                Level = existsVerdict.Level,
                Title = DbProbeCatalog.SqliteDbExistsTitle,
                Measured = existsVerdict.Measured,
                Message = existsVerdict.Message,
                Detail = existsVerdict.Detail,
            },
        ];
    }

    /// <summary>
    /// 目录可写探测（只读语义：不创建目录；目录存在时写一个 0 字节临时文件并立即删除，不碰任何既有文件）。
    /// 目录尚不存在（首次启动）→ 看最近存在的上级目录是否可写。
    /// </summary>
    private static bool ProbeDirectoryWritable(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                var probe = Path.Combine(directory, ".kds-probe-" + Guid.NewGuid().ToString("N") + ".tmp");
                using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                {
                    // 打开即可写 → 关闭即自动删除
                }

                return true;
            }

            var current = directory;
            while (!string.IsNullOrEmpty(current) && !Directory.Exists(current))
            {
                current = Path.GetDirectoryName(current) ?? string.Empty;
            }

            return !string.IsNullOrEmpty(current) && ProbeDirectoryWritable(current);
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ SQL 执行 / 连接

    private async Task<ProbeQueryOutcome> QueryAsync(
        DbProbeRequest request,
        string? catalog,
        string sql,
        IReadOnlyList<(string Name, object? Value)>? parameters,
        bool encrypt,
        bool trustServerCertificate,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = BuildConnectionString(request, catalog, encrypt, trustServerCertificate, timeoutMs);
            await using var connection = new SqlConnection(connectionString);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);
            await connection.OpenAsync(timeoutCts.Token).ConfigureAwait(false);

            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.CommandTimeout = TimeoutSeconds(timeoutMs);
            if (parameters is not null)
            {
                foreach (var (name, value) in parameters)
                {
                    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                }
            }

            await using var reader = await command.ExecuteReaderAsync(timeoutCts.Token).ConfigureAwait(false);
            if (!await reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false))
            {
                return new ProbeQueryOutcome([], null, null);
            }

            var row = new object?[reader.FieldCount];
            for (var index = 0; index < reader.FieldCount; index++)
            {
                row[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            }

            return new ProbeQueryOutcome(row, null, null);
        }
        catch (SqlException exception)
        {
            return new ProbeQueryOutcome(null, exception.Number, Sanitize(exception.Message, request.Password));
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new ProbeQueryOutcome(null, null, $"检测超时（{TimeoutSeconds(timeoutMs)} 秒）：{exception.GetType().Name}");
        }
        catch (Exception exception)
        {
            return new ProbeQueryOutcome(null, null, Sanitize(DescribeException(exception), request.Password));
        }
    }

    private async Task<OpenOutcome> TryOpenAsync(
        DbProbeRequest request,
        string? catalog,
        bool encrypt,
        bool trustServerCertificate,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            var connectionString = BuildConnectionString(request, catalog, encrypt, trustServerCertificate, timeoutMs);
            await using var connection = new SqlConnection(connectionString);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeoutMs);
            await connection.OpenAsync(timeoutCts.Token).ConfigureAwait(false);
            await connection.CloseAsync().ConfigureAwait(false);
            return new OpenOutcome(true, null);
        }
        catch (SqlException exception)
        {
            return new OpenOutcome(false, $"SqlException {exception.Number}");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new OpenOutcome(false, exception.GetType().Name);
        }
    }

    private static string BuildConnectionString(
        DbProbeRequest request,
        string? catalog,
        bool encrypt,
        bool trustServerCertificate,
        int timeoutMs)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = request.Server?.Trim() ?? string.Empty,
            MultipleActiveResultSets = false,
            TrustServerCertificate = trustServerCertificate,
            ConnectTimeout = TimeoutSeconds(timeoutMs),
            Encrypt = encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
        };

        if (!string.IsNullOrWhiteSpace(catalog))
        {
            builder.InitialCatalog = catalog;
        }

        if (string.Equals(request.AuthMode?.Trim(), DbAuthModes.Windows, StringComparison.OrdinalIgnoreCase))
        {
            builder.IntegratedSecurity = true;
        }
        else
        {
            builder.UserID = request.User?.Trim() ?? string.Empty;
            builder.Password = request.Password ?? string.Empty;
        }

        return builder.ConnectionString;
    }

    // ------------------------------------------------------------------ 辅助

    private static bool IsSqlite(DbProbeRequest request) =>
        string.Equals(request.Provider?.Trim(), KdsApiProviderNames.Sqlite, StringComparison.OrdinalIgnoreCase);

    private static int NormalizeTimeout(int timeoutMs) => Math.Clamp(timeoutMs <= 0 ? 3000 : timeoutMs, 100, 60_000);

    private static int TimeoutSeconds(int timeoutMs) => Math.Max(1, (int)Math.Ceiling(timeoutMs / 1000d));

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

    private static long ElapsedMs(long startedTimestamp) =>
        (long)Math.Round(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);

    private static bool IsCallerCancellation(Exception exception, CancellationToken cancellationToken) =>
        exception is OperationCanceledException && cancellationToken.IsCancellationRequested;

    private static int ParseMajorVersion(string? productVersion)
    {
        if (string.IsNullOrWhiteSpace(productVersion))
        {
            return 0;
        }

        var dot = productVersion.IndexOf('.');
        var head = dot >= 0 ? productVersion[..dot] : productVersion;
        return int.TryParse(head.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) ? major : 0;
    }

    private static int? ToInt(object? value) => value switch
    {
        null => null,
        int number => number,
        long number => (int)number,
        short number => number,
        byte number => number,
        string text when int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => null,
    };

    private static bool ToBool(object? value) => value switch
    {
        null => false,
        bool flag => flag,
        int number => number != 0,
        long number => number != 0,
        short number => number != 0,
        byte number => number != 0,
        string text => text.Trim() is "1" or "true" or "True" or "TRUE",
        _ => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
    };

    private static string DescribeException(Exception exception)
    {
        var current = exception;
        while (current.InnerException is not null)
        {
            current = current.InnerException;
        }

        return current == exception
            ? $"{exception.GetType().Name}: {exception.Message}"
            : $"{exception.GetType().Name}: {exception.Message} → {current.GetType().Name}: {current.Message}";
    }

    /// <summary>脱敏：去掉连接串口令 / User Id 与已知明文密码（≤2 字符的密码不替换，避免误伤正常文本）。</summary>
    private static string Sanitize(string? text, string? password)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var result = text;
        if (!string.IsNullOrEmpty(password) && password.Length >= 3)
        {
            result = result.Replace(password, "***", StringComparison.Ordinal);
        }

        result = Regex.Replace(result, @"(?i)\b(?:password|pwd)\s*=\s*[^;""'\r\n]*", "Password=***");
        result = Regex.Replace(result, @"(?i)\buser\s*id\s*=\s*[^;""'\r\n]*", "User Id=***");
        return result;
    }

    private static long? TryGetFreeSpace(string driveRoot)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(driveRoot))
            {
                return null;
            }

            var drive = new DriveInfo(driveRoot);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void AddNotTested(List<DbProbeCheck> checks, int from, int to, string measured, string message)
    {
        for (var no = from; no <= to; no++)
        {
            var definition = DbProbeCatalog.Find(no)
                ?? throw new ArgumentOutOfRangeException(nameof(from), no, "检测序号必须是 1..12");
            checks.Add(new DbProbeCheck
            {
                No = no,
                Code = definition.Code,
                Level = DbProbeLevels.Info,
                Title = definition.Title,
                Measured = measured,
                Message = message,
            });
        }
    }

    /// <summary>查询失败：Error 类项（1/2/3/5/7）记 Error 阻断；其余记 Warn（不阻断但可见）。</summary>
    private static DbProbeVerdict QueryFailureVerdict(int no, string action, ProbeQueryOutcome outcome, string? password)
    {
        var severity = DbProbeCatalog.Find(no)?.Severity ?? DbProbeLevels.Error;
        var level = severity == DbProbeLevels.Error ? DbProbeLevels.Error : DbProbeLevels.Warn;
        var detail = Sanitize(outcome.ErrorText ?? "未知错误", password);
        return new DbProbeVerdict(level, "检测失败", $"{action}：{detail}", detail);
    }

    private static DbProbeVerdict UnexpectedFailure(int no, string action, Exception exception, string? password)
    {
        var severity = DbProbeCatalog.Find(no)?.Severity ?? DbProbeLevels.Error;
        var level = severity == DbProbeLevels.Error ? DbProbeLevels.Error : DbProbeLevels.Warn;
        var detail = Sanitize(DescribeException(exception), password);
        return new DbProbeVerdict(level, "检测失败", $"{action}：{detail}", detail);
    }

    private sealed record LoginProbe(bool Success, DbProbeVerdict Verdict);

    private sealed record OpenOutcome(bool Success, string? Error);

    private sealed record ProbeQueryOutcome(object?[]? Row, int? SqlErrorNumber, string? ErrorText)
    {
        public bool Success => ErrorText is null;
    }
}
