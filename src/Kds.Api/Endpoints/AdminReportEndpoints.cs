namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 管理端报表端点（设计 <c>docs/Design/reporting.md</c> §6 / §10）：
/// <c>GET /api/Admin/Reports/Summary</c>（B-04 日报 + B-05 区间合并）。
/// </summary>
/// <remarks>
/// 端点只做「解析入参 → 调服务 → 按错误码映射 HTTP 状态」；参数校验、窗口解析、T2 补齐、对比与组装全在
/// <see cref="AdminReportService"/>。权限：<c>.RequireAdminPermission(AdminPermission.ViewReports)</c>
/// （无会话 401 <c>AUTH_REQUIRED</c>、无权限 403 <c>FORBIDDEN</c>）。GET 属安全方法，不需要 CSRF 头。
/// <c>Details</c> / CSV（卡 7）与快照（卡 8）不在本文件本期范围。
/// </remarks>
internal static class AdminReportEndpoints
{
    /// <summary>聚合报表端点路径（<c>GET</c>）。</summary>
    public const string SummaryRoute = "/api/Admin/Reports/Summary";

    /// <summary>注册管理端报表端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapAdminReportEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // 聚合报表 Summary（B-04 / B-05：range + date + from/to + mealPeriod）
        app.MapGet(
            SummaryRoute,
            async (
                string? range,
                string? date,
                string? from,
                string? to,
                string? mealPeriod,
                AdminReportService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetSummaryAsync(range, date, from, to, mealPeriod, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ViewReports);
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
