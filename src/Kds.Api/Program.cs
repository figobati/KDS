using Kds.Api;
using Kds.Api.Configuration;
using Kds.Api.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.WindowsServices;

// KDS Master 服务入口（PRD 06 §13.8.1 v7.12 / 架构方案 §3.1.3 §3.1.5）：
// 引导配置 → 解析 RuntimeProfile/DataRoot/SiteConfigPath → 有效配置 → 装配宿主 → 初始化 → 记录监听地址 → 运行。
// 任一步失败：CrashLogger 同步写 crash 日志 → EventLog → 退出码 1（不吞异常）。
var baseDirectory = AppContext.BaseDirectory;
var isWindowsService = WindowsServiceHelpers.IsWindowsService();
var phase = "Startup";

CrashLogger.InstallGlobalHandlers();

try
{
    // 1. 引导配置：appsettings.json → KDS_* 环境变量 → 命令行（引导键只认这一层）
    var bootstrap = new ConfigurationBuilder()
        .SetBasePath(baseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .AddEnvironmentVariables(KdsApiHost.EnvironmentVariablePrefix)
        .AddCommandLine(args)
        .Build();

    var profile = KdsRuntimeProfile.ResolveProfile(bootstrap[KdsRuntimeProfile.RuntimeProfileKey], isWindowsService);
    var bootstrapPaths = KdsRuntimeProfile.DerivePaths(
        profile,
        baseDirectory,
        dataRoot: bootstrap[KdsRuntimeProfile.DataRootKey],
        siteConfigPath: bootstrap[KdsRuntimeProfile.SiteConfigPathKey]);

    // 早期崩溃路径（有效配置算出前先用引导路径；下面用 LogsPath 再校准）
    CrashLogger.Configure(bootstrapPaths.CrashPath);

    // 2. 站点配置 <DataRoot>\config\kds.json：不存在静默跳过；引导键在站点文件里无效
    var siteEntries = KdsSiteConfig.LoadFlattened(bootstrapPaths.SiteConfigPath);

    // 3. 最终有效配置：内置默认 → appsettings.json → <DataRoot>\config\kds.json → KDS_* 环境变量 → 命令行
    var configuration = new ConfigurationBuilder()
        .SetBasePath(baseDirectory)
        .AddJsonFile("appsettings.json", optional: true)
        .AddInMemoryCollection(siteEntries)
        .AddEnvironmentVariables(KdsApiHost.EnvironmentVariablePrefix)
        .AddCommandLine(args)
        .Build();

    var options = KdsApiOptions.FromConfiguration(configuration, baseDirectory, isWindowsService);
    CrashLogger.Configure(CrashLogger.ResolveCrashDirectory(options.LogsPath));

    await using var app = KdsApiHost.Build(options, configuration);

    var report = await KdsApiHost.InitializeAsync(app);

    app.Logger.LogInformation(
        "KdsMaster 就绪：provider={Provider} database={Database} migrations={Migrations} pending={Pending} seedRows={SeedRows} demoSeeded={DemoSeeded} storeId={StoreId} storeIdReboundRows={StoreIdReboundRows}",
        report.Provider,
        report.DatabasePath,
        report.AppliedMigrationCount,
        report.PendingMigrationCount,
        report.SeedInsertedRows,
        report.SeedAlreadyApplied,
        report.StoreId,
        report.StoreIdReboundRows);

    if (report.StoreIdReboundFrom is not null)
    {
        app.Logger.LogInformation(
            "StoreId 归一：'{OldStoreId}' → '{NewStoreId}'，改写 {Rows} 行",
            report.StoreIdReboundFrom,
            report.StoreId,
            report.StoreIdReboundRows);
    }

    await app.StartAsync();

    var addresses = KdsApiHost.GetAddresses(app);
    var listening = addresses.Count > 0 ? string.Join(",", addresses) : $"0.0.0.0:{options.Port}";
    app.Logger.LogInformation(
        "KdsMaster ApplicationStarted：profile={Profile} dataRoot={DataRoot} logs={Logs} backups={Backups} addresses={Addresses}",
        options.RuntimeProfile,
        options.DataRoot,
        options.LogsPath,
        options.BackupPath,
        listening);

    phase = "Run";
    await app.WaitForShutdownAsync();
    return 0;
}
catch (Exception exception)
{
    CrashLogger.Write(phase, exception);

    // 拒绝启动的中文提示（设计 §10.6：connection.json 损坏/解密失败/不可读、Provider=SqlServer 无串）：
    // ① 控制台（非服务）打 stderr，让开发者/实施当场看到人话；② 写 Windows 事件日志（服务场景主要看这里）；
    // ③ crash 日志已由 CrashLogger 写；退出码 1（不吞异常）。
    if (exception is InvalidOperationException)
    {
        try
        {
            if (!isWindowsService)
            {
                Console.Error.WriteLine($"KdsMaster 启动失败：{exception.Message}");
                Console.Error.WriteLine($"详情见崩溃日志：{CrashLogger.CrashDirectory ?? CrashLogger.ResolveCrashDirectory()}");
            }
        }
        catch (IOException)
        {
        }

        try
        {
            if (OperatingSystem.IsWindows() && phase == "Startup")
            {
                System.Diagnostics.EventLog.WriteEntry(
                    KdsApiHost.ServiceName,
                    $"KdsMaster 启动失败：{exception.Message}",
                    System.Diagnostics.EventLogEntryType.Error);
            }
        }
        catch (Exception)
        {
            // 事件日志源未注册 / 无权限：忽略（crash 日志已落盘）
        }
    }

    return 1;
}
