namespace Kds.Infrastructure.Setup;

using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>自动建库六步的 Code 闭集（设计 §11.4 表；顺序固定 1..6）。</summary>
public static class BootstrapStepCodes
{
    /// <summary>① 创建数据库。</summary>
    public const string CreateDatabase = "CREATE_DATABASE";

    /// <summary>② 恢复模式设为 SIMPLE。</summary>
    public const string SetRecoverySimple = "SET_RECOVERY_SIMPLE";

    /// <summary>③ 日志文件上限 4096MB / 增长 512MB。</summary>
    public const string SetLogLimit = "SET_LOG_LIMIT";

    /// <summary>④ 开启 READ_COMMITTED_SNAPSHOT。</summary>
    public const string EnableRcsi = "ENABLE_RCSI";

    /// <summary>⑤ 执行迁移（EF Core）。</summary>
    public const string RunMigrations = "RUN_MIGRATIONS";

    /// <summary>⑥ 写入种子数据。</summary>
    public const string SeedData = "SEED_DATA";
}

/// <summary>建库步骤状态闭集（与设计 §11.4 进度事件 <c>State</c> 一致；<c>Pending</c> 只出现在结果里表示「尚未开始」）。</summary>
public static class BootstrapStepStates
{
    /// <summary>尚未开始（前序步骤失败时，结果里后续步骤的状态）。</summary>
    public const string Pending = "Pending";

    /// <summary>执行中（进度事件）。</summary>
    public const string Running = "Running";

    /// <summary>成功。</summary>
    public const string Success = "Success";

    /// <summary>幂等跳过。</summary>
    public const string Skipped = "Skipped";

    /// <summary>失败（停在该步，不删库）。</summary>
    public const string Failed = "Failed";
}

/// <summary>建库步骤失败时的错误码（写进 <see cref="BootstrapResult.ErrorCode"/> 与 <see cref="BootstrapStepResult.ErrorCode"/>）。</summary>
public static class BootstrapErrorCodes
{
    /// <summary>① 创建数据库失败。</summary>
    public const string CreateDbFailed = "CREATE_DB_FAILED";

    /// <summary>② 设置恢复模式失败。</summary>
    public const string SetRecoveryFailed = "SET_RECOVERY_FAILED";

    /// <summary>③ 设置日志上限失败。</summary>
    public const string SetLogLimitFailed = "SET_LOG_LIMIT_FAILED";

    /// <summary>④ 开启 RCSI 失败。</summary>
    public const string EnableRcsiFailed = "ENABLE_RCSI_FAILED";

    /// <summary>⑤ 执行迁移失败。</summary>
    public const string MigrationFailed = "MIGRATION_FAILED";

    /// <summary>⑥ 写入种子数据失败。</summary>
    public const string SeedFailed = "SEED_FAILED";
}

/// <summary>建库步骤定义（序号 / Code / 中文名）。</summary>
/// <param name="StepNo">步骤序号（1..6）。</param>
/// <param name="Code">Code（见 <see cref="BootstrapStepCodes"/>）。</param>
/// <param name="Name">中文名（UI 直接显示）。</param>
public sealed record BootstrapStepDefinition(int StepNo, string Code, string Name);

/// <summary>自动建库六步目录（唯一真源：顺序固定 ①→②→③→④→⑤→⑥，②③④必须在⑤之前）。</summary>
public static class BootstrapSteps
{
    /// <summary>步骤总数（恒 6）。</summary>
    public const int Total = 6;

    /// <summary>六步定义（按 StepNo 升序）。</summary>
    public static readonly IReadOnlyList<BootstrapStepDefinition> All =
    [
        new(1, BootstrapStepCodes.CreateDatabase, "创建数据库"),
        new(2, BootstrapStepCodes.SetRecoverySimple, "设置恢复模式"),
        new(3, BootstrapStepCodes.SetLogLimit, "设置日志上限"),
        new(4, BootstrapStepCodes.EnableRcsi, "开启 RCSI"),
        new(5, BootstrapStepCodes.RunMigrations, "执行迁移"),
        new(6, BootstrapStepCodes.SeedData, "写入种子数据"),
    ];
}

/// <summary>建库进度事件（设计 §11.4：每步 <c>Running</c> + 终态 <c>Success|Skipped|Failed</c>）。</summary>
/// <param name="StepNo">步骤序号（1..6）。</param>
/// <param name="Code">步骤 Code。</param>
/// <param name="Name">步骤中文名。</param>
/// <param name="State">见 <see cref="BootstrapStepStates"/>。</param>
/// <param name="Message">可读提示（可选）。</param>
/// <param name="ElapsedMs">耗时毫秒（终态事件带）。</param>
public sealed record SetupProgress(
    int StepNo,
    string Code,
    string Name,
    string State,
    string? Message = null,
    long? ElapsedMs = null);

/// <summary>单步执行结果。</summary>
public sealed record BootstrapStepResult
{
    /// <summary>步骤序号（1..6）。</summary>
    public required int StepNo { get; init; }

    /// <summary>步骤 Code。</summary>
    public required string Code { get; init; }

    /// <summary>步骤中文名。</summary>
    public required string Name { get; init; }

    /// <summary>见 <see cref="BootstrapStepStates"/>。</summary>
    public required string State { get; init; }

    /// <summary>可读提示（含失败原因；已脱敏）。</summary>
    public string? Message { get; init; }

    /// <summary>耗时毫秒。</summary>
    public long ElapsedMs { get; init; }

    /// <summary>本步执行的 DDL（跳过分步为 <see langword="null"/>）。</summary>
    public string? Sql { get; init; }

    /// <summary>失败时的错误码（见 <see cref="BootstrapErrorCodes"/>）。</summary>
    public string? ErrorCode { get; init; }
}

/// <summary>建库请求（设计 §11.4：<c>BootstrapRequest{ DbProbeRequest, InitMode, Options, ProgressCallback }</c>）。</summary>
public sealed record BootstrapRequest
{
    /// <summary>连接参数（§11.6 请求体；密码只在内存）。</summary>
    public required DbProbeRequest Connection { get; init; }

    /// <summary>初始化方式：<see cref="DbProbeInitModes.AutoCreate"/>（默认）/ <see cref="DbProbeInitModes.UseExisting"/>。</summary>
    public string InitMode { get; init; } = DbProbeInitModes.AutoCreate;

    /// <summary>数据根 / StoreId / 超时 / 测试注入。</summary>
    public BootstrapOptions Options { get; init; } = new();

    /// <summary>进度回报（每步 Running + 终态事件）。</summary>
    public IProgress<SetupProgress>? ProgressCallback { get; init; }
}

/// <summary>建库选项（非契约；数据根 / StoreId / 超时 / 测试注入）。</summary>
public sealed record BootstrapOptions
{
    /// <summary>数据根（日志目录缺省 <c>&lt;DataRoot&gt;\logs\setup</c>；SQLite 缺省路径的锚）；缺省 exe 目录。</summary>
    public string? DataRoot { get; init; }

    /// <summary>门店标识（写种子用；缺省用 <c>SeedIdentifiers.StoreId</c>）。</summary>
    public string? StoreId { get; init; }

    /// <summary>单条 SQL / 连接超时（秒；缺省 30）。</summary>
    public int CommandTimeoutSeconds { get; init; } = 30;

    /// <summary>前置 12 项检测的单次探测超时（毫秒；缺省 3000）。</summary>
    public int ProbeTimeoutMs { get; init; } = 3000;

