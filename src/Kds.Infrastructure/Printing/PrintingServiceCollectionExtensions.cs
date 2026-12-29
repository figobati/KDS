namespace Kds.Infrastructure.Printing;

using Kds.Core.Ports;
using Kds.Printing.Delivery;
using Kds.Printing.Fonts;
using Kds.Printing.Layout;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>打印子系统基础设施装配（<c>IPrintTaskSink</c> + 队列执行器 + 60 天清理 + 任务工厂 / 快照裁剪 / 字体解析）。</summary>
public static class PrintingServiceCollectionExtensions
{
    /// <summary>
    /// 注册打印子系统（设计 §9.1 / §8.1）：
    /// 入队侧 <c>IPrintTaskSink</c>（scoped，依赖 scoped 的 <c>KdsDbContext</c>）
    /// + <see cref="PrintJobFactory"/> / <see cref="PrintSnapshotBuilder"/> / <see cref="FontResolver"/>（单例）；
    /// 执行侧 <see cref="IPrintQueueConnectionFactory"/> / <see cref="IPrintQueueStore"/> / <see cref="PrintJobRenderer"/> /
    /// <see cref="IPrintPayloadSender"/> / <see cref="PrintDispatcher"/> / <see cref="PrintRetentionService"/>（单例）。
    /// <para>
    /// 宿主需已注册 <c>KdsDbContext</c>、<see cref="TimeProvider"/> 与日志（<c>KdsApiHost</c> 均已注册）。
    /// 后台循环由宿主按开关挂载（<c>KdsApiHost</c>：<c>Kds:RunPrintQueue</c> → <c>AddHostedService</c>）。
    /// </para>
    /// </summary>
    /// <param name="services">服务容器。</param>
    public static IServiceCollection AddKdsPrinting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // ── 入队侧（划单写事务内） ───────────────────────────────────────────────
        services.AddSingleton(_ => FontResolver.Default);
        services.AddSingleton<PrintSnapshotBuilder>();
        services.AddSingleton<PrintJobFactory>();
        services.AddScoped<IPrintTaskSink, PrintTaskSink>();

        // ── 队列执行侧（MasterDirect，设计 §8.1） ────────────────────────────────
        services.AddSingleton<IPrintQueueConnectionFactory, PrintQueueConnectionFactory>();
        services.AddSingleton<PrintQueueStore>();
        services.AddSingleton<IPrintQueueStore>(sp => sp.GetRequiredService<PrintQueueStore>());
        services.AddSingleton(sp => new PrintJobRenderer(
            sp.GetRequiredService<FontResolver>(),
            PrintLanguagePacks.Embedded));
        services.AddSingleton<IPrintPayloadSender>(_ => new Tcp9100Sender());
        services.AddSingleton(sp => new PrintDispatcher(
            sp.GetRequiredService<IPrintQueueStore>(),
            sp.GetRequiredService<PrintJobRenderer>(),
            sp.GetRequiredService<IPrintPayloadSender>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PrintDispatcher>>()));
        services.AddSingleton(sp => new PrintRetentionService(
            sp.GetRequiredService<IPrintQueueStore>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<PrintRetentionService>>()));
        return services;
    }
}
