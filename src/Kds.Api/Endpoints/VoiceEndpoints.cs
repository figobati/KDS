namespace Kds.Api.Endpoints;

using Kds.Api.Archive;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.CrossDay;
using Kds.Api.Maintenance;
using Kds.Api.Services;
using Kds.Core.Auth;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Voice;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 语音叫号端点（设计 <c>docs/Design/voice-call.md</c> §5.1）：<c>POST /api/Terminal/{terminalId}/Call</c> +
/// 离线补发 <c>Action="CallTable"</c>（<c>/api/Terminal/{terminalId}/Action</c> 与 <c>/ReportAction</c>，走同一个
/// <see cref="CallService.CallAsync"/>）。
/// </summary>
public static class VoiceEndpoints
{
    /// <summary>离线补发动作名（PRD 08 §10.5.3：<c>CallTable</c>）。</summary>
    public const string ActionCallTable = "CallTable";

    /// <summary>统一健康检查里语音自检的类别名（设计 §3.3：<c>Category="Voice"</c>）。</summary>
    public const string HealthCategoryVoice = "Voice";

    /// <summary>统一健康检查里归档自检的类别名（设计 archive-businessday-logs §10.6：<c>Category="Archive"</c>）。</summary>
    public const string HealthCategoryArchive = ArchiveSelfCheckService.CategoryArchive;

    /// <summary>统一健康检查里文件日志自检的类别名（设计 archive-businessday-logs §10.6）。</summary>
    public const string HealthCategoryLogs = "Logs";

    /// <summary>统一健康检查里数据库自检的类别名（设计 archive-businessday-logs §10.6）。</summary>
    public const string HealthCategoryDatabase = "Database";

    /// <summary>统一健康检查里跨日未完成自检的类别名（设计 archive-businessday-logs §10.6）。</summary>
    public const string HealthCategoryCrossDay = "CrossDay";

    /// <summary>注册叫号端点。</summary>
    /// <param name="app">端点路由。</param>
    public static IEndpointRouteBuilder MapVoiceEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        // 手动叫号（PRD 08 §10.5；写 CallLog + 入队 TTS 在后台）
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/Call",
            async (Guid terminalId, CallRequest request, CallService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .CallAsync(terminalId, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 离线补发 / 操作提交（PRD 08 §10.5.3）：Action="CallTable" → 同一 CallService.CallAsync
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/Action",
            HandleActionAsync);

        // /ReportAction 同语义别名（设计 §5.1「/Action（与 /ReportAction）」；不新增 Hub 方法）
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/ReportAction",
            HandleActionAsync);

        MapVoiceAdminEndpoints(app);