    /// <summary>
    /// 测试注入点：每步开始（发出 <c>Running</c> 之后、执行步骤之前）调用；抛异常即模拟该步失败（B105）。
    /// 生产为 <see langword="null"/>。
    /// </summary>
    public Func<int, CancellationToken, Task>? BeforeStepAsync { get; init; }
}

/// <summary>建完复检结果（§11.4 ⑦：复跑 #11/#12，期望 RCSI=1 + SIMPLE；未通过只标 Warn 不算失败）。</summary>
public sealed record BootstrapRecheckResult
{
    /// <summary>是否适用（SQLite 无 RCSI/恢复模式，恒 <see langword="false"/>）。</summary>
    public bool Applicable { get; init; }

    /// <summary>读已提交快照是否开启。</summary>
    public bool RcsiOn { get; init; }

    /// <summary>恢复模式（SIMPLE / FULL / …）。</summary>
    public string RecoveryModel { get; init; } = string.Empty;

    /// <summary>复检是否通过（RCSI=1 且恢复模式 SIMPLE）。</summary>
    public bool Passed { get; init; }

    /// <summary>未通过项（「复检未通过：{项}」，Warn 语义，不阻断）。</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>建库总结果。</summary>
public sealed record BootstrapResult
{
    /// <summary>六步是否全部成功或幂等跳过（复检 Warn 不影响本值）。</summary>
    public required bool Success { get; init; }

    /// <summary>实际使用的初始化方式（已归一）。</summary>
    public required string InitMode { get; init; }

    /// <summary>Provider（SqlServer / Sqlite）。</summary>
    public required string Provider { get; init; }

    /// <summary>目标库名（SQLite 为库文件名）。</summary>
    public required string Database { get; init; }

    /// <summary>失败步骤错误码（成功为 <see langword="null"/>）。</summary>
    public string? ErrorCode { get; init; }

    /// <summary>失败可读原因（已脱敏；成功为 <see langword="null"/>）。</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>6 步结果（恒 6 条；失败后的步骤为 <see cref="BootstrapStepStates.Pending"/>）。</summary>
    public required IReadOnlyList<BootstrapStepResult> Steps { get; init; }

    /// <summary>前置 12 项检测报告（写日志存档用；只读，判定口径复用卡 9）。</summary>
    public required DbProbeReport Probe { get; init; }

    /// <summary>建完复检结果。</summary>
    public required BootstrapRecheckResult Recheck { get; init; }

    /// <summary>本次执行的 DDL 列表（绝不含 <c>DROP DATABASE</c>；B105 断言用）。</summary>
    public required IReadOnlyList<string> ExecutedSql { get; init; }

    /// <summary>开始时间（本地时区，秒级）。</summary>
    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>结束时间（本地时区，秒级）。</summary>
    public required DateTimeOffset FinishedAt { get; init; }

    /// <summary>日志文件绝对路径（<c>setup/db-setup-*.log</c>；写失败为 <see cref="string.Empty"/>）。</summary>
    public required string LogPath { get; init; }
}

/// <summary>「一键开启 RCSI」/「改为 SIMPLE」执行记录（§11.5；B106）。</summary>
public sealed record BootstrapActionRecord
{
    /// <summary>是否执行成功（无异常）。</summary>
    public required bool Success { get; init; }

    /// <summary>是否真的执行了 <c>ALTER</c>（已是目标状态则 <see langword="false"/> = 幂等跳过）。</summary>
    public required bool Executed { get; init; }

    /// <summary>动作 Code（<c>ENABLE_RCSI</c> / <c>SET_RECOVERY_SIMPLE</c>）。</summary>
    public required string Code { get; init; }

    /// <summary>目标库名。</summary>
    public required string Database { get; init; }

    /// <summary>执行的 SQL（未执行为空串）。</summary>
    public required string Sql { get; init; }

    /// <summary>可读结果（已脱敏）。</summary>
    public required string Message { get; init; }

    /// <summary>耗时毫秒。</summary>
    public long ElapsedMs { get; init; }
}

/// <summary>重建库（D24）检查/执行结果。</summary>
public sealed record BootstrapRestartResult
{
    /// <summary>是否已 DROP（默认永远 <see langword="false"/>）。</summary>
    public required bool Dropped { get; init; }

    /// <summary>当前库内表数（INFORMATION_SCHEMA.TABLES）。</summary>
    public required int BusinessTableCount { get; init; }

    /// <summary>可读原因。</summary>
    public required string Message { get; init; }

    /// <summary>执行的 DROP SQL（未执行为 <see langword="null"/>）。</summary>
    public string? Sql { get; init; }
}

/// <summary>
/// 建库判定 / SQL 构造纯函数（唯一口径；服务只负责取数与执行，这里负责判定与拼 T-SQL）。
/// </summary>
public static class BootstrapRules
{
    /// <summary>日志文件上限：4096MB（sys.master_files.max_size 单位 8KB 页 → 4096*128 = 524288）。</summary>
    public const long LogMaxSizePages = 4096L * 128;

    /// <summary>日志文件增长：512MB（growth 单位 8KB 页 → 512*128 = 65536）。</summary>
    public const long LogGrowthPages = 512L * 128;

    /// <summary>日志上限（MB，写进 <c>MAXSIZE = {}MB</c>）。</summary>
    public const long LogMaxSizeMb = 4096;

    /// <summary>日志增长（MB，写进 <c>FILEGROWTH = {}MB</c>）。</summary>
    public const long LogGrowthMb = 512;

    /// <summary>恢复模式 <c>recovery_model_desc</c> = <c>SIMPLE</c> 即简单模式（<c>recovery_model</c> 数值 3 = SIMPLE，1 = FULL）。</summary>
    public const string SimpleRecoveryModel = "SIMPLE";

    /// <summary>② 幂等判据：恢复模式已是 SIMPLE（按 <c>recovery_model_desc</c> 判定，避免数值枚举混淆）。</summary>
    /// <param name="recoveryModelDesc">sys.databases.recovery_model_desc。</param>
    public static bool IsSimpleRecoveryModel(string? recoveryModelDesc) =>
        string.Equals(recoveryModelDesc?.Trim(), SimpleRecoveryModel, StringComparison.OrdinalIgnoreCase);

    /// <summary>③ 幂等判据：<c>max_size == 524288 && growth == 65536</c>（<c>-1</c> = 无限制不满足）。</summary>
    /// <param name="maxSizePages">sys.master_files.max_size（8KB 页）。</param>
    /// <param name="growthPages">sys.master_files.growth（8KB 页）。</param>
    public static bool IsLogLimitConfigured(long? maxSizePages, long? growthPages) =>
        maxSizePages == LogMaxSizePages && growthPages == LogGrowthPages;

    /// <summary>T-SQL 标识符转义（<c>]</c> → <c>]]</c> 后包方括号）。</summary>
    /// <param name="name">标识符（库名/逻辑名）。</param>
    public static string QuoteIdentifier(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";
    }

    /// <summary>T-SQL 字符串字面量转义（<c>'</c> → <c>''</c> 后包单引号）。</summary>
    /// <param name="value">字面量内容。</param>
    public static string QuoteStringLiteral(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    }

