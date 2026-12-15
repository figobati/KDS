namespace Kds.Api.Outbox;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Outbox 投递通道的 DI 装配：配了 <c>PosReceipts:EndpointUrl</c> 用真实 HTTP 投递，
/// 否则回退 <see cref="LoggedOutboxTransport"/>（不破坏现有测试与本地演示）。
/// </summary>
public static class OutboxServiceCollectionExtensions
{
    /// <summary>注册 <see cref="IOutboxTransport"/> 实现（按配置二选一）。</summary>
    /// <param name="services">服务集合。</param>
    /// <param name="configuration">宿主配置（读 <c>PosReceipts</c> 节）。</param>
    /// <returns>同一个服务集合（便于链式调用）。</returns>
    public static IServiceCollection AddOutboxDelivery(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var options = PosReceiptsOptions.FromConfiguration(configuration.GetSection(PosReceiptsOptions.SectionName));
        if (options.IsConfigured)
        {
            services.AddSingleton(options);
            services.AddSingleton<IOutboxTransport, HttpOutboxTransport>();
        }
        else
        {
            services.AddSingleton<IOutboxTransport, LoggedOutboxTransport>();
        }

        return services;
    }
}
