namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 管理端出站触发端点（OBS-2）：报损 / 沽清 / 做不了 / 跨日清理 → Outbox 回执。
/// </summary>
/// <remarks>
/// 端点只做「解析入参 → 调服务 → 按错误码映射 HTTP 状态」；业务校验与 Outbox 入队全在
/// <see cref="AdminOutboxService"/>，业务失败一律返回 <see cref="ApiError"/> 信封（§10.6）。
/// </remarks>
internal static class AdminOutboxEndpoints
{
    /// <summary>注册管理端出站触发端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapAdminOutboxEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // 报损 → Item.Void
        app.MapPost(
            "/api/Admin/voids",
            async (AdminVoidRequest request, AdminOutboxService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .VoidAsync(request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.VoidSoldOutRecover);

        // 沽清申请 / 通知 → Item.SoldOutRequest
        app.MapPost(
            "/api/Admin/soldouts",
            async (AdminSoldOutRequest request, AdminOutboxService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .SoldOutAsync(request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.VoidSoldOutRecover);

        // 做不了 → Item.UnableToCook
        app.MapPost(
            "/api/Admin/unable-to-cook",
            async (AdminUnableToCookRequest request, AdminOutboxService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UnableToCookAsync(request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.VoidSoldOutRecover);

        // 跨日清理 → Item.Cancelled（IsFullCancel=true）
        app.MapPost(
            "/api/Admin/crossday/close",
            async (AdminCrossDayCloseRequest? request, AdminOutboxService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .CrossDayCloseAsync(request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.VoidSoldOutRecover);
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