    /// <summary>① 建库 SQL（库名经 <see cref="QuoteIdentifier"/> 转义；不支持推荐排序规则时去掉 <c>COLLATE</c> 用实例默认）。</summary>
    /// <param name="database">库名（已过正则校验）。</param>
    /// <param name="includeRecommendedCollation">实例是否支持 <c>Chinese_PRC_CI_AS</c>。</param>
    public static string BuildCreateDatabaseSql(string database, bool includeRecommendedCollation) =>
        includeRecommendedCollation
            ? $"CREATE DATABASE {QuoteIdentifier(database)} COLLATE {DbProbeRules.RecommendedCollation}"
            : $"CREATE DATABASE {QuoteIdentifier(database)}";

    /// <summary>① 新建库后关闭 AUTO_CLOSE（默认 OFF）。</summary>
    /// <param name="database">库名。</param>
    public static string BuildSetAutoCloseOffSql(string database) =>
        $"ALTER DATABASE {QuoteIdentifier(database)} SET AUTO_CLOSE OFF";

    /// <summary>② 改为简单恢复模式。</summary>
    /// <param name="database">库名。</param>
    public static string BuildSetSimpleSql(string database) =>
        $"ALTER DATABASE {QuoteIdentifier(database)} SET RECOVERY SIMPLE";

    /// <summary>③ 调整日志文件上限/增长（<c>NAME</c> 用从 <c>sys.master_files</c> 查到的真实逻辑名，不假定 <c>{db}_log</c>）。</summary>
    /// <param name="database">库名。</param>
    /// <param name="logicalLogName">真实日志逻辑名（<c>sys.master_files.name</c>）。</param>
    /// <param name="maxSizeMb">上限 MB（缺省 4096）。</param>
    /// <param name="growthMb">增长 MB（缺省 512）。</param>
    public static string BuildModifyLogFileSql(
        string database, string logicalLogName, long maxSizeMb = LogMaxSizeMb, long growthMb = LogGrowthMb) =>
        $"ALTER DATABASE {QuoteIdentifier(database)} MODIFY FILE (NAME = N{QuoteStringLiteral(logicalLogName)}, " +
        $"MAXSIZE = {maxSizeMb.ToString(CultureInfo.InvariantCulture)}MB, FILEGROWTH = {growthMb.ToString(CultureInfo.InvariantCulture)}MB)";

    /// <summary>④ 开启读已提交快照（需短暂独占）。</summary>
    /// <param name="database">库名。</param>
    public static string BuildEnableRcsiSql(string database) =>
        $"ALTER DATABASE {QuoteIdentifier(database)} SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE";

    /// <summary>显式「删除新建空库并重来」才用的 DROP 语句（D24；默认流程从不调用）。</summary>
    /// <param name="database">库名。</param>
    public static string BuildDropDatabaseSql(string database) =>
        $"ALTER DATABASE {QuoteIdentifier(database)} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE {QuoteIdentifier(database)}";

    /// <summary>
    /// B108 / D24 重建保护：仅「本次向导新建 + 库内 0 张表 + 用户显式勾选」才允许 DROP；默认一律拒绝。
    /// </summary>
    /// <param name="createdByThisRun">库是否为本次向导新建。</param>
    /// <param name="businessTableCount">库内表数（INFORMATION_SCHEMA.TABLES）。</param>
    /// <param name="userConfirmed">用户是否显式勾选「删除新建的库并重来」。</param>
    public static bool CanDropDatabase(bool createdByThisRun, int businessTableCount, bool userConfirmed) =>
        createdByThisRun && userConfirmed && businessTableCount == 0;

    /// <summary>
    /// ⑦ 建完复检判定：期望 <c>is_read_committed_snapshot_on=1</c> + <c>recovery_model_desc=SIMPLE</c>；
    /// 不通过返回「复检未通过：{项}」警告（Warn 语义，不算失败）。
    /// </summary>
    /// <param name="rcsiOn">is_read_committed_snapshot_on。</param>
    /// <param name="recoveryModelDesc">recovery_model_desc。</param>
    public static BootstrapRecheckResult EvaluateRecheck(bool rcsiOn, string? recoveryModelDesc)
    {
        var model = (recoveryModelDesc ?? string.Empty).Trim().ToUpperInvariant();
        var warnings = new List<string>();
        if (!rcsiOn)
        {
            warnings.Add("复检未通过：读已提交快照（RCSI）未开启");
        }

        if (model != "SIMPLE")
        {
            warnings.Add($"复检未通过：恢复模式不是 SIMPLE（当前 {(model.Length == 0 ? "未知" : model)}）");
        }

        return new BootstrapRecheckResult
        {
            Applicable = true,
            RcsiOn = rcsiOn,
            RecoveryModel = model.Length == 0 ? "(未知)" : model,
            Passed = warnings.Count == 0,
            Warnings = warnings,
        };
    }
}

/// <summary>
/// PRD 10 §13.10.4 / 设计 §11.4 / §11.5 的<b>自动建库六步</b> + <b>使用已有库分支</b> + <b>建完复检</b> + 进度回报 + 日志存档。
/// </summary>
/// <remarks>
/// <para>
/// 顺序固定：① 创建数据库 → ② 恢复模式 SIMPLE → ③ 日志上限 4096MB / 增长 512MB → ④ 开启 RCSI → ⑤ EF 迁移 → ⑥ 种子 → ⑦ 复检。
/// ②③④ 必须在 ⑤ 之前（避免迁移期日志涨满）；每步先判存在/现状，满足即 <c>Skipped</c>（幂等可重跑）。
/// </para>
/// <para>
/// <b>失败不删库</b>：任何一步失败只停在失败步并返回结果（<c>Success=false</c>），绝不执行 <c>DROP DATABASE</c>；
/// 半成品库可修复后重试（再跑时已完成的步骤幂等跳过）。显式「重来」只在
/// <see cref="ResetCreatedDatabaseAsync"/> 里按 D24（本次新建 + 空库 + 显式勾选）保护。
/// </para>
/// <para>
/// <b>日志</b>：<c>&lt;DataRoot&gt;\logs\setup\db-setup-{yyyyMMdd-HHmmss}.log</c>（DataRoot 不可写回落 exe <c>setup-logs\</c>、再回落 <c>%TEMP%</c>），
/// 内容 = 12 项检测 + 六步结果 + 复检 + 时间戳/操作账号/机器名，<b>不含密码</b>。
/// </para>
/// <para>
/// SQL Server 的迁移走 <see cref="KdsSqlServerDbContext"/>（<c>Migrations/SqlServer</c> 迁移集）；SQLite 走 <see cref="KdsDbContext"/>（<c>Migrations/Sqlite</c>）。
/// 种子与身份对齐复用 <see cref="KdsDatabaseInitializer"/>（与宿主首启同一段代码；不写演示订单）。
/// </para>
/// </remarks>
public sealed class DbBootstrapService(TimeProvider clock, ILogger<DbBootstrapService> logger, DbProbeService probeService)
{
    /// <summary>动作 Code：一键开启 RCSI（见 <see cref="EnableRcsiAsync"/>）。</summary>
    public const string ActionEnableRcsi = "ENABLE_RCSI";

    /// <summary>动作 Code：改为简单恢复模式（见 <see cref="SetSimpleAsync"/>）。</summary>
    public const string ActionSetSimple = "SET_RECOVERY_SIMPLE";

