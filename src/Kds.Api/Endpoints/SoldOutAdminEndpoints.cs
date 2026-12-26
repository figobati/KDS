namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 管理端沽清审批流端点（设计 <c>docs/Design/sold-out-void.md</c> §5.1 / §5.3 / §5.4）：
/// <c>GET /api/Admin/SoldOuts</c>（读，<c>RequireAdminSession</c>）、
/// <c>POST /api/Admin/SoldOuts/{uid}/Approve</c>、<c>POST /api/Admin/SoldOuts/{uid}/Release</c>（写，<c>VoidSoldOutRecover</c> + CSRF）。
/// </summary>
/// <remarks>
/// 端点只做「解析入参 → 调服务 → 按错误码映射 HTTP 状态」；校验、状态机、条件 UPDATE 与副作用全在
/// <see cref="SoldOutAdminService"/>。Approve / Release 不读请求体（带 body 也忽略），操作人取管理端会话账号。
/// </remarks>
internal static class SoldOutAdminEndpoints
{
    /// <summary>注册管理端沽清审批流端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapSoldOutAdminEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // 沽清记录列表（B-16 主表格；任一管理端角色可读，无权限点）
        app.MapGet(
            "/api/Admin/SoldOuts",
            async (
                string? businessDate,
                string? status,
                string? soldOutType,
                string? dishItemId,
                string? keyword,
                int? page,
                int? pageSize,
                SoldOutAdminService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetSoldOutsAsync(
                        businessDate,
                        status,
                        soldOutType,
                        dishItemId,
                        keyword,
                        page,
                        pageSize,
                        clock.GetLocalNow(),
                        cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        // 审批通过（Requested → Active）
        app.MapPost(
            "/api/Admin/SoldOuts/{uid:guid}/Approve",
            async (
                Guid uid,
                HttpContext httpContext,
                SoldOutAdminService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .ApproveAsync(uid, OperatorNameOf(httpContext), clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.VoidSoldOutRecover);

        // 恢复售卖（Requested | Active → Ended；兼「撤回申请」）
        app.MapPost(
            "/api/Admin/SoldOuts/{uid:guid}/Release",
            async (
                Guid uid,
                HttpContext httpContext,
                SoldOutAdminService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .ReleaseAsync(uid, OperatorNameOf(httpContext), clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.VoidSoldOutRecover);
    }

    /// <summary>操作人 = 登录账号 <c>UserAccount.UserName</c>（会话上下文取，不取请求体；空 → 服务层回落 <c>Admin</c>）。</summary>
    private static string OperatorNameOf(HttpContext httpContext)
        => (httpContext.Items[AdminSessionContext.ItemKey] as AdminSessionContext)?.Account.UserName ?? string.Empty;

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
