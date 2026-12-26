namespace Kds.Api.Endpoints;

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 打印子系统端点（设计 §9.5–§9.8）：
/// 执行端 E1–E4（<c>/api/Print/*</c> + <c>/api/Terminal/{terminalId}/Print/Reprint</c>，deviceKey 鉴权）+
/// 管理端 A1–A12（<c>/api/Admin/Print/*</c>，会话 + CSRF，写端点按权限点门禁）。
/// </summary>
/// <remarks>
/// 端点只做「解析入参 → 调服务 → 按错误码映射 HTTP 状态」；业务判定全在服务层，失败一律返回 <see cref="ApiError"/> 信封。
/// </remarks>
internal static class PrintEndpoints
{
    private static readonly JsonSerializerOptions OptionalBodyJson = CreateJsonOptions();

    /// <summary>注册打印子系统全部端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapPrintEndpoints(IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        MapTerminalPrintEndpoints(app);
        MapAdminPrintEndpoints(app);
    }

    // ───────────────────────── 执行端 E1–E4 ─────────────────────────

    private static void MapTerminalPrintEndpoints(IEndpointRouteBuilder app)
    {
        // E1 原子 claim：GET /api/Print/Jobs?terminalId=&max=
        app.MapGet(
            "/api/Print/Jobs",
            async (
                Guid? terminalId,
                int? max,
                HttpRequest httpRequest,
                PrintTerminalService service,
                CancellationToken cancellationToken) =>
            {
                if (terminalId is null || terminalId == Guid.Empty)
                    return Failure(ApiError.From(ErrorCode.ValidationFailed, "TerminalIdRequired"));
                var (header, query) = DeviceKeys(httpRequest);
                var outcome = await service
                    .ClaimJobsAsync(terminalId.Value, header, query, max, cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // E2 取已渲染字节流：GET /api/Print/Jobs/{jobId}/Payload?terminalId=
        app.MapGet(
            "/api/Print/Jobs/{jobId:guid}/Payload",
            async (
                Guid jobId,
                Guid? terminalId,
                HttpRequest httpRequest,
                PrintTerminalService service,
                CancellationToken cancellationToken) =>
            {
                if (terminalId is null || terminalId == Guid.Empty)
                    return Failure(ApiError.From(ErrorCode.ValidationFailed, "TerminalIdRequired"));
                var (header, query) = DeviceKeys(httpRequest);
                var outcome = await service
                    .GetPayloadAsync(jobId, terminalId.Value, header, query, cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // E3 回执：POST /api/Print/Jobs/{jobId}/Result
        app.MapPost(
            "/api/Print/Jobs/{jobId:guid}/Result",
            async (
                Guid jobId,
                PrintResultRequest request,
                HttpRequest httpRequest,
                PrintTerminalService service,
                CancellationToken cancellationToken) =>
            {
                var (header, query) = DeviceKeys(httpRequest);
                var outcome = await service
                    .SubmitResultAsync(jobId, request, header, query, cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // E4 屏端补打：POST /api/Terminal/{terminalId}/Print/Reprint
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/Print/Reprint",
            async (
                Guid terminalId,
                PrintTerminalReprintRequest request,
                HttpRequest httpRequest,
                PrintTerminalService service,
                CancellationToken cancellationToken) =>
            {
                var (header, query) = DeviceKeys(httpRequest);
                var outcome = await service
                    .TerminalReprintAsync(terminalId, request, header, query, cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });
    }

    // ───────────────────────── 管理端 A1–A12 ─────────────────────────

    private static void MapAdminPrintEndpoints(IEndpointRouteBuilder app)
    {
        // ── A1–A4 打印机 ─────────────────────────────────────────────
        app.MapGet(
            "/api/Admin/Print/Printers",
            async (PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.ListPrintersAsync(cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        app.MapPost(
            "/api/Admin/Print/Printers",
            async (PrintPrinterRequest request, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.CreatePrinterAsync(request, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapPut(
            "/api/Admin/Print/Printers/{uid:guid}",
            async (Guid uid, PrintPrinterRequest request, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.UpdatePrinterAsync(uid, request, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapDelete(
            "/api/Admin/Print/Printers/{uid:guid}",
            async (Guid uid, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.DeletePrinterAsync(uid, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // A3 测试页：TCP 探测 3s + 测试任务（Trigger=Test）
        app.MapPost(
            "/api/Admin/Print/Printers/{uid:guid}/Test",
            async (Guid uid, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.TestPrinterAsync(uid, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // A4 清空队列：写 QueueClearedAt（不删任务）
        app.MapPost(
            "/api/Admin/Print/Printers/{uid:guid}/ClearQueue",
            async (Guid uid, HttpRequest httpRequest, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var (body, bodyError) = await ReadOptionalBodyAsync<PrintClearQueueRequest>(httpRequest, cancellationToken).ConfigureAwait(false);
                if (bodyError is not null)
                    return Failure(bodyError);
                var outcome = await service.ClearQueueAsync(uid, body, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // ── A5 规则 ─────────────────────────────────────────────────
        app.MapGet(
            "/api/Admin/Print/Rules",
            async (PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.ListRulesAsync(cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        app.MapPost(
            "/api/Admin/Print/Rules",
            async (PrintRuleRequest request, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.CreateRuleAsync(request, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapPut(
            "/api/Admin/Print/Rules/{uid:guid}",
            async (Guid uid, PrintRuleRequest request, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.UpdateRuleAsync(uid, request, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapDelete(
            "/api/Admin/Print/Rules/{uid:guid}",
            async (Guid uid, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.DeleteRuleAsync(uid, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // ── A6 模板 ─────────────────────────────────────────────────
        app.MapGet(
            "/api/Admin/Print/Templates",
            async (PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.ListTemplatesAsync(cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        app.MapGet(
            "/api/Admin/Print/Templates/{uid:guid}",
            async (Guid uid, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.GetTemplateAsync(uid, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        app.MapPost(
            "/api/Admin/Print/Templates",
            async (PrintTemplateRequest request, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.CreateTemplateAsync(request, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapPut(
            "/api/Admin/Print/Templates/{uid:guid}",
            async (Guid uid, PrintTemplateRequest request, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.UpdateTemplateAsync(uid, request, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapDelete(
            "/api/Admin/Print/Templates/{uid:guid}",
            async (Guid uid, PrintConfigService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.DeleteTemplateAsync(uid, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // ── A7 字体 ─────────────────────────────────────────────────
        app.MapGet(
            "/api/Admin/Print/Fonts",
            (PrintConfigService service) =>
            {
                var outcome = service.ListFonts();
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        // ── A8 预览 ─────────────────────────────────────────────────
        app.MapPost(
            "/api/Admin/Print/Preview",
            async (PrintPreviewRequest request, PrintAdminJobService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.PreviewAsync(request, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        // ── A9–A11 记录 / 详情 / 补打 ───────────────────────────────
        app.MapGet(
            "/api/Admin/Print/Jobs",
            async (
                string? from,
                string? to,
                string? tableNo,
                string? dish,
                Guid? printerId,
                Guid? lastPrinterId,
                Guid? terminalId,
                string? status,
                int? printIndex,
                string? trigger,
                int? page,
                int? pageSize,
                PrintAdminJobService service,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .ListJobsAsync(from, to, tableNo, dish, printerId, lastPrinterId, terminalId, status, printIndex, trigger, page, pageSize, cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        app.MapGet(
            "/api/Admin/Print/Jobs/{jobId:guid}",
            async (Guid jobId, PrintAdminJobService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.GetJobAsync(jobId, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        app.MapPost(
            "/api/Admin/Print/Jobs/{jobId:guid}/Reprint",
            async (Guid jobId, HttpRequest httpRequest, PrintAdminJobService service, CancellationToken cancellationToken) =>
            {
                var (body, bodyError) = await ReadOptionalBodyAsync<PrintReprintRequest>(httpRequest, cancellationToken).ConfigureAwait(false);
                if (bodyError is not null)
                    return Failure(bodyError);
                var outcome = await service
                    .ReprintAsync(jobId, body?.ReRender ?? false, "Admin", cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.Reprint);

        // ── A12 自检 ────────────────────────────────────────────────
        app.MapGet(
            "/api/Admin/Print/SelfCheck",
            async (PrintAdminJobService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.SelfCheckAsync(cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();
    }

    // ───────────────────────── 工具 ─────────────────────────

    private static (string? Header, string? Query) DeviceKeys(HttpRequest request)
    {
        var headerValues = request.Headers["X-Kds-DeviceKey"];
        var header = headerValues.Count == 0 ? null : headerValues.ToString();
        var query = request.Query.TryGetValue("deviceKey", out var values) ? values.ToString() : null;
        return (
            string.IsNullOrWhiteSpace(header) ? null : header,
            string.IsNullOrWhiteSpace(query) ? null : query);
    }

    private static async Task<(T? Body, ApiError? Error)> ReadOptionalBodyAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : class
    {
        string text;
        using (var reader = new StreamReader(request.Body, Encoding.UTF8))
        {
            text = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(text))
            return (null, null);

        try
        {
            return (JsonSerializer.Deserialize<T>(text, OptionalBodyJson), null);
        }
        catch (JsonException exception)
        {
            return (null, ApiError.From(ErrorCode.ValidationFailed, exception.Message));
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