    /// <summary>运行自动建库 / 使用已有库（六步 + 复检 + 日志）。</summary>
    /// <param name="request">建库请求（连接参数 / 初始化方式 / 选项 / 进度回调）。</param>
    /// <param name="cancellationToken">取消令牌（在当前步骤结束后生效，不删库）。</param>
    public async Task<BootstrapResult> RunAsync(BootstrapRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var options = request.Options ?? new BootstrapOptions();
        var validation = DbProbeRequestValidator.Validate(request.Connection);
        if (validation is not null)
        {
            throw new ArgumentException($"数据库连接参数无效：{validation}", nameof(request));
        }

        var initMode = NormalizeInitMode(request.InitMode);
        var isSqlite = IsSqlite(request.Connection);
        var provider = isSqlite ? KdsApiProviderNames.Sqlite : KdsApiProviderNames.SqlServer;
        var database = (request.Connection.Database ?? string.Empty).Trim();
        var password = request.Connection.Password;
        var startedAt = TruncateToSeconds(clock.GetLocalNow());
        var startedTs = Stopwatch.GetTimestamp();
        var executedSql = new List<string>();
        var stepResults = new List<BootstrapStepResult>(BootstrapSteps.Total);

        // 前置 12 项检测（只读；写日志存档；判定口径复用 DbProbeService，不改动）
        var probe = await RunProbeAsync(request.Connection, initMode, options, startedAt, cancellationToken).ConfigureAwait(false);

        void ReportProgress(int stepNo, string state, string? message, long? elapsedMs)
        {
            var definition = BootstrapSteps.All[stepNo - 1];
            request.ProgressCallback?.Report(new SetupProgress(stepNo, definition.Code, definition.Name, state, message, elapsedMs));
        }

        async Task<bool> ExecuteStepAsync(int stepNo, Func<Task<StepOutcome>> body)
        {
            var definition = BootstrapSteps.All[stepNo - 1];
            var stepStarted = Stopwatch.GetTimestamp();
            ReportProgress(stepNo, BootstrapStepStates.Running, null, null);
            try
            {
                if (options.BeforeStepAsync is not null)
                {
                    await options.BeforeStepAsync(stepNo, cancellationToken).ConfigureAwait(false);
                }

                var outcome = await body().ConfigureAwait(false);
                var elapsed = ElapsedMs(stepStarted);
                stepResults.Add(new BootstrapStepResult
                {
                    StepNo = stepNo,
                    Code = definition.Code,
                    Name = definition.Name,
                    State = outcome.State,
                    Message = outcome.Message,
                    ElapsedMs = elapsed,
                    Sql = outcome.Sql,
                    ErrorCode = outcome.ErrorCode,
                });
                ReportProgress(stepNo, outcome.State, outcome.Message, elapsed);
                return outcome.State != BootstrapStepStates.Failed;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                var elapsed = ElapsedMs(stepStarted);
                var errorCode = StepErrorCode(stepNo);
                var detail = Sanitize(DescribeException(exception), password);
                var message = BuildStepFailureMessage(stepNo, detail);
                stepResults.Add(new BootstrapStepResult
                {
                    StepNo = stepNo,
                    Code = definition.Code,
                    Name = definition.Name,
                    State = BootstrapStepStates.Failed,
                    Message = message,
                    ElapsedMs = elapsed,
                    ErrorCode = errorCode,
                });
                ReportProgress(stepNo, BootstrapStepStates.Failed, message, elapsed);
                logger.LogError(
                    "数据库初始化步骤失败：step={StepNo} code={Code} errorCode={ErrorCode} message={Message}",
                    stepNo,
                    definition.Code,
                    errorCode,
                    message);
                return false;
            }
        }

        var ok = true;
        if (isSqlite)
        {
            for (var stepNo = 1; stepNo <= 4; stepNo++)
            {
                ok = await ExecuteStepAsync(stepNo, () => Task.FromResult(StepOutcome.Skipped("SQLite：无需此步骤（由初始化器自动建库）")))
                    .ConfigureAwait(false);
            }
        }
        else if (string.Equals(initMode, DbProbeInitModes.UseExisting, StringComparison.Ordinal))
        {
            for (var stepNo = 1; stepNo <= 4; stepNo++)
            {
                ok = await ExecuteStepAsync(stepNo, () => Task.FromResult(StepOutcome.Skipped("使用已有库：不改数据库设置（跳过）")))
                    .ConfigureAwait(false);
            }
        }
        else
        {
            ok = await ExecuteStepAsync(
                    1,
                    () => StepCreateDatabaseAsync(request.Connection, database, options, executedSql, cancellationToken))
                .ConfigureAwait(false);
            if (ok)
            {
                ok = await ExecuteStepAsync(
                        2,
                        () => StepSetRecoverySimpleAsync(request.Connection, database, options, executedSql, cancellationToken))
                    .ConfigureAwait(false);
            }

            if (ok)
            {
                ok = await ExecuteStepAsync(
                        3,
                        () => StepSetLogLimitAsync(request.Connection, database, options, executedSql, cancellationToken))
                    .ConfigureAwait(false);
            }

            if (ok)
            {
                ok = await ExecuteStepAsync(
                        4,
                        () => StepEnableRcsiAsync(request.Connection, database, options, executedSql, cancellationToken))
                    .ConfigureAwait(false);
            }
        }

        if (ok)
        {
            ok = await ExecuteStepAsync(
                    5,
                    () => StepMigrationsAsync(request.Connection, database, isSqlite, options, cancellationToken))
                .ConfigureAwait(false);
        }

        if (ok)
        {
            ok = await ExecuteStepAsync(
                    6,
                    () => StepSeedAsync(request.Connection, database, isSqlite, options, cancellationToken))
                .ConfigureAwait(false);
        }

        while (stepResults.Count < BootstrapSteps.Total)
        {
            var stepNo = stepResults.Count + 1;
            var definition = BootstrapSteps.All[stepNo - 1];
            stepResults.Add(new BootstrapStepResult
            {
                StepNo = stepNo,
                Code = definition.Code,
                Name = definition.Name,
                State = BootstrapStepStates.Pending,
                Message = "前序步骤失败，未执行",
                ElapsedMs = 0,
            });
        }

        BootstrapRecheckResult recheck;
        if (!ok)
        {
            recheck = new BootstrapRecheckResult
            {
                Applicable = false,
                Passed = false,
                Warnings = ["未执行复检：初始化未完成"],
            };
        }
        else if (isSqlite)
        {
            recheck = new BootstrapRecheckResult
            {
                Applicable = false,
                Passed = true,
                RcsiOn = false,
                RecoveryModel = "N/A",
                Warnings = [],
            };
        }
        else
        {
            recheck = await RunRecheckAsync(request.Connection, database, options, cancellationToken).ConfigureAwait(false);
            if (recheck.Warnings.Count > 0)
            {
                logger.LogWarning("数据库建完复检未通过：{Warnings}", string.Join("；", recheck.Warnings));
            }
        }

        var failed = stepResults.FirstOrDefault(step => step.State == BootstrapStepStates.Failed);
        var finishedAt = TruncateToSeconds(clock.GetLocalNow());
        var totalMs = ElapsedMs(startedTs);
        var result = new BootstrapResult
        {
            Success = ok,
            InitMode = initMode,
            Provider = provider,
            Database = database,
            ErrorCode = failed?.ErrorCode,
            ErrorMessage = failed?.Message,
            Steps = stepResults,
            Probe = probe,
            Recheck = recheck,
            ExecutedSql = executedSql,
            StartedAt = startedAt,
            FinishedAt = finishedAt,
            LogPath = string.Empty,
        };

        result = result with { LogPath = WriteLogFile(result, request.Connection, options) };

        logger.LogInformation(
            "数据库初始化完成：provider={Provider} initMode={InitMode} database={Database} success={Success} errorCode={ErrorCode} totalMs={TotalMs} log={LogPath}",
            provider,
            initMode,
            database,
            result.Success,
            result.ErrorCode ?? "-",
            totalMs,
            string.IsNullOrEmpty(result.LogPath) ? "(none)" : result.LogPath);

        return result;
    }

