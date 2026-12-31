namespace Kds.Api.Configuration;

using Kds.Api.Hosting;
using Kds.Infrastructure.Seed;
using Kds.Infrastructure.Setup;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.WindowsServices;

/// <summary>
/// Kds.Api 宿主参数（PRD 06 §13.8.1 v7.12：Master = Windows 服务宿主 + Kestrel 固定端口 :5000）。
/// </summary>
/// <remarks>
/// 组合根只认这一份参数：<c>Program</c> 从 <c>appsettings.json</c> / 站点配置 / 环境变量装配，
/// 测试则直接构造（临时 SQLite 快照 + 端口 0），两条路径走**同一段**装配代码，测试测的就是真宿主。
/// </remarks>
public sealed class KdsApiOptions
{
    /// <summary>Kestrel 监听端口缺省值（PRD 06 §13.8.1 固定端口）。</summary>
    public const int DefaultPort = 5000;

    /// <summary>EF Core provider：<c>Sqlite</c>（门店默认）/ <c>SqlServer</c>。</summary>
    public const string ProviderSqlite = "Sqlite";

    /// <summary>EF Core provider：<c>SqlServer</c>（PRD §13.10.2 由管理端向导建库）。</summary>
    public const string ProviderSqlServer = "SqlServer";

    /// <summary>默认门店标识（<c>Kds:StoreId</c> 缺省值，任意非空字符串，见 <see cref="StoreIdRules"/>）。</summary>
    public const string DefaultStoreId = "123";

    /// <summary>停机等待缺省值（秒，&lt; SCM 默认 30s；架构方案 §3.1.1）。</summary>
    public const int DefaultShutdownTimeoutSeconds = 15;

    /// <summary>门店唯一标识（<c>Kds:StoreId</c>，写入 <c>StoreConfig.StoreId</c>；任意非空字符串，长度 ≤32）。</summary>
    public string StoreId { get; init; } = DefaultStoreId;

    /// <summary>数据库连接串（SQLite 为 <c>Data Source=...</c>）。</summary>
    public required string ConnectionString { get; init; }

    /// <summary>EF Core provider（<c>Sqlite</c> / <c>SqlServer</c>）。</summary>
    public string DatabaseProvider { get; init; } = ProviderSqlite;

    /// <summary>Kestrel 监听端口，绑定 <c>0.0.0.0</c>；<c>0</c> = 由内核分配（测试用）。</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>只绑 IPv4 回环（127.0.0.1）——测试/本机调试用；缺省 false = ListenAnyIP（生产 LAN 需要）。</summary>
    public bool ListenLoopbackOnly { get; init; }

    /// <summary>是否挂 Windows 服务宿主（<c>UseWindowsService</c>）；非 Windows / 测试可关。</summary>
    public bool UseWindowsService { get; init; } = true;

    /// <summary>解析后的运行 profile（<c>Kds:RuntimeProfile</c> = <c>Auto|Service|Console</c>）。</summary>
    public KdsRuntimeProfileKind RuntimeProfile { get; init; } = KdsRuntimeProfileKind.Console;

    /// <summary>
    /// 数据根（<c>Kds:DataRoot</c>）：Service=<c>%ProgramData%\Kds</c>；Console=&lt;exe 目录&gt;。
    /// </summary>
    public string? DataRoot { get; init; }

    /// <summary>文件日志根（<c>Kds:LogsPath</c>，缺省 <c>&lt;DataRoot&gt;\logs</c>）。</summary>
    public string? LogsPath { get; init; }

    /// <summary>备份根（<c>Kds:BackupPath</c>，缺省 <c>&lt;DataRoot&gt;\backup</c>；本阶段契约先定）。</summary>
    public string? BackupPath { get; init; }

    /// <summary>归档卷根（<c>Kds:ArchivePath</c>，缺省 <c>&lt;主库目录&gt;\archive</c>；设计 §附录 C）。</summary>
    public string? ArchivePath { get; init; }

