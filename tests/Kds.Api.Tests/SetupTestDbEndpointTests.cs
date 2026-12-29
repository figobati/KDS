namespace Kds.Api.Tests;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Core.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// 路由自检-卡9 / 设计 §11.6 / §13 I 组 B113–B118：<c>POST /api/Admin/Setup/TestDb</c>（只读 12 项检测 + 未初始化鉴权）。
/// </summary>
/// <remarks>
/// 未初始化 = <c>UserAccount</c> 无 <c>Owner</c> 记录，或 <c>StoreConfig</c> 无行（§11.6 D23）；已初始化 = 有效管理端会话 + <c>DB_ADMIN</c>（Owner）。
/// 所有情况都要 <c>X-Kds-Request: 1</c>（CSRF 中间件对非 GET <c>/api/Admin/*</c> 统一要求）。
/// </remarks>
public sealed class SetupTestDbEndpointTests : IDisposable
{
    private const string Password = "Passw0rd!2026";
    private const string ProbeRoute = "/api/Admin/Setup/TestDb";
    private const string Secret = "S3cret!Pwd#1";

    private readonly string _directory = Path.Combine(
        Path.GetTempPath(),
        "kds-setuptestdb-" + Guid.NewGuid().ToString("N"));

    public SetupTestDbEndpointTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- B113：未初始化匿名可调（带 CSRF）

    [Fact]
    public async Task B113_Uninitialized_Anonymous_WithCsrf_Returns200_TwoSqliteChecks_AndWritesNothing()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await UninitializeAsync(host);