    /// <summary>
    /// 「使用已有库」#11 一键开启 RCSI（<c>ALTER DATABASE [db] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE</c>）；
    /// 已是 1 时幂等跳过（<see cref="BootstrapActionRecord.Executed"/>=false）。
    /// </summary>
    /// <param name="request">连接参数（SqlServer）。</param>
    /// <param name="options">选项（超时）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<BootstrapActionRecord> EnableRcsiAsync(
        DbProbeRequest request, BootstrapOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureSqlServer(request);
        options ??= new BootstrapOptions();
        var database = (request.Database ?? string.Empty).Trim();
        var timeout = TimeoutSeconds(options);
        var masterCs = BuildSqlConnectionString(request, "master", timeout);
        var started = Stopwatch.GetTimestamp();
        var sql = string.Empty;
        try
        {
            var current = await ScalarAsync(
                    masterCs,
                    "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE name = @db",
                    "@db",
                    database,
                    timeout,
                    cancellationToken)
                .ConfigureAwait(false);
            if (current is null)
            {
                throw new InvalidOperationException($"数据库 {database} 不存在或当前账号无权读取其状态");
            }

            if (ToInt32(current) == 1)
            {
                return new BootstrapActionRecord
                {
                    Success = true,
                    Executed = false,
                    Code = ActionEnableRcsi,
                    Database = database,
                    Sql = string.Empty,
                    Message = "读已提交快照（RCSI）已开启",
                    ElapsedMs = ElapsedMs(started),
                };
            }

            sql = BootstrapRules.BuildEnableRcsiSql(database);
            await ExecuteNonQueryAsync(masterCs, sql, timeout, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("已开启 RCSI：database={Database}", database);
            return new BootstrapActionRecord
            {
                Success = true,
                Executed = true,
                Code = ActionEnableRcsi,
                Database = database,
                Sql = sql,
                Message = "已开启读已提交快照（RCSI）",
                ElapsedMs = ElapsedMs(started),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var detail = Sanitize(DescribeException(exception), request.Password);
            return new BootstrapActionRecord
            {
                Success = false,
                Executed = false,
                Code = ActionEnableRcsi,
                Database = database,
                Sql = sql,
                Message = $"开启 RCSI 失败：{detail}。请确认没有其他连接后重试（开启时需短暂独占数据库）。",
                ElapsedMs = ElapsedMs(started),
            };
        }
    }

    /// <summary>
    /// 「使用已有库」#12 改为简单恢复模式（<c>ALTER DATABASE [db] SET RECOVERY SIMPLE</c>）；
    /// 已是 SIMPLE 时幂等跳过（<see cref="BootstrapActionRecord.Executed"/>=false）。
    /// </summary>
    /// <param name="request">连接参数（SqlServer）。</param>
    /// <param name="options">选项（超时）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<BootstrapActionRecord> SetSimpleAsync(
        DbProbeRequest request, BootstrapOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureSqlServer(request);
        options ??= new BootstrapOptions();
        var database = (request.Database ?? string.Empty).Trim();
        var timeout = TimeoutSeconds(options);
        var masterCs = BuildSqlConnectionString(request, "master", timeout);
        var started = Stopwatch.GetTimestamp();
        var sql = string.Empty;
        try
        {
            var current = await ScalarAsync(
                    masterCs,
                    "SELECT CAST(recovery_model_desc AS nvarchar(60)) FROM sys.databases WHERE name = @db",
                    "@db",
                    database,
                    timeout,
                    cancellationToken)
                .ConfigureAwait(false);
            if (current is null)
            {
                throw new InvalidOperationException($"数据库 {database} 不存在或当前账号无权读取其状态");
            }

            if (BootstrapRules.IsSimpleRecoveryModel(Convert.ToString(current, CultureInfo.InvariantCulture)))
            {
                return new BootstrapActionRecord
                {
                    Success = true,
                    Executed = false,
                    Code = ActionSetSimple,
                    Database = database,
                    Sql = string.Empty,
                    Message = "恢复模式已是 SIMPLE",
                    ElapsedMs = ElapsedMs(started),
                };
            }

            sql = BootstrapRules.BuildSetSimpleSql(database);
            await ExecuteNonQueryAsync(masterCs, sql, timeout, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("已改为简单恢复模式：database={Database}", database);
            return new BootstrapActionRecord
            {
                Success = true,
                Executed = true,
                Code = ActionSetSimple,
                Database = database,
                Sql = sql,
                Message = "已设置恢复模式为 SIMPLE",
                ElapsedMs = ElapsedMs(started),
            };
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var detail = Sanitize(DescribeException(exception), request.Password);
            return new BootstrapActionRecord
            {
                Success = false,
                Executed = false,
                Code = ActionSetSimple,
                Database = database,
                Sql = sql,
                Message = $"设置恢复模式失败：{detail}。",
                ElapsedMs = ElapsedMs(started),
            };
        }
    }

    /// <summary>
    /// 显式「删除新建的库并重来」（D24 / B108）：仅「本次向导新建（<paramref name="createdByThisRun"/>）+
    /// 库内 0 张表 + 用户显式勾选（<paramref name="userConfirmed"/>）」才 DROP；其余一律拒绝且不改库。
    /// 默认建库流程从不调用本方法。
    /// </summary>
    /// <param name="request">连接参数（SqlServer）。</param>
    /// <param name="createdByThisRun">库是否为本次向导新建。</param>
    /// <param name="userConfirmed">用户是否显式勾选「删除新建的库并重来」。</param>
    /// <param name="options">选项（超时）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<BootstrapRestartResult> ResetCreatedDatabaseAsync(
        DbProbeRequest request,
        bool createdByThisRun,
        bool userConfirmed,
        BootstrapOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureSqlServer(request);
        options ??= new BootstrapOptions();
        var database = (request.Database ?? string.Empty).Trim();
        var timeout = TimeoutSeconds(options);
        var masterCs = BuildSqlConnectionString(request, "master", timeout);

        var databaseId = await QueryDatabaseIdAsync(masterCs, database, timeout, cancellationToken).ConfigureAwait(false);
        if (databaseId is null)
        {
            return new BootstrapRestartResult
            {
                Dropped = false,
                BusinessTableCount = 0,
                Message = $"数据库 {database} 不存在，无需重建",
            };
        }

        var tableCount = await QueryTableCountAsync(masterCs, database, timeout, cancellationToken).ConfigureAwait(false);
        if (!createdByThisRun)
        {
            return new BootstrapRestartResult
            {
                Dropped = false,
                BusinessTableCount = tableCount,
                Message = "仅当数据库为本次向导新建时才允许重建（默认不删除数据库）",
            };
        }

        if (tableCount > 0)
        {
            return new BootstrapRestartResult
            {
                Dropped = false,
                BusinessTableCount = tableCount,
                Message = $"数据库现有 {tableCount} 张表，禁止重建（不会删除已有数据）",
            };
        }

        if (!userConfirmed)
        {
            return new BootstrapRestartResult
            {
                Dropped = false,
                BusinessTableCount = tableCount,
                Message = "未显式勾选确认，不删除数据库",
            };
        }

        var sql = BootstrapRules.BuildDropDatabaseSql(database);
        await ExecuteNonQueryAsync(masterCs, sql, timeout, cancellationToken).ConfigureAwait(false);
        logger.LogWarning("已按显式确认删除新建空库：database={Database}", database);
        return new BootstrapRestartResult
        {
            Dropped = true,
            BusinessTableCount = 0,
            Message = $"已删除空库 {database}",
            Sql = sql,
        };
    }

