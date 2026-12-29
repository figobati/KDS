namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.I18n;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 语言包自检端点（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §7.4 / Q2）：
/// <c>GET /api/Admin/I18n/SelfCheck</c>（<c>RequireAdminSession</c>；只读；不写 <c>OperationLog</c>）。
/// </summary>
internal static class I18nEndpoints
{
    /// <summary>语言包自检端点路径（<c>GET</c>）。</summary>
    public const string SelfCheckRoute = "/api/Admin/I18n/SelfCheck";

    /// <summary>注册语言包自检端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapI18nEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // GET /api/Admin/I18n/SelfCheck：实时重算（读缓存包，纯内存），成功套 Success(Item) 信封
        app.MapGet(
            SelfCheckRoute,
            async (I18nSelfCheckService service, CancellationToken cancellationToken) =>
            {
                var report = await service.CheckAsync(cancellationToken).ConfigureAwait(false);
                return Success(new I18nSelfCheckResponse(ErrorCode.Ok.ToWireName(), report));
            }).RequireAdminSession();
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);
}
