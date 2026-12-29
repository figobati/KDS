namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Routing;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

/// <summary>
/// 路由自检端点（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §3.7 / §4.1）：
/// <c>GET /api/Admin/Routing/SelfCheck</c>（只读；<c>RequireAdminSession</c>；不写 <c>OperationLog</c>）。
/// </summary>
/// <remarks>
/// 只做「鉴权复核 → 调服务 → <c>Success(Item)</c> 信封 / 错误映射」；判定与聚合在
/// <see cref="RoutingSelfCheckService"/> / <see cref="Kds.Core.Routing.RouteResolver"/>。
/// 内部异常由端点 try/catch → <c>500 INTERNAL_ERROR</c> + 日志（<c>RouteResolver</c> 不抛；缓存重建 DB 异常走这里）。
/// </remarks>
internal static class RoutingEndpoints
{
    /// <summary><c>GET /api/Admin/Routing/SelfCheck</c> 路由。</summary>
    public const string SelfCheckRoute = "/api/Admin/Routing/SelfCheck";

    private const string LoggerCategory = "Kds.Api.Routing";

    /// <summary>注册路由自检端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapRoutingEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // GET /api/Admin/Routing/SelfCheck（无参数；全量扫描；任意已登录管理端角色 / 只读 Viewer 均可看）
        app.MapGet(
            SelfCheckRoute,
            async (
                HttpContext httpContext,
                RoutingSelfCheckService service,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var session = httpContext.Items[AdminSessionContext.ItemKey] as AdminSessionContext;
                if (session is null
                    || !AdminPermissionMatrix.CanAccessAdmin(
                        session.Account.AccountType,
                        session.Account.Role,
                        session.Account.IsEnabled,
                        session.Account.IsDeleted))
                {
                    return Failure(ApiError.From(ErrorCode.Forbidden, AuthConstants.ForbiddenReasons.NotAdmin));
                }

                try
                {
                    var item = await service.GetSelfCheckAsync(cancellationToken).ConfigureAwait(false);
                    return Success(new RoutingSelfCheckEnvelope(ErrorCode.Ok.ToWireName(), item));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    loggerFactory.CreateLogger(LoggerCategory).LogError(exception, "路由自检执行失败");
                    return Failure(ApiError.From(ErrorCode.InternalError));
                }
            }).RequireAdminSession();
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