    // ------------------------------------------------------------------ 六步实现

    private async Task<StepOutcome> StepCreateDatabaseAsync(
        DbProbeRequest request,
        string database,
        BootstrapOptions options,
        List<string> executedSql,
        CancellationToken cancellationToken)
    {
        var timeout = TimeoutSeconds(options);
        var masterCs = BuildSqlConnectionString(request, "master", timeout);
        var existing = await QueryDatabaseIdAsync(masterCs, database, timeout, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return StepOutcome.Skipped("数据库已存在，跳过创建");
        }

        var collationSupported = await IsRecommendedCollationSupportedAsync(masterCs, timeout, cancellationToken).ConfigureAwait(false);
        var sql = BootstrapRules.BuildCreateDatabaseSql(database, collationSupported);
        await ExecuteNonQueryAsync(masterCs, sql, timeout, cancellationToken).ConfigureAwait(false);
        executedSql.Add(sql);

        var autoCloseSql = BootstrapRules.BuildSetAutoCloseOffSql(database);
        await ExecuteNonQueryAsync(masterCs, autoCloseSql, timeout, cancellationToken).ConfigureAwait(false);
        executedSql.Add(autoCloseSql);

        var message = collationSupported
            ? $"已创建数据库 {database}（排序规则 {DbProbeRules.RecommendedCollation}）"
            : $"已创建数据库 {database}（实例不支持 {DbProbeRules.RecommendedCollation}，回退实例默认排序规则）";
        return StepOutcome.Success(message, sql + "; " + autoCloseSql);
    }

    private async Task<StepOutcome> StepSetRecoverySimpleAsync(
        DbProbeRequest request,
        string database,
        BootstrapOptions options,
        List<string> executedSql,
        CancellationToken cancellationToken)
    {
        var timeout = TimeoutSeconds(options);
        var masterCs = BuildSqlConnectionString(request, "master", timeout);
        var current = await ScalarAsync(
                masterCs,
                "SELECT CAST(recovery_model_desc AS nvarchar(60)) FROM sys.databases WHERE name = @db",
                "@db",
                database,
                timeout,
                cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
        {
            throw new InvalidOperationException("无法读取恢复模式（数据库不存在或当前账号无权限）");
        }

        var recoveryModel = Convert.ToString(current, CultureInfo.InvariantCulture);
        if (BootstrapRules.IsSimpleRecoveryModel(recoveryModel))
        {
            return StepOutcome.Skipped("恢复模式已是 SIMPLE");
        }

        var sql = BootstrapRules.BuildSetSimpleSql(database);
        await ExecuteNonQueryAsync(masterCs, sql, timeout, cancellationToken).ConfigureAwait(false);
        executedSql.Add(sql);
        return StepOutcome.Success("已设置恢复模式为 SIMPLE", sql);
    }

    private async Task<StepOutcome> StepSetLogLimitAsync(
        DbProbeRequest request,
        string database,
        BootstrapOptions options,
        List<string> executedSql,
        CancellationToken cancellationToken)
    {
        var timeout = TimeoutSeconds(options);
        var masterCs = BuildSqlConnectionString(request, "master", timeout);
        var rows = await QueryLogFilesAsync(masterCs, database, timeout, cancellationToken).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            throw new InvalidOperationException("未找到数据库日志文件（sys.master_files type=1 无记录）");
        }

        var logicalNames = string.Join("、", rows.Select(row => row.Name));
        if (rows.All(row => BootstrapRules.IsLogLimitConfigured(row.MaxSize, row.Growth)))
        {
            return StepOutcome.Skipped($"日志上限已满足（MAXSIZE {BootstrapRules.LogMaxSizeMb}MB / FILEGROWTH {BootstrapRules.LogGrowthMb}MB，逻辑名：{logicalNames}）");
        }

        var statements = new List<string>();
        foreach (var row in rows)
        {
            var sql = BootstrapRules.BuildModifyLogFileSql(database, row.Name);
            await ExecuteNonQueryAsync(masterCs, sql, timeout, cancellationToken).ConfigureAwait(false);
            executedSql.Add(sql);
            statements.Add(sql);
        }

        return StepOutcome.Success(
            $"已设置日志上限 {BootstrapRules.LogMaxSizeMb}MB、增长 {BootstrapRules.LogGrowthMb}MB（逻辑名：{logicalNames}）",
            string.Join("; ", statements));
    }

    private async Task<StepOutcome> StepEnableRcsiAsync(
        DbProbeRequest request,
        string database,
        BootstrapOptions options,
        List<string> executedSql,
        CancellationToken cancellationToken)
    {
        var timeout = TimeoutSeconds(options);
        var masterCs = BuildSqlConnectionString(request, "master", timeout);
        var current = await ScalarAsync(
                masterCs,
                "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE name = @db",
                "@db",
                database,
                timeout,
                cancellationToken)
            .ConfigureAwait(false);
        if (current is null)
        {
            throw new InvalidOperationException("无法读取 RCSI 现状（数据库不存在或当前账号无权限）");
        }

        if (ToInt32(current) == 1)
        {
            return StepOutcome.Skipped("读已提交快照（RCSI）已开启");
        }

        var sql = BootstrapRules.BuildEnableRcsiSql(database);
        await ExecuteNonQueryAsync(masterCs, sql, timeout, cancellationToken).ConfigureAwait(false);
        executedSql.Add(sql);
        return StepOutcome.Success("已开启读已提交快照（RCSI）", sql);
    }