        return app;
    }

    /// <summary>注册语音叫号管理端端点（设计 §6.1 清单与鉴权：新 GET 一律 <c>RequireAdminSession</c>；写端点 <c>ConfigEdit</c> + <c>X-Kds-Request:1</c>）。</summary>
    private static void MapVoiceAdminEndpoints(IEndpointRouteBuilder app)
    {
        // 模板矩阵（5 场景 × 3 语言 + 内置默认 + 变量表 + 样例，§6.2）
        app.MapGet(
            "/api/Admin/VoiceTemplates",
            async (VoiceTemplateAdminService service, CancellationToken cancellationToken) =>
            {
                var outcome = await service.GetMatrixAsync(cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        // 保存模板（§6.3：校验 / 审计 / 缓存失效 / 幂等 / ExpectedVersion 乐观锁）
        app.MapPut(
            "/api/Admin/VoiceTemplates/{kind}/{lang}",
            async (
                string kind,
                string lang,
                VoiceTemplateSaveRequest request,
                HttpContext httpContext,
                VoiceTemplateAdminService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .SaveAsync(kind, lang, request, OperatorNameOf(httpContext), clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 恢复内置默认（§6.4：置 IsEnabled=false 不删行；无行 → 204；已是 false → 200 不变）
        app.MapDelete(
            "/api/Admin/VoiceTemplates/{kind}/{lang}",
            async (
                string kind,
                string lang,
                HttpContext httpContext,
                VoiceTemplateAdminService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .DeleteAsync(kind, lang, OperatorNameOf(httpContext), clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                if (!outcome.IsSuccess)
                {
                    return Failure(outcome.Error!);
                }

                return outcome.Value!.NoContent ? TypedResults.NoContent() : Success(outcome.Value.Template!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 试播 / 预览（§6.5：不写任何表；Speak=true 有实际发声副作用 → 按写端点要求会话 + CSRF + ConfigEdit）
        app.MapPost(
            "/api/Admin/VoiceTemplates/Preview",
            async (
                VoiceTemplatePreviewRequest request,
                VoiceTemplateAdminService service,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service.PreviewAsync(request, cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 回滚到上一版（§6.6：1 步可逆、Version 只增；回滚源 = VoiceTemplate.Previous*）
        app.MapPost(
            "/api/Admin/VoiceTemplates/{kind}/{lang}/Rollback",
            async (
                string kind,
                string lang,
                VoiceTemplateRollbackRequest request,
                HttpContext httpContext,
                VoiceTemplateAdminService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .RollbackAsync(kind, lang, request, OperatorNameOf(httpContext), clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 审计历史（§6.7：读 OperationLog；limit 夹紧 1~50，缺省 20）
        app.MapGet(
            "/api/Admin/VoiceTemplates/{kind}/{lang}/History",
            async (
                string kind,
                string lang,
                int? limit,
                VoiceTemplateAdminService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetHistoryAsync(kind, lang, limit, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        // 叫号记录（§6.11 补契约：businessDate/tableId/page/pageSize）
        app.MapGet(
            "/api/Admin/CallLogs",
            async (
                string? businessDate,
                string? tableId,
                int? page,
                int? pageSize,
                VoiceTemplateAdminService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetCallLogsAsync(businessDate, tableId, page, pageSize, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminSession();

        // 语音自检（§3.3：ActiveProvider / EffectiveProvider / InstalledVoices / LangCoverage / QuietHoursValid / CooldownSeconds）
        app.MapGet(
            "/api/Admin/Voice/SelfCheck",
            async (VoiceSelfCheckService service, CancellationToken cancellationToken) =>
            {
                var result = await service.CheckAsync(cancellationToken).ConfigureAwait(false);
                return Success(result);
            }).RequireAdminSession();

        // 统一健康检查出口（PRD 09 §11.7.4）：Voice 类（Routing / Printing / I18n 自检尚未实现）+
        // Archive 类（设计 archive-businessday-logs §10.6 / §4.6）+ Logs / Database / CrossDay 类（设计 §10.6）；
        // 任一服务异常 → 该类别 1 条 Error，不拖垮整响应
        app.MapGet(
            "/api/Admin/Health/SelfCheck",
            async (
                VoiceSelfCheckService service,
                ArchiveSelfCheckService archiveSelfCheck,
                MaintenanceSelfCheckService maintenanceSelfCheck,
                CrossDayScanService crossDayService,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var checkedAt = clock.GetLocalNow();
                var categories = new List<HealthSelfCheckCategoryDto>();

                try
                {
                    var voice = await service.CheckAsync(cancellationToken).ConfigureAwait(false);
                    var items = voice.Items
                        .Select(item => new HealthSelfCheckItemDto(item.Code, item.Severity, HealthCategoryVoice, item.Message))
                        .ToArray();
                    categories.Add(BuildHealthCategory(HealthCategoryVoice, items));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    categories.Add(BuildHealthCategory(
                        HealthCategoryVoice,
                        [new HealthSelfCheckItemDto("VoiceSelfCheckFailed", VoiceSelfCheckSeverities.Error, HealthCategoryVoice, exception.Message)]));
                }

                try
                {
                    var archiveItems = await archiveSelfCheck.CheckAsync(cancellationToken).ConfigureAwait(false);
                    categories.Add(BuildHealthCategory(HealthCategoryArchive, archiveItems));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    categories.Add(BuildHealthCategory(
                        HealthCategoryArchive,
                        [new HealthSelfCheckItemDto("ArchiveSelfCheckFailed", ArchiveSelfCheckLevels.Error, HealthCategoryArchive, exception.Message)]));
                }

                try
                {
                    var logs = await maintenanceSelfCheck.CheckLogsAsync(cancellationToken).ConfigureAwait(false);
                    categories.Add(BuildHealthCategory(HealthCategoryLogs, logs));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    categories.Add(BuildHealthCategory(
                        HealthCategoryLogs,
                        [new HealthSelfCheckItemDto("LogsSelfCheckFailed", MaintenanceSelfCheckLevels.Error, HealthCategoryLogs, exception.Message)]));
                }

                try
                {
                    var database = await maintenanceSelfCheck.CheckDatabaseAsync(cancellationToken).ConfigureAwait(false);
                    categories.Add(BuildHealthCategory(HealthCategoryDatabase, database));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    categories.Add(BuildHealthCategory(
                        HealthCategoryDatabase,
                        [new HealthSelfCheckItemDto("DatabaseSelfCheckFailed", MaintenanceSelfCheckLevels.Error, HealthCategoryDatabase, exception.Message)]));
                }

                try
                {
                    var crossDay = await crossDayService.CheckSelfCheckAsync(cancellationToken).ConfigureAwait(false);
                    categories.Add(BuildHealthCategory(HealthCategoryCrossDay, crossDay));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    categories.Add(BuildHealthCategory(
                        HealthCategoryCrossDay,
                        [new HealthSelfCheckItemDto("CrossDaySelfCheckFailed", MaintenanceSelfCheckLevels.Error, HealthCategoryCrossDay, exception.Message)]));
                }

                return Success(new HealthSelfCheckResponse(checkedAt, categories));
            }).RequireAdminSession();
    }

    private static HealthSelfCheckCategoryDto BuildHealthCategory(
        string category,
        IReadOnlyList<HealthSelfCheckItemDto> items)
        => new(
            category,
            items.Count(item => item.Level == VoiceSelfCheckSeverities.Error),
            items.Count(item => item.Level == VoiceSelfCheckSeverities.Warn),
            items);

    /// <summary>操作人 = 登录账号 <c>UserAccount.UserName</c>（会话上下文取，不取请求体；设计 §6.8）。</summary>
    private static string OperatorNameOf(HttpContext httpContext)
        => (httpContext.Items[AdminSessionContext.ItemKey] as AdminSessionContext)?.Account.UserName ?? string.Empty;

    private static async Task<IResult> HandleActionAsync(
        Guid terminalId,
        TerminalActionRequest request,
        HttpRequest httpRequest,
        CallService service,
        AdminOutboxService outboxService,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var action = request.Action?.Trim();

        // 离线补发别名：Action="ItemUnableToCook" → 与 POST /UnableToCook 同一服务方法（设计 D12 / §9.1）
        if (string.Equals(action, KitchenActionEndpoints.ActionItemUnableToCook, StringComparison.OrdinalIgnoreCase))
        {
            var unableRequest = new TerminalUnableToCookRequest
            {
                DetailId = request.DetailId,
                PosOrderNo = request.PosOrderNo,
                LineNo = request.LineNo,
                Reason = request.Reason,
                RequestedBy = request.RequestedBy,
                ClientEventId = request.ClientEventId,
                OccurredAt = request.OccurredAt,
            };
            var unableOutcome = await outboxService
                .UnableToCookFromTerminalAsync(
                    terminalId,
                    KitchenActionEndpoints.DeviceKeyOf(httpRequest),
                    unableRequest,
                    clock.GetLocalNow(),
                    cancellationToken)
                .ConfigureAwait(false);
            return unableOutcome.IsSuccess ? Success(unableOutcome.Value!) : Failure(unableOutcome.Error!);
        }

        if (!string.Equals(action, ActionCallTable, StringComparison.OrdinalIgnoreCase))
        {
            // 屏端沽清走在线 HTTP（不进离线 Action）；其它 Action 走各自既有端点 / Hub 通道
            return Failure(ApiError.From(ErrorCode.ValidationFailed, "UnsupportedAction:" + (action ?? string.Empty)));
        }

        // 载荷同 POST /Call；ClientEventId / OccurredAt 不落 CallLog（设计 Q6：冷却窗口兜底）
        var callRequest = new CallRequest(request.TableId, request.OrderId, request.TableNo, request.OperatorName);
        var outcome = await service
            .CallAsync(terminalId, callRequest, clock.GetLocalNow(), cancellationToken)
            .ConfigureAwait(false);
        return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