    /// <summary>
    /// 归档卷根的有效绝对路径（设计 §附录 C 的 <c>KdsApiOptions.ArchiveRootPath</c>）：
    /// <see cref="ArchivePath"/> 非空时以它为准（相对路径按 <see cref="DataRoot"/> / <see cref="ContentRootPath"/> 解析），
    /// 否则缺省 <c>&lt;主库目录&gt;\archive</c>（SQLite 取连接串 <c>Data Source</c> 所在目录；非 SQLite 取 <see cref="DataRoot"/>）。
    /// </summary>
    public string ArchiveRootPath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(ArchivePath))
            {
                var configured = ArchivePath.Trim();
                if (Path.IsPathRooted(configured))
                {
                    return Path.GetFullPath(configured);
                }

                var anchor = DataRoot ?? ContentRootPath ?? AppContext.BaseDirectory;
                return Path.GetFullPath(Path.Combine(anchor, configured));
            }

            var databaseDirectory = ResolveSqliteDatabaseDirectory();
            var root = databaseDirectory ?? DataRoot ?? ContentRootPath ?? AppContext.BaseDirectory;
            return Path.Combine(root, "archive");
        }
    }

    /// <summary>站点配置文件（<c>Kds:SiteConfigPath</c>，缺省 <c>&lt;DataRoot&gt;\config\kds.json</c>）。</summary>
    public string? SiteConfigPath { get; init; }

    /// <summary>
    /// 语言包目录覆盖（<c>Kds:I18n:PackDir</c>，绝对路径或相对 exe 目录）；<see langword="null"/> / 空 = 按默认顺序探测
    /// （<c>&lt;exe&gt;\lang</c> → 向上 8 层 <c>docs/Design/lang</c>；设计 <c>routing-selfcheck-and-dbsetup.md</c> §7.2）。
    /// 测试用它把三份包指向临时目录制造缺 key / 占位符错位，不改仓库语言包。
    /// </summary>
    public string? I18nPackDir { get; init; }

    /// <summary>
    /// 启动时是否写入演示订单（最小可协作用：让作业屏一启动就有菜品、划单/撤单能跑通）。
    /// <para>
    /// 配置装载时缺省随 profile 派生：Service=<c>false</c>，Console=<c>true</c>（可显式覆盖）。
    /// Infrastructure 的 <c>SeedData</c> 只建门店配置 / 主数据（无订单行），
    /// 而 <c>ActiveItems</c> 的语义是「订单明细行」；故演示订单由 Api 侧的
    /// <c>DemoOrderSeeder</c> 按种子菜品生成（幂等，按 <c>PosOrderNo</c> 判存在）。
    /// </para>
    /// </summary>
    public bool SeedDemoOrders { get; init; } = true;

    /// <summary>停机等待秒数（<c>Kds:ShutdownTimeoutSeconds</c>，1..120，缺省 15；映射 <c>HostOptions.ShutdownTimeout</c>）。</summary>
    public int ShutdownTimeoutSeconds { get; init; } = DefaultShutdownTimeoutSeconds;

    /// <summary>文件日志开关（<c>Kds:Logging:FileEnabled</c>；缺省 Service=true / Console=false）。</summary>
    public bool FileLogEnabled { get; init; }

    /// <summary>EventLog 开关（<c>Kds:Logging:EventLogEnabled</c>；缺省 Service=true / Console=false）。</summary>
    public bool EventLogEnabled { get; init; }

    /// <summary>单日志文件上限（MB，<c>Kds:Logging:FileSizeLimitMb</c>，缺省 100）。</summary>
    public int FileSizeLimitMb { get; init; } = 100;

    /// <summary>普通日志保留天数（<c>Kds:Logging:RetentionDays</c>，缺省 30，最小 7）。</summary>
    public int RetentionDays { get; init; } = 30;

    /// <summary>超 N 天压缩归档（<c>Kds:Logging:CompressAfterDays</c>，缺省 7）。</summary>
    public int CompressAfterDays { get; init; } = 7;

    /// <summary>logs 目录总容量上限（MB，<c>Kds:Logging:MaxTotalMb</c>，缺省 2048）。</summary>
    public int MaxTotalMb { get; init; } = 2048;

    /// <summary>crash 目录单独保留天数（<c>Kds:Logging:CrashRetentionDays</c>，缺省 90）。</summary>
    public int CrashRetentionDays { get; init; } = 90;

    /// <summary>静态文件 / appsettings 的根目录；<see langword="null"/> = 用宿主默认值。</summary>
    public string? ContentRootPath { get; init; }

    /// <summary>
    /// 作业屏原型（<c>docs/ProtoType</c>）的静态根；<see langword="null"/> / 空 = 自动探测。
    /// <para>
    /// 解析顺序（架构方案 §3.6 / D14）：本值（相对按 exe 目录）→ <c>&lt;exe 目录&gt;\prototype</c>（含 <c>app.html</c>）
    /// → 沿目录树向上找 <c>docs/ProtoType/app.html</c>。找不到就不挂静态托管（服务照跑）。
    /// </para>
    /// </summary>
    public string? StaticRootPath { get; init; }

    /// <summary>
    /// 是否把 <c>docs/ProtoType</c> 挂成静态站点（开发期「浏览器打开就能看到闭环」用）。
    /// 生产部署可关；关掉后 <c>/app.html</c> 返回 404，API 不受影响。
    /// </summary>
    public bool ServeStaticFiles { get; init; } = true;

    /// <summary>是否放开开发期 CORS（任意来源 / 方法 / 头）。生产可按需关闭并由网关收紧。</summary>
    public bool AllowAnyOriginCors { get; init; } = true;

    /// <summary>
    /// 增量环缓冲容量（PRD 02 §2.10.4 ②：最近 300 个 <c>Revision</c> 的变更集，约 10 分钟）。
    /// <para>小于它的滞后能拿到增量；超出窗口的 <c>sinceRevision</c> 一律要求客户端全量同步。</para>
    /// </summary>
    public int RevisionWindowSize { get; init; } = Kds.Api.Realtime.RevisionJournal.DefaultCapacity;

    /// <summary>下发给屏端的轮询间隔（秒，PRD 02 §2.10.4 ⑤；客户端再乘 0.8~1.2 抖动）。</summary>
    public int PollIntervalSeconds { get; init; } = 15;

    /// <summary>
    /// 是否在宿主里跑 Outbox 轮询投递器（<c>false</c> = 只写消息不投递，测试宿主用这种模式保证确定性）。
    /// </summary>
    public bool RunOutboxPump { get; init; }

    /// <summary>Outbox 投递循环间隔（毫秒）。</summary>
    public int OutboxPumpIntervalMilliseconds { get; init; } = 1000;

    /// <summary>Outbox 每批投递条数（小批避免长事务占住 SQLite 写锁）。</summary>
    public int OutboxBatchSize { get; init; } = 50;

    // ── connection.json 连接解析状态（设计 routing-selfcheck-and-dbsetup.md §10.6 / §10.10，additive 带默认值）──

    /// <summary>连接来源（<c>Environment</c> / <c>ConnectionFile</c> / <c>Config</c> / <c>Default</c>；缺省 <c>Default</c>）。</summary>
    public string ConnectionSource { get; init; } = ConnectionSources.Default;

    /// <summary><c>connection.json</c> 读取状态（<c>None</c> / <c>Ok</c> / <c>Invalid</c> / <c>DecryptFailed</c> / <c>Unreadable</c>；缺省 <c>None</c>）。</summary>
    public string ConnectionFileStatus { get; init; } = ConnectionFileStatuses.None;

    /// <summary>解析后的 <c>connection.json</c> 绝对路径（日志/状态用；直接 <c>new KdsApiOptions</c> 时为 <see langword="null"/>）。</summary>
    public string? ConnectionFilePath { get; init; }

    /// <summary>脱敏后的文件错误原因（仅 <see cref="ConnectionFileStatus"/> ≠ Ok/None 时有值）。</summary>
    public string? ConnectionFileError { get; init; }

    /// <summary>启动日志 Warn 行（环境变量覆盖配置文件时的冲突提示；不含密码/用户名）。</summary>
    public string? ConnectionWarning { get; init; }

    /// <summary>配置键 <c>Kds:ConnectionFile</c> 原值（覆盖 <c>connection.json</c> 位置；<see langword="null"/> = 缺省 <c>&lt;DataRoot&gt;\connection.json</c>）。</summary>
    public string? ConnectionFile { get; init; }

    // ── Setup / 自检相关配置键（§10.10 增补，additive 带默认值；由各自实现卡消费）──


    /// <summary>12 项数据库检测单次超时（毫秒，<c>Kds:Setup:ProbeTimeoutMs</c>，缺省 3000）。</summary>
    public int ProbeTimeoutMs { get; init; } = 3000;

    /// <summary>打印自检 TCP 连通性单次超时（毫秒，<c>Kds:Printing:ProbeTimeoutMs</c>，缺省 1500）。</summary>
    public int PrintProbeTimeoutMs { get; init; } = 1500;

    /// <summary>打印自检连通性结果缓存（秒，<c>Kds:Printing:ProbeCacheSeconds</c>，缺省 30）。</summary>
    public int PrintProbeCacheSeconds { get; init; } = 30;

    /// <summary>打印队列积压阈值（<c>Kds:Printing:QueueBacklogThreshold</c>，缺省 50）。</summary>
    public int PrintQueueBacklogThreshold { get; init; } = 50;

    /// <summary>路由自检逐 Code 截断条数（<c>Kds:Routing:SelfCheckMaxItemsPerCode</c>，缺省 50）。</summary>
    public int RoutingSelfCheckMaxItemsPerCode { get; init; } = 50;

    /// <summary>
    /// 是否在宿主里跑打印队列后台执行器（<c>PrintDispatcher</c> + <c>PrintRetentionService</c>，设计 §8.1）：
    /// <c>false</c> = 不启动后台 claim/发送/清理循环（测试宿主用这种模式保证确定性；用例直接调单步方法）。
    /// 由配置 <c>Kds:RunPrintQueue</c> 控制（真实服务缺省开）。
    /// </summary>
    public bool RunPrintQueue { get; init; }

    /// <summary>
    /// 是否在宿主里跑「配置投影重载后路由自检自动运行」后台服务（设计 <c>stage-no-station-degradation.md</c> §3 D3 ② / §4.6）：
    /// <c>false</c> = 不启动轮询（测试宿主用这种模式保证确定性；用例直接调单步 / Runner）。
    /// 由配置 <c>Kds:RunRoutingSelfCheckWatch</c> 控制（真实服务缺省开）。
    /// </summary>
    public bool RunRoutingSelfCheckWatch { get; init; }

    /// <summary>按配置装配参数（<c>Kds:*</c> + <c>ConnectionStrings:Kds</c> + <c>connection.json</c> / <c>KDS_DB_CONNECTION</c>）。</summary>
    /// <param name="configuration">宿主配置。</param>
    /// <param name="baseDirectory">exe 目录（默认库文件 / 相对路径的锚）。</param>
    /// <param name="isWindowsService">是否由 SCM 拉起；<see langword="null"/> = 用 <see cref="WindowsServiceHelpers.IsWindowsService()"/>。</param>
    /// <param name="environment">环境变量读取器（缺省 <see cref="Environment.GetEnvironmentVariable(string)"/>；测试注入 <c>KDS_DB_CONNECTION</c> 用）。</param>
    /// <returns>宿主参数。</returns>
    /// <exception cref="InvalidOperationException">
    /// Service profile 下 <c>connection.json</c> 损坏/解密失败/不可读（§10.6 严格矩阵），
    /// 或 <c>Provider=SqlServer</c> 却无连接串（中文提示）。
    /// </exception>
    public static KdsApiOptions FromConfiguration(
        IConfiguration configuration,
        string baseDirectory,
        bool? isWindowsService = null,
        Func<string, string?>? environment = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        var windowsService = isWindowsService ?? WindowsServiceHelpers.IsWindowsService();
        var profile = KdsRuntimeProfile.ResolveProfile(configuration[KdsRuntimeProfile.RuntimeProfileKey], windowsService);
        var paths = KdsRuntimeProfile.DerivePaths(
            profile,
            baseDirectory,
            dataRoot: configuration[KdsRuntimeProfile.DataRootKey],
            databasePath: configuration["Kds:DatabasePath"],
            logsPath: configuration["Kds:LogsPath"],
            backupPath: configuration["Kds:BackupPath"],
            siteConfigPath: configuration[KdsRuntimeProfile.SiteConfigPathKey]);

        var isServiceProfile = profile == KdsRuntimeProfileKind.Service;

        // 连接解析优先级链（设计 routing-selfcheck-and-dbsetup.md §10.5）：env > connection.json > 配置 > 默认 SQLite；
        // Service profile 对坏/不可读/解密失败文件拒绝启动（§10.6），Console profile 降级走 3/4。
        var resolution = ConnectionResolver.Resolve(
            configuration,
            baseDirectory,
            paths.DataRoot,
            paths.DatabasePath,
            strict: isServiceProfile,
            environment: environment);

        var configuredStoreId = configuration["Kds:StoreId"];
        var storeId = string.IsNullOrWhiteSpace(configuredStoreId) ? DefaultStoreId : configuredStoreId.Trim();
        if (!StoreIdRules.IsValid(storeId))
        {
            throw new InvalidOperationException(
                $"Kds:StoreId 非法：'{configuredStoreId}'（要求非空且长度不超过 {StoreIdRules.ContractMaxLength}）。");
        }

        var shutdownSeconds = int.TryParse(configuration["Kds:ShutdownTimeoutSeconds"], out var parsedShutdown)
            ? parsedShutdown
            : DefaultShutdownTimeoutSeconds;

        return new KdsApiOptions
        {
            ConnectionString = resolution.ConnectionString,
            DatabaseProvider = resolution.Provider,
            ConnectionSource = resolution.Source,
            ConnectionFileStatus = resolution.FileStatus,
            ConnectionFilePath = resolution.FilePath,
            ConnectionFileError = resolution.FileError,
            ConnectionWarning = resolution.Warning,
            ConnectionFile = string.IsNullOrWhiteSpace(configuration[ConnectionResolver.ConnectionFileConfigurationKey])
                ? null
                : configuration[ConnectionResolver.ConnectionFileConfigurationKey],
            ProbeTimeoutMs = ReadInt(configuration, "Kds:Setup:ProbeTimeoutMs", defaultValue: 3000),
            PrintProbeTimeoutMs = ReadInt(configuration, "Kds:Printing:ProbeTimeoutMs", defaultValue: 1500),
            PrintProbeCacheSeconds = ReadInt(configuration, "Kds:Printing:ProbeCacheSeconds", defaultValue: 30),
            PrintQueueBacklogThreshold = ReadInt(configuration, "Kds:Printing:QueueBacklogThreshold", defaultValue: 50),
            RoutingSelfCheckMaxItemsPerCode = ReadInt(configuration, "Kds:Routing:SelfCheckMaxItemsPerCode", defaultValue: 50),
            StoreId = storeId,
            Port = int.TryParse(configuration["Kds:Port"], out var port) ? port : DefaultPort,
            ListenLoopbackOnly = ReadBool(configuration, "Kds:ListenLoopbackOnly", defaultValue: false),
            UseWindowsService = ReadBool(configuration, "Kds:UseWindowsService", defaultValue: true),
            RuntimeProfile = profile,
            DataRoot = paths.DataRoot,
            LogsPath = paths.LogsPath,
            BackupPath = paths.BackupPath,
            ArchivePath = string.IsNullOrWhiteSpace(configuration["Kds:ArchivePath"]) ? null : configuration["Kds:ArchivePath"],
            SiteConfigPath = paths.SiteConfigPath,
            I18nPackDir = string.IsNullOrWhiteSpace(configuration["Kds:I18n:PackDir"]) ? null : configuration["Kds:I18n:PackDir"],
            // 服务 profile 不预置演示订单；开发（Console）开箱有菜可划（可用站点/环境变量覆盖）
            SeedDemoOrders = ReadBool(configuration, "Kds:SeedDemoOrders", defaultValue: !isServiceProfile),
            ShutdownTimeoutSeconds = Math.Clamp(shutdownSeconds, 1, 120),
            FileLogEnabled = ReadBool(configuration, "Kds:Logging:FileEnabled", defaultValue: isServiceProfile),
            EventLogEnabled = ReadBool(configuration, "Kds:Logging:EventLogEnabled", defaultValue: isServiceProfile),
            FileSizeLimitMb = ReadInt(configuration, "Kds:Logging:FileSizeLimitMb", defaultValue: 100),
            RetentionDays = ReadInt(configuration, "Kds:Logging:RetentionDays", defaultValue: 30, minimum: 7),
            CompressAfterDays = ReadInt(configuration, "Kds:Logging:CompressAfterDays", defaultValue: 7),
            MaxTotalMb = ReadInt(configuration, "Kds:Logging:MaxTotalMb", defaultValue: 2048),
            CrashRetentionDays = ReadInt(configuration, "Kds:Logging:CrashRetentionDays", defaultValue: 90),
            ServeStaticFiles = ReadBool(configuration, "Kds:ServeStaticFiles", defaultValue: true),
            AllowAnyOriginCors = ReadBool(configuration, "Kds:AllowAnyOriginCors", defaultValue: true),
            StaticRootPath = string.IsNullOrWhiteSpace(configuration["Kds:StaticRoot"]) ? null : configuration["Kds:StaticRoot"],
            ContentRootPath = baseDirectory,
            RevisionWindowSize = int.TryParse(configuration["Kds:RevisionWindowSize"], out var window) && window > 0
                ? window
                : Kds.Api.Realtime.RevisionJournal.DefaultCapacity,
            PollIntervalSeconds = int.TryParse(configuration["Kds:PollIntervalSeconds"], out var pollSeconds) && pollSeconds > 0
                ? pollSeconds
                : 15,
            // 真实服务默认开投递器；测试宿主不读配置，直接 new KdsApiOptions 时保持关（确定性）
            RunOutboxPump = !bool.TryParse(configuration["Kds:RunOutboxPump"], out var pumpEnabled) || pumpEnabled,
            OutboxPumpIntervalMilliseconds = int.TryParse(configuration["Kds:OutboxPumpIntervalMilliseconds"], out var pumpInterval) && pumpInterval > 0
                ? pumpInterval
                : 1000,
            OutboxBatchSize = int.TryParse(configuration["Kds:OutboxBatchSize"], out var outboxBatch) && outboxBatch > 0
                ? outboxBatch
                : 50,
            // 打印队列执行器：真实服务默认开（断外网照常出单）；测试宿主直接 new KdsApiOptions 时默认关（确定性）
            RunPrintQueue = !bool.TryParse(configuration["Kds:RunPrintQueue"], out var printQueueEnabled) || printQueueEnabled,
            // 路由自检配置重载监视：真实服务默认开；测试宿主直接 new KdsApiOptions 时默认关（确定性）
            RunRoutingSelfCheckWatch = !bool.TryParse(configuration["Kds:RunRoutingSelfCheckWatch"], out var routingWatchEnabled) || routingWatchEnabled,
        };
    }

    private string? ResolveSqliteDatabaseDirectory()
    {
        if (string.Equals(DatabaseProvider, ProviderSqlServer, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(ConnectionString))
        {
            return null;
        }

        try
        {
            var dataSource = new SqliteConnectionStringBuilder(ConnectionString).DataSource;
            if (string.IsNullOrWhiteSpace(dataSource)
                || string.Equals(dataSource, ":memory:", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(dataSource));
            return string.IsNullOrWhiteSpace(directory) ? null : directory;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool ReadBool(IConfiguration configuration, string key, bool defaultValue)
        => bool.TryParse(configuration[key], out var value) ? value : defaultValue;

    private static int ReadInt(IConfiguration configuration, string key, int defaultValue, int minimum = 1)
        => int.TryParse(configuration[key], out var value) ? Math.Max(minimum, value) : defaultValue;
}
