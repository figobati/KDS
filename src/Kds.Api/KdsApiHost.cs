namespace Kds.Api;

using System.Net;
using System.Text.Json.Serialization;
using Kds.Api.Archive;
using Kds.Api.Configuration;
using Kds.Api.Config;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.CrossDay;
using Kds.Api.Diagnostics;
using Kds.Api.Endpoints;
using Kds.Api.Health;
using Kds.Api.Hosting;
using Kds.Api.I18n;
using Kds.Api.Maintenance;
using Kds.Api.Outbox;
using Kds.Api.Printing;
using Kds.Api.Realtime;
using Kds.Api.Reporting;
using Kds.Api.Routing;
using Kds.Api.Seeding;
using Kds.Api.Services;
using Kds.Api.Setup;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Infrastructure.Archive;
using Kds.Infrastructure.I18n;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Printing;
using Kds.Infrastructure.Setup;
using Kds.Infrastructure.Voice;
using Kds.Printing.Queue;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;

/// <summary>
/// Master 宿主组合根（PRD 06 §13.8.1 v7.12：Windows 服务宿主 + Kestrel 固定端口 :5000）。
/// </summary>
/// <remarks>
/// <para>
/// <b>一条装配路径</b>：<c>Program</c> 与冒烟测试都走 <see cref="Build"/> + <see cref="InitializeAsync"/>，
/// 测试跑的就是真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子），不存在「测试里另写一套」的漂移。
/// </para>
/// <para>
/// 启动顺序：建宿主 → 建库/迁移/种子（<see cref="KdsDatabaseInitializer"/>）→ 演示订单（可关）→ 加载内存投影
/// → 开始监听。**先初始化再监听**，避免首个请求打到空投影上。
/// </para>
/// </remarks>
public static class KdsApiHost
{
    /// <summary>Windows 服务名（PRD 06 §13.8.1）。</summary>
    public const string ServiceName = "KdsMaster";

    /// <summary>
    /// 统一的环境变量前缀：<c>Program</c> 与宿主配置源共用同一个前缀，
    /// <c>Kds:*</c>（如 <c>KDS_Kds__Port</c>）与 <c>PosReceipts:*</c>（如 <c>KDS_PosReceipts__EndpointUrl</c>）一致生效。
    /// </summary>
    public const string EnvironmentVariablePrefix = "KDS_";

    /// <summary>开发期 CORS 策略名（作业屏 / 管理端页面跨域直连 Master）。</summary>
    public const string DevCorsPolicy = "KdsDevCors";

    /// <summary>按参数装配 WebApplication（不启动）。</summary>
    /// <param name="options">宿主参数。</param>
    /// <param name="configuration">有效配置（Program 传入；单参重载 = 只走宿主默认配置源，测试用）。</param>
    /// <param name="clock">Master 时钟（测试可注入固定时钟；缺省 <see cref="TimeProvider.System"/>）。</param>
    /// <returns>已注册端点、尚未监听的宿主。</returns>
    public static WebApplication Build(KdsApiOptions options, IConfiguration? configuration = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var builderOptions = new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(KdsApiHost).Assembly.GetName().Name,
            ContentRootPath = string.IsNullOrWhiteSpace(options.ContentRootPath) ? null : options.ContentRootPath,
        };

        var builder = WebApplication.CreateBuilder(builderOptions);

        // 配置源统一（OBS-3）：appsettings.json 由 CreateBuilder 按 ContentRoot 装载（最低优先级），
        // 这里补上 KDS_ 前缀环境变量覆盖（与 Program.cs 同一前缀），让 PosReceipts:* 等所有节
        // 都能用 KDS_PosReceipts__EndpointUrl 这类变量覆盖，而不是只有 Program 直接读的 Kds:* 能吃到前缀。
        builder.Configuration.AddEnvironmentVariables(EnvironmentVariablePrefix);

        // Program 传入的「最终有效配置」（内置默认 → appsettings → 站点 kds.json → KDS_* → 命令行）
        if (configuration is not null)
        {
            builder.Configuration.AddConfiguration(configuration);
        }

