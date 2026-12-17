namespace Kds.Api.Auth;

using Kds.Core.Auth;
using Microsoft.AspNetCore.Builder;

/// <summary>
/// 管理端端点鉴权策略元数据（方案 §3.7）：中间件据此决定是否校验会话、CSRF 与权限点。
/// </summary>
/// <param name="Permission">需要的权限点；<see langword="null"/> = 仅要求有效管理端会话（或仅 CSRF）。</param>
/// <param name="SessionRequired">是否要求有效管理端会话。</param>
public sealed record AdminEndpointPolicy(AdminPermission? Permission, bool SessionRequired);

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
}
