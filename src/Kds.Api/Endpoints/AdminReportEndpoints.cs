namespace Kds.Api.Endpoints;

using System.Globalization;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 管理端报表端点（设计 <c>docs/Design/reporting.md</c> §6 / §10）：
/// <c>GET /api/Admin/Reports/Summary</c>（B-04 日报 + B-05 区间合并）、
/// <c>GET /api/Admin/Reports/Details</c>（B-06 明细 + <c>export=csv</c> 全量导出）。
/// </summary>
/// <remarks>
/// 端点只做「解析入参 → 调服务 → 按错误码映射 HTTP 状态」；参数校验、窗口解析、T2 补齐、对比与组装全在
/// <see cref="AdminReportService"/>。权限：<c>.RequireAdminPermission(AdminPermission.ViewReports)</c>
/// （无会话 401 <c>AUTH_REQUIRED</c>、无权限 403 <c>FORBIDDEN</c>）。GET 属安全方法，不需要 CSRF 头。
/// 快照（卡 8）不在本文件本期范围。
/// </remarks>
internal static class AdminReportEndpoints
{
    /// <summary>聚合报表端点路径（<c>GET</c>）。</summary>
    public const string SummaryRoute = "/api/Admin/Reports/Summary";

    /// <summary>明细报表端点路径（<c>GET</c>，含 <c>export=csv</c> 分支）。</summary>
    public const string DetailsRoute = "/api/Admin/Reports/Details";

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

        // 明细报表 Details（B-06 五类；export=csv → 全量 CSV 下载，否则 JSON 分页）
        app.MapGet(
            DetailsRoute,
            async (
                string? type,
                string? range,
                string? date,
                string? from,
                string? to,
                string? mealPeriod,
                string? keyword,
                int? page,
                int? pageSize,
                string? export,
                string? lang,
                AdminReportService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                if (!string.IsNullOrWhiteSpace(export))
                {
                    var csvOutcome = await service
                        .ExportDetailsCsvAsync(
                            type,
                            range,
                            date,
                            from,
                            to,
                            mealPeriod,
                            keyword,
                            page,
                            pageSize,
                            export,
                            lang,
                            clock.GetLocalNow(),
                            cancellationToken)
                        .ConfigureAwait(false);
                    return csvOutcome.IsSuccess ? new CsvFileResult(csvOutcome.Value!) : Failure(csvOutcome.Error!);
                }

                var outcome = await service
                    .GetDetailsAsync(
                        type,
                        range,
                        date,
                        from,
                        to,
                        mealPeriod,
                        keyword,
                        page,
                        pageSize,
                        clock.GetLocalNow(),
                        cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ViewReports);
    }


    /// <summary>
    /// CSV 下载响应（§7.5）：<c>200 OK</c> + <c>text/csv; charset=utf-8</c> +
    /// <c>Content-Disposition: attachment; filename="report-{Type}-{From}_{To}.csv"</c> +
    /// <c>X-Kds-DataUpdatedAt</c> 头 + <c>Cache-Control: no-store</c>。
    /// </summary>
    private sealed class CsvFileResult(ReportCsvFile file) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "text/csv; charset=utf-8";
            response.Headers.ContentDisposition = $"attachment; filename=\"{file.FileName}\"";
            response.Headers["X-Kds-DataUpdatedAt"] = file.DataUpdatedAt.ToString(
                "yyyy-MM-dd'T'HH:mm:sszzz",
                CultureInfo.InvariantCulture);
            response.Headers.CacheControl = "no-store";
            response.ContentLength = file.Content.Length;
            await response.Body.WriteAsync(file.Content, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
