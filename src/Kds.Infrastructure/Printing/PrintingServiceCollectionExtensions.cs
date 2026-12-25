namespace Kds.Infrastructure.Printing;

using Kds.Core.Ports;
using Kds.Printing.Fonts;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;
using Microsoft.Extensions.DependencyInjection;

/// <summary>打印子系统基础设施装配（<c>IPrintTaskSink</c> 实现 + 任务工厂 / 快照裁剪 / 字体解析）。</summary>
public static class PrintingServiceCollectionExtensions
{
    /// <summary>
    /// 注册打印任务入队侧（设计 §9.1）：<c>IPrintTaskSink</c>（scoped，依赖 scoped 的 <c>KdsDbContext</c>）
    /// + <see cref="PrintJobFactory"/> / <see cref="PrintSnapshotBuilder"/> / <see cref="FontResolver"/>（单例）。
    /// <para>宿主需已注册 <c>KdsDbContext</c> 与 <see cref="TimeProvider"/>（<c>KdsApiHost</c> 均已注册）。</para>
    /// </summary>
    /// <param name="services">服务容器。</param>
    public static IServiceCollection AddKdsPrinting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(_ => FontResolver.Default);
        services.AddSingleton<PrintSnapshotBuilder>();
        services.AddSingleton<PrintJobFactory>();
        services.AddScoped<IPrintTaskSink, PrintTaskSink>();
        return services;
    }
}