    private async Task<StepOutcome> StepMigrationsAsync(
        DbProbeRequest request,
        string database,
        bool isSqlite,
        BootstrapOptions options,
        CancellationToken cancellationToken)
    {
        if (isSqlite)
        {
            var path = DbProbeService.ResolveSqlitePath(request.SqlitePath, options.DataRoot);
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var sqliteOptions = new DbContextOptionsBuilder<KdsDbContext>()
                .UseSqlite(BuildSqliteConnectionString(path))
                .Options;
            await using var sqliteDb = new KdsDbContext(sqliteOptions);
            var sqlitePending = (await sqliteDb.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
            if (sqlitePending.Count == 0)
            {
                return StepOutcome.Skipped("无待应用迁移（已是最新结构）");
            }

            await sqliteDb.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
            return StepOutcome.Success($"已应用 {sqlitePending.Count} 个迁移");
        }

        var sqlServerOptions = new DbContextOptionsBuilder<KdsSqlServerDbContext>()
            .UseSqlServer(BuildSqlConnectionString(request, database, TimeoutSeconds(options)))
            .Options;
        await using var sqlServerDb = new KdsSqlServerDbContext(sqlServerOptions);
        var pending = (await sqlServerDb.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
        if (pending.Count == 0)
        {
            return StepOutcome.Skipped("无待应用迁移（已是最新结构）");
        }

        await sqlServerDb.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
        return StepOutcome.Success($"已应用 {pending.Count} 个迁移");
    }

    private async Task<StepOutcome> StepSeedAsync(
        DbProbeRequest request,
        string database,
        bool isSqlite,
        BootstrapOptions options,
        CancellationToken cancellationToken)
    {
        DatabaseInitializationReport report;
        if (isSqlite)
        {
            var path = DbProbeService.ResolveSqlitePath(request.SqlitePath, options.DataRoot);
            var sqliteOptions = new DbContextOptionsBuilder<KdsDbContext>()
                .UseSqlite(BuildSqliteConnectionString(path))
                .Options;
            await using var sqliteDb = new KdsDbContext(sqliteOptions);
            report = await new KdsDatabaseInitializer(sqliteDb, options.StoreId)
                .InitializeAsync(cancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            var sqlServerOptions = new DbContextOptionsBuilder<KdsSqlServerDbContext>()
                .UseSqlServer(BuildSqlConnectionString(request, database, TimeoutSeconds(options)))
                .Options;
            await using var sqlServerDb = new KdsSqlServerDbContext(sqlServerOptions);
            report = await new KdsDatabaseInitializer(sqlServerDb, options.StoreId)
                .InitializeAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        if (report.SeedAlreadyApplied || report.SeedInsertedRows == 0)
        {
            return StepOutcome.Skipped("种子数据已存在（新增 0 行）");
        }

        return StepOutcome.Success($"写入种子数据 {report.SeedInsertedRows} 行（迁移累计 {report.AppliedMigrationCount}）");
    }

    // ------------------------------------------------------------------ 复检 / 前置检测

    private async Task<DbProbeReport> RunProbeAsync(
        DbProbeRequest connection,
        string initMode,
        BootstrapOptions options,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        try
        {
            return await probeService.ProbeAsync(
                    connection,
                    new DbProbeOptions
                    {
                        TimeoutMs = options.ProbeTimeoutMs,
                        InitMode = initMode,
                        DataRoot = options.DataRoot,
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("数据库初始化前置检测失败：{Error}", exception.GetType().Name);
            return new DbProbeReport
            {
                TestedAt = startedAt,
                DurationMs = 0,
                Summary = new DbProbeSummary(0, 0, 0),
                Checks = [],
            };
        }
    }

    private async Task<BootstrapRecheckResult> RunRecheckAsync(
        DbProbeRequest request,
        string database,
        BootstrapOptions options,
        CancellationToken cancellationToken)
    {
        var timeout = TimeoutSeconds(options);
        var masterCs = BuildSqlConnectionString(request, "master", timeout);
        try
        {
            var rcsiValue = await ScalarAsync(
                    masterCs,
                    "SELECT CAST(is_read_committed_snapshot_on AS int) FROM sys.databases WHERE name = @db",
                    "@db",
                    database,
                    timeout,
                    cancellationToken)
                .ConfigureAwait(false);
            var recoveryValue = await ScalarAsync(
                    masterCs,
                    "SELECT CAST(recovery_model_desc AS nvarchar(60)) FROM sys.databases WHERE name = @db",
                    "@db",
                    database,
                    timeout,
                    cancellationToken)
                .ConfigureAwait(false);
            if (rcsiValue is null || recoveryValue is null)
            {
                return new BootstrapRecheckResult
                {
                    Applicable = true,
                    Passed = false,
                    Warnings = ["复检未通过：无法读取数据库状态"],
                };
            }

            return BootstrapRules.EvaluateRecheck(
                ToInt32(rcsiValue) == 1,
                Convert.ToString(recoveryValue, CultureInfo.InvariantCulture));
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var detail = Sanitize(DescribeException(exception), request.Password);
            return new BootstrapRecheckResult
            {
                Applicable = true,
                Passed = false,
                Warnings = [$"复检未通过：{detail}"],
            };
        }
    }

    // ------------------------------------------------------------------ 日志

    private string WriteLogFile(BootstrapResult result, DbProbeRequest connection, BootstrapOptions options)
    {
        var content = Sanitize(BuildLogContent(result, connection), connection.Password);
        var fileName = $"db-setup-{result.StartedAt:yyyyMMdd-HHmmss}.log";
        foreach (var directory in CandidateLogDirectories(options))
        {
            try
            {
                Directory.CreateDirectory(directory);
                var path = UniqueLogPath(directory, fileName);
                File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return path;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
            {
                logger.LogWarning(
                    "写入数据库初始化日志失败：directory={Directory} error={Error}", directory, exception.GetType().Name);
            }
        }

        return string.Empty;
    }

    private static IEnumerable<string> CandidateLogDirectories(BootstrapOptions options)
    {
        var primaryRoot = string.IsNullOrWhiteSpace(options.DataRoot) ? AppContext.BaseDirectory : options.DataRoot!;
        var candidates = new[]
        {
            Path.Combine(primaryRoot, "logs", "setup"),
            Path.Combine(AppContext.BaseDirectory, "setup-logs"),
            Path.GetTempPath(),
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            if (seen.Add(full))
            {
                yield return full;
            }
        }
    }

    private static string UniqueLogPath(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        if (!File.Exists(path))
        {
            return path;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var suffix = 2; suffix < 1000; suffix++)
        {
            var candidate = Path.Combine(directory, $"{stem}-{suffix}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        return Path.Combine(directory, $"{stem}-{Guid.NewGuid().ToString("N")[..6]}{extension}");
    }

    private static string BuildLogContent(BootstrapResult result, DbProbeRequest connection)
    {
        var text = new StringBuilder(4096);
        text.AppendLine("KDS 数据库初始化日志");
        text.Append("生成时间: ").AppendLine(result.FinishedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        text.Append("开始时间: ").AppendLine(result.StartedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        text.Append("操作账号: ").AppendLine(Environment.UserName);
        text.Append("机器名: ").AppendLine(Environment.MachineName);
        text.Append("Provider: ").AppendLine(result.Provider);
        text.Append("Server: ").AppendLine(connection.Server?.Trim() ?? "(n/a)");
        text.Append("Database: ").AppendLine(result.Database);
        text.Append("AuthMode: ").AppendLine(connection.AuthMode?.Trim() ?? "(n/a)");
        text.Append("InitMode: ").AppendLine(result.InitMode);
        text.Append("结果: ").AppendLine(result.Success ? "成功" : "失败");
        text.Append("错误码: ").AppendLine(result.ErrorCode ?? "-");
        text.Append("错误信息: ").AppendLine(result.ErrorMessage ?? "-");
        text.AppendLine();

        text.AppendLine("[检测项]");
        text.Append("检测时间: ").AppendLine(result.Probe.TestedAt.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
        text.Append("汇总: Error=").Append(result.Probe.Summary.ErrorCount.ToString(CultureInfo.InvariantCulture))
            .Append(" Warn=").Append(result.Probe.Summary.WarnCount.ToString(CultureInfo.InvariantCulture))
            .Append(" Ok=").AppendLine(result.Probe.Summary.OkCount.ToString(CultureInfo.InvariantCulture));
        foreach (var check in result.Probe.Checks)
        {
            text.Append('#').Append(check.No.ToString(CultureInfo.InvariantCulture))
                .Append(' ').Append(check.Code)
                .Append(" [").Append(check.Level).Append("] ")
                .Append(check.Title)
                .Append(" | 实测: ").Append(check.Measured)
                .Append(" | ").AppendLine(check.Message);
        }

        text.AppendLine();
        text.AppendLine("[六步执行]");
        foreach (var step in result.Steps)
        {
            text.Append(step.StepNo.ToString(CultureInfo.InvariantCulture))
                .Append(". ").Append(step.Code)
                .Append(' ').Append(step.Name)
                .Append(" | ").Append(step.State)
                .Append(" | ").Append(step.ElapsedMs.ToString(CultureInfo.InvariantCulture)).Append("ms")
                .Append(" | ").Append(step.Message ?? "-")
                .Append(" | SQL: ").AppendLine(step.Sql ?? "-");
        }

        text.AppendLine();
        text.AppendLine("[复检]");
        text.Append("适用: ").Append(result.Recheck.Applicable)
            .Append(" | 通过: ").Append(result.Recheck.Passed)
            .Append(" | RCSI: ").Append(result.Recheck.RcsiOn)
            .Append(" | 恢复模式: ").AppendLine(result.Recheck.RecoveryModel);
        foreach (var warning in result.Recheck.Warnings)
        {
            text.Append("警告: ").AppendLine(warning);
        }

        text.AppendLine();
        text.AppendLine("[执行 SQL]");
        if (result.ExecutedSql.Count == 0)
        {
            text.AppendLine("(无)");
        }
        else
        {
            foreach (var sql in result.ExecutedSql)
            {
                text.AppendLine(sql);
            }
        }

        return text.ToString();
    }

    // ------------------------------------------------------------------ SQL 执行 / 辅助

    private static string BuildSqlConnectionString(DbProbeRequest request, string catalog, int timeoutSeconds)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = request.Server?.Trim() ?? string.Empty,
            InitialCatalog = catalog,
            MultipleActiveResultSets = false,
            TrustServerCertificate = request.TrustServerCertificate,
            ConnectTimeout = timeoutSeconds,
            Encrypt = request.Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
        };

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

    private static string BuildSqliteConnectionString(string path) =>
        new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString;

    private static async Task<object?> ScalarAsync(
        string connectionString,
        string sql,
        string? parameterName,
        object? value,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = timeoutSeconds;
        if (parameterName is not null)
        {
            command.Parameters.AddWithValue(parameterName, value ?? DBNull.Value);
        }

        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is null or DBNull ? null : result;
    }

    private static async Task ExecuteNonQueryAsync(
        string connectionString, string sql, int timeoutSeconds, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = timeoutSeconds;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int?> QueryDatabaseIdAsync(
        string connectionString, string database, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var value = await ScalarAsync(
                connectionString,
                "SELECT CAST(DB_ID(@db) AS int) AS DbId",
                "@db",
                database,
                timeoutSeconds,
                cancellationToken)
            .ConfigureAwait(false);
        return value is null ? null : ToInt32(value);
    }

    private static async Task<bool> IsRecommendedCollationSupportedAsync(
        string connectionString, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var value = await ScalarAsync(
                connectionString,
                "SELECT COUNT(*) FROM sys.fn_helpcollations() WHERE name = @collation",
                "@collation",
                DbProbeRules.RecommendedCollation,
                timeoutSeconds,
                cancellationToken)
            .ConfigureAwait(false);
        return value is not null && ToInt32(value) > 0;
    }

    private static async Task<int> QueryTableCountAsync(
        string connectionString, string database, int timeoutSeconds, CancellationToken cancellationToken)
    {
        var value = await ScalarAsync(
                connectionString,
                $"SELECT CAST(COUNT(*) AS int) FROM {BootstrapRules.QuoteIdentifier(database)}.INFORMATION_SCHEMA.TABLES",
                parameterName: null,
                value: null,
                timeoutSeconds,
                cancellationToken)
            .ConfigureAwait(false);
        return value is null ? 0 : ToInt32(value);
    }

    private static async Task<List<LogFileRow>> QueryLogFilesAsync(
        string connectionString, string database, int timeoutSeconds, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT CAST(name AS nvarchar(128)) AS LogicalName, CAST(max_size AS bigint) AS MaxSize, CAST(growth AS bigint) AS Growth " +
            "FROM sys.master_files WHERE database_id = DB_ID(@db) AND type = 1";
        command.CommandTimeout = timeoutSeconds;
        command.Parameters.AddWithValue("@db", database);
        var rows = new List<LogFileRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new LogFileRow(
                reader.GetString(0),
                reader.IsDBNull(1) ? 0 : reader.GetInt64(1),
                reader.IsDBNull(2) ? 0 : reader.GetInt64(2)));
        }

        return rows;
    }

    private static string NormalizeInitMode(string? initMode) =>
        string.Equals(initMode?.Trim(), DbProbeInitModes.UseExisting, StringComparison.OrdinalIgnoreCase)
            ? DbProbeInitModes.UseExisting
            : DbProbeInitModes.AutoCreate;

    private static bool IsSqlite(DbProbeRequest request) =>
        string.Equals(request.Provider?.Trim(), KdsApiProviderNames.Sqlite, StringComparison.OrdinalIgnoreCase);

    private static void EnsureSqlServer(DbProbeRequest request)
    {
        if (IsSqlite(request))
        {
            throw new ArgumentException("该操作仅支持 SQL Server 连接", nameof(request));
        }

        var validation = DbProbeRequestValidator.Validate(request);
        if (validation is not null)
        {
            throw new ArgumentException($"数据库连接参数无效：{validation}", nameof(request));
        }
    }

    private static int TimeoutSeconds(BootstrapOptions options) => Math.Clamp(options.CommandTimeoutSeconds, 1, 600);

    private static int ToInt32(object? value) => value switch
    {
        null => 0,
        int number => number,
        long number => (int)number,
        short number => number,
        byte number => number,
        string text when int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) =>
            parsed,
        _ => Convert.ToInt32(value, CultureInfo.InvariantCulture),
    };

    private static string StepErrorCode(int stepNo) => stepNo switch
    {
        1 => BootstrapErrorCodes.CreateDbFailed,
        2 => BootstrapErrorCodes.SetRecoveryFailed,
        3 => BootstrapErrorCodes.SetLogLimitFailed,
        4 => BootstrapErrorCodes.EnableRcsiFailed,
        5 => BootstrapErrorCodes.MigrationFailed,
        _ => BootstrapErrorCodes.SeedFailed,
    };

    private static string BuildStepFailureMessage(int stepNo, string detail) => stepNo switch
    {
        1 => $"创建数据库失败：{detail}。数据库不会被删除，可修复后重试。",
        2 => $"设置恢复模式失败：{detail}。数据库不会被删除，可修复后重试。",
        3 => $"设置日志上限失败：{detail}。数据库不会被删除，可修复后重试。",
        4 => $"开启 RCSI 失败：{detail}。请确认没有其他连接后重试（开启时需短暂独占数据库）。",
        5 => $"结构升级失败：{detail}。数据库已创建但未完成初始化，可修复后重试（不会删除已有数据）。",
        _ => $"写入种子数据失败：{detail}。数据库已创建但未完成初始化，可修复后重试（不会删除已有数据）。",
    };

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

    private static long ElapsedMs(long startedTimestamp) =>
        (long)Math.Round(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds);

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

    /// <summary>脱敏：去掉明文密码（≥3 字符）、<c>Password=</c>/<c>Pwd=</c>、<c>User Id=</c>。</summary>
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
        result = Regex.Replace(result, @"(?i)\buser\s+id\s*=\s*[^;""'\r\n]*", "User Id=***");
        return result;
    }

    private sealed record StepOutcome(string State, string Message, string? Sql = null, string? ErrorCode = null)
    {
        public static StepOutcome Success(string message, string? sql = null) =>
            new(BootstrapStepStates.Success, message, sql);

        public static StepOutcome Skipped(string message) =>
            new(BootstrapStepStates.Skipped, message);
    }

    private sealed record LogFileRow(string Name, long MaxSize, long Growth);
}
