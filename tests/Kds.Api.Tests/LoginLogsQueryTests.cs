namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// <c>GET /api/Admin/LoginLogs</c> 过滤 / 排序 / 分页 / 权限 / 非法参数（方案 §3.6、§4 用例 13）。
/// </summary>
public sealed class LoginLogsQueryTests
{
    private const string Password = "Passw0rd!2026";

    [Fact]
    public async Task Owner_can_filter_sort_and_page_login_logs()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var offset = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 17, 12, 0, 0));
        DateTimeOffset At(int year, int month, int day, int hour, int minute, int second) =>
            new(year, month, day, hour, minute, second, offset);

        Guid aliceId = Guid.NewGuid();
        Guid bobId = Guid.NewGuid();
        var row1 = Row(host.Options.StoreId, "Login", "alice", aliceId, true, null, At(2026, 12, 16, 23, 59, 59), "1.1.1.1");
        var row2 = Row(host.Options.StoreId, "Login", "Alice", aliceId, false, "BadPassword", At(2026, 12, 17, 0, 0, 0), "1.1.1.2");
        var row3 = Row(host.Options.StoreId, "AdminAccess", "bob", bobId, true, null, At(2026, 12, 17, 12, 0, 0), "1.1.1.3");
        var row4 = Row(host.Options.StoreId, "Login", "alice2", aliceId, true, null, At(2026, 12, 17, 23, 59, 59), "1.1.1.4");
        var row5 = Row(host.Options.StoreId, "Login", "charlie", null, false, "NoSuchUser", At(2026, 12, 18, 0, 0, 0), null);

        await using (var db = host.CreateDbContext())
        {
            var existing = await db.LoginLogs.ToListAsync();
            db.LoginLogs.RemoveRange(existing);
            db.LoginLogs.AddRange(row1, row2, row3, row4, row5);
            await db.SaveChangesAsync();
        }

        // 默认：全部，OccurredAt DESC, Uid；Page=1 / PageSize=50
        var all = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs");
        Assert.Equal("OK", all.ErrorCode);
        Assert.Equal(5, all.Total);
        Assert.Equal(1, all.Page);
        Assert.Equal(50, all.PageSize);
        Assert.Equal(new[] { "charlie", "alice2", "bob", "Alice", "alice" }, all.Items.Select(x => x.UserName));
        var first = all.Items[0];
        Assert.Equal(row5.Uid, first.Uid);
        Assert.Equal("Login", first.EventType);
        Assert.Null(first.UserId);
        Assert.False(first.Success);
        Assert.Equal("NoSuchUser", first.FailReason);
        Assert.Null(first.IpAddress);
        Assert.Equal("UA-Test", first.UserAgent);
        Assert.Equal("1.1.1.1", all.Items.Single(x => x.Uid == row1.Uid).IpAddress);
        Assert.Equal("session-1", all.Items.Single(x => x.Uid == row1.Uid).SessionId);
        Assert.Equal(row1.OccurredAt, all.Items.Single(x => x.Uid == row1.Uid).OccurredAt);

        // from=yyyy-MM-dd 含当日 00:00；to=yyyy-MM-dd 排他到次日 00:00
        var day = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?from=2026-12-17&to=2026-12-17");
        Assert.Equal(3, day.Total);
        Assert.Equal(new[] { "alice2", "bob", "Alice" }, day.Items.Select(x => x.UserName));

        // 同日 from/to 合法（to 按次日 00:00 排他，结果即当日一天）
        var sameDay = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?from=2026-12-17&to=2026-12-17");
        Assert.Equal(3, sameDay.Total);

        var fromOnly = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?from=2026-12-17");
        Assert.Equal(4, fromOnly.Total);
        Assert.Equal("charlie", fromOnly.Items[0].UserName);

        var toOnly = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?to=2026-12-17");
        Assert.Equal(4, toOnly.Total);
        Assert.Equal("alice2", toOnly.Items[0].UserName);

        // 完整 ISO 8601
        var isoFrom = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?from=2026-12-17T12:00:00%2B08:00");
        Assert.Equal(3, isoFrom.Total);
        Assert.Equal(new[] { "charlie", "alice2", "bob" }, isoFrom.Items.Select(x => x.UserName));

        var isoTo = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?to=2026-12-17T00:00:00%2B08:00");
        Assert.Equal(1, isoTo.Total);
        Assert.Equal("alice", isoTo.Items[0].UserName);

        // userName 不区分大小写包含
        var byName = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?userName=ALICE");
        Assert.Equal(3, byName.Total);
        Assert.Equal(new[] { "alice2", "Alice", "alice" }, byName.Items.Select(x => x.UserName));

        // success / eventType
        var failed = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?success=false");
        Assert.Equal(2, failed.Total);
        Assert.Equal(new[] { "charlie", "Alice" }, failed.Items.Select(x => x.UserName));

        var access = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?eventType=AdminAccess");
        Assert.Equal(1, access.Total);
        Assert.Equal("bob", access.Items[0].UserName);

        // 分页
        var page2 = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?page=2&pageSize=2");
        Assert.Equal(5, page2.Total);
        Assert.Equal(2, page2.Page);
        Assert.Equal(2, page2.PageSize);
        Assert.Equal(new[] { "bob", "Alice" }, page2.Items.Select(x => x.UserName));

        // pageSize > 200 截断到 200
        var big = await host.GetAsync<LoginLogListResponse>("/api/Admin/LoginLogs?pageSize=500");
        Assert.Equal(200, big.PageSize);
        Assert.Equal(5, big.Items.Count);
    }

    [Fact]
    public async Task Invalid_query_parameters_return_400_validation_failed_with_reason()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var cases = new (string Query, string Reason)[]
        {
            ("from=abc", "InvalidFrom"),
            ("to=abc", "InvalidTo"),
            ("from=2026-12-18&to=2026-12-17", "InvalidDateRange"),
            ("from=2026-12-17T00:00:00%2B08:00&to=2026-12-17T00:00:00%2B08:00", "InvalidDateRange"),
            ("success=1", "InvalidSuccess"),
            ("eventType=Foo", "InvalidEventType"),
            ("page=0", "InvalidPage"),
            ("page=abc", "InvalidPage"),
            ("pageSize=0", "InvalidPageSize"),
            ("pageSize=abc", "InvalidPageSize"),
        };

        foreach (var (query, reason) in cases)
        {
            using var response = await host.Client.GetAsync($"/api/Admin/LoginLogs?{query}");
            var actualBody = await response.Content.ReadAsStringAsync();
            Assert.True(
                HttpStatusCode.BadRequest == response.StatusCode,
                $"query={query} 期望 400，实际 {(int)response.StatusCode}：{actualBody}");
            var error = KdsApiTestHost.Parse<ApiError>(actualBody);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal(reason, error.Reason);
        }
    }

    [Fact]
    public async Task LoginLogs_requires_session_and_account_manage_permission()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("llmanager", Password, accountType: "Admin", role: "Manager");
        await host.SeedAccountAsync("llviewer", Password, accountType: "Admin", role: "Viewer");

        // 无会话 → 401 AUTH_REQUIRED
        using var anonymous = host.CreateAnonymousClient();
        using (var response = await anonymous.GetAsync("/api/Admin/LoginLogs"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
            Assert.Equal("NotAuthenticated", error.Reason);
        }

        // Manager → 403 MissingPermission:ACCOUNT_MANAGE
        using var manager = host.CreateAnonymousClient();
        manager.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(manager, "llmanager", Password)).Status);
        using (var response = await manager.GetAsync("/api/Admin/LoginLogs"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingPermission:ACCOUNT_MANAGE", error.Reason);
        }

        // Viewer → 403 MissingPermission:ACCOUNT_MANAGE
        using var viewer = host.CreateAnonymousClient();
        viewer.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(viewer, "llviewer", Password)).Status);
        using (var response = await viewer.GetAsync("/api/Admin/LoginLogs"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("MissingPermission:ACCOUNT_MANAGE", error.Reason);
        }

        // Owner（宿主预置会话）→ 200
        using (var response = await host.Client.GetAsync("/api/Admin/LoginLogs"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = KdsApiTestHost.Parse<LoginLogListResponse>(await response.Content.ReadAsStringAsync());
            Assert.Equal("OK", body.ErrorCode);
        }
    }

    private static LoginLog Row(
        string storeId,
        string eventType,
        string userName,
        Guid? userId,
        bool success,
        string? failReason,
        DateTimeOffset occurredAt,
        string? ipAddress) =>
        new()
        {
            Uid = Guid.NewGuid(),
            StoreId = storeId,
            EventType = eventType,
            UserName = userName,
            UserId = userId,
            Success = success,
            FailReason = failReason,
            IpAddress = ipAddress,
            UserAgent = "UA-Test",
            SessionId = "session-1",
            OccurredAt = occurredAt,
        };

    private sealed record LoginAttempt(HttpStatusCode Status);

    private static async Task<LoginAttempt> LoginAsync(HttpClient client, string userName, string password)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
        {
            Content = JsonContent.Create(new AuthLoginRequest(userName, password)),
        };
        request.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using var response = await client.SendAsync(request);
        return new LoginAttempt(response.StatusCode);
    }
}