        if (options.UseWindowsService)
        {
            // 非 Windows / 非服务方式运行时是 no-op；服务方式启动时由 SCM 接管生命周期
            builder.Host.UseWindowsService(host => host.ServiceName = ServiceName);
        }

        // 优雅停机：15s（< SCM 默认 30s）；映射 HostOptions.ShutdownTimeout
        var shutdownSeconds = Math.Clamp(options.ShutdownTimeoutSeconds, 1, 120);
        builder.Services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(shutdownSeconds));

        // 日志：文件日志 provider（非阻塞有界 Channel；仅 FileEnabled 时装配）+ EventLog 开关
        ConfigureLogging(builder, options);

        // IPv6 双栈监听（等价 IPv6Any + DualMode）：Windows 的 localhost 优先解析成 ::1，
        // 只绑 IPAddress.Any（IPv4）会让 http://localhost:5000 连不上；ListenAnyIP 同时接受 IPv4 + IPv6。
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            // ListenLoopbackOnly=true：只绑 IPv4 回环（127.0.0.1），测试/本机调试用——Windows 防火墙不弹授权；
            // 缺省 false：ListenAnyIP（IPv6 双栈 AnyIP，生产 LAN 可达）。
            if (options.ListenLoopbackOnly)
            {
                kestrel.Listen(IPAddress.Loopback, options.Port);
            }
            else
            {
                kestrel.ListenAnyIP(options.Port);
            }
        });

        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<TimeProvider>(clock ?? TimeProvider.System);
        // 语言包共享单例（设计 routing-selfcheck-and-dbsetup.md §7.2 / C12 / D11）：AdminReportService 与 I18nSelfCheckService 共用
        builder.Services.AddSingleton(services => new LanguagePackCatalog(services.GetRequiredService<KdsApiOptions>().I18nPackDir));
        builder.Services.AddSingleton<I18nSelfCheckCache>();
        builder.Services.AddScoped<I18nSelfCheckService>();
        builder.Services.AddDbContext<KdsDbContext>(db => ConfigureProvider(db, options));

        // 开发期 CORS：浏览器里的作业屏 / 管理端页面可能不在 Master 同源（file:// 或另一端口）。
        // 只放开「任意来源 / 方法 / 头」，不带凭据（AllowCredentials 与 AllowAnyOrigin 互斥）。
        if (options.AllowAnyOriginCors)
        {
            builder.Services.AddCors(cors => cors.AddPolicy(
                DevCorsPolicy,
                policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));
        }

        // 内存投影是单例：屏幕查询与划单判定都只读它（红线 1：热路径 0 查库）
        builder.Services.AddSingleton<MasterSnapshot>();
        builder.Services.AddSingleton<DisplayQueryService>();
        builder.Services.AddSingleton<AdminQueryService>();
        builder.Services.AddSingleton<TerminalConfigService>();
        // 路由自检（设计 routing-selfcheck §3.5 / §3.6）：RoutingCache 单例（按 ConfigRevision 懒重建 + 单飞）；
        // 组装器与自检服务 scoped（与请求同一个 KdsDbContext，仅重建时 2 条批量读）。
        builder.Services.AddSingleton<RoutingCache>();
        builder.Services.AddScoped<RoutingSnapshotBuilder>();
        builder.Services.AddScoped<RoutingSelfCheckService>();
        // 路由自检自动运行 + 留痕（设计 stage-no-station-degradation.md §3 D3 / §4.6）：
        // 启动钩子在 InitializeAsync 跑（Remark="startup"）；配置投影重载后由后台服务 debounce 1.5s 合并跑（Remark="config"，RunRoutingSelfCheckWatch 控制）
        builder.Services.AddSingleton<RoutingSelfCheckRunner>();
        if (options.RunRoutingSelfCheckWatch)
        {
            builder.Services.AddSingleton<RoutingSelfCheckWatchService>();
            builder.Services.AddHostedService(services => services.GetRequiredService<RoutingSelfCheckWatchService>());
        }
        // 路由追溯 / 矩阵 / 导出（设计 §4 / §5；scoped：只读快照 + 在线态，不持 DbContext）
        builder.Services.AddScoped<RoutingQueryService>();

        // 实时同步三件套（PRD 02 §2.10 / 08 §10.5 / 07 §9.14）：
        // 环缓冲 + 增量推送服务 + Outbox 投递器。全是单例，全程吃内存投影（0 查库）。
        builder.Services.AddSingleton(_ => new RevisionJournal(options.RevisionWindowSize));
        builder.Services.AddSingleton<TerminalSyncService>();

        // 终端在线状态（只来自 SignalR 连接，内存计数；Hub 写、AdminQueryService 读，故必须单例）
        builder.Services.AddSingleton<TerminalPresenceService>();

        builder.Services.AddSignalR().AddJsonProtocol(json =>
        {
            // PRD 06 §10：JSON 序列化强制 PascalCase（默认 camelCase 会让屏端字段名与 REST 不一致）
            json.PayloadSerializerOptions.PropertyNamingPolicy = null;
            json.PayloadSerializerOptions.DictionaryKeyPolicy = null;
            json.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        // POS 能力位（设计 sold-out-void §9.3 / D9）：绑定 Kds:Pos:Capabilities，V1 默认全开，仅显式 false 降级
        builder.Services.Configure<PosCapabilities>(builder.Configuration.GetSection("Kds:Pos:Capabilities"));

        // 配了 PosReceipts:EndpointUrl 走真实 HTTP 投递，否则回退日志占位（装配逻辑见 Outbox/OutboxServiceCollectionExtensions.cs）
        builder.Services.AddOutboxDelivery(builder.Configuration);
        builder.Services.AddSingleton<OutboxPump>();
        if (options.RunOutboxPump)
        {
            builder.Services.AddHostedService<OutboxPumpService>();
        }

        builder.Services.AddScoped<CompletedQueryService>();
        builder.Services.AddScoped<LineCommandService>();
        builder.Services.AddScoped<AdminCommandService>();
        builder.Services.AddScoped<AdminOutboxService>();
        // 跨日未完成（设计 archive-businessday-logs §9）：扫描/三策略（P0 钩子）+ 清单查询 + 恢复
        builder.Services.AddScoped<CrossDayScanService>();
        builder.Services.AddScoped<IBusinessDaySwitchHook>(services => services.GetRequiredService<CrossDayScanService>());
        builder.Services.AddScoped<CrossDayQueryService>();
        builder.Services.AddScoped<CrossDayResumeService>();
        // 管理端沽清审批流（设计 sold-out-void §5.1–§5.4：列表读 / Approve / Release）
        builder.Services.AddScoped<SoldOutAdminService>();
        builder.Services.AddScoped<AdminOverviewService>();
        // 报表快照（设计 reporting.md §8.1）：IMemoryCache + 5 分钟 TTL slot，Summary/Details 子键挂 slot。
        // 缓存到期时钟绑定 Master TimeProvider（B45：测试推固定时钟 5 分钟 → slot 与子键一同到期）。
        builder.Services.AddMemoryCache();
        builder.Services.AddSingleton<IMemoryCache>(services =>
            ReportSnapshotStore.CreateCache(services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton<ReportSnapshotStore>();
        // 聚合报表端点业务（设计 reporting.md §6 / §7：Summary + Details/CSV；T2 读时补齐 / 今日实时 / 对比 / 榜单时段餐段）
        builder.Services.AddScoped<AdminReportService>();
        // 明细数据源（§9 抽象；Main 主库 + Archive 归档卷段：设计 archive-businessday-logs.md §7.1）
        builder.Services.AddScoped<MainReportDetailSource>();
        builder.Services.AddScoped<IReportDetailDataSource>(services => services.GetRequiredService<MainReportDetailSource>());
        builder.Services.AddScoped<ArchiveReportDetailSource>();
        builder.Services.AddScoped<IReportDetailDataSource>(services => services.GetRequiredService<ArchiveReportDetailSource>());
        builder.Services.AddScoped<AuthService>();
        builder.Services.AddScoped<PosEventService>();

        // 打印子系统入队侧（设计 §9.1 / §D10）：IPrintTaskSink（scoped，与划单写事务同一个 KdsDbContext）
        builder.Services.AddKdsPrinting();
        // 打印自检（设计 routing-selfcheck-and-dbsetup.md §6.1–§6.5）：TCP 探测缓存单例（30s）+ 只读自检服务 scoped
        builder.Services.AddSingleton<PrinterProbeCache>();
        builder.Services.AddScoped<PrintSelfCheckService>();

        // 屏端播放通道适配器（设计 voice-screen-playback §4.6 S5/S6）：在线口径 = TerminalPresenceService；VoicePlay 只推目标屏组
        builder.Services.AddSingleton<IVoiceScreenPresence, HubVoiceScreenPresence>();
        builder.Services.AddSingleton<IVoicePlayPublisher, HubVoicePlayPublisher>();
        // 语音叫号（设计 voice-call.md §3.2）：Console/LocalSapi 提供者 + Registry + 有界队列 + 单消费者派发 + 自检
        builder.Services.AddKdsVoice(builder.Configuration);
        // 语音叫号手动叫号服务（设计 voice-call.md §5.1）：冷却带锁 + 两阶段写 CallLog（scoped，与请求同 DbContext）
        builder.Services.AddScoped<CallService>();
        // 语音模板管理端服务（设计 voice-call.md §6）：矩阵 / 保存 / 恢复默认 / 试播 / 回滚 / 历史 / 叫号记录（scoped，与请求同 DbContext）
        builder.Services.AddScoped<VoiceTemplateAdminService>();
        // 屏端播放端点服务（设计 voice-screen-playback §4.8 / §4.9）：拉音频 + 回执（scoped，与请求同 DbContext）
        builder.Services.AddScoped<VoicePlaybackService>();

        // 打印子系统端点侧（设计 §9.5–§9.8）：在线探针内存态 / 渲染字节 LRU / 样例快照 / 配置·任务·执行端服务
        builder.Services.AddSingleton<PrintPrinterHealth>();
        builder.Services.AddSingleton(_ => new PrintPayloadCache());
        builder.Services.AddSingleton<PrintSampleSnapshots>();
        builder.Services.AddScoped<PrintConfigService>();
        builder.Services.AddScoped<PrintAdminJobService>();
        builder.Services.AddScoped<PrintTerminalService>();
        builder.Services.AddSingleton<PrintPrinterMonitor>();

        if (options.RunPrintQueue)
        {
            // 打印队列执行器（设计 §8.1 MasterDirect）：后台 claim → 渲染 → TCP 9100 发送 → 回执 + 每 15s sweep + 60 天清理
            builder.Services.AddHostedService(services => services.GetRequiredService<PrintDispatcher>());
            builder.Services.AddHostedService(services => services.GetRequiredService<PrintRetentionService>());
            builder.Services.AddHostedService(services => services.GetRequiredService<PrintPrinterMonitor>());
        }

        // 出站心跳后台任务（OBS-2）：定时入队 Heartbeat，按 Kds:HeartbeatIntervalSeconds 周期（缺省 60s）
        builder.Services.AddSingleton<HeartbeatHostedService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<HeartbeatHostedService>());

        // 沽清定时恢复 / 跨营业日失效（设计 sold-out-void §8.3 / D5）：每拍扫描到点恢复 / 跨日失效，周期 Kds:SoldOut:ExpiryScanSeconds（缺省 60s）
        builder.Services.AddSingleton<SoldOutExpiryHostedService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<SoldOutExpiryHostedService>());

        // 报表 L3 聚合（设计 reporting.md §4.1 / §4.3）：脏营业日登记（singleton）+ 聚合落库（scoped）+ 定时调度（每 60s 一拍）
        builder.Services.AddSingleton<ReportDirtyTracker>();
        builder.Services.AddScoped<ReportAggregator>();
        builder.Services.AddSingleton<ReportAggregationHostedService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<ReportAggregationHostedService>());

        // 归档卷存储 + MOVE Phase A / Phase B（设计 archive-businessday-logs.md §4–§5）+ 封卷 / 巡检 / selfcheck（§6 / §10.6）：
        // 卷存储按宿主参数解析卷根（{主库目录}/archive）建 SqliteArchiveStore；VACUUM 按 Kds:Archive:VacuumOnSeal（缺省 true，Q12）；
        // 维护宿主调度属卡 6（本处只注册服务）。
        builder.Services.AddSingleton(services => ArchivePaths.Resolve(services.GetRequiredService<KdsApiOptions>()));
        builder.Services.AddSingleton<IArchiveStore>(services =>
        {
            var apiOptions = services.GetRequiredService<KdsApiOptions>();
            var archivePaths = services.GetRequiredService<ArchivePaths>();
            var configuration = services.GetRequiredService<IConfiguration>();
            var vacuumOnSeal = !bool.TryParse(configuration[ArchiveSealService.VacuumOnSealConfigurationKey], out var configured) || configured;
            // 卡 11 provider 选实现：Sqlite → SqliteArchiveStore（卷文件）；SqlServer → SqlServerArchiveStore（同实例独立归档库）。
            return ArchiveStoreFactory.Create(apiOptions.DatabaseProvider, archivePaths.RootPath, apiOptions.ConnectionString, vacuumOnSeal);
        });
        builder.Services.AddSingleton<ArchiveRuntimeState>();
        builder.Services.AddScoped<ArchiveMoveService>();
        builder.Services.AddScoped<ArchiveHeaderSweepService>();
        builder.Services.AddScoped<ArchiveSealService>();
        builder.Services.AddScoped<ArchiveSelfCheckService>();
        // 归档只读查询三端点（卡 4：List/Query/Export；只读会话每卷 1 条 Mode=ReadOnly 连接、用完即关）
        builder.Services.AddScoped<ArchiveQueryService>();
        builder.Services.AddScoped<ArchiveExportService>();
        builder.Services.AddSingleton(_ => Kds.Api.Validation.InboundSchemaValidator.Load());

        // 统一维护宿主（设计 archive-businessday-logs §8.2）：营业日切换 P0 + 日志保留 P1 + DB 维护 P6 + 维护记录 P7
        builder.Services.AddSingleton<MaintenanceState>();
        builder.Services.AddScoped<MaintenanceService>();
        builder.Services.AddScoped<MaintenanceSelfCheckService>();
        // 统一健康检查聚合器（设计 docs/Design/routing-selfcheck-and-dbsetup.md §8.2）：端点 Health/SelfCheck 与
        // 诊断包 health.json 的唯一实现（scoped，与请求同 KdsDbContext）
        builder.Services.AddScoped<HealthSelfCheckAggregator>();
        // 健康自检 CSV 报告（设计 §8.4 / 卡7）：同源聚合器 + 留痕 OperationLog(Action="SelfCheckReport")
        builder.Services.AddScoped<HealthReportService>();
        // 配置快照导出（设计 §9.2 / 卡12）：只读导出，不写 OperationLog；导入本期不做（Q9）
        builder.Services.AddScoped<ConfigSnapshotService>();
        // 管理端日志 / 诊断包 / 数据库状态（设计 archive-businessday-logs §10.1 / §10.3 / §10.5）
        builder.Services.AddScoped<AdminLogsService>();
        builder.Services.AddScoped<DbStatusService>();
        builder.Services.AddScoped<DiagnosticsPackageService>();
        // 数据库 12 项只读检测（设计 routing-selfcheck-and-dbsetup.md §11.3 / §11.6）：POST /api/Admin/Setup/TestDb 与 Kds.DbSetup 共用同一份检测代码
        builder.Services.AddScoped<DbProbeService>();
        builder.Services.AddSingleton<MaintenanceHostedService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<MaintenanceHostedService>());

        if (options.FileLogEnabled)
        {
            // 日志清理后台任务：仅启动后首跑一次（周期保留已并入 MaintenanceHostedService P1）
            builder.Services.AddHostedService<KdsLogMaintenanceService>();
        }

        // 载荷格式错也要走 §10.6 错误信封：让 RequestDelegateFactory 抛 BadHttpRequestException，
        // 由 MapApiExceptionsAsync 统一翻成 VALIDATION_FAILED（否则 Kestrel 只回 400 空体，客户端拿不到错误码）
        builder.Services.Configure<RouteHandlerOptions>(routing => routing.ThrowOnBadRequest = true);

        // JSON 契约：属性名 PascalCase（PRD §1.5 强制），枚举走 PascalCase 文本（Stage/StageStatus 口径）
        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNamingPolicy = null;
            json.SerializerOptions.DictionaryKeyPolicy = null;
            json.SerializerOptions.PropertyNameCaseInsensitive = true;
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        var app = builder.Build();

        // 连接解析结论落启动日志（设计 routing-selfcheck-and-dbsetup.md §10.6 / §10.9）：
        // 只打 provider/source/fileStatus/路径与脱敏原因；不打印连接串/密码/用户名。
        LogConnectionConfiguration(app.Logger, options);

        app.Use(MapApiExceptionsAsync);

        // WebSocket 升级中间件：SignalR 的 WebSocket 传输依赖它（缺了会退化成 404/400，屏端永远连不上）
        app.UseWebSockets();

        // Hub 接入闸门：terminalId / deviceKey 在握手阶段就拒（PRD 08 §10.5），
        // 不能等 101 升级完再 Context.Abort()——那样屏端只看到「连上又被踢」，无法区分鉴权失败
        app.UseKdsHubAccess();

        // 顺序：CORS 在最外层（预检不被后面任何中间件吃掉）→ 原型静态站点 → API 端点
        if (options.AllowAnyOriginCors)
        {
            app.UseCors(DevCorsPolicy);
        }

        // 权限门禁（方案 §3.7）：在 CORS 之后、端点之前；UseRouting 由 WebApplication 置于管道最前
        app.UseMiddleware<AdminAuthMiddleware>();

        // 作业屏原型托管（docs/ProtoType 或发布目录 prototype）：浏览器 http://localhost:5000/app.html 直接打开
        app.MapPrototypeSite(options);

        app.MapKdsApi();
        app.MapVoicePlaybackEndpoints();
        app.MapAdminOutboxEndpoints();
        app.MapAdminArchiveEndpoints();
        app.MapAdminDiagnosticsEndpoints();
        app.MapI18nEndpoints();
        app.MapRoutingEndpoints();
        app.MapHealthEndpoints();
        app.MapConfigEndpoints();
        app.MapAuthEndpoints();
        app.MapSetupEndpoints();

        // 打印自检（设计 routing-selfcheck-and-dbsetup.md §6.5）：Success(Item) 信封；只读、RequireAdminSession
        app.MapGet(
            "/api/Admin/Print/SelfCheck",
            async (bool? probe, PrintSelfCheckService service, CancellationToken cancellationToken) =>
            {
                var result = await service.CheckAsync(probe ?? true, cancellationToken).ConfigureAwait(false);
                return TypedResults.Json(
                    new AdminWriteResponse<PrintSelfCheckResponse>("OK", result),
                    statusCode: StatusCodes.Status200OK);
            }).RequireAdminSession();

        PrintEndpoints.MapPrintEndpoints(app);

        // 终端实时推送 Hub（PRD 08 §10.5：/hub/KdsHub?terminalId=...&deviceKey=...）
        app.MapHub<KdsHub>(KdsHub.Path);

        // 优雅停机日志（§3.1.5）：ApplicationStopping → Kestrel 停收 → HostedService 取消 → ApplicationStopped
        app.Lifetime.ApplicationStopping.Register(() =>
        {
            try
            {
                app.Logger.LogInformation("KdsMaster ApplicationStopping：开始优雅停机（ShutdownTimeout={Timeout}s）", shutdownSeconds);
            }
            catch (Exception)
            {
            }
        });

        app.Lifetime.ApplicationStopped.Register(() =>
        {
            try
            {
                app.Logger.LogInformation("KdsMaster ApplicationStopped：停机完成");
            }
            catch (Exception)
            {
            }
        });

        return app;
    }

    /// <summary>建库 + 迁移 + 种子 + 演示订单 + 加载内存投影（幂等，可重复调用）。</summary>
    /// <param name="app">已装配的宿主。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>数据库初始化报告。</returns>
    public static async Task<DatabaseInitializationReport> InitializeAsync(
        WebApplication app,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(app);

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
        var options = app.Services.GetRequiredService<KdsApiOptions>();
        var report = await new KdsDatabaseInitializer(db, options.StoreId).InitializeAsync(cancellationToken).ConfigureAwait(false);

        var now = DateTimeOffset.Now;

        if (options.SeedDemoOrders)
        {
            var demoLines = await DemoOrderSeeder.SeedAsync(db, now, cancellationToken).ConfigureAwait(false);
            app.Logger.LogInformation("演示订单种子：本次写入 {Lines} 行（0 = 已存在）", demoLines);
        }

        var snapshot = app.Services.GetRequiredService<MasterSnapshot>();
        snapshot.Load(await SnapshotLoader.LoadAsync(db, now, cancellationToken).ConfigureAwait(false));

        // 整体加载后重置 Revision 环缓冲基线：早于此刻的 sinceRevision 一律让客户端全量（PRD 02 §2.10.4 ②）
        app.Services.GetRequiredService<RevisionJournal>().Reset(snapshot.Revision);

        // 语言包自检启动钩子（设计 routing-selfcheck-and-dbsetup.md §7.3）：跑 1 次写 OperationLog(Action="I18nSelfCheck")；
        // 只告警不阻塞启动——任何异常（含读文件 / 写库失败）只记日志，不阻止宿主继续启动
        try
        {
            var i18nSelfCheck = scope.ServiceProvider.GetRequiredService<I18nSelfCheckService>();
            var i18nReport = await i18nSelfCheck.RunAsync(recordLog: true, cancellationToken).ConfigureAwait(false);
            app.Logger.LogInformation(
                "语言包自检（启动）：Errors={Errors} Warnings={Warnings} Infos={Infos}",
                i18nReport.Summary.Errors,
                i18nReport.Summary.Warnings,
                i18nReport.Summary.Infos);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            app.Logger.LogWarning(exception, "语言包自检启动执行失败（不影响启动）");
        }

        // 路由自检启动钩子（设计 stage-no-station-degradation.md §3 D3 / §4.6 触发 1）：首次投影加载完成后异步跑 1 次，
        // 写 OperationLog(Action="RoutingSelfCheck", Remark="startup")；异常只告警、绝不抛出、不阻塞启动
        try
        {
            var routingRunner = app.Services.GetRequiredService<RoutingSelfCheckRunner>();
            var routingReport = await routingRunner.RunAsync(RoutingSelfCheckRunner.RemarkStartup, cancellationToken).ConfigureAwait(false);
            if (routingReport is not null)
            {
                app.Logger.LogInformation(
                    "路由自检（启动）：Errors={Errors} Warnings={Warnings} Infos={Infos}",
                    routingReport.Summary.Errors,
                    routingReport.Summary.Warnings,
                    routingReport.Summary.Infos);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            app.Logger.LogWarning(exception, "路由自检启动执行失败（不影响启动）");
        }

        return report;
    }

    /// <summary>宿主实际监听的地址（端口 0 时由内核分配，测试用）。</summary>
    /// <param name="app">已启动的宿主。</param>
    /// <returns>地址列表（形如 <c>http://0.0.0.0:5000</c>）。</returns>
    public static IReadOnlyList<string> GetAddresses(WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var feature = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        return feature is null ? [] : [.. feature.Addresses];
    }

    private static void ConfigureLogging(WebApplicationBuilder builder, KdsApiOptions options)
    {
        // 文件日志 provider（非阻塞 Channel + 单写线程；崩溃日志 CrashLogger 独立于本开关）
        if (options.FileLogEnabled)
        {
            var logOptions = KdsFileLoggerOptions.FromApiOptions(options);
            builder.Logging.AddProvider(new KdsFileLoggerProvider(logOptions));
        }

        // EventLog：服务模式默认开 / 控制台默认关；只存在一个 source=KdsMaster 的 provider，不重复注册
        var hasEventLogProvider = builder.Services.Any(descriptor =>
            descriptor.ServiceType == typeof(ILoggerProvider)
            && (descriptor.ImplementationType == typeof(EventLogLoggerProvider)
                || descriptor.ImplementationInstance is EventLogLoggerProvider));

        if (!options.EventLogEnabled)
        {
            for (var index = builder.Services.Count - 1; index >= 0; index--)
            {
                var descriptor = builder.Services[index];
                if (descriptor.ServiceType == typeof(ILoggerProvider)
                    && descriptor.ImplementationType == typeof(EventLogLoggerProvider))
                {
                    builder.Services.RemoveAt(index);
                }
            }

            return;
        }

        if (hasEventLogProvider || !OperatingSystem.IsWindows())
        {
            return;
        }

        builder.Logging.AddEventLog(settings =>
        {
            if (OperatingSystem.IsWindows())
            {
                settings.SourceName = ServiceName;
                settings.LogName = "Application";
            }
        });
    }

    private static void ConfigureProvider(DbContextOptionsBuilder db, KdsApiOptions options)
    {
        if (string.Equals(options.DatabaseProvider, KdsApiOptions.ProviderSqlServer, StringComparison.OrdinalIgnoreCase))
        {
            db.UseSqlServer(options.ConnectionString);
            return;
        }

        db.UseSqlite(options.ConnectionString);
    }

    /// <summary>
    /// 启动日志三行（§10.6 / §10.9）：
    /// ① Info 连接摘要（provider/source/fileStatus/file，不含连接串）；
    /// ② Warn 环境变量覆盖配置文件（<see cref="KdsApiOptions.ConnectionWarning"/>，不含用户名/密码）；
    /// ③ Error 忽略损坏的 connection.json 并回落 SQLite（带文件路径 + 脱敏原因；Console 降级路径）。
    /// </summary>
    private static void LogConnectionConfiguration(ILogger logger, KdsApiOptions options)
    {
        logger.LogInformation(
            "数据库连接配置：provider={Provider} source={Source} fileStatus={FileStatus} file={File}",
            options.DatabaseProvider,
            options.ConnectionSource,
            options.ConnectionFileStatus,
            options.ConnectionFilePath ?? "(none)");

        if (!string.IsNullOrWhiteSpace(options.ConnectionWarning))
        {
            logger.LogWarning("{Warning}", options.ConnectionWarning);
        }

        var degraded = !string.Equals(options.ConnectionSource, ConnectionSources.Environment, StringComparison.Ordinal)
            && options.ConnectionFileStatus is ConnectionFileStatuses.Invalid
                or ConnectionFileStatuses.DecryptFailed
                or ConnectionFileStatuses.Unreadable;
        if (degraded)
        {
            logger.LogError(
                "已忽略损坏的 connection.json，使用临时 SQLite 默认库：{Error}（文件：{Path}）",
                options.ConnectionFileError ?? options.ConnectionFileStatus,
                options.ConnectionFilePath ?? "(none)");
        }
    }

    /// <summary>端点兜底：业务失败一律走错误信封（E3），这里只兜「请求格式错」与「程序错」。</summary>
    private static async Task MapApiExceptionsAsync(HttpContext context, RequestDelegate next)
    {
        try
        {
            await next(context).ConfigureAwait(false);
        }
        catch (BadHttpRequestException exception)
        {
            if (context.Response.HasStarted)
            {
                throw;
            }

            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response
                .WriteAsJsonAsync(ApiError.From(ErrorCode.ValidationFailed, exception.Message))
                .ConfigureAwait(false);
        }
        catch (Exception exception) when (!context.Response.HasStarted)
        {
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Kds.Api.Unhandled");
            logger.LogError(exception, "未处理异常：{Method} {Path}", context.Request.Method, context.Request.Path);

            context.Response.Clear();
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            await context.Response
                .WriteAsJsonAsync(ApiError.From(ErrorCode.InternalError))
                .ConfigureAwait(false);
        }
    }
}
