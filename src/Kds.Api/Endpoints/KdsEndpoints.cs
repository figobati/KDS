namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Services;
using Kds.Core.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 最小可协作 REST 端点（PRD 08 §10.5 的路径/方法口径；本卡补 <c>Poll</c> 增量轮询）。
/// </summary>
/// <remarks>
/// <para>
/// 端点职责只有三件：解析入参 → 调服务 → 按错误码映射 HTTP 状态（§10.6）。
/// 业务判定全在 Core/Workflow，服务层失败一律返回 <see cref="ApiError"/>，**不抛业务异常**。
/// </para>
/// <para>
/// 路由用 <c>api/Terminal/...</c> 声明；ASP.NET 路由匹配大小写不敏感，故 PRD 里的
/// <c>/api/Admin/Stations</c> 与本卡的 <c>/api/Admin/stations</c> 是同一条端点。
/// </para>
/// </remarks>
public static class KdsEndpoints
{
    /// <summary>注册全部端点。</summary>
    /// <param name="app">端点路由。</param>
    public static IEndpointRouteBuilder MapKdsApi(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        MapTerminalEndpoints(app);
        MapAdminEndpoints(app);
        AdminCommandEndpoints.MapAdminCommandEndpoints(app);
        PosEndpoints.MapPosEventEndpoints(app);
        VoiceEndpoints.MapVoiceEndpoints(app);
        SoldOutAdminEndpoints.MapSoldOutAdminEndpoints(app);
        KitchenActionEndpoints.MapKitchenActionEndpoints(app);
        AdminReportEndpoints.MapAdminReportEndpoints(app);
        return app;
    }

    private static void MapTerminalEndpoints(IEndpointRouteBuilder app)
    {
        // 拉本屏当前全量菜品（初始化 / 重连 / 轮询要求全量）：明细行 + CardSummaries + Revision + ServerNow
        app.MapGet(
            "/api/Terminal/{terminalId:guid}/ActiveItems",
            (Guid terminalId, string? stages, string? view, bool? singlePortion, DisplayQueryService service, TimeProvider clock) =>
            {
                var outcome = service.GetActiveItems(terminalId, stages, view, singlePortion ?? false, clock.GetLocalNow());
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 本机轻量轮询（PRD 02 §2.10.2 / 08 §10.5）：无变化只回 RevChanged=false，窗口外回 RequiredFullSync=true
        app.MapGet(
            "/api/Terminal/{terminalId:guid}/Poll",
            (Guid terminalId, long? sinceRevision, string? view, bool? singlePortion, TerminalSyncService service, TimeProvider clock) =>
            {
                var outcome = service.Poll(terminalId, sinceRevision, view, singlePortion ?? false, clock.GetLocalNow());
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 屏配置（本屏自己的窗口按钮开关 / ConfigVersion / IsEnabled）：读内存快照，0 查库
        app.MapGet(
            "/api/Terminal/{terminalId:guid}/Config",
            (Guid terminalId, TerminalConfigService service) =>
            {
                var outcome = service.GetConfig(terminalId);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 屏端窄写本屏「每卡行数」（屏端可写策略：无管理端会话，凭 X-Kds-DeviceKey 鉴权，口径对齐 Hub 接入闸门）
        app.MapPut(
            "/api/Terminal/{terminalId:guid}/CardRows",
            async (
                Guid terminalId,
                TerminalCardRowsRequest request,
                HttpRequest httpRequest,
                AdminCommandService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var header = httpRequest.Headers["X-Kds-DeviceKey"];
                var deviceKeyHeader = header.Count == 0 ? null : header.ToString();
                var outcome = await service
                    .UpdateTerminalCardRowsFromScreenAsync(terminalId, request, deviceKeyHeader, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 屏端窄写本屏「桌台模式排序」（PRD 04 §3.1.1；鉴权链与 CardRows 同口径：X-Kds-DeviceKey，未配置放行）
        app.MapPut(
            "/api/Terminal/{terminalId:guid}/SortMode",
            async (
                Guid terminalId,
                TerminalSortModeRequest request,
                HttpRequest httpRequest,
                AdminCommandService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var header = httpRequest.Headers["X-Kds-DeviceKey"];
                var deviceKeyHeader = header.Count == 0 ? null : header.ToString();
                var outcome = await service
                    .UpdateTerminalSortModeFromScreenAsync(terminalId, request, deviceKeyHeader, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 已完成视图（PRD 06 §181 ③ / 08 §10.5.5）：唯一允许的非热路径读，走 Dapper 分页查询
        app.MapGet(
            "/api/Terminal/{terminalId:guid}/Completed",
            async (
                Guid terminalId,
                DateOnly? businessDate,
                string? keyword,
                bool? onlySelf,
                string? mine,
                string? stage,
                int? page,
                int? pageSize,
                CompletedQueryService service,
                TimeProvider clock,
                CancellationToken cancellationToken) =>
            {
                var outcome = await service.GetCompletedAsync(
                        terminalId,
                        businessDate,
                        keyword,
                        onlySelf,
                        mine,
                        stage,
                        page,
                        pageSize,
                        clock.GetLocalNow(),
                        cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 划单（落库即确认，无接单步骤 D5）
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/Bump",
            async (Guid terminalId, BumpRequest request, LineCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service.BumpAsync(terminalId, request, clock.GetLocalNow(), cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 撤单（120s 窗口 + 四条判定）
        app.MapPost(
            "/api/Terminal/{terminalId:guid}/Undo",
            async (Guid terminalId, UndoRequest request, LineCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service.UndoAsync(terminalId, request, clock.GetLocalNow(), cancellationToken).ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });
    }

    private static void MapAdminEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/Admin/terminals", (AdminQueryService service) => Success(service.GetTerminals()));
        app.MapGet("/api/Admin/stations", (AdminQueryService service) => Success(service.GetStations()));
        app.MapGet("/api/Admin/tables", (AdminQueryService service) => Success(service.GetTables()));
        app.MapGet("/api/Admin/dishes", (AdminQueryService service) => Success(service.GetDishes()));

        // 概览看板 B-03（PRD UI 清单 §4.2 / PRD 10 §13.6.7）：L3 聚合，毫秒级，与明细归档无关
        app.MapGet(
            "/api/Admin/overview",
            async (string? range, string? date, AdminOverviewService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .GetOverviewAsync(range, date, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            });

        // 桌台配置写入（B-10）：POST 新建 / PUT 更新 / DELETE 停用（IsEnabled=false 软删）
        app.MapPost(
            "/api/Admin/tables",
            async (AdminTableRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .CreateTableAsync(request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapPut(
            "/api/Admin/tables/{uid:guid}",
            async (Guid uid, AdminTableRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UpdateTableAsync(uid, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapDelete(
            "/api/Admin/tables/{uid:guid}",
            async (Guid uid, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .DisableTableAsync(uid, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 菜品配置写入（B-09）：POST 新建 / PUT 更新 / DELETE 停用（IsEnabled=false 软删）
        app.MapPost(
            "/api/Admin/dishes",
            async (AdminDishRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .CreateDishAsync(request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapPut(
            "/api/Admin/dishes/{uid:guid}",
            async (Guid uid, AdminDishRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UpdateDishAsync(uid, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapDelete(
            "/api/Admin/dishes/{uid:guid}",
            async (Guid uid, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .DisableDishAsync(uid, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
