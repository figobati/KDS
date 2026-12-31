namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Kds.Api.Auth;
using Kds.Api.Configuration;
using Kds.Core.Auth;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 冒烟测试宿主：**起真宿主**（真 Kestrel + 真 SQLite 迁移 + 真种子），不是 WebApplicationFactory 假替身。
/// </summary>
/// <remarks>
/// 每个用例一个临时库目录 + 一个独立端口（AGENTS.md：测试用隔离环境、禁止连真实/生产库），用完连目录删掉。
/// 走的是 <see cref="KdsApiHost.Build"/> + <see cref="KdsApiHost.InitializeAsync"/> —— 与 <c>Program.cs</c> 同一条装配路径。
/// <para>
/// 权限门禁（D11）：<see cref="StartAsync"/> 在初始化后直写一条 Owner <c>UserSession</c>（不跑 PBKDF2）
/// → <see cref="Client"/> 预置该会话 Cookie + 默认头 <c>X-Kds-Request: 1</c>，既有 193 条 Api 测试一行不改。
/// </para>
/// </remarks>
internal sealed class KdsApiTestHost : IAsyncDisposable
{
    private readonly string _directory;
    private readonly WebApplication _app;
    private readonly Uri _baseAddress;
    private readonly CookieContainer _cookieContainer;
    private readonly List<HttpClient> _extraClients = [];

    private KdsApiTestHost(
        string directory,
        string databasePath,
        KdsApiOptions options,
        WebApplication app,
        HttpClient client,
        DatabaseInitializationReport report,
        Uri baseAddress,
        CookieContainer cookieContainer)
    {
        _directory = directory;
        _app = app;
        _baseAddress = baseAddress;
        _cookieContainer = cookieContainer;
        DatabasePath = databasePath;
        Options = options;
        Client = client;
        Report = report;
    }

    /// <summary>指向该宿主监听的 HTTP 客户端（已带 Owner 会话 Cookie + <c>X-Kds-Request: 1</c>）。</summary>
    public HttpClient Client { get; }

    /// <summary>宿主监听地址。</summary>
    public Uri BaseAddress => _baseAddress;

    /// <summary>库文件绝对路径（用例据此直连校验落库结果）。</summary>
    public string DatabasePath { get; }

    /// <summary>数据目录（临时库所在目录；用于日志/明文口令扫描）。</summary>
    public string DataDirectory => _directory;

    /// <summary>宿主参数。</summary>
    public KdsApiOptions Options { get; }

    /// <summary>启动时的迁移/种子报告。</summary>
    public DatabaseInitializationReport Report { get; }

    /// <summary>宿主服务容器（用例可直接解析单例 / 后台服务做确定性断言）。</summary>
    public IServiceProvider Services => _app.Services;

