namespace Kds.Api.Auth;

using Kds.Api.Contracts;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// 管理端鉴权中间件（方案 §3.7）：只处理 <c>/api/Auth/*</c> 与 <c>/api/Admin/*</c> 前缀。
/// </summary>
/// <remarks>
/// 判定顺序：解析会话 → <c>SessionRequired</c> 且无上下文 → 401（<c>AllowUninitialized</c> 且系统未初始化例外，见 <see cref="AdminEndpointPolicy.AllowUninitialized"/>）
/// → 非 GET/HEAD/OPTIONS 缺 CSRF → 403 → 权限（CanAccessAdmin / Has）→ 403 → 放行。<c>HttpContext.Items[AdminSessionContext.ItemKey]</c> 始终写入解析结果。
/// 端点不带 <see cref="AdminEndpointPolicy"/> 元数据 = 不校验会话/权限（未知路由仍 404）。
/// </remarks>
public sealed class AdminAuthMiddleware(RequestDelegate next)
{
    /// <summary>中间件入口。</summary>
    /// <param name="context">HTTP 上下文。</param>
    /// <param name="authService">scoped 认证服务。</param>
    /// <param name="db">scoped 数据库上下文（仅用于「系统是否未初始化」判定）。</param>
    public async Task InvokeAsync(HttpContext context, AuthService authService, KdsDbContext db)
    {
        var path = context.Request.Path;
        if (!path.StartsWithSegments("/api/Auth", StringComparison.OrdinalIgnoreCase)
            && !path.StartsWithSegments("/api/Admin", StringComparison.OrdinalIgnoreCase))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var resolution = await authService.ResolveSessionAsync(context, context.RequestAborted).ConfigureAwait(false);
        context.Items[AdminSessionContext.ItemKey] = resolution.Context;

        var policy = context.GetEndpoint()?.Metadata.GetMetadata<AdminEndpointPolicy>();

        // 未初始化例外（设计 §11.6 D23）：仅 AllowUninitialized 端点、且当前请求无有效管理端会话时，才去查「是否未初始化」。
        var anonymousAllowed = policy is { AllowUninitialized: true }
            && resolution.Context is null
            && await IsSystemUninitializedAsync(db, context.RequestAborted).ConfigureAwait(false);

        if (policy is { SessionRequired: true } && resolution.Context is null && !anonymousAllowed)
        {
            await WriteErrorAsync(context, ErrorCode.AuthRequired, resolution.FailureReason ?? AuthConstants.AuthReasons.NotAuthenticated)
                .ConfigureAwait(false);
            return;
        }

        if (!IsSafeMethod(context.Request.Method) && !HasCsrfHeader(context.Request))
        {
            await WriteErrorAsync(context, ErrorCode.Forbidden, AuthConstants.ForbiddenReasons.MissingCsrfHeader)
                .ConfigureAwait(false);
            return;
        }

        if (policy?.Permission is { } permission && !anonymousAllowed)
        {
            if (resolution.Context is null)
            {
                await WriteErrorAsync(context, ErrorCode.AuthRequired, resolution.FailureReason ?? AuthConstants.AuthReasons.NotAuthenticated)
                    .ConfigureAwait(false);
                return;
            }

            var account = resolution.Context.Account;
            if (!AdminPermissionMatrix.CanAccessAdmin(account.AccountType, account.Role, account.IsEnabled, account.IsDeleted))
            {
                await WriteErrorAsync(context, ErrorCode.Forbidden, AuthConstants.ForbiddenReasons.NotAdmin)
                    .ConfigureAwait(false);
                return;
            }

            if (!AdminPermissionMatrix.Has(account.Role, permission))
            {
                await WriteErrorAsync(
                        context,
                        ErrorCode.Forbidden,
                        AuthConstants.ForbiddenReasons.MissingPermissionPrefix + AdminPermissionMatrix.ToWireCode(permission))
                    .ConfigureAwait(false);
                return;
            }
        }

        await next(context).ConfigureAwait(false);
    }

    private static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    /// <summary>
    /// 系统是否「未初始化」（设计 §11.6 D23）：<c>UserAccount</c> 表无 <c>Owner</c> 记录，或 <c>StoreConfig</c> 无行。
    /// 软删的 Owner 不算；停用的 Owner 仍算已初始化（避免停用管理员反而放开匿名入口）。
    /// </summary>
    private static async Task<bool> IsSystemUninitializedAsync(KdsDbContext db, CancellationToken cancellationToken)
    {
        var hasOwner = await db.UserAccounts
            .AnyAsync(x => x.Role == AdminRoles.Owner && !x.IsDeleted, cancellationToken)
            .ConfigureAwait(false);
        if (!hasOwner)
        {
            return true;
        }

        return !await db.StoreConfigs.AnyAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool HasCsrfHeader(HttpRequest request)
    {
        if (!request.Headers.TryGetValue(AuthConstants.CsrfHeaderName, out var values) || values.Count != 1)
        {
            return false;
        }

        return string.Equals(values[0], AuthConstants.CsrfHeaderValue, StringComparison.Ordinal);
    }

    private static async Task WriteErrorAsync(HttpContext context, ErrorCode errorCode, string reason)
    {
        var error = ApiError.From(errorCode, reason);
        context.Response.StatusCode = error.HttpStatus;
        await context.Response.WriteAsJsonAsync(error, context.RequestAborted).ConfigureAwait(false);
    }
}
