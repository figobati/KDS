namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.CrossDay;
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

        // 报损候选 / 报损记录 / 待归因（三用一表；设计 §5.5.1，读端点仅要求管理端会话）
        app.MapGet(
            "/api/Admin/Voids",
            async (
                string? businessDate,
                string? keyword,
                bool? voidableOnly,
                bool? reasonPending,
                int? page,
                int? pageSize,
                AdminOutboxService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetVoidsAsync(
                        businessDate,
                        keyword,
                        voidableOnly,
                        reasonPending,
                        page,
                        pageSize,
                        clock.GetLocalNow(),
                        cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        // 补填 / 纠正报损原因（设计 §5.5.2；VoidSoldOutRecover + CSRF，不入队 Outbox）
        app.MapPost(
            "/api/Admin/voids/{detailId:guid}/Reason",
            async (
                Guid detailId,
                AdminVoidReasonRequest request,
                HttpContext httpContext,
                AdminOutboxService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .SetVoidReasonAsync(detailId, request, OperatorNameOf(httpContext), clock.GetLocalNow(), cancellationToken)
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

        // 跨日未完成清单（设计 archive-businessday-logs §9.4；读端点仅要求管理端会话）
        app.MapGet(
            "/api/Admin/CrossDay/List",
            async (
                string? mode,
                int? page,
                int? pageSize,
                CrossDayQueryService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetListAsync(mode, page, pageSize, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        // 跨日清理恢复（设计 §9.6；VoidSoldOutRecover + CSRF，不发 POS 回执）
        app.MapPost(
            "/api/Admin/CrossDay/Resume",
            async (
                AdminCrossDayResumeRequest? request,
                HttpContext httpContext,
                CrossDayResumeService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .ResumeAsync(request, OperatorNameOf(httpContext), clock.GetLocalNow(), cancellationToken)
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
