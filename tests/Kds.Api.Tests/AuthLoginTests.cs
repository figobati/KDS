namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Core.Auth;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 管理端登录 / 会话 / 防枚举 / 锁定 / 大小写 / 超时 / 登出 / 入参 / 无明文口令 契约测试（方案 §4 用例 1–7、11–14、16）。
/// </summary>
public sealed class AuthLoginTests
{
    private const string Password = "Passw0rd!2026";

    [Fact]
    public async Task Case1_Me_without_cookie_is_401_and_Login_without_csrf_is_403_without_login_log()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        using var anon = host.CreateAnonymousClient();

        using var me = await anon.GetAsync("/api/Auth/Me");
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
        var meError = KdsApiTestHost.Parse<ApiError>(await me.Content.ReadAsStringAsync());
        Assert.Equal("AUTH_REQUIRED", meError.ErrorCode);
        Assert.Equal("NotAuthenticated", meError.Reason);
        Assert.Equal("未登录或登录已过期", meError.ErrorMessage);

        using var content = JsonContent.Create(new AuthLoginRequest("admin", Password));
        using var login = await anon.PostAsync("/api/Auth/Login", content);
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.False(login.Headers.Contains("Set-Cookie"));
        var loginError = KdsApiTestHost.Parse<ApiError>(await login.Content.ReadAsStringAsync());
        Assert.Equal("FORBIDDEN", loginError.ErrorCode);
        Assert.Equal("MissingCsrfHeader", loginError.Reason);

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.LoginLogs.CountAsync());
        Assert.False(await db.UserAccounts.AnyAsync(x => x.LastLoginAt != null));
    }

    [Fact]
    public async Task Case2_Login_success_issues_cookie_session_and_single_login_log()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("admin", Password, mustChangePassword: true);
        using var anon = host.CreateAnonymousClient();

        var attempt = await LoginAsync(anon, "admin", Password, userAgent: "KdsAuthTest/1.0");
        Assert.Equal(HttpStatusCode.OK, attempt.Status);
        var raw = attempt.Body;

        var auth = KdsApiTestHost.Parse<AuthResponse>(raw);
        Assert.Equal("OK", auth.ErrorCode);
        Assert.Equal("admin", auth.User.UserName);
        Assert.Equal("Admin", auth.User.AccountType);
        Assert.Equal("Owner", auth.User.Role);
        Assert.True(auth.User.CanAccessAdmin);
        Assert.True(auth.User.MustChangePassword);
        Assert.Equal(11, auth.User.Permissions.Count);
        Assert.Contains("CONFIG_EDIT", auth.User.Permissions);
        Assert.Contains("ACCOUNT_MANAGE", auth.User.Permissions);
        Assert.True(auth.User.CanOperate);
        Assert.True(auth.User.CanManageUndo);
        Assert.True(auth.User.CanConfig);
        Assert.Equal(30, auth.Session.IdleTimeoutMinutes);
        Assert.NotNull(auth.Session.ExpiresAt);

        var setCookie = attempt.SetCookie;
        Assert.NotNull(setCookie);
        Assert.Contains("Kds.AdminSession=", setCookie);
        Assert.Contains("Path=/", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("HttpOnly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("SameSite=Lax", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Max-Age", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Expires", setCookie, StringComparison.OrdinalIgnoreCase);
        var token = ExtractCookieToken(setCookie);

        await using var db = host.CreateDbContext();
        var session = await db.UserSessions.SingleAsync(x => x.TokenHash == SessionTokens.HashToken(token));
        Assert.NotEqual(token, session.TokenHash);
        Assert.Equal(64, session.TokenHash.Length);
        Assert.Equal("Admin", session.SessionType);
        Assert.Null(session.TerminalId);
        Assert.Null(session.DeviceKey);
        Assert.Equal(TimeSpan.FromHours(12), session.ExpiresAt!.Value - session.CreatedAt);
        Assert.Equal(session.CreatedAt, session.LastSeenAt);
        Assert.Null(session.RevokedAt);
        Assert.Null(session.RevokedReason);
        Assert.Equal(0, session.RotationCount);
        Assert.Equal("127.0.0.1", session.IpAddress);
        Assert.Equal("KdsAuthTest/1.0", session.UserAgent);

        var account = await db.UserAccounts.SingleAsync(x => x.UserName == "admin");
        Assert.Equal(account.Uid, session.UserId);
        Assert.NotNull(account.LastLoginAt);
        Assert.Equal(0, account.FailedLoginCount);
        Assert.Null(account.LockedUntil);

        // 登录成功只写 1 行 LoginLog（EventType=Login），不算 AdminAccess
        var log = await db.LoginLogs.SingleAsync();
        Assert.Equal("Login", log.EventType);
        Assert.True(log.Success);
        Assert.Null(log.FailReason);
        Assert.Equal("admin", log.UserName);
        Assert.Equal(account.Uid, log.UserId);
        Assert.Equal(session.Uid.ToString("N"), log.SessionId);
        Assert.Equal("127.0.0.1", log.IpAddress);
        Assert.Equal("KdsAuthTest/1.0", log.UserAgent);
        Assert.Equal(session.CreatedAt, log.OccurredAt);

        // 响应体不得出现明文口令
        Assert.DoesNotContain(Password, raw, StringComparison.Ordinal);

        // 带 Cookie 请求 Me → 200 且不再写 LoginLog
        using var me = await anon.GetAsync("/api/Auth/Me");
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        var meAuth = KdsApiTestHost.Parse<AuthResponse>(await me.Content.ReadAsStringAsync());
        Assert.Equal("OK", meAuth.ErrorCode);
        Assert.Equal("Owner", meAuth.User.Role);
        Assert.Equal(1, await db.LoginLogs.CountAsync());
    }

    [Fact]
    public async Task Case3_Anti_enumeration_all_failure_responses_are_byte_identical()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("badpwd", Password, accountType: "Admin", role: "Owner");
        await host.SeedAccountAsync("opuser", Password, accountType: "Operator", role: null);
        await host.SeedAccountAsync("disabled", Password, accountType: "Admin", role: "Owner", isEnabled: false);
        await host.SeedAccountAsync("nopassword", password: null, accountType: "Admin", role: "Owner");
        await host.SeedAccountAsync("locked", Password, accountType: "Admin", role: "Owner");
        await host.SeedAccountAsync("weirdhash", Password, accountType: "Admin", role: "Owner");

        await using (var db = host.CreateDbContext())
        {
            var locked = await db.UserAccounts.SingleAsync(x => x.UserName == "locked");
            locked.LockedUntil = DateTimeOffset.Now.AddMinutes(15);
            var weird = await db.UserAccounts.SingleAsync(x => x.UserName == "weirdhash");
            weird.PasswordHash = "argon2id$AAAA";
            await db.SaveChangesAsync();
        }

        using var anon = host.CreateAnonymousClient();
        var attempts = new[]
        {
            await LoginAsync(anon, "ghost", Password),
            await LoginAsync(anon, "badpwd", "WrongPassword!"),
            await LoginAsync(anon, "opuser", Password),
            await LoginAsync(anon, "disabled", Password),
            await LoginAsync(anon, "nopassword", Password),
            await LoginAsync(anon, "locked", Password),
            await LoginAsync(anon, "weirdhash", Password),
        };

        foreach (var attempt in attempts)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, attempt.Status);
            Assert.Null(attempt.SetCookie);
        }

        // 7 种失败响应逐字节相同
        Assert.All(attempts, attempt => Assert.Equal(attempts[0].Body, attempt.Body));
        var error = KdsApiTestHost.Parse<ApiError>(attempts[0].Body);
        Assert.Equal("AUTH_FAILED", error.ErrorCode);
        Assert.Equal("账号或密码错误", error.ErrorMessage);
        Assert.Null(error.Reason);

        await using var verifyDb = host.CreateDbContext();
        var logs = await verifyDb.LoginLogs.AsNoTracking().ToListAsync();
        Assert.Equal(7, logs.Count);
        Assert.All(logs, log =>
        {
            Assert.Equal("Login", log.EventType);
            Assert.False(log.Success);
            Assert.Equal("127.0.0.1", log.IpAddress);
        });

        Assert.Equal("NoSuchUser", logs.Single(x => x.UserName == "ghost").FailReason);
        Assert.Null(logs.Single(x => x.UserName == "ghost").UserId);
        Assert.Equal("BadPassword", logs.Single(x => x.UserName == "badpwd").FailReason);
        Assert.Equal("NotAdmin", logs.Single(x => x.UserName == "opuser").FailReason);
        Assert.Equal("Disabled", logs.Single(x => x.UserName == "disabled").FailReason);
        Assert.Equal("MustChangePassword", logs.Single(x => x.UserName == "nopassword").FailReason);
        Assert.Equal("LockedOut", logs.Single(x => x.UserName == "locked").FailReason);
        Assert.Equal("BadPassword", logs.Single(x => x.UserName == "weirdhash").FailReason);

        // 计数只在 BadPassword 时累加；其余不改
        Assert.Equal(1, (await verifyDb.UserAccounts.SingleAsync(x => x.UserName == "badpwd")).FailedLoginCount);
        Assert.Equal(0, (await verifyDb.UserAccounts.SingleAsync(x => x.UserName == "opuser")).FailedLoginCount);
        Assert.Equal(0, (await verifyDb.UserAccounts.SingleAsync(x => x.UserName == "disabled")).FailedLoginCount);
        Assert.Equal(0, (await verifyDb.UserAccounts.SingleAsync(x => x.UserName == "nopassword")).FailedLoginCount);
        Assert.Equal(1, (await verifyDb.UserAccounts.SingleAsync(x => x.UserName == "weirdhash")).FailedLoginCount);
        var lockedAccount = await verifyDb.UserAccounts.SingleAsync(x => x.UserName == "locked");
        Assert.Equal(0, lockedAccount.FailedLoginCount);
        Assert.True(lockedAccount.LockedUntil > DateTimeOffset.Now.AddMinutes(10));
    }

    [Fact]
    public async Task Case4_Five_bad_passwords_lock_for_15_minutes_and_expired_lock_recovers()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("lockuser", Password, accountType: "Admin", role: "Owner");
        using var anon = host.CreateAnonymousClient();

        var bodies = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var attempt = await LoginAsync(anon, "lockuser", "WrongPassword!");
            Assert.Equal(HttpStatusCode.Unauthorized, attempt.Status);
            bodies.Add(attempt.Body);
        }

        Assert.All(bodies, body => Assert.Equal(bodies[0], body));

        DateTimeOffset? lockedUntil;
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "lockuser");
            Assert.Equal(0, account.FailedLoginCount);
            Assert.NotNull(account.LockedUntil);
            lockedUntil = account.LockedUntil;
            Assert.InRange(
                account.LockedUntil!.Value,
                DateTimeOffset.Now.AddMinutes(14),
                DateTimeOffset.Now.AddMinutes(16));
            Assert.Equal(5, await db.LoginLogs.CountAsync(x => x.UserName == "lockuser" && x.FailReason == "BadPassword"));
        }

        // 第 6 次（口令正确）→ 仍 401，FailReason=LockedOut，不改计数与锁定时刻
        var lockedAttempt = await LoginAsync(anon, "lockuser", Password);
        Assert.Equal(HttpStatusCode.Unauthorized, lockedAttempt.Status);
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "lockuser");
            Assert.Equal(0, account.FailedLoginCount);
            Assert.Equal(lockedUntil, account.LockedUntil);
            var lockUserLogs = await db.LoginLogs.Where(x => x.UserName == "lockuser").ToListAsync();
            Assert.Equal(6, lockUserLogs.Count);
            Assert.Single(lockUserLogs, x => x.FailReason == "LockedOut");
        }

        // 锁定到期后正确口令 → 200，计数清零、LockedUntil 清空
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "lockuser");
            account.LockedUntil = DateTimeOffset.Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        var ok = await LoginAsync(anon, "lockuser", Password);
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "lockuser");
            Assert.Equal(0, account.FailedLoginCount);
            Assert.Null(account.LockedUntil);
            Assert.NotNull(account.LastLoginAt);
            Assert.Equal(1, await db.LoginLogs.CountAsync(x => x.UserName == "lockuser" && x.Success));
        }
    }

    [Fact]
    public async Task Case4b_LoginLockoutCount_zero_never_locks()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("nolock", Password, accountType: "Admin", role: "Owner");
        await using (var db = host.CreateDbContext())
        {
            var config = await db.StoreConfigs.SingleAsync(x => x.StoreId == host.Options.StoreId);
            config.LoginLockoutCount = 0;
            await db.SaveChangesAsync();
        }

        using var anon = host.CreateAnonymousClient();
        for (var i = 0; i < 6; i++)
        {
            var attempt = await LoginAsync(anon, "nolock", "WrongPassword!");
            Assert.Equal(HttpStatusCode.Unauthorized, attempt.Status);
        }

        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "nolock");
            Assert.Equal(6, account.FailedLoginCount);
            Assert.Null(account.LockedUntil);
            Assert.Equal(6, await db.LoginLogs.CountAsync(x => x.UserName == "nolock" && x.FailReason == "BadPassword"));
        }
    }

    [Fact]
    public async Task Case5_UserName_lookup_is_trimmed_and_case_insensitive()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("admin", Password, accountType: "Admin", role: "Owner");
        using var anon = host.CreateAnonymousClient();

        var upper = await LoginAsync(anon, "ADMIN", Password);
        Assert.Equal(HttpStatusCode.OK, upper.Status);

        var padded = await LoginAsync(anon, " admin ", Password);
        Assert.Equal(HttpStatusCode.OK, padded.Status);

        await using var db = host.CreateDbContext();
        var logs = await db.LoginLogs.AsNoTracking().Where(x => x.Success && x.EventType == "Login").ToListAsync();
        Assert.Equal(2, logs.Count);
        Assert.Contains(logs, x => x.UserName == "ADMIN");
        Assert.Contains(logs, x => x.UserName == "admin");
        Assert.DoesNotContain(logs, x => x.UserName != x.UserName!.Trim());
    }

    [Fact]
    public async Task Case6_Session_idle_and_absolute_timeouts_revoke_with_reason()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("sessionuser", Password, accountType: "Admin", role: "Owner");

        // 闲置超时 + 30s 节流
        using var client = host.CreateAnonymousClient();
        client.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        var login1 = await LoginAsync(client, "sessionuser", Password);
        Assert.Equal(HttpStatusCode.OK, login1.Status);
        var token1 = login1.Token!;
        var hash1 = SessionTokens.HashToken(token1);

        using (var me = await client.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }

        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == hash1);
            var createdAt = session.CreatedAt;
            Assert.Equal(createdAt, session.LastSeenAt); // 30s 内不回写
            session.LastSeenAt = DateTimeOffset.Now.AddSeconds(-60);
            await db.SaveChangesAsync();
        }

        using (var me = await client.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }

        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == hash1);
            Assert.True(session.LastSeenAt > DateTimeOffset.Now.AddSeconds(-5));
            session.LastSeenAt = DateTimeOffset.Now.AddMinutes(-31);
            await db.SaveChangesAsync();
        }

        using (var me = await client.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await me.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
            Assert.Equal("SessionExpired", error.Reason);
            Assert.Equal("未登录或登录已过期", error.ErrorMessage);
        }

        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == hash1);
            Assert.NotNull(session.RevokedAt);
            Assert.Equal("IdleTimeout", session.RevokedReason);
        }

        // 已撤销 → SessionRevoked
        using (var me = await client.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await me.Content.ReadAsStringAsync());
            Assert.Equal("SessionRevoked", error.Reason);
        }

        // 绝对上限（ExpiresAt）→ SessionExpired + RevokedReason=Expired
        using var client2 = host.CreateAnonymousClient();
        client2.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        var login2 = await LoginAsync(client2, "sessionuser", Password);
        Assert.Equal(HttpStatusCode.OK, login2.Status);
        var hash2 = SessionTokens.HashToken(login2.Token!);
        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == hash2);
            session.ExpiresAt = DateTimeOffset.Now.AddSeconds(-1);
            await db.SaveChangesAsync();
        }

        using (var me = await client2.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await me.Content.ReadAsStringAsync());
            Assert.Equal("SessionExpired", error.Reason);
        }

        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == hash2);
            Assert.NotNull(session.RevokedAt);
            Assert.Equal("Expired", session.RevokedReason);
        }

        // 持续活动（每 <30min）可一直用到 CreatedAt+12h
        using var client3 = host.CreateAnonymousClient();
        var login3 = await LoginAsync(client3, "sessionuser", Password);
        Assert.Equal(HttpStatusCode.OK, login3.Status);
        var hash3 = SessionTokens.HashToken(login3.Token!);
        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == hash3);
            session.CreatedAt = DateTimeOffset.Now.AddHours(-11);
            session.ExpiresAt = DateTimeOffset.Now.AddHours(1);
            session.LastSeenAt = DateTimeOffset.Now.AddMinutes(-10);
            await db.SaveChangesAsync();
        }

        using (var me = await client3.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
        }
    }

    [Fact]
    public async Task Case12_Logout_is_idempotent_revokes_session_and_does_not_write_login_log()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("logoutuser", Password, accountType: "Admin", role: "Owner");
        using var client = host.CreateAnonymousClient();
        client.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);

        var login = await LoginAsync(client, "logoutuser", Password);
        Assert.Equal(HttpStatusCode.OK, login.Status);
        var token = login.Token!;
        var hash = SessionTokens.HashToken(token);

        using (var logout = await client.PostAsync("/api/Auth/Logout", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, logout.StatusCode);
            var setCookie = Assert.Single(logout.Headers.GetValues("Set-Cookie"));
            Assert.Contains("Kds.AdminSession=", setCookie);
            Assert.Contains("Max-Age=0", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("HttpOnly", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("SameSite=Lax", setCookie, StringComparison.OrdinalIgnoreCase);
            var body = KdsApiTestHost.Parse<AuthLogoutResponse>(await logout.Content.ReadAsStringAsync());
            Assert.Equal("OK", body.ErrorCode);
        }

        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == hash);
            Assert.NotNull(session.RevokedAt);
            Assert.Equal("Logout", session.RevokedReason);
            Assert.Equal(1, await db.LoginLogs.CountAsync());
        }

        // 旧 Cookie 再请求 → SessionRevoked
        using var stale = host.CreateClientWithSession(token);
        using (var me = await stale.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await me.Content.ReadAsStringAsync());
            Assert.Equal("SessionRevoked", error.Reason);
        }

        // 无 Cookie 登出 → 仍 200（幂等）
        using var noCookie = host.CreateAnonymousClient();
        noCookie.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using (var logout2 = await noCookie.PostAsync("/api/Auth/Logout", content: null))
        {
            Assert.Equal(HttpStatusCode.OK, logout2.StatusCode);
        }

        // 缺 CSRF 头 → 403 FORBIDDEN MissingCsrfHeader
        using var noCsrf = host.CreateAnonymousClient();
        using (var logout3 = await noCsrf.PostAsync("/api/Auth/Logout", content: null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, logout3.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await logout3.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingCsrfHeader", error.Reason);
        }
    }

    [Fact]
    public async Task Case14_Login_input_validation_rejects_before_lookup_and_never_writes_login_log()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        using var anon = host.CreateAnonymousClient();

        var cases = new (string UserName, string Password, string Reason)[]
        {
            (string.Empty, Password, "UserNameRequired"),
            ("   ", Password, "UserNameRequired"),
            (new string('a', 65), Password, "UserNameTooLong"),
            ("admin", string.Empty, "PasswordRequired"),
            ("admin", new string('p', 129), "PasswordTooLong"),
        };

        foreach (var (userName, password, reason) in cases)
        {
            var attempt = await LoginAsync(anon, userName, password);
            Assert.Equal(HttpStatusCode.BadRequest, attempt.Status);
            var error = KdsApiTestHost.Parse<ApiError>(attempt.Body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal(reason, error.Reason);
        }

        // 坏 JSON → 400 VALIDATION_FAILED（沿用 MapApiExceptionsAsync）
        using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login"))
        {
            request.Headers.Add("X-Kds-Request", "1");
            request.Content = new StringContent("{ not json", Encoding.UTF8, "application/json");
            using var response = await anon.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        }

        await using var db = host.CreateDbContext();
        Assert.Equal(0, await db.LoginLogs.CountAsync());
    }

    [Fact]
    public async Task Case16_No_plaintext_password_in_responses_login_logs_database_or_logs()
    {
        const string secret = "Zq9!Vault-Secret-2026";
        const string wrong = "Zq9!Vault-Wrong-2026";

        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("vaultuser", secret, accountType: "Admin", role: "Owner");
        using var anon = host.CreateAnonymousClient();

        var failed = await LoginAsync(anon, "vaultuser", wrong);
        Assert.Equal(HttpStatusCode.Unauthorized, failed.Status);
        Assert.DoesNotContain(wrong, failed.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, failed.Body, StringComparison.Ordinal);

        var success = await LoginAsync(anon, "vaultuser", secret);
        Assert.Equal(HttpStatusCode.OK, success.Status);
        Assert.DoesNotContain(secret, success.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(wrong, success.Body, StringComparison.Ordinal);

        await using (var db = host.CreateDbContext())
        {
            var logs = await db.LoginLogs.AsNoTracking().ToListAsync();
            Assert.Equal(2, logs.Count);
            Assert.All(logs, log =>
            {
                Assert.DoesNotContain(secret, log.UserName, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, log.FailReason ?? string.Empty, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, log.UserAgent ?? string.Empty, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, log.IpAddress ?? string.Empty, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, log.SessionId ?? string.Empty, StringComparison.Ordinal);
            });

            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "vaultuser");
            Assert.NotEqual(secret, account.PasswordHash);
            Assert.NotEqual(secret, account.PasswordSalt);
            Assert.StartsWith("pbkdf2-sha256$", account.PasswordHash);
        }

        // 数据目录内所有文件（库 + 可能的日志）不得出现明文口令
        foreach (var file in Directory.EnumerateFiles(host.DataDirectory, "*", SearchOption.AllDirectories))
        {
            var text = Encoding.UTF8.GetString(await File.ReadAllBytesAsync(file));
            Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
            Assert.DoesNotContain(wrong, text, StringComparison.Ordinal);
        }
    }

    private sealed record LoginAttempt(HttpStatusCode Status, string Body, string? Token, string? SetCookie);

    private static async Task<LoginAttempt> LoginAsync(
        HttpClient client,
        string userName,
        string password,
        bool withCsrf = true,
        string? userAgent = null)
    {
        using var request = CreateLoginRequest(userName, password, withCsrf, userAgent);
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var setCookie = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault() : null;
        var token = setCookie is null ? null : ExtractCookieToken(setCookie);
        return new LoginAttempt(response.StatusCode, body, token, setCookie);
    }

    private static HttpRequestMessage CreateLoginRequest(string userName, string password, bool withCsrf, string? userAgent)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
        {
            Content = JsonContent.Create(new AuthLoginRequest(userName, password)),
        };
        if (withCsrf)
        {
            request.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        }

        if (userAgent is not null)
        {
            request.Headers.Add("User-Agent", userAgent);
        }

        return request;
    }

    private static string ExtractCookieToken(string setCookie)
    {
        var first = setCookie.Split(';')[0].Trim();
        var index = first.IndexOf('=');
        Assert.True(index > 0);
        return first[(index + 1)..];
    }
}
