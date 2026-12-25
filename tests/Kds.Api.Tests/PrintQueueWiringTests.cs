namespace Kds.Api.Tests;

using Kds.Api.Configuration;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Printing;
using Kds.Printing.Delivery;
using Kds.Printing.Queue;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

/// <summary>
/// 打印队列执行侧真宿主装配（设计 §8.1）：<c>AddKdsPrinting</c> 注册的 <see cref="PrintDispatcher"/> /
/// <see cref="PrintRetentionService"/> / <see cref="IPrintQueueStore"/> / <see cref="PrintJobRenderer"/> 能在真宿主里解析；
/// 测试宿主默认 <see cref="Kds.Configuration.KdsApiOptions.RunPrintQueue"/>=false → 不挂后台循环（确定性）。
/// </summary>
public sealed class PrintQueueWiringTests
{
    [Fact]
    public async Task Host_registers_print_queue_services_without_starting_background_loop_by_default()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        Assert.False(host.Options.RunPrintQueue);

        var store = host.Services.GetRequiredService<IPrintQueueStore>();
        Assert.IsType<PrintQueueStore>(store);
        Assert.Same(store, host.Services.GetRequiredService<IPrintQueueStore>());   // 单例
        Assert.Equal(PrintQueueDialect.Sqlite, host.Services.GetRequiredService<IPrintQueueConnectionFactory>().Dialect);

        var dispatcher = host.Services.GetRequiredService<PrintDispatcher>();
        var retention = host.Services.GetRequiredService<PrintRetentionService>();
        Assert.IsType<PrintDispatcher>(dispatcher);
        Assert.IsType<PrintRetentionService>(retention);
        Assert.IsType<PrintJobRenderer>(host.Services.GetRequiredService<PrintJobRenderer>());
        Assert.IsType<Tcp9100Sender>(host.Services.GetRequiredService<IPrintPayloadSender>());

        // 测试宿主默认不挂打印后台循环（同一开关同时控制两个 hosted service）
        var hosted = host.Services.GetServices<IHostedService>().ToList();
        Assert.DoesNotContain(hosted, service => service is PrintDispatcher);
        Assert.DoesNotContain(hosted, service => service is PrintRetentionService);
    }

    [Fact]
    public async Task Host_queue_store_resolves_store_id_and_seeded_printers_against_real_database()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var store = host.Services.GetRequiredService<IPrintQueueStore>();
        var storeId = await store.ResolveStoreIdAsync();

        Assert.Equal(host.Options.StoreId, storeId);
        var printers = await store.LoadPrintersAsync(storeId!);
        Assert.NotNull(printers);   // 种子未建打印机时为 0 条也不报错
        Assert.All(printers, printer => Assert.Equal(storeId, printer.StoreId));
    }

    [Fact]
    public void Connection_factory_resolves_sqlite_dialect_from_dbcontext()
    {
        var services = new ServiceCollection();
        services.AddDbContext<KdsDbContext>(db => db.UseSqlite("Data Source=:memory:"));
        services.AddSingleton<IPrintQueueConnectionFactory, PrintQueueConnectionFactory>();
        using var provider = services.BuildServiceProvider();

        var factory = provider.GetRequiredService<IPrintQueueConnectionFactory>();
        Assert.Equal(PrintQueueDialect.Sqlite, factory.Dialect);
    }
}
