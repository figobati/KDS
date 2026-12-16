namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Kds.Api.Configuration;
using Kds.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 冒烟测试宿主：**起真宿主**（真 Kestrel + 真 SQLite 迁移 + 真种子），不是 WebApplicationFactory 假替身。
/// </summary>
/// <remarks>
/// 每个用例一个临时库目录 + 一个独立端口（AGENTS.md：测试用隔离环境、禁止连真实/生产库），用完连目录删掉。
/// 走的是 <see cref="KdsApiHost.Build"/> + <see cref="KdsApiHost.InitializeAsync"/> —— 与 <c>Program.cs</c> 同一条装配路径。
/// </remarks>
internal sealed class KdsApiTestHost : IAsyncDisposable
{
    private readonly string _directory;
    private readonly WebApplication _app;

    private KdsApiTestHost(
        string directory,
        string databasePath,
        KdsApiOptions options,
        WebApplication app,
        HttpClient client,
        DatabaseInitializationReport report)
    {
        _directory = directory;
        _app = app;
        DatabasePath = databasePath;
        Options = options;
        Client = client;
        Report = report;
    }

    /// <summary>指向该宿主监听的 HTTP 客户端（BaseAddress 已就绪）。</summary>
    public HttpClient Client { get; }

    /// <summary>库文件绝对路径（用例据此直连校验落库结果）。</summary>
    public string DatabasePath { get; }

    /// <summary>宿主参数。</summary>
    public KdsApiOptions Options { get; }

    /// <summary>启动时的迁移/种子报告。</summary>
    public DatabaseInitializationReport Report { get; }

    /// <summary>宿主服务容器（用例可直接解析单例 / 后台服务做确定性断言）。</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>起一个隔离宿主（端口由内核分配后回填）。</summary>
    /// <param name="storeId">部署配置 <c>Kds:StoreId</c>；缺省用 <see cref="KdsApiOptions.DefaultStoreId"/>。</param>
    public static async Task<KdsApiTestHost> StartAsync(string? storeId = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-api-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var databasePath = Path.Combine(directory, "kds.db");
        var port = FindFreePort();

        var options = new KdsApiOptions
        {
            // Pooling=False：避免连接池持有文件句柄（用例要能直接读库、能删库文件）
            ConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Pooling = false,
            }.ToString(),
            DatabaseProvider = KdsApiOptions.ProviderSqlite,
            StoreId = storeId ?? KdsApiOptions.DefaultStoreId,
            Port = port,
            UseWindowsService = false,
            SeedDemoOrders = true,
            ContentRootPath = AppContext.BaseDirectory,
        };

        var app = KdsApiHost.Build(options);
        var report = await KdsApiHost.InitializeAsync(app).ConfigureAwait(false);
        await app.StartAsync().ConfigureAwait(false);

        var client = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(30),
        };

        return new KdsApiTestHost(directory, databasePath, options, app, client, report);
    }

    /// <summary>直连该宿主的库（只读校验用；调用方负责释放）。</summary>
    public KdsDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<KdsDbContext>()
            .UseSqlite(Options.ConnectionString)
            .Options;

        return new KdsDbContext(options);
    }

    /// <summary>发 GET 并反序列化（断言 200 用）。</summary>
    /// <typeparam name="T">响应载荷。</typeparam>
    /// <param name="path">相对路径。</param>
    public async Task<T> GetAsync<T>(string path)
    {
        using var response = await Client.GetAsync(path).ConfigureAwait(false);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<T>(ApiJson.Options).ConfigureAwait(false);
        Assert.NotNull(payload);
        return payload!;
    }

    /// <summary>发 POST 并返回「状态码 + 原始 JSON」（成功/失败都要能断言）。</summary>
    /// <typeparam name="TBody">请求体。</typeparam>
    /// <param name="path">相对路径。</param>
    /// <param name="body">请求体。</param>
    public async Task<(HttpStatusCode Status, string Body)> PostAsync<TBody>(string path, TBody body)
    {
        using var content = JsonContent.Create(body, options: ApiJson.Options);
        using var response = await Client.PostAsync(path, content).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return (response.StatusCode, raw);
    }

    /// <summary>解析响应体（PascalCase，枚举按字符串）。</summary>
    /// <typeparam name="T">载荷类型。</typeparam>
    /// <param name="json">原始 JSON。</param>
    public static T Parse<T>(string json)
    {
        var payload = JsonSerializer.Deserialize<T>(json, ApiJson.Options);
        Assert.NotNull(payload);
        return payload!;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);

        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 临时目录清理失败不影响断言结果
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>取一个空闲端口（Kestrel 显式 <c>Listen</c> 不回填 <c>IServerAddressesFeature</c>，只能先占后放）。</summary>
    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>测试侧 JSON 口径：与宿主一致（PascalCase 属性名、枚举文本）。</summary>
internal static class ApiJson
{
    /// <summary>序列化选项。</summary>
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
        };
        options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        return options;
    }
}
