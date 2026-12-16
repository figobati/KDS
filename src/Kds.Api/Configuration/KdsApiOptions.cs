namespace Kds.Api.Configuration;

using Kds.Infrastructure.Seed;
using Microsoft.Extensions.Configuration;

/// <summary>
/// Kds.Api 宿主参数（PRD 06 §13.8.1 v7.12：Master = Windows 服务宿主 + Kestrel 固定端口 :5000）。
/// </summary>
/// <remarks>
/// 组合根只认这一份参数：<c>Program</c> 从 <c>appsettings.json</c> / 环境变量装配，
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

    /// <summary>门店唯一标识（<c>Kds:StoreId</c>，写入 <c>StoreConfig.StoreId</c>；任意非空字符串，长度 ≤32）。</summary>
    public string StoreId { get; init; } = DefaultStoreId;

    /// <summary>数据库连接串（SQLite 为 <c>Data Source=...</c>）。</summary>
    public required string ConnectionString { get; init; }

    /// <summary>EF Core provider（<c>Sqlite</c> / <c>SqlServer</c>）。</summary>
    public string DatabaseProvider { get; init; } = ProviderSqlite;

    /// <summary>Kestrel 监听端口，绑定 <c>0.0.0.0</c>；<c>0</c> = 由内核分配（测试用）。</summary>
    public int Port { get; init; } = DefaultPort;

    /// <summary>是否挂 Windows 服务宿主（<c>UseWindowsService</c>）；非 Windows / 测试可关。</summary>
    public bool UseWindowsService { get; init; } = true;

    /// <summary>
    /// 启动时是否写入演示订单（最小可协作用：让作业屏一启动就有菜品、划单/撤单能跑通）。
    /// <para>
    /// Infrastructure 的 <c>SeedData</c> 只建门店配置 / 主数据（无订单行），
    /// 而 <c>ActiveItems</c> 的语义是「订单明细行」；故演示订单由 Api 侧的
    /// <c>DemoOrderSeeder</c> 按种子菜品生成（幂等，按 <c>PosOrderNo</c> 判存在）。
    /// </para>
    /// </summary>
    public bool SeedDemoOrders { get; init; } = true;

    /// <summary>静态文件 / appsettings 的根目录；<see langword="null"/> = 用宿主默认值。</summary>
    public string? ContentRootPath { get; init; }

    /// <summary>
    /// 作业屏原型（<c>docs/ProtoType</c>）的静态根；<see langword="null"/> / 空 = 自动探测。
    /// <para>
    /// 自动探测顺序：本值 → <see cref="ContentRootPath"/> 逐级向上找 <c>docs/ProtoType/app.html</c>
    /// → <see cref="AppContext.BaseDirectory"/> 同上 → 进程当前目录同上。找不到就不挂静态托管（服务照跑）。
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

    /// <summary>按配置装配参数（<c>Kds:*</c> + <c>ConnectionStrings:Kds</c>）。</summary>
    /// <param name="configuration">宿主配置。</param>
    /// <param name="baseDirectory">默认库文件的落地目录（通常 <see cref="AppContext.BaseDirectory"/>）。</param>
    /// <returns>宿主参数。</returns>
    public static KdsApiOptions FromConfiguration(IConfiguration configuration, string baseDirectory)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);

        var provider = configuration["Kds:Provider"] ?? ProviderSqlite;
        var configured = configuration.GetConnectionString("Kds") ?? configuration["Kds:ConnectionString"];
        var connectionString = string.IsNullOrWhiteSpace(configured)
            ? BuildDefaultConnectionString(provider, configuration["Kds:DatabasePath"], baseDirectory)
            : configured;

        var configuredStoreId = configuration["Kds:StoreId"];
        var storeId = string.IsNullOrWhiteSpace(configuredStoreId) ? DefaultStoreId : configuredStoreId.Trim();
        if (!StoreIdRules.IsValid(storeId))
        {
            throw new InvalidOperationException(
                $"Kds:StoreId 非法：'{configuredStoreId}'（要求非空且长度不超过 {StoreIdRules.ContractMaxLength}）。");
        }

        return new KdsApiOptions
        {
            ConnectionString = connectionString,
            DatabaseProvider = provider,
            StoreId = storeId,
            Port = int.TryParse(configuration["Kds:Port"], out var port) ? port : DefaultPort,
            UseWindowsService = !bool.TryParse(configuration["Kds:UseWindowsService"], out var windowsService) || windowsService,
            SeedDemoOrders = !bool.TryParse(configuration["Kds:SeedDemoOrders"], out var seedDemo) || seedDemo,
            ServeStaticFiles = !bool.TryParse(configuration["Kds:ServeStaticFiles"], out var staticFiles) || staticFiles,
            AllowAnyOriginCors = !bool.TryParse(configuration["Kds:AllowAnyOriginCors"], out var cors) || cors,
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
        };
    }

    private static string BuildDefaultConnectionString(string provider, string? databasePath, string baseDirectory)
    {
        if (string.Equals(provider, ProviderSqlServer, StringComparison.OrdinalIgnoreCase))
        {
            // SQL Server 不自动建库（PRD §13.10.2 图形化向导）；连接串必须由管理端配置提供
            throw new InvalidOperationException(
                "Kds:Provider=SqlServer 时必须提供 ConnectionStrings:Kds（SQL Server 建库走管理端向导，PRD §13.10.2）。");
        }

        var relative = string.IsNullOrWhiteSpace(databasePath) ? Path.Combine("data", "kds.db") : databasePath;
        var fullPath = Path.IsPathRooted(relative) ? relative : Path.Combine(baseDirectory, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        return $"Data Source={fullPath}";
    }
}
