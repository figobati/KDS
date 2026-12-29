namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Core.Auth;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 写端点门禁矩阵 / AdminAccess 留痕 / 会话撤销立即生效 / 端点标注守卫（方案 §4 用例 7、10、11、15）。
/// </summary>
public sealed class AdminAccessGateTests
{
    private const string Password = "Passw0rd!2026";

    [Fact]
    public async Task Case15_Guard_all_admin_and_auth_non_get_endpoints_have_admin_policy_metadata()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var endpoints = host.Services.GetRequiredService<EndpointDataSource>().Endpoints;

        var guarded = new List<string>();
        foreach (var endpoint in endpoints.OfType<RouteEndpoint>())
        {
            var raw = endpoint.RoutePattern.RawText ?? string.Empty;
            if (!raw.StartsWith("/api/Admin", StringComparison.OrdinalIgnoreCase)
                && !raw.StartsWith("/api/Auth", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [];
            var policy = endpoint.Metadata.GetMetadata<AdminEndpointPolicy>();
            foreach (var method in methods)
            {
                if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))
                {
                    continue;
                }

                Assert.True(policy is not null, $"非 GET 端点缺 AdminEndpointPolicy 标注：{method} {raw}");
                guarded.Add($"{method} {raw}");
            }
        }

        // 17 个既有写端点（含 WindowControls）+ CardRows + Login + Logout + AdminAccess = 21
        // + 语音模板管理 4 个写端点（PUT/DELETE VoiceTemplates/{kind}/{lang} + Preview + Rollback）= 25
        // + 沽清审批流 2 个写端点（Approve + Release）= 27
        // + 报损补归因 1 个写端点（POST /api/Admin/voids/{detailId:guid}/Reason）= 28
        // + 归档导出 1 个写端点（POST /api/Admin/Archive/Export，卡 4）= 29
        // + 跨日恢复 1 个写端点（POST /api/Admin/CrossDay/Resume，卡 7）= 30
        // + 数据库只读检测 1 个写端点（POST /api/Admin/Setup/TestDb，卡 9：未初始化可匿名，已初始化 DB_ADMIN）= 31
        // + 语音播报 2 个窄写端点（PUT /api/Admin/terminals/{uid}/Voice + PUT /api/Admin/StoreConfig/Voice，语音卡 5）= 33
        // + 打印子系统 13 个写端点（打印机 POST/PUT/DELETE + Test + ClearQueue、规则 POST/PUT/DELETE、
        //   模板 POST/PUT/DELETE、Preview、Jobs/Reprint）= 46
        // + 本地打印窄写端点 1 个（PUT /api/Admin/terminals/{uid}/Print，本地打印卡 1）= 47
        Assert.Equal(47, guarded.Count);
        Assert.Contains("PUT /api/Admin/terminals/{uid:guid}/Print", guarded);
        Assert.Contains("PUT /api/Admin/terminals/{uid:guid}/Voice", guarded);
        Assert.Contains("PUT /api/Admin/StoreConfig/Voice", guarded);
        Assert.Contains("POST /api/Admin/Setup/TestDb", guarded);
        Assert.Contains("POST /api/Admin/Archive/Export", guarded);
        Assert.Contains("POST /api/Admin/CrossDay/Resume", guarded);
        Assert.Contains("POST /api/Admin/SoldOuts/{uid:guid}/Approve", guarded);
        Assert.Contains("POST /api/Admin/SoldOuts/{uid:guid}/Release", guarded);
        Assert.Contains("POST /api/Admin/voids/{detailId:guid}/Reason", guarded);
        Assert.Contains("PUT /api/Admin/VoiceTemplates/{kind}/{lang}", guarded);
        Assert.Contains("DELETE /api/Admin/VoiceTemplates/{kind}/{lang}", guarded);
        Assert.Contains("POST /api/Admin/VoiceTemplates/Preview", guarded);
        Assert.Contains("POST /api/Admin/VoiceTemplates/{kind}/{lang}/Rollback", guarded);
        Assert.Contains("POST /api/Admin/Print/Printers", guarded);
        Assert.Contains("POST /api/Admin/Print/Printers/{uid:guid}/ClearQueue", guarded);
        Assert.Contains("POST /api/Admin/Print/Jobs/{jobId:guid}/Reprint", guarded);
        Assert.Contains("POST /api/Admin/Print/Preview", guarded);
        Assert.Contains("POST /api/Admin/terminals", guarded);
        Assert.Contains("PUT /api/Admin/terminals/{uid:guid}/WindowControls", guarded);
        Assert.Contains("PUT /api/Admin/terminals/{uid:guid}/CardRows", guarded);
        Assert.Contains("POST /api/Admin/stations", guarded);
        Assert.Contains("POST /api/Admin/tables", guarded);
        Assert.Contains("POST /api/Admin/dishes", guarded);
        Assert.Contains("POST /api/Admin/voids", guarded);
        Assert.Contains("POST /api/Admin/soldouts", guarded);
        Assert.Contains("POST /api/Admin/unable-to-cook", guarded);
        Assert.Contains("POST /api/Admin/crossday/close", guarded);
        Assert.Contains("POST /api/Auth/Login", guarded);
        Assert.Contains("POST /api/Auth/Logout", guarded);
        Assert.Contains("POST /api/Auth/AdminAccess", guarded);

