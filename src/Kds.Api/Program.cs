using Kds.Api;
using Kds.Api.Configuration;

// KDS Master 服务入口（PRD 06 §13.8.1 v7.12）：Windows 服务宿主 + Kestrel 固定端口。
// 顺序：读配置 → 装配宿主 → 建库/迁移/种子/投影 → 开始监听。
var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true)
    .AddEnvironmentVariables(KdsApiHost.EnvironmentVariablePrefix)
    .AddCommandLine(args)
    .Build();

var options = KdsApiOptions.FromConfiguration(configuration, AppContext.BaseDirectory);
var app = KdsApiHost.Build(options);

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

await app.RunAsync();
