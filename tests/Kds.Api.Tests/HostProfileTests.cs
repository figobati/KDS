namespace Kds.Api.Tests;

using System.Net;
using Kds.Api;
using Kds.Api.Configuration;
using Kds.Api.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

/// <summary>
/// 阶段 8 卡 1 宿主层：RuntimeProfile 解析 + 路径派生 + 静态内核解析 + /admin 别名（架构方案 §3.1.2 / §3.6）。
/// </summary>
public sealed class HostProfileTests
{
    /// <summary><c>Auto</c> 且非 SCM 拉起 → Console profile（开发零破坏）。</summary>
    [Fact]
    public void RuntimeProfile_Auto_NotService_ResolvesConsole()
    {
        Assert.Equal(KdsRuntimeProfileKind.Console, KdsRuntimeProfile.ResolveProfile("Auto", isWindowsService: false));
        Assert.Equal(KdsRuntimeProfileKind.Console, KdsRuntimeProfile.ResolveProfile(null, isWindowsService: false));
        Assert.Equal(KdsRuntimeProfileKind.Console, KdsRuntimeProfile.ResolveProfile("", isWindowsService: false));
    }

    /// <summary><c>Auto</c> 且由 SCM 拉起 → Service profile。</summary>
    [Fact]
    public void RuntimeProfile_Auto_IsService_ResolvesService()
    {
        Assert.Equal(KdsRuntimeProfileKind.Service, KdsRuntimeProfile.ResolveProfile("Auto", isWindowsService: true));
        Assert.Equal(KdsRuntimeProfileKind.Service, KdsRuntimeProfile.ResolveProfile(null, isWindowsService: true));
    }

    /// <summary>显式 <c>Service</c>/<c>Console</c> 优先于 SCM 判定；非法值报错。</summary>
    [Fact]
    public void RuntimeProfile_Explicit_OverridesAuto()
    {
        Assert.Equal(KdsRuntimeProfileKind.Service, KdsRuntimeProfile.ResolveProfile("Service", isWindowsService: false));
        Assert.Equal(KdsRuntimeProfileKind.Console, KdsRuntimeProfile.ResolveProfile("Console", isWindowsService: true));
        Assert.Throws<InvalidOperationException>(() => KdsRuntimeProfile.ResolveProfile("Bogus", isWindowsService: false));
    }

    /// <summary>Service profile 路径派生表逐项一致（默认 <c>%ProgramData%\Kds</c>）。</summary>
    [Fact]
    public void RuntimePaths_ServiceProfile_MatchesContractTable()
    {
        var baseDirectory = CreateTempDirectory();
        try
        {
            var paths = KdsRuntimeProfile.DerivePaths(KdsRuntimeProfileKind.Service, baseDirectory);
            var programDataKds = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Kds");

            Assert.Equal(programDataKds, paths.DataRoot);
            Assert.Equal(Path.Combine(programDataKds, "data", "kds.db"), paths.DatabasePath);
            Assert.Equal(Path.Combine(programDataKds, "backup"), paths.BackupPath);
            Assert.Equal(Path.Combine(programDataKds, "logs"), paths.LogsPath);
            Assert.Equal(Path.Combine(programDataKds, "config", "kds.json"), paths.SiteConfigPath);
        }
        finally
        {
            DeleteDirectory(baseDirectory);
        }
    }

    /// <summary>Console profile 路径派生 = exe 目录（与开发现状一致）。</summary>
    [Fact]
    public void RuntimePaths_ConsoleProfile_MatchesContractTable()
    {
        var baseDirectory = CreateTempDirectory();
        try
        {
            var paths = KdsRuntimeProfile.DerivePaths(KdsRuntimeProfileKind.Console, baseDirectory);

            Assert.Equal(Path.GetFullPath(baseDirectory), paths.DataRoot);
            Assert.Equal(Path.Combine(Path.GetFullPath(baseDirectory), "data", "kds.db"), paths.DatabasePath);
            Assert.Equal(Path.Combine(Path.GetFullPath(baseDirectory), "backup"), paths.BackupPath);
            Assert.Equal(Path.Combine(Path.GetFullPath(baseDirectory), "logs"), paths.LogsPath);
            Assert.Equal(Path.Combine(Path.GetFullPath(baseDirectory), "config", "kds.json"), paths.SiteConfigPath);
        }
        finally
        {
            DeleteDirectory(baseDirectory);
        }
    }