        var mePolicy = FindPolicy(endpoints, "/api/Auth/Me", "GET");
        Assert.NotNull(mePolicy);
        Assert.True(mePolicy!.SessionRequired);
        Assert.Null(mePolicy.Permission);

        var adminAccessPolicy = FindPolicy(endpoints, "/api/Auth/AdminAccess", "POST");
        Assert.NotNull(adminAccessPolicy);
        Assert.True(adminAccessPolicy!.SessionRequired);
        Assert.Null(adminAccessPolicy.Permission);

        var loginPolicy = FindPolicy(endpoints, "/api/Auth/Login", "POST");
        Assert.NotNull(loginPolicy);
        Assert.False(loginPolicy!.SessionRequired);
        Assert.Null(loginPolicy.Permission);

        var logoutPolicy = FindPolicy(endpoints, "/api/Auth/Logout", "POST");
        Assert.NotNull(logoutPolicy);
        Assert.False(logoutPolicy!.SessionRequired);
        Assert.Null(logoutPolicy.Permission);

        // 数据库只读检测（设计 routing-selfcheck-and-dbsetup.md §11.6 D23）：已初始化需会话 + DB_ADMIN；未初始化允许匿名（仅此一个例外）
        var setupTestDbPolicy = FindPolicy(endpoints, "/api/Admin/Setup/TestDb", "POST");
        Assert.NotNull(setupTestDbPolicy);
        Assert.True(setupTestDbPolicy!.SessionRequired);
        Assert.Equal(AdminPermission.DbAdmin, setupTestDbPolicy.Permission);
        Assert.True(setupTestDbPolicy.AllowUninitialized);

