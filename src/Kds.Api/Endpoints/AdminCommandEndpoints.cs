namespace Kds.Api.Endpoints;

using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Services;
using Kds.Core.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// 管理端配置写入端点（终端 + 档口 CRUD）：POST 新建 / PUT 更新 / DELETE 停用（<c>IsEnabled=false</c> 软删）。
/// </summary>
/// <remarks>
/// 端点只做「解析入参 → 调服务 → 按错误码映射 HTTP 状态」；校验与落库全在 <see cref="AdminCommandService"/>，
/// 业务失败一律返回 <see cref="ApiError"/> 信封（§10.6）。
/// </remarks>
internal static class AdminCommandEndpoints
{
    /// <summary>注册管理端写入端点。</summary>
    /// <param name="app">端点路由。</param>
    public static void MapAdminCommandEndpoints(IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapPost(
            "/api/Admin/terminals",
            async (AdminTerminalRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .CreateTerminalAsync(request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapPut(
            "/api/Admin/terminals/{uid:guid}",
            async (Guid uid, AdminTerminalRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UpdateTerminalAsync(uid, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapDelete(
            "/api/Admin/terminals/{uid:guid}",
            async (Guid uid, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .DisableTerminalAsync(uid, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 窗口按钮开关（窄写端点）：只改 TerminalConfig.EnableScreenWindowControls 一列；幂等；值变化才递增 ConfigVersion + 推 ConfigChanged
        app.MapPut(
            "/api/Admin/terminals/{uid:guid}/WindowControls",
            async (Guid uid, AdminTerminalWindowControlsRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UpdateTerminalWindowControlsAsync(uid, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 每卡行数（窄写端点）：只改 TerminalConfig.CardRows 一列；幂等；值变化才递增 ConfigVersion + 推 ConfigChanged
        app.MapPut(
            "/api/Admin/terminals/{uid:guid}/CardRows",
            async (Guid uid, AdminTerminalCardRowsRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UpdateTerminalCardRowsAsync(uid, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 本屏语音（窄写端点，设计 voice-screen-playback §4.11）：只改 EnableVoice / 可选 CallRepeatCount；幂等；
        // 值变化才 ConfigVersion+1 → 重载投影 → 只推该屏 ConfigChanged；不写 OperationLog
        app.MapPut(
            "/api/Admin/terminals/{uid:guid}/Voice",
            async (Guid uid, AdminTerminalVoiceRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UpdateTerminalVoiceAsync(uid, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 本地打印三列（窄写端点，设计 terminal-direct-printing §5.2）：只改 EnablePrint / EnableReprint / PrintPriority；
        // 幂等；三值有变化才 ConfigVersion+1 → 重载投影 → 只推该屏 ConfigChanged；不写 OperationLog
        app.MapPut(
            "/api/Admin/terminals/{uid:guid}/Print",
            async (Guid uid, AdminTerminalPrintRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UpdateTerminalPrintAsync(uid, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        // 门店播报落点（窄写端点，设计 voice-screen-playback §4.11）：只改 VoiceOutput / VoiceTerminalId 两列；
        // 幂等；值变化才写库 + 重载投影；不推 ConfigChanged、不递增终端 ConfigVersion；不写 OperationLog
        app.MapPut(
            "/api/Admin/StoreConfig/Voice",
            async (AdminStoreVoiceRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UpdateStoreVoiceAsync(request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapPost(
            "/api/Admin/stations",
            async (AdminStationRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .CreateStationAsync(request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapPut(
            "/api/Admin/stations/{uid:guid}",
            async (Guid uid, AdminStationRequest request, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .UpdateStationAsync(uid, request, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);

        app.MapDelete(
            "/api/Admin/stations/{uid:guid}",
            async (Guid uid, AdminCommandService service, TimeProvider clock, CancellationToken cancellationToken) =>
            {
                var outcome = await service
                    .DisableStationAsync(uid, clock.GetLocalNow(), cancellationToken)
                    .ConfigureAwait(false);
                return outcome.IsSuccess ? Success(outcome.Value!) : Failure(outcome.Error!);
            }).RequireAdminPermission(AdminPermission.ConfigEdit);
    }

    private static IResult Success<T>(T payload) => TypedResults.Json(payload, statusCode: StatusCodes.Status200OK);

    private static IResult Failure(ApiError error) => TypedResults.Json(error, statusCode: error.HttpStatus);
}