    /// <summary>Service profile：相对 DatabasePath 按 DataRoot 解析（demo 订单缺省关、文件日志缺省开）。</summary>
    [Fact]
    public void DatabasePath_Relative_ResolvesAgainstDataRoot_ServiceProfile()
    {
        var baseDirectory = CreateTempDirectory();
        var dataRoot = Path.Combine(baseDirectory, "svc-root");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Kds:RuntimeProfile"] = "Service",
                    ["Kds:DataRoot"] = dataRoot,
                })
                .Build();

            var options = KdsApiOptions.FromConfiguration(configuration, baseDirectory, isWindowsService: true);

            Assert.Equal(KdsRuntimeProfileKind.Service, options.RuntimeProfile);
            Assert.Equal(Path.GetFullPath(dataRoot), options.DataRoot);
            Assert.Equal($"Data Source={Path.Combine(Path.GetFullPath(dataRoot), "data", "kds.db")}", options.ConnectionString);
            Assert.False(options.SeedDemoOrders);
            Assert.True(options.FileLogEnabled);
            Assert.Equal(Path.Combine(Path.GetFullPath(dataRoot), "logs"), options.LogsPath);
            Assert.Equal(Path.Combine(Path.GetFullPath(dataRoot), "backup"), options.BackupPath);
        }
        finally
        {
            DeleteDirectory(baseDirectory);
        }
    }

    /// <summary>Console profile：相对 DatabasePath 按 exe 目录解析（开发默认 seed=true、文件日志关）。</summary>
    [Fact]
    public void DatabasePath_Relative_ResolvesAgainstDataRoot_ConsoleProfile()
    {
        var baseDirectory = CreateTempDirectory();
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Kds:RuntimeProfile"] = "Console",
                })
                .Build();

            var options = KdsApiOptions.FromConfiguration(configuration, baseDirectory, isWindowsService: false);

            Assert.Equal(KdsRuntimeProfileKind.Console, options.RuntimeProfile);
            Assert.Equal($"Data Source={Path.Combine(Path.GetFullPath(baseDirectory), "data", "kds.db")}", options.ConnectionString);
            Assert.True(options.SeedDemoOrders);
            Assert.False(options.FileLogEnabled);
            Assert.False(options.EventLogEnabled);
        }
        finally
        {
            DeleteDirectory(baseDirectory);
        }
    }

    /// <summary>绝对 DatabasePath 原样保留（不被 DataRoot 改写）。</summary>
    [Fact]
    public void DatabasePath_Absolute_Preserved()
    {
        var baseDirectory = CreateTempDirectory();
        var dataRoot = Path.Combine(baseDirectory, "root");
        var absoluteDatabase = Path.Combine(baseDirectory, "elsewhere", "custom.db");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Kds:RuntimeProfile"] = "Service",
                    ["Kds:DataRoot"] = dataRoot,
                    ["Kds:DatabasePath"] = absoluteDatabase,
                })
                .Build();

            var options = KdsApiOptions.FromConfiguration(configuration, baseDirectory, isWindowsService: true);

            Assert.Equal($"Data Source={Path.GetFullPath(absoluteDatabase)}", options.ConnectionString);
        }
        finally
        {
            DeleteDirectory(baseDirectory);
        }
    }

    /// <summary>发布布局：<c>&lt;baseDir&gt;\prototype</c> 含 app.html 时优先于向上探测。</summary>
    [Fact]
    public void StaticRoot_ResolvesPrototypeUnderBaseDir()
    {
        var baseDirectory = CreateTempDirectory();
        try
        {
            var prototype = Path.Combine(baseDirectory, "prototype");
            Directory.CreateDirectory(prototype);
            File.WriteAllText(Path.Combine(prototype, "app.html"), "<html></html>");

            var root = PrototypeStaticSite.ResolveRoot(null, baseDirectory);

            Assert.Equal(Path.GetFullPath(prototype), root);
        }
        finally
        {
            DeleteDirectory(baseDirectory);
        }
    }

    /// <summary>开发期向上探测 docs/ProtoType 仍然可用。</summary>
    [Fact]
    public void StaticRoot_DevProbeStillFindsDocsProtoType()
    {
        var root = PrototypeStaticSite.ResolveRoot(null, AppContext.BaseDirectory);

        Assert.NotNull(root);
        Assert.EndsWith(Path.Combine("docs", "ProtoType"), root!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(root!, PrototypeStaticSite.EntryFile)));
    }

    /// <summary><c>/admin</c> 与 <c>/admin/</c> → 302 <c>/admin.html</c>（保留 query）。</summary>
    [Fact]
    public async Task Admin_RedirectsToAdminHtml_PreservesQuery()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        using var handler = new HttpClientHandler { AllowAutoRedirect = false };
        using var client = new HttpClient(handler) { BaseAddress = host.Client.BaseAddress };

        using var withQuery = await client.GetAsync("/admin?theme=dark&lang=en");
        Assert.Equal(HttpStatusCode.Redirect, withQuery.StatusCode);
        Assert.Equal("/admin.html?theme=dark&lang=en", withQuery.Headers.Location?.OriginalString);

        using var withSlash = await client.GetAsync("/admin/");
        Assert.Equal(HttpStatusCode.Redirect, withSlash.StatusCode);
        Assert.Equal("/admin.html", withSlash.Headers.Location?.OriginalString);
    }

    /// <summary><c>ServeStaticFiles=false</c> 时不注册 <c>/admin</c> 别名（404）。</summary>
    [Fact]
    public async Task Admin_NotMappedWhenStaticDisabled()
    {
        var baseDirectory = CreateTempDirectory();
        var port = FindFreePort();
        try
        {
            var options = new KdsApiOptions
            {
                ConnectionString = $"Data Source={Path.Combine(baseDirectory, "kds.db")}",
                DatabaseProvider = KdsApiOptions.ProviderSqlite,
                Port = port,
                ListenLoopbackOnly = true,
                UseWindowsService = false,
                SeedDemoOrders = false,
                ServeStaticFiles = false,
                ContentRootPath = baseDirectory,
            };

            await using var app = KdsApiHost.Build(options);
            await app.StartAsync();

            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var client = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            using var admin = await client.GetAsync("/admin?theme=dark");
            Assert.Equal(HttpStatusCode.NotFound, admin.StatusCode);

            using var appHtml = await client.GetAsync("/app.html");
            Assert.Equal(HttpStatusCode.NotFound, appHtml.StatusCode);
        }
        finally
        {
            DeleteDirectory(baseDirectory);
        }
    }

    private static int FindFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-host-" + Guid.NewGuid().ToString("N"));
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
        catch (UnauthorizedAccessException)
        {
        }
    }
}
