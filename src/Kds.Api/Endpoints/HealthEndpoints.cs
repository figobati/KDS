namespace Kds.Api.Endpoints;

using System.Globalization;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Health;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;

/// <summary>
/// 统一健康检查的报告端点（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §8.4 / §13 B81–B83 / §14 卡7）：
/// <c>GET /api/Admin/Health/SelfCheck/Report?format=csv</c>（<c>RequireAdminSession</c>；本期只做 CSV，PDF 不做）。
/// </summary>
/// <remarks>
/// 独立 <c>HealthEndpoints</c> 文件（不改既有 <c>VoiceEndpoints</c> 的 <c>Health/SelfCheck</c> 直出契约）。
/// 非法格式（<c>format=pdf</c> 或其它）→ <c>400 VALIDATION_FAILED Reason=InvalidFormat</c>，不写 <c>OperationLog</c>。
/// </remarks>
internal static class HealthEndpoints
{
    /// <summary>健康自检报告端点路径（<c>GET</c>）。</summary>
    public const string ReportRoute = "/api/Admin/Health/SelfCheck/Report";

    /// <summary>非法格式错误说明（§8.4 写死文案）。</summary>
    public const string InvalidFormatMessage = "当前版本支持导出 CSV 报告";

    private const string LoggerCategory = "Kds.Api.Health";

    /// <summary>注册健康自检报告端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // GET /api/Admin/Health/SelfCheck/Report?format=csv（format 缺省 csv，大小写不敏感；其它 → 400 InvalidFormat）
        app.MapGet(
            ReportRoute,
            async (
                HttpContext httpContext,
                string? format,
                HealthReportService service,
                ILoggerFactory loggerFactory,
                CancellationToken cancellationToken) =>
            {
                var normalized = string.IsNullOrWhiteSpace(format)
                    ? HealthReportService.FormatCsv
                    : format.Trim().ToLowerInvariant();
                if (!string.Equals(normalized, HealthReportService.FormatCsv, StringComparison.Ordinal))
                {
                    return Failure(
                        new ApiError(
                            ErrorCode.ValidationFailed.ToWireName(),
                            InvalidFormatMessage,
                            "InvalidFormat"),
                        StatusCodes.Status400BadRequest);
                }

                var operatorName = (httpContext.Items[AdminSessionContext.ItemKey] as AdminSessionContext)?.Account.UserName
                    ?? string.Empty;
                try
                {
                    var result = await service.PrepareAsync(operatorName, cancellationToken).ConfigureAwait(false);
                    return new HealthReportCsvResult(service, result);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    loggerFactory.CreateLogger(LoggerCategory).LogError(exception, "健康自检报告导出失败");
                    return Failure(ApiError.From(ErrorCode.InternalError), StatusCodes.Status500InternalServerError);
                }
            }).RequireAdminSession();
    }

    private static IResult Failure(ApiError error, int statusCode) =>
        TypedResults.Json(error, statusCode: statusCode);

    /// <summary>
    /// CSV 下载响应（§8.4）：<c>200 OK</c> + <c>text/csv; charset=utf-8</c> +
    /// <c>Content-Disposition: attachment; filename="selfcheck-report-{yyyyMMdd-HHmmss}.csv"</c> +
    /// <c>X-Kds-ErrorCount</c> / <c>X-Kds-WarnCount</c> / <c>X-Kds-ItemCount</c> + <c>Cache-Control: no-store</c>。
    /// </summary>
    private sealed class HealthReportCsvResult(HealthReportService service, HealthReportResult result) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var response = httpContext.Response;
            response.StatusCode = StatusCodes.Status200OK;
            response.ContentType = "text/csv; charset=utf-8";
            response.Headers.ContentDisposition = $"attachment; filename=\"{result.FileName}\"";
            response.Headers["X-Kds-ErrorCount"] = result.ErrorCount.ToString(CultureInfo.InvariantCulture);
            response.Headers["X-Kds-WarnCount"] = result.WarnCount.ToString(CultureInfo.InvariantCulture);
            response.Headers["X-Kds-ItemCount"] = result.ItemCount.ToString(CultureInfo.InvariantCulture);
            response.Headers.CacheControl = "no-store";
            await service.WriteCsvAsync(response.Body, result, httpContext.RequestAborted).ConfigureAwait(false);
        }
    }
}