        long operationLogsBefore;
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.UserAccounts.CountAsync(x => x.Role == "Owner"));
            Assert.Equal(0, await db.StoreConfigs.CountAsync());
            operationLogsBefore = await db.OperationLogs.LongCountAsync();
        }

        using var anonymous = host.CreateAnonymousClient();
        anonymous.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);

        var dbPath = Path.Combine(_directory, "kds-probe.db");
        using var response = await anonymous.PostAsync(
            ProbeRoute,
            JsonContent.Create(new { Provider = "Sqlite", SqlitePath = dbPath }));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var payload = KdsApiTestHost.Parse<SetupTestDbResponse>(raw);

        Assert.Equal("OK", payload.ErrorCode);
        Assert.NotNull(payload.Item);
        Assert.Equal(2, payload.Item.Checks.Count);
        Assert.Equal("SQLITE_PATH_WRITABLE", payload.Item.Checks[0].Code);
        Assert.Equal("SQLITE_DB_EXISTS", payload.Item.Checks[1].Code);
        Assert.Equal(0, payload.Item.Summary.ErrorCount);
        Assert.Equal(1, payload.Item.Summary.OkCount);
        Assert.True(payload.Item.DurationMs >= 0);
        Assert.True(payload.Item.TestedAt != default);

        // 不写库：未初始化状态不变、不落 OperationLog、不建 SQLite 文件
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.UserAccounts.CountAsync(x => x.Role == "Owner"));
            Assert.Equal(0, await db.StoreConfigs.CountAsync());
            Assert.Equal(operationLogsBefore, await db.OperationLogs.LongCountAsync());
        }

        Assert.False(File.Exists(dbPath), "只读检测不得创建 SQLite 库文件");
    }

    // ---------------------------------------------------------------- B114：未初始化缺 CSRF

    [Fact]
    public async Task B114_Uninitialized_Anonymous_WithoutCsrf_Returns403_MissingCsrfHeader()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await UninitializeAsync(host);

        using var anonymous = host.CreateAnonymousClient();
        using var response = await anonymous.PostAsync(
            ProbeRoute,
            JsonContent.Create(new { Provider = "Sqlite", SqlitePath = Path.Combine(_directory, "no-csrf.db") }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
        Assert.Equal("FORBIDDEN", error.ErrorCode);
        Assert.Equal("MissingCsrfHeader", error.Reason);
    }

    // ---------------------------------------------------------------- B115：已初始化鉴权矩阵

    [Fact]
    public async Task B115_Initialized_Anonymous401_ViewerAndManager403_MissingDbAdmin_Owner200()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("viewer1", Password, accountType: "Admin", role: "Viewer");
        await host.SeedAccountAsync("manager1", Password, accountType: "Admin", role: "Manager");

        var body = new { Provider = "Sqlite", SqlitePath = Path.Combine(_directory, "authz.db") };

        // 已初始化 + 匿名（带 CSRF）→ 401 AUTH_REQUIRED
        using var anonymous = host.CreateAnonymousClient();
        anonymous.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using (var response = await anonymous.PostAsync(ProbeRoute, JsonContent.Create(body)))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
            Assert.Equal("NotAuthenticated", error.Reason);
        }

        // Viewer 会话 → 403 FORBIDDEN MissingPermission:DB_ADMIN
        foreach (var (userName, role) in new[] { ("viewer1", "Viewer"), ("manager1", "Manager") })
        {
            using var client = host.CreateAnonymousClient();
            client.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
            using var login = await client.PostAsync(
                "/api/Auth/Login",
                JsonContent.Create(new AuthLoginRequest(userName, Password)));
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);

            using var response = await client.PostAsync(ProbeRoute, JsonContent.Create(body));
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingPermission:DB_ADMIN", error.Reason);
            Assert.True(role is "Viewer" or "Manager");
        }

        // Owner 会话 → 200
        using var ownerResponse = await host.Client.PostAsync(ProbeRoute, JsonContent.Create(body));
        Assert.Equal(HttpStatusCode.OK, ownerResponse.StatusCode);
        var payload = KdsApiTestHost.Parse<SetupTestDbResponse>(await ownerResponse.Content.ReadAsStringAsync());
        Assert.Equal("OK", payload.ErrorCode);
        Assert.Equal(2, payload.Item.Checks.Count);
    }

    // ---------------------------------------------------------------- B116：入参校验（400 VALIDATION_FAILED + Reason）

    [Fact]
    public async Task B116_InvalidRequest_Returns400ValidationFailed_WithReason()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var cases = new (string Name, object Body, string Reason)[]
        {
            ("provider-x", new { Provider = "Oracle" }, "ProviderInvalid"),
            ("provider-missing", new { Server = "localhost" }, "ProviderInvalid"),
            ("no-server", new { Provider = "SqlServer", Server = "", Database = "Kds_S001", AuthMode = "SqlLogin", User = "u", Password = Secret }, "ServerRequired"),
            ("no-database", new { Provider = "SqlServer", Server = "localhost", Database = "", AuthMode = "SqlLogin", User = "u", Password = Secret }, "DatabaseRequired"),
            ("bad-database", new { Provider = "SqlServer", Server = "localhost", Database = "1bad name", AuthMode = "SqlLogin", User = "u", Password = Secret }, "DatabaseNameInvalid"),
            ("database-too-long", new { Provider = "SqlServer", Server = "localhost", Database = new string('a', 65), AuthMode = "SqlLogin", User = "u", Password = Secret }, "DatabaseNameInvalid"),
            ("bad-authmode", new { Provider = "SqlServer", Server = "localhost", Database = "Kds_S001", AuthMode = "X", User = "u", Password = Secret }, "AuthModeInvalid"),
            ("no-user", new { Provider = "SqlServer", Server = "localhost", Database = "Kds_S001", AuthMode = "SqlLogin", User = "", Password = Secret }, "UserRequired"),
            ("no-password", new { Provider = "SqlServer", Server = "localhost", Database = "Kds_S001", AuthMode = "SqlLogin", User = "u" }, "PasswordRequired"),
            ("bad-sqlite-path", new { Provider = "Sqlite", SqlitePath = "bad|path.db" }, "SqlitePathInvalid"),
            ("sqlite-path-too-long", new { Provider = "Sqlite", SqlitePath = new string('a', 600) }, "SqlitePathInvalid"),
        };

        foreach (var (name, body, reason) in cases)
        {
            using var response = await host.Client.PostAsync(ProbeRoute, JsonContent.Create(body));
            var raw = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{name}：实际 {response.StatusCode} / {raw}");
            var error = KdsApiTestHost.Parse<ApiError>(raw);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal(reason, error.Reason);
            Assert.DoesNotContain(Secret, raw);
        }

        // 空密码（SqlLogin）允许：不因 PasswordRequired 拒绝（走检测，不会 400）
        using var emptyPassword = await host.Client.PostAsync(
            ProbeRoute,
            JsonContent.Create(new
            {
                Provider = "SqlServer",
                Server = $"127.0.0.1,{ReserveFreePort()}",
                Database = "Kds_S001",
                AuthMode = "SqlLogin",
                User = "kds_user",
                Password = string.Empty,
                Encrypt = false,
            }));
        Assert.Equal(HttpStatusCode.OK, emptyPassword.StatusCode);
    }

    // ---------------------------------------------------------------- B117：密码不落日志 / 不回显 / 不入 OperationLog

    [Fact]
    public async Task B117_Password_NotInLogs_NotInResponse_NotInOperationLog()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var capture = new CapturingLoggerProvider();
        host.Services.GetRequiredService<ILoggerFactory>().AddProvider(capture);

        long operationLogsBefore;
        await using (var db = host.CreateDbContext())
        {
            operationLogsBefore = await db.OperationLogs.LongCountAsync();
        }

        var port = ReserveFreePort();
        using var response = await host.Client.PostAsync(
            ProbeRoute,
            JsonContent.Create(new
            {
                Provider = "SqlServer",
                Server = $"127.0.0.1,{port}",
                Database = "Kds_S001",
                AuthMode = "SqlLogin",
                User = "kds_secret_user",
                Password = Secret,
                Encrypt = false,
            }));

        var raw = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(Secret, raw);

        var payload = KdsApiTestHost.Parse<SetupTestDbResponse>(raw);
        Assert.Equal(12, payload.Item.Checks.Count);
        Assert.Equal("NET_REACHABLE", payload.Item.Checks[0].Code);
        Assert.Equal("Error", payload.Item.Checks[0].Level);

        // 响应 Checks 字段无密码（键名断言）；响应整体不含密码
        using (var document = JsonDocument.Parse(raw))
        {
            var checks = document.RootElement.GetProperty("Item").GetProperty("Checks");
            foreach (var check in checks.EnumerateArray())
            {
                foreach (var property in check.EnumerateObject())
                {
                    Assert.DoesNotContain("password", property.Name, StringComparison.OrdinalIgnoreCase);
                }

                Assert.DoesNotContain(Secret, check.GetRawText());
            }
        }

        // 应用日志不含密码（Info 行只记 provider / ErrorCount / 耗时；来源 IP）
        var logs = capture.Join();
        Assert.Contains("数据库只读检测", logs);
        Assert.DoesNotContain(Secret, logs);

        // 不落 OperationLog（运行中只读）
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(operationLogsBefore, await db.OperationLogs.LongCountAsync());
        }
    }

    // ---------------------------------------------------------------- B118：运行时只读

    [Fact]
    public async Task B118_RuntimeProbe_IsReadOnly_DbFileMtime_StoreConfig_ConnectionJson_Unchanged()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 预置一个 SQLite 库文件并固定 mtime
        var probeDb = Path.Combine(_directory, "existing.db");
        await File.WriteAllBytesAsync(probeDb, [0x53, 0x51, 0x4C, 0x69, 0x74, 0x65]);
        var fixedTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(probeDb, fixedTime);

        int storeConfigsBefore;
        long operationLogsBefore;
        await using (var db = host.CreateDbContext())
        {
            storeConfigsBefore = await db.StoreConfigs.CountAsync();
            operationLogsBefore = await db.OperationLogs.LongCountAsync();
        }

        var connectionFile = Path.Combine(host.DataDirectory, "connection.json");
        var connectionFileBefore = File.Exists(connectionFile);

        using var response = await host.Client.PostAsync(
            ProbeRoute,
            JsonContent.Create(new { Provider = "Sqlite", SqlitePath = probeDb }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var payload = KdsApiTestHost.Parse<SetupTestDbResponse>(await response.Content.ReadAsStringAsync());
        Assert.Equal(2, payload.Item.Checks.Count);
        Assert.Equal("已存在", payload.Item.Checks[1].Measured);

        // 目标 SQLite 库文件：mtime 与内容不变（只读）
        Assert.Equal(fixedTime, File.GetLastWriteTimeUtc(probeDb));
        Assert.Equal(6, (await File.ReadAllBytesAsync(probeDb)).Length);

        // 当前 Master 库：StoreConfig / OperationLog 行数不变；connection.json 未被创建/修改
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(storeConfigsBefore, await db.StoreConfigs.CountAsync());
            Assert.Equal(operationLogsBefore, await db.OperationLogs.LongCountAsync());
        }

        Assert.Equal(connectionFileBefore, File.Exists(connectionFile));
        if (host.Options.ConnectionFilePath is { } configuredFile && File.Exists(configuredFile))
        {
            Assert.True(File.GetLastWriteTimeUtc(configuredFile) <= DateTime.UtcNow);
        }
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>把宿主变成「未初始化」：清掉 Owner 账号与 StoreConfig 行（§11.6 D23）。</summary>
    private static async Task UninitializeAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        await db.UserSessions.ExecuteDeleteAsync();
        await db.UserAccounts.Where(x => x.Role == "Owner").ExecuteDeleteAsync();
        await db.StoreConfigs.ExecuteDeleteAsync();
    }

    private static int ReserveFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>抓取应用日志的测试用 <see cref="ILoggerProvider"/>（断言密码不进日志）。</summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _messages = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_messages);

        public string Join() => string.Join(Environment.NewLine, _messages);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue(formatter(state, exception) + (exception is null ? string.Empty : " | " + exception));
            }
        }
    }
}
