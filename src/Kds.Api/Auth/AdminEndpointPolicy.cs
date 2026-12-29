namespace Kds.Api.Auth;

using Kds.Core.Auth;
using Microsoft.AspNetCore.Builder;

/// <summary>
/// 管理端端点鉴权策略元数据（方案 §3.7）：中间件据此决定是否校验会话、CSRF 与权限点。
/// </summary>
/// <param name="Permission">需要的权限点；<see langword="null"/> = 仅要求有效管理端会话（或仅 CSRF）。</param>
/// <param name="SessionRequired">是否要求有效管理端会话。</param>
/// <param name="AllowUninitialized">
/// 系统<b>未初始化</b>时（<c>UserAccount</c> 无 <c>Owner</c> 记录，或 <c>StoreConfig</c> 无行）是否允许匿名调用
/// （设计 <c>routing-selfcheck-and-dbsetup.md</c> §11.6 D23：B-02 网页向导登录前唯一入口 <c>POST /api/Admin/Setup/TestDb</c>）。
/// 已初始化时仍按 <see cref="SessionRequired"/> + <see cref="Permission"/> 校验；CSRF 头永不可省。
/// </param>
public sealed record AdminEndpointPolicy(
    AdminPermission? Permission,
    bool SessionRequired,
    bool AllowUninitialized = false);

/// <summary>端点策略标注扩展方法（只加元数据，不改 handler 体）。</summary>
public static class AdminEndpointPolicyExtensions
{
    /// <summary>需要有效管理端会话 + 该权限（403 <c>MissingPermission:{WIRE}</c>）。</summary>
    /// <typeparam name="TBuilder">端点构建器。</typeparam>
    /// <param name="builder">端点构建器。</param>
    /// <param name="permission">权限点。</param>
    /// <returns>原构建器。</returns>
    public static TBuilder RequireAdminPermission<TBuilder>(this TBuilder builder, AdminPermission permission)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new AdminEndpointPolicy(permission, SessionRequired: true));

    /// <summary>只需有效管理端会话（<c>/api/Auth/Me</c>、<c>/api/Auth/AdminAccess</c>）。</summary>
    /// <typeparam name="TBuilder">端点构建器。</typeparam>
    /// <param name="builder">端点构建器。</param>
    /// <returns>原构建器。</returns>
    public static TBuilder RequireAdminSession<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new AdminEndpointPolicy(null, SessionRequired: true));

    /// <summary>仅要求 CSRF 头、不要求会话（<c>/api/Auth/Login</c>、<c>/api/Auth/Logout</c>）。</summary>
    /// <typeparam name="TBuilder">端点构建器。</typeparam>
    /// <param name="builder">端点构建器。</param>
    /// <returns>原构建器。</returns>
    public static TBuilder RequireAdminCsrfOnly<TBuilder>(this TBuilder builder)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new AdminEndpointPolicy(null, SessionRequired: false));

    /// <summary>
    /// 系统未初始化时允许匿名；已初始化时必须有效管理端会话 + 该权限（设计 §11.6 D23，<c>RequireAdminSessionOrUninitialized</c>）。
    /// </summary>
    /// <typeparam name="TBuilder">端点构建器。</typeparam>
    /// <param name="builder">端点构建器。</param>
    /// <param name="permission">已初始化时要求的权限点（如 <see cref="AdminPermission.DbAdmin"/>）。</param>
    /// <returns>原构建器。</returns>
    public static TBuilder RequireAdminSessionOrUninitialized<TBuilder>(this TBuilder builder, AdminPermission permission)
        where TBuilder : IEndpointConventionBuilder
        => builder.WithMetadata(new AdminEndpointPolicy(permission, SessionRequired: true, AllowUninitialized: true));
}
