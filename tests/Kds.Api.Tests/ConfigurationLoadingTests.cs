namespace Kds.Api.Tests;

using Kds.Api;
using Kds.Api.Configuration;
using Kds.Api.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 配置装载统一（OBS-3）：<c>PosReceipts:*</c> 与 <c>Kds:*</c> 一样吃 <c>KDS_</c> 前缀环境变量，
/// <c>appsettings.json</c> 的 <c>PosReceipts</c> 节照常工作。
/// </summary>
public sealed class ConfigurationLoadingTests
{
    /// <summary><c>appsettings.json</c> 的 <c>PosReceipts</c> 节照常装载进真实 HTTP 投递。</summary>
    [Fact]
    public async Task PosReceipts_section_from_appsettings_is_loaded()
    {
        var directory = CreateTempDirectory();
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "appsettings.json"),
                """
                {
                  "PosReceipts": {
                    "EndpointUrl": "http://127.0.0.1:5091/receipts",
                    "TimeoutSeconds": 9,
                    "ApiKey": "from-appsettings"
                  }
                }
                """);

            await using var app = KdsApiHost.Build(CreateOptions(directory));

            var options = app.Services.GetRequiredService<PosReceiptsOptions>();
            Assert.Equal("http://127.0.0.1:5091/receipts", options.EndpointUrl);
            Assert.Equal(9, options.TimeoutSeconds);
            Assert.Equal("from-appsettings", options.ApiKey);
            Assert.IsType<HttpOutboxTransport>(app.Services.GetRequiredService<IOutboxTransport>());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// <c>KDS_PosReceipts__EndpointUrl</c> / <c>__TimeoutSeconds</c> / <c>__ApiKey</c> 均生效，
    /// 且覆盖 <c>appsettings.json</c> 里的同名配置；未配置时回退日志占位。
    /// </summary>
    [Fact]
    public async Task KDS_prefixed_environment_variables_configure_PosReceipts()
    {
        var directory = CreateTempDirectory();
        var previousEndpoint = Environment.GetEnvironmentVariable("KDS_PosReceipts__EndpointUrl");
        var previousTimeout = Environment.GetEnvironmentVariable("KDS_PosReceipts__TimeoutSeconds");
        var previousApiKey = Environment.GetEnvironmentVariable("KDS_PosReceipts__ApiKey");
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "appsettings.json"),
                """
                {
                  "PosReceipts": {
                    "EndpointUrl": "",
                    "TimeoutSeconds": 5,
                    "ApiKey": ""
                  }
                }
                """);

            Environment.SetEnvironmentVariable("KDS_PosReceipts__EndpointUrl", "http://127.0.0.1:5091/receipts");
            Environment.SetEnvironmentVariable("KDS_PosReceipts__TimeoutSeconds", "12");
            Environment.SetEnvironmentVariable("KDS_PosReceipts__ApiKey", "from-env");

            await using var app = KdsApiHost.Build(CreateOptions(directory));

            var options = app.Services.GetRequiredService<PosReceiptsOptions>();
            Assert.Equal("http://127.0.0.1:5091/receipts", options.EndpointUrl);
            Assert.Equal(12, options.TimeoutSeconds);
            Assert.Equal("from-env", options.ApiKey);
            Assert.IsType<HttpOutboxTransport>(app.Services.GetRequiredService<IOutboxTransport>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("KDS_PosReceipts__EndpointUrl", previousEndpoint);
            Environment.SetEnvironmentVariable("KDS_PosReceipts__TimeoutSeconds", previousTimeout);
            Environment.SetEnvironmentVariable("KDS_PosReceipts__ApiKey", previousApiKey);
            DeleteDirectory(directory);
        }
    }

    /// <summary>未配 EndpointUrl 时回退 <see cref="LoggedOutboxTransport"/>（不破坏本地演示）。</summary>
    [Fact]
    public async Task Unconfigured_PosReceipts_falls_back_to_logged_transport()
    {
        var directory = CreateTempDirectory();
        var previousEndpoint = Environment.GetEnvironmentVariable("KDS_PosReceipts__EndpointUrl");
        try
        {
            Environment.SetEnvironmentVariable("KDS_PosReceipts__EndpointUrl", null);
            var options = CreateOptions(directory);
            await using var app = KdsApiHost.Build(options);

            Assert.IsType<LoggedOutboxTransport>(app.Services.GetRequiredService<IOutboxTransport>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("KDS_PosReceipts__EndpointUrl", previousEndpoint);
            DeleteDirectory(directory);
        }
    }

    private static KdsApiOptions CreateOptions(string contentRoot) => new()
    {
        ConnectionString = "Data Source=" + Path.Combine(contentRoot, "kds.db"),
        DatabaseProvider = KdsApiOptions.ProviderSqlite,
        Port = 0,
        UseWindowsService = false,
        SeedDemoOrders = false,
        ServeStaticFiles = false,
        ContentRootPath = contentRoot,
    };

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结果
        }
    }
}