    /// <summary>起一个隔离宿主（端口由内核分配后回填）。</summary>
    /// <param name="storeId">部署配置 <c>Kds:StoreId</c>；缺省用 <see cref="KdsApiOptions.DefaultStoreId"/>。</param>
    /// <param name="clock">Master 时钟（测试可注入固定时钟；缺省 <see cref="TimeProvider.System"/>）。</param>
    /// <param name="runRoutingSelfCheckWatch">
    /// 是否启用「配置投影重载后路由自检自动运行」后台服务（缺省关：避免 1.5s debounce 在其它用例里产生时序不确定性；
    /// 相关用例显式传 <see langword="true"/>）。
    /// </param>
    public static async Task<KdsApiTestHost> StartAsync(
        string? storeId = null,
        TimeProvider? clock = null,
        string? logsPath = null,
        string? backupPath = null,
        string? i18nPackDir = null,
        bool runRoutingSelfCheckWatch = false)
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
            // 只绑 127.0.0.1：客户端本来就连 http://127.0.0.1:{port}；绑 AnyIP 会让 Windows 防火墙每次弹 testhost 授权。
            ListenLoopbackOnly = true,
            UseWindowsService = false,
            SeedDemoOrders = true,
            ContentRootPath = AppContext.BaseDirectory,
            LogsPath = logsPath,
            BackupPath = backupPath,
            I18nPackDir = i18nPackDir,
            RunRoutingSelfCheckWatch = runRoutingSelfCheckWatch,
        };

        var app = KdsApiHost.Build(options, clock: clock);
        var report = await KdsApiHost.InitializeAsync(app).ConfigureAwait(false);
        await app.StartAsync().ConfigureAwait(false);

        var baseAddress = new Uri($"http://127.0.0.1:{port}");
        var cookieContainer = new CookieContainer();
        var client = CreateClient(baseAddress, cookieContainer);
        client.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);

        var host = new KdsApiTestHost(directory, databasePath, options, app, client, report, baseAddress, cookieContainer);
        await host.SeedOwnerSessionAsync().ConfigureAwait(false);
        return host;
    }

    /// <summary>新建一个匿名客户端：独立 CookieContainer、无默认 Cookie、无默认 CSRF 头（认证测试用）。</summary>
    public HttpClient CreateAnonymousClient()
    {
        var client = CreateClient(_baseAddress, new CookieContainer());
        _extraClients.Add(client);
        return client;
    }

    /// <summary>新建一个带指定会话令牌 Cookie 的客户端（可选带默认 <c>X-Kds-Request: 1</c>）。</summary>
    /// <param name="token">明文会话令牌。</param>
    /// <param name="includeCsrfHeader">是否带默认 CSRF 头。</param>
    public HttpClient CreateClientWithSession(string token, bool includeCsrfHeader = true)
    {
        var container = new CookieContainer();
        container.Add(_baseAddress, new Cookie(AuthConstants.AdminSessionCookie, token, "/"));
        var client = CreateClient(_baseAddress, container);
        if (includeCsrfHeader)
        {
            client.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        }

        _extraClients.Add(client);
        return client;
    }

    /// <summary>
    /// 用真 <see cref="PasswordHasher"/> 建 / 更新测试账号（同门店同名已存在则更新口令与属性，方便给种子 <c>admin</c> 设口令）。
    /// </summary>
    /// <param name="userName">账号名。</param>
    /// <param name="password">口令；<see langword="null"/> = 不设口令（PasswordHash 置空，模拟未设口令）。</param>
    /// <param name="accountType">账号类型（Admin / Operator）。</param>
    /// <param name="role">管理角色（Owner / Manager / Viewer；可为 null）。</param>
    /// <param name="isEnabled">是否启用。</param>
    /// <param name="isDeleted">是否软删。</param>
    /// <param name="displayName">显示名。</param>
    /// <param name="mustChangePassword">是否回传首登改密标志。</param>
    public async Task<UserAccount> SeedAccountAsync(
        string userName,
        string? password = null,
        string accountType = "Admin",
        string? role = "Owner",
        bool isEnabled = true,
        bool isDeleted = false,
        string? displayName = null,
        bool mustChangePassword = false)
    {
        string? hash = null;
        string? salt = null;
        int? iterations = null;
        if (password is not null)
        {
            var hashed = PasswordHasher.Hash(password);
            hash = hashed.Hash;
            salt = hashed.Salt;
            iterations = hashed.Iterations;
        }

        await using var db = CreateDbContext();
        var now = TruncateToSeconds(_app.Services.GetRequiredService<TimeProvider>().GetLocalNow());
        var lowered = userName.ToLowerInvariant();
        var matches = await db.UserAccounts
            .Where(x => x.StoreId == Options.StoreId && x.UserName.ToLower() == lowered)
            .ToListAsync()
            .ConfigureAwait(false);
        var existing = matches.Count == 0 ? null : matches.OrderBy(x => x.CreatedAt).First();

        if (existing is not null)
        {
            existing.UserName = userName;
            existing.DisplayName = displayName ?? existing.DisplayName;
            existing.AccountType = accountType;
            existing.Role = role;
            existing.IsEnabled = isEnabled;
            existing.IsDeleted = isDeleted;
            existing.PasswordHash = hash;
            existing.PasswordSalt = salt;
            existing.PasswordIterations = iterations;
            existing.PasswordUpdatedAt = password is null ? existing.PasswordUpdatedAt : now;
            existing.MustChangePassword = mustChangePassword;
            existing.FailedLoginCount = 0;
            existing.LockedUntil = null;
            existing.UpdatedAt = now;
            await db.SaveChangesAsync().ConfigureAwait(false);
            return existing;
        }

        var account = new UserAccount
        {
            Uid = Guid.NewGuid(),
            StoreId = Options.StoreId,
            UserName = userName,
            DisplayName = displayName ?? userName,
            AccountType = accountType,
            Role = role,
            PasswordHash = hash,
            PasswordSalt = salt,
            PasswordIterations = iterations,
            PasswordUpdatedAt = password is null ? null : now,
            MustChangePassword = mustChangePassword,
            IsEnabled = isEnabled,
            IsRosterVisible = false,
            FailedLoginCount = 0,
            Source = "Local",
            CreatedAt = now,
            CreatedBy = "Tests",
            UpdatedAt = now,
            UpdatedBy = "Tests",
            IsDeleted = isDeleted,
        };
        db.UserAccounts.Add(account);
        await db.SaveChangesAsync().ConfigureAwait(false);
        return account;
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
        foreach (var extra in _extraClients)
        {
            extra.Dispose();
        }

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

    private static HttpClient CreateClient(Uri baseAddress, CookieContainer container)
    {
        var handler = new HttpClientHandler
        {
            UseCookies = true,
            CookieContainer = container,
        };
        return new HttpClient(handler)
        {
            BaseAddress = baseAddress,
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>
    /// 预置 Owner 会话（D11）：直接写 <c>UserSession</c>（不跑 PBKDF2）+ 写入 <see cref="Client"/> 的 CookieContainer。
    /// </summary>
    private async Task SeedOwnerSessionAsync()
    {
        await using var db = CreateDbContext();
        var account = await db.UserAccounts
            .FirstOrDefaultAsync(x => x.StoreId == Options.StoreId && x.UserName == SeedIdentifiers.AdminUserName)
            .ConfigureAwait(false);
        if (account is null)
        {
            throw new InvalidOperationException("测试宿主种子缺少 admin 账号");
        }

        var now = TruncateToSeconds(_app.Services.GetRequiredService<TimeProvider>().GetLocalNow());
        var token = SessionTokens.CreateToken();
        db.UserSessions.Add(new UserSession
        {
            Uid = Guid.NewGuid(),
            StoreId = Options.StoreId,
            UserId = account.Uid,
            TokenHash = SessionTokens.HashToken(token),
            SessionType = AuthConstants.AdminSessionType,
            TerminalId = null,
            DeviceKey = null,
            ExpiresAt = now.AddHours(AuthConstants.AdminSessionAbsoluteHours),
            LastSeenAt = now,
            RevokedAt = null,
            RevokedReason = null,
            RotationCount = 0,
            IpAddress = "127.0.0.1",
            UserAgent = "KdsApiTestHost",
            CreatedAt = now,
        });
        await db.SaveChangesAsync().ConfigureAwait(false);
        _cookieContainer.Add(_baseAddress, new Cookie(AuthConstants.AdminSessionCookie, token, "/"));
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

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
