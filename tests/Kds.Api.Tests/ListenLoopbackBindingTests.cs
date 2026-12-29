namespace Kds.Api.Tests;

using System.Net;
using System.Text.Json;
using Kds.Api;
using Kds.Api.Configuration;
using Kds.Infrastructure.Seed;
using Microsoft.Extensions.Configuration;
using Xunit;

/// <summary>
/// 监听绑定契约（t_a911710e）：<see cref="KdsApiOptions.ListenLoopbackOnly"/> = true 时只绑 IPv4 回环
/// （127.0.0.1），避免 testhost 在 Windows 防火墙逐次弹授权；缺省 false 仍是 ListenAnyIP（生产 LAN 可达）。
/// </summary>
public sealed class ListenLoopbackBindingTests
{
    /// <summary>
    /// ListenLoopbackOnly=true：<see cref="KdsApiHost.GetAddresses"/> 每条地址都是 127.0.0.1:{port}
    /// （不含 0.0.0.0 / [::]），且从 http://127.0.0.1:{port} 请求 ActiveItems 能通。
    /// </summary>
    [Fact]
    public async Task LoopbackOnly_binds_only_127_0_0_1_and_serves_ActiveItems()
    {
        var directory = CreateTempDirectory();
        try
        {
            await using var app = KdsApiHost.Build(CreateOptions(directory, listenLoopbackOnly: true));
            await KdsApiHost.InitializeAsync(app);
            await app.StartAsync();

            var addresses = KdsApiHost.GetAddresses(app);
            Assert.NotEmpty(addresses);
            Assert.All(addresses, address =>
            {
                var uri = new Uri(address);
                Assert.Equal("127.0.0.1", uri.Host);
                Assert.True(uri.Port > 0);
                Assert.DoesNotContain("0.0.0.0", address, StringComparison.Ordinal);
                Assert.DoesNotContain("[::]", address, StringComparison.Ordinal);
            });

            var port = new Uri(addresses[0]).Port;
            var terminalId = SeedIdentifiers.TerminalConfig("SCR-ALL-01");
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            using var response = await client.GetAsync($"/api/Terminal/{terminalId}/ActiveItems");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("OK", doc.RootElement.GetProperty("ErrorCode").GetString());
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// 缺省（ListenLoopbackOnly=false）仍是 ListenAnyIP：<see cref="KdsApiHost.GetAddresses"/> 含 [::]（AnyIP 双栈），
    /// 不含 127.0.0.1——固定住「生产默认仍是 ListenAnyIP」（LAN 可达）。
    /// </summary>
    [Fact]
    public async Task Default_still_binds_AnyIP()
    {
        Assert.False(new KdsApiOptions { ConnectionString = "Data Source=:memory:" }.ListenLoopbackOnly);

        var directory = CreateTempDirectory();
        try
        {
            await using var app = KdsApiHost.Build(CreateOptions(directory, listenLoopbackOnly: false));
            await KdsApiHost.InitializeAsync(app);
            await app.StartAsync();

            var addresses = KdsApiHost.GetAddresses(app);
            Assert.NotEmpty(addresses);
            Assert.Contains(addresses, address => address.Contains("[::]:", StringComparison.Ordinal));
            Assert.DoesNotContain(addresses, address => address.Contains("127.0.0.1", StringComparison.Ordinal));
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    /// <summary>
    /// <c>Kds:ListenLoopbackOnly</c> 由 <see cref="KdsApiOptions.FromConfiguration"/> 读取（缺省 false）；
    /// tests/web 的 <c>KDS_Kds__ListenLoopbackOnly</c> 走同一配置键。
    /// </summary>
    [Fact]
    public void FromConfiguration_reads_Kds_ListenLoopbackOnly_default_false()
    {
        var directory = CreateTempDirectory();
        try
        {
            var withFlag = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Kds:ListenLoopbackOnly"] = "true",
                    ["Kds:DatabasePath"] = Path.Combine(directory, "kds.db"),
                })
                .Build();
            Assert.True(KdsApiOptions.FromConfiguration(withFlag, directory, isWindowsService: false).ListenLoopbackOnly);

            var withoutFlag = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Kds:DatabasePath"] = Path.Combine(directory, "kds.db"),
                })
                .Build();
            Assert.False(KdsApiOptions.FromConfiguration(withoutFlag, directory, isWindowsService: false).ListenLoopbackOnly);
        }
        finally
        {
            DeleteDirectory(directory);
        }
    }

    private static KdsApiOptions CreateOptions(string directory, bool listenLoopbackOnly) => new()
    {
        ConnectionString = "Data Source=" + Path.Combine(directory, "kds.db"),
        DatabaseProvider = KdsApiOptions.ProviderSqlite,
        Port = 0,
        UseWindowsService = false,
        SeedDemoOrders = true,
        ServeStaticFiles = false,
        ContentRootPath = AppContext.BaseDirectory,
        ListenLoopbackOnly = listenLoopbackOnly,
    };

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-listen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void DeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }
}
