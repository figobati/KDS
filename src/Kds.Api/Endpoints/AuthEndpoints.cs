namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 认证 / 会话 / 留痕端点（方案 §3.2–§3.6）：Login / Logout / Me / AdminAccess / LoginLogs。
/// </summary>
/// <remarks>
/// 鉴权由 <see cref="AdminAuthMiddleware"/> 按端点上的 <see cref="AdminEndpointPolicy"/> 元数据统一执行；
/// handler 只做「取会话上下文 → 调服务 → 写 Cookie/状态码」。失败一律 <see cref="ApiError"/> 信封。
/// </remarks>
public static class AuthEndpoints
{
    /// <summary>注册认证 / 会话 / 留痕端点。</summary>
    /// <param name="app">端点路由。</param>
    /// <returns>原端点路由。</returns>
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // 管理端账号登录（仅需 CSRF 头，无会话要求）
        app.MapPost(
            "/api/Auth/Login",
            async (AuthLoginRequest request, HttpContext context, AuthService service, CancellationToken cancellationToken) =>
            {
                var result = await service
                    .LoginAsync(request, ClientInfo.From(context), cancellationToken)
                    .ConfigureAwait(false);
                if (!result.IsSuccess)
                {
                    return Failure(result.Error!);
                }

                AppendSessionCookie(context, result.SessionToken!);
                return Success(result.Response!);
            }).RequireAdminCsrfOnly();

        // 登出（幂等：无/无效 Cookie 也 200；不写 LoginLog）
        app.MapPost(
            "/api/Auth/Logout",
            async (HttpContext context, AuthService service, CancellationToken cancellationToken) =>
            {
                var session = context.Items[AdminSessionContext.ItemKey] as AdminSessionContext;
                await service.LogoutAsync(session, cancellationToken).ConfigureAwait(false);
                AppendDeleteSessionCookie(context);
                return Success(new AuthLogoutResponse("OK"));
            }).RequireAdminCsrfOnly();

        // 当前身份（需有效管理端会话；无 CSRF 要求）
        app.MapGet(
            "/api/Auth/Me",
            (HttpContext context, AuthService service) =>
            {
                var session = (AdminSessionContext)context.Items[AdminSessionContext.ItemKey]!;
                return Success(service.BuildAuthResponse(session));
            }).RequireAdminSession();

        // 进入管理端留痕（需有效管理端会话；一次进入 = 一行）
        app.MapPost(
            "/api/Auth/AdminAccess",
            async (HttpContext context, AuthService service, CancellationToken cancellationToken) =>
            {
                var session = (AdminSessionContext)context.Items[AdminSessionContext.ItemKey]!;
                var error = await service
                    .RecordAdminAccessAsync(session, ClientInfo.From(context), cancellationToken)
                    .ConfigureAwait(false);
                return error is null ? Success(new AdminAccessResponse("OK")) : Failure(error);
            }).RequireAdminSession();

        // 登录日志查询（Owner 专用）
        app.MapGet(
            "/api/Admin/LoginLogs",
            async (
                string? from,
                string? to,
                string? userName,
                string? success,
                string? eventType,
                string? page,
                string? pageSize,
                AuthService service,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .QueryLoginLogsAsync(from, to, userName, success, eventType, page, pageSize, cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.AccountManage);

        return app;
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);

    /// <summary>会话 Cookie：HttpOnly + SameSite=Lax + Path=/，不设 Max-Age/Expires（浏览器关闭即失效）。</summary>
    private static void AppendSessionCookie(HttpContext context, string token)
    {
        context.Response.Headers.Append(
            "Set-Cookie",
            $"{AuthConstants.AdminSessionCookie}={token}; Path=/; HttpOnly; SameSite=Lax");
    }

    /// <summary>登出清 Cookie：同名同属性 + Max-Age=0。</summary>
    private static void AppendDeleteSessionCookie(HttpContext context)
    {
        context.Response.Headers.Append(
            "Set-Cookie",
            $"{AuthConstants.AdminSessionCookie}=; Path=/; HttpOnly; SameSite=Lax; Max-Age=0");
    }
}