        // 未初始化匿名的例外清单只允许这一个端点（防后加的端点随手放开匿名入口）
        var uninitializedExceptions = endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<AdminEndpointPolicy>() is { AllowUninitialized: true })
            .Select(e => $"{string.Join(',', e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? [])} {e.RoutePattern.RawText}")
            .ToArray();
        Assert.Equal(["POST /api/Admin/Setup/TestDb"], uninitializedExceptions);

        var loginLogsPolicy = FindPolicy(endpoints, "/api/Admin/LoginLogs", "GET");
        Assert.NotNull(loginLogsPolicy);
        Assert.True(loginLogsPolicy!.SessionRequired);
        Assert.Equal(AdminPermission.AccountManage, loginLogsPolicy.Permission);

        var terminalPolicy = FindPolicy(endpoints, "/api/Admin/terminals", "POST");
        Assert.NotNull(terminalPolicy);
        Assert.Equal(AdminPermission.ConfigEdit, terminalPolicy!.Permission);

        var windowPolicy = FindPolicy(endpoints, "/api/Admin/terminals/{uid:guid}/WindowControls", "PUT");
        Assert.NotNull(windowPolicy);
        Assert.Equal(AdminPermission.ConfigEdit, windowPolicy!.Permission);

        var cardRowsPolicy = FindPolicy(endpoints, "/api/Admin/terminals/{uid:guid}/CardRows", "PUT");
        Assert.NotNull(cardRowsPolicy);
        Assert.Equal(AdminPermission.ConfigEdit, cardRowsPolicy!.Permission);

        // 本地打印卡1 窄写端点（设计 terminal-direct-printing §5.2）：写端点 ConfigEdit + 会话
        var terminalPrintPolicy = FindPolicy(endpoints, "/api/Admin/terminals/{uid:guid}/Print", "PUT");
        Assert.NotNull(terminalPrintPolicy);
        Assert.True(terminalPrintPolicy!.SessionRequired);
        Assert.Equal(AdminPermission.ConfigEdit, terminalPrintPolicy.Permission);

        var terminalVoicePolicy = FindPolicy(endpoints, "/api/Admin/terminals/{uid:guid}/Voice", "PUT");
        Assert.NotNull(terminalVoicePolicy);
        Assert.True(terminalVoicePolicy!.SessionRequired);
        Assert.Equal(AdminPermission.ConfigEdit, terminalVoicePolicy.Permission);

        var storeVoicePolicy = FindPolicy(endpoints, "/api/Admin/StoreConfig/Voice", "PUT");
        Assert.NotNull(storeVoicePolicy);
        Assert.True(storeVoicePolicy!.SessionRequired);
        Assert.Equal(AdminPermission.ConfigEdit, storeVoicePolicy.Permission);

        // 语音模板管理端点（设计 voice-call.md §6.1）：写端点 ConfigEdit + 会话；新 GET 端点 RequireAdminSession
        var voiceSavePolicy = FindPolicy(endpoints, "/api/Admin/VoiceTemplates/{kind}/{lang}", "PUT");
        Assert.NotNull(voiceSavePolicy);
        Assert.True(voiceSavePolicy!.SessionRequired);
        Assert.Equal(AdminPermission.ConfigEdit, voiceSavePolicy.Permission);

        var voiceDeletePolicy = FindPolicy(endpoints, "/api/Admin/VoiceTemplates/{kind}/{lang}", "DELETE");
        Assert.NotNull(voiceDeletePolicy);
        Assert.Equal(AdminPermission.ConfigEdit, voiceDeletePolicy!.Permission);

        var voicePreviewPolicy = FindPolicy(endpoints, "/api/Admin/VoiceTemplates/Preview", "POST");
        Assert.NotNull(voicePreviewPolicy);
        Assert.Equal(AdminPermission.ConfigEdit, voicePreviewPolicy!.Permission);

        var voiceRollbackPolicy = FindPolicy(endpoints, "/api/Admin/VoiceTemplates/{kind}/{lang}/Rollback", "POST");
        Assert.NotNull(voiceRollbackPolicy);
        Assert.Equal(AdminPermission.ConfigEdit, voiceRollbackPolicy!.Permission);

        foreach (var (route, method) in new[]
                 {
                     ("/api/Admin/VoiceTemplates", "GET"),
                     ("/api/Admin/VoiceTemplates/{kind}/{lang}/History", "GET"),
                     ("/api/Admin/CallLogs", "GET"),
                     ("/api/Admin/Voice/SelfCheck", "GET"),
                     ("/api/Admin/Health/SelfCheck", "GET"),
                     ("/api/Admin/Health/SelfCheck/Report", "GET"),
                     ("/api/Admin/Routing/SelfCheck", "GET"),
                     ("/api/Admin/Print/SelfCheck", "GET"),
                     ("/api/Admin/I18n/SelfCheck", "GET"),
                     ("/api/Admin/Config/Snapshot/Export", "GET"),
                 })
        {
            var policy = FindPolicy(endpoints, route, method);
            Assert.True(policy is not null, $"语音 GET 端点缺 AdminEndpointPolicy 标注：{method} {route}");
            Assert.True(policy!.SessionRequired, $"语音 GET 端点必须要求管理端会话：{method} {route}");
            Assert.Null(policy.Permission);
        }

        var voidPolicy = FindPolicy(endpoints, "/api/Admin/voids", "POST");
        Assert.NotNull(voidPolicy);
        Assert.Equal(AdminPermission.VoidSoldOutRecover, voidPolicy!.Permission);

        // 沽清审批流（设计 sold-out-void §5.3 / §5.4 / §5.7）：读端点 RequireAdminSession；两写端点 VoidSoldOutRecover + 会话
        var soldOutListPolicy = FindPolicy(endpoints, "/api/Admin/SoldOuts", "GET");
        Assert.NotNull(soldOutListPolicy);
        Assert.True(soldOutListPolicy!.SessionRequired);
        Assert.Null(soldOutListPolicy.Permission);

        foreach (var route in new[]
                 {
                     "/api/Admin/SoldOuts/{uid:guid}/Approve",
                     "/api/Admin/SoldOuts/{uid:guid}/Release",
                     "/api/Admin/voids/{detailId:guid}/Reason",
                 })
        {
            var policy = FindPolicy(endpoints, route, "POST");
            Assert.NotNull(policy);
            Assert.True(policy!.SessionRequired);
            Assert.Equal(AdminPermission.VoidSoldOutRecover, policy.Permission);
        }

        // 报损读端点（设计 sold-out-void §5.5.1 / §5.7）：GET /api/Admin/Voids 仅要求管理端会话
        var voidsListPolicy = FindPolicy(endpoints, "/api/Admin/Voids", "GET");
        Assert.NotNull(voidsListPolicy);
        Assert.True(voidsListPolicy!.SessionRequired);
        Assert.Null(voidsListPolicy.Permission);

        // 打印子系统权限点（设计 §9.6）：配置写 = CONFIG_EDIT；补打 = REPRINT；预览 = 仅会话（读）
        var printPrinterPolicy = FindPolicy(endpoints, "/api/Admin/Print/Printers", "POST");
        Assert.NotNull(printPrinterPolicy);
        Assert.Equal(AdminPermission.ConfigEdit, printPrinterPolicy!.Permission);

        var printClearQueuePolicy = FindPolicy(endpoints, "/api/Admin/Print/Printers/{uid:guid}/ClearQueue", "POST");
        Assert.NotNull(printClearQueuePolicy);
        Assert.Equal(AdminPermission.ConfigEdit, printClearQueuePolicy!.Permission);

        var printReprintPolicy = FindPolicy(endpoints, "/api/Admin/Print/Jobs/{jobId:guid}/Reprint", "POST");
        Assert.NotNull(printReprintPolicy);
        Assert.Equal(AdminPermission.Reprint, printReprintPolicy!.Permission);

        var printPreviewPolicy = FindPolicy(endpoints, "/api/Admin/Print/Preview", "POST");
        Assert.NotNull(printPreviewPolicy);
        Assert.True(printPreviewPolicy!.SessionRequired);
        Assert.Null(printPreviewPolicy.Permission);

        // 未知路由仍 404（中间件不对未知路由返 401）
        using var unknown = await host.Client.GetAsync("/api/Admin/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Case7_Write_endpoint_gate_matrix_session_csrf_role_permission()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("owner1", Password, accountType: "Admin", role: "Owner");
        await host.SeedAccountAsync("manager1", Password, accountType: "Admin", role: "Manager");
        await host.SeedAccountAsync("viewer1", Password, accountType: "Admin", role: "Viewer");

        int terminalCount;
        await using (var db = host.CreateDbContext())
        {
            terminalCount = await db.TerminalConfigs.CountAsync();
        }

        // 1) 无会话（带 CSRF）→ 401 AUTH_REQUIRED，不落库
        using var anonymous = host.CreateAnonymousClient();
        anonymous.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using (var response = await anonymous.PostAsync(
            "/api/Admin/terminals",
            JsonContent.Create(new { })))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
            Assert.Equal("NotAuthenticated", error.Reason);
        }

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(terminalCount, await db.TerminalConfigs.CountAsync());
        }

        // 2) Owner 会话但无 CSRF 头 → 403 FORBIDDEN MissingCsrfHeader，不落库
        using var ownerNoCsrf = host.CreateAnonymousClient();
        var ownerLogin = await LoginAsync(ownerNoCsrf, "owner1", Password);
        Assert.Equal(HttpStatusCode.OK, ownerLogin.Status);
        using (var noCsrfResponse = await ownerNoCsrf.PostAsync(
            "/api/Admin/terminals",
            JsonContent.Create(new { })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, noCsrfResponse.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await noCsrfResponse.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingCsrfHeader", error.Reason);
        }

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(terminalCount, await db.TerminalConfigs.CountAsync());
        }

        // 3) Owner 会话 + CSRF → 放行到业务校验（不是 401/403）
        ownerNoCsrf.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using (var allowed = await ownerNoCsrf.PostAsync(
            "/api/Admin/terminals",
            JsonContent.Create(new { })))
        {
            Assert.NotEqual(HttpStatusCode.Unauthorized, allowed.StatusCode);
            Assert.NotEqual(HttpStatusCode.Forbidden, allowed.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, allowed.StatusCode);
        }

        // 4) Viewer → 403 MissingPermission:CONFIG_EDIT
        using var viewer = host.CreateAnonymousClient();
        viewer.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(viewer, "viewer1", Password)).Status);
        using (var viewerTerminals = await viewer.PostAsync("/api/Admin/terminals", JsonContent.Create(new { })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, viewerTerminals.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await viewerTerminals.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingPermission:CONFIG_EDIT", error.Reason);
        }

        // 5) Manager → 配置写端点 403 MissingPermission:CONFIG_EDIT；报损端点放行（不返 403）
        using var manager = host.CreateAnonymousClient();
        manager.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(manager, "manager1", Password)).Status);
        using (var managerTerminals = await manager.PostAsync("/api/Admin/terminals", JsonContent.Create(new { })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, managerTerminals.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await managerTerminals.Content.ReadAsStringAsync());
            Assert.Equal("MissingPermission:CONFIG_EDIT", error.Reason);
        }

        using (var managerVoids = await manager.PostAsync("/api/Admin/voids", JsonContent.Create(new { })))
        {
            Assert.NotEqual(HttpStatusCode.Forbidden, managerVoids.StatusCode);
            Assert.NotEqual(HttpStatusCode.Unauthorized, managerVoids.StatusCode);
        }

        // 6) Viewer 报损端点 → 403 MissingPermission:VOID_SOLD_OUT_RECOVER
        using (var viewerVoids = await viewer.PostAsync("/api/Admin/voids", JsonContent.Create(new { })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, viewerVoids.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await viewerVoids.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingPermission:VOID_SOLD_OUT_RECOVER", error.Reason);
        }

        // 7) 其他写端点同样受门禁（以窗口按钮 PUT / 档口 POST 为例，Viewer 被拒）
        using (var viewerWindow = await viewer.PutAsync(
            $"/api/Admin/terminals/{Guid.NewGuid()}/WindowControls",
            JsonContent.Create(new { EnableScreenWindowControls = true })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, viewerWindow.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await viewerWindow.Content.ReadAsStringAsync());
            Assert.Equal("MissingPermission:CONFIG_EDIT", error.Reason);
        }

        using (var viewerCardRows = await viewer.PutAsync(
            $"/api/Admin/terminals/{Guid.NewGuid()}/CardRows",
            JsonContent.Create(new { CardRows = 2 })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, viewerCardRows.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await viewerCardRows.Content.ReadAsStringAsync());
            Assert.Equal("MissingPermission:CONFIG_EDIT", error.Reason);
        }

        using (var viewerStation = await viewer.PostAsync("/api/Admin/stations", JsonContent.Create(new { })))
        {
            Assert.Equal(HttpStatusCode.Forbidden, viewerStation.StatusCode);
        }
    }

    [Fact]
    public async Task Case10_AdminAccess_writes_one_log_per_entry_and_rejects_non_admin_with_log()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("accessuser", Password, accountType: "Admin", role: "Owner", displayName: "访问测试");
        using var client = host.CreateAnonymousClient();
        client.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);

        // 无会话 → 401 且不写行
        using (var noSession = await client.PostAsync("/api/Auth/AdminAccess", content: null))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, noSession.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await noSession.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
            Assert.Equal("NotAuthenticated", error.Reason);
        }

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(0, await db.LoginLogs.CountAsync());
        }

        var login = await LoginAsync(client, "accessuser", Password);
        Assert.Equal(HttpStatusCode.OK, login.Status);

        Guid accountUid;
        string sessionId;
        await using (var db = host.CreateDbContext())
        {
            accountUid = (await db.UserAccounts.SingleAsync(x => x.UserName == "accessuser")).Uid;
            var loginLog = await db.LoginLogs.SingleAsync(x => x.EventType == "Login");
            sessionId = loginLog.SessionId!;
            Assert.False(string.IsNullOrWhiteSpace(sessionId));
        }

        // 一次进入 = 一行；两次进入 = 两行
        for (var i = 0; i < 2; i++)
        {
            using var access = await client.PostAsync("/api/Auth/AdminAccess", content: null);
            Assert.Equal(HttpStatusCode.OK, access.StatusCode);
            var body = KdsApiTestHost.Parse<AdminAccessResponse>(await access.Content.ReadAsStringAsync());
            Assert.Equal("OK", body.ErrorCode);
        }

        await using (var db = host.CreateDbContext())
        {
            var accessLogs = (await db.LoginLogs.AsNoTracking()
                .Where(x => x.EventType == "AdminAccess")
                .ToListAsync())
                .OrderBy(x => x.OccurredAt)
                .ToList();
            Assert.Equal(2, accessLogs.Count);
            Assert.All(accessLogs, log =>
            {
                Assert.True(log.Success);
                Assert.Null(log.FailReason);
                Assert.Equal("accessuser", log.UserName);
                Assert.Equal(accountUid, log.UserId);
                Assert.Equal(sessionId, log.SessionId);
                Assert.Equal("127.0.0.1", log.IpAddress);
            });
        }

        // 会话有效但不再 CanAccessAdmin（改成非管理角色）→ 403 NotAdmin + 写失败留痕
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "accessuser");
            account.Role = "Operator";
            await db.SaveChangesAsync();
        }

        using (var denied = await client.PostAsync("/api/Auth/AdminAccess", content: null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await denied.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("NotAdmin", error.Reason);
        }

        await using (var db = host.CreateDbContext())
        {
            var failedAccess = await db.LoginLogs.AsNoTracking()
                .Where(x => x.EventType == "AdminAccess" && !x.Success)
                .SingleAsync();
            Assert.Equal("NotAdmin", failedAccess.FailReason);
            Assert.Equal("accessuser", failedAccess.UserName);
            Assert.Equal(accountUid, failedAccess.UserId);
            Assert.Equal(sessionId, failedAccess.SessionId);
        }
    }

    [Fact]
    public async Task Case11_Revoked_disabled_deleted_and_role_changes_take_effect_immediately()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("revokeuser", Password, accountType: "Admin", role: "Owner");
        using var client = host.CreateAnonymousClient();
        client.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);

        // RevokedReason=StaffSync:Inactive 同样立即拒绝（SessionRevoked）
        var login1 = await LoginAsync(client, "revokeuser", Password);
        Assert.Equal(HttpStatusCode.OK, login1.Status);
        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == SessionTokens.HashToken(login1.Token!));
            session.RevokedAt = DateTimeOffset.Now;
            session.RevokedReason = "StaffSync:Inactive";
            await db.SaveChangesAsync();
        }

        using (var me = await client.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await me.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
            Assert.Equal("SessionRevoked", error.Reason);
        }

        // 停用账号 → 立即 AccountDisabled 并写 RevokedReason=Disabled
        var login2 = await LoginAsync(client, "revokeuser", Password);
        Assert.Equal(HttpStatusCode.OK, login2.Status);
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "revokeuser");
            account.IsEnabled = false;
            await db.SaveChangesAsync();
        }

        using (var me = await client.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await me.Content.ReadAsStringAsync());
            Assert.Equal("AccountDisabled", error.Reason);
            Assert.Equal("未登录或登录已过期", error.ErrorMessage);
        }

        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == SessionTokens.HashToken(login2.Token!));
            Assert.NotNull(session.RevokedAt);
            Assert.Equal("Disabled", session.RevokedReason);
        }

        // 软删账号同样立即拒绝
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "revokeuser");
            account.IsEnabled = true;
            await db.SaveChangesAsync();
        }

        var login3 = await LoginAsync(client, "revokeuser", Password);
        Assert.Equal(HttpStatusCode.OK, login3.Status);
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "revokeuser");
            account.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        using (var me = await client.GetAsync("/api/Auth/Me"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await me.Content.ReadAsStringAsync());
            Assert.Equal("AccountDisabled", error.Reason);
            Assert.Equal("未登录或登录已过期", error.ErrorMessage);
        }

        await using (var db = host.CreateDbContext())
        {
            var session = await db.UserSessions.SingleAsync(x => x.TokenHash == SessionTokens.HashToken(login3.Token!));
            Assert.NotNull(session.RevokedAt);
            Assert.Equal("Disabled", session.RevokedReason);
        }

        // 角色实时生效：Owner 改 Viewer 后 LoginLogs 立刻 403 MissingPermission:ACCOUNT_MANAGE
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "revokeuser");
            account.IsDeleted = false;
            account.IsEnabled = true;
            await db.SaveChangesAsync();
        }

        var login4 = await LoginAsync(client, "revokeuser", Password);
        Assert.Equal(HttpStatusCode.OK, login4.Status);
        await using (var db = host.CreateDbContext())
        {
            var account = await db.UserAccounts.SingleAsync(x => x.UserName == "revokeuser");
            account.Role = "Viewer";
            await db.SaveChangesAsync();
        }

        using (var logs = await client.GetAsync("/api/Admin/LoginLogs"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, logs.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await logs.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingPermission:ACCOUNT_MANAGE", error.Reason);
        }
    }

    private static AdminEndpointPolicy? FindPolicy(IEnumerable<Endpoint> endpoints, string route, string method) =>
        endpoints.OfType<RouteEndpoint>()
            .Where(e => string.Equals(e.RoutePattern.RawText, route, StringComparison.OrdinalIgnoreCase))
            .Where(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []).Contains(method, StringComparer.OrdinalIgnoreCase))
            .Select(e => e.Metadata.GetMetadata<AdminEndpointPolicy>())
            .FirstOrDefault();

    private sealed record LoginAttempt(HttpStatusCode Status, string? Token);

    private static async Task<LoginAttempt> LoginAsync(HttpClient client, string userName, string password)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
        {
            Content = JsonContent.Create(new AuthLoginRequest(userName, password)),
        };
        request.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using var response = await client.SendAsync(request);
        var setCookie = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault() : null;
        var token = setCookie is null ? null : ExtractCookieToken(setCookie);
        return new LoginAttempt(response.StatusCode, token);
    }

    private static string ExtractCookieToken(string setCookie)
    {
        var first = setCookie.Split(';')[0].Trim();
        var index = first.IndexOf('=');
        return first[(index + 1)..];
    }
}
