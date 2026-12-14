namespace Kds.Api.Realtime;

using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

/// <summary>
/// Hub 接入闸门：在 WebSocket 升级**之前**校验 <c>terminalId</c> / <c>deviceKey</c>（PRD 08 §10.5 鉴权口径）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么要在升级前拦</b>：<see cref="KdsHub.OnConnectedAsync"/> 里的 <c>Context.Abort()</c> 发生在
/// WebSocket 已经 101 升级之后——屏端拿到的是「连上了又被踢」，日志里看不出是鉴权失败，
/// 也没法按 <c>Unauthorized</c> 走「重新绑定终端」提示。在握手阶段回 401/403，
/// 屏端 <c>ClientWebSocket.ConnectAsync</c> 直接失败，错误语义与 REST 端点一致。
/// </para>
/// <para>
/// <b>策略与现有 REST 端点同口径</b>（本卡不改已有鉴权语义）：
/// 终端不存在 → <c>UNAUTHORIZED</c>(401)；终端停用 → <c>TERMINAL_DISABLED</c>(403)；
/// 屏配置了 <c>DeviceKey</c> 而连接未带或带错 → <c>UNAUTHORIZED</c>(401)；
/// 未配置 <c>DeviceKey</c> 的屏放行（全量强校验留给鉴权专项卡）。
/// </para>
/// </remarks>
public static class KdsHubAccess
{
    /// <summary>挂上 Hub 接入闸门（须在 <see cref="KdsHub"/> 映射之前调用）。</summary>
    /// <param name="app">应用装配器。</param>
    /// <returns>同一个装配器（链式）。</returns>
    public static IApplicationBuilder UseKdsHubAccess(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        return app.UseMiddleware<KdsHubAccessMiddleware>();
    }
}

/// <summary>Hub 接入闸门的中间件实现（只拦 Hub 路径，其余请求原样放行）。</summary>
/// <param name="next">下一段中间件。</param>
/// <param name="snapshot">内存投影（屏配置 / <c>DeviceKey</c> 的唯一来源，0 次 DB 查询）。</param>
/// <param name="logger">日志。</param>
internal sealed class KdsHubAccessMiddleware(
    RequestDelegate next,
    MasterSnapshot snapshot,
    ILogger<KdsHubAccessMiddleware> logger)
{
    /// <summary>校验并放行 / 拒绝。</summary>
    /// <param name="context">请求上下文。</param>
    public async Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.Request.Path.StartsWithSegments(KdsHub.Path))
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        var rawTerminalId = context.Request.Query["terminalId"].ToString();
        if (!Guid.TryParse(rawTerminalId, out var terminalId)
            || !snapshot.TryGetTerminal(terminalId, out var terminal))
        {
            logger.LogWarning("KdsHub 拒绝连接：terminalId={TerminalId} 不存在", rawTerminalId);
            await RejectAsync(context, ApiError.From(ErrorCode.Unauthorized, "TerminalNotFound")).ConfigureAwait(false);
            return;
        }

        if (!terminal.IsEnabled)
        {
            logger.LogWarning("KdsHub 拒绝连接：terminalId={TerminalId} 已停用", terminalId);
            await RejectAsync(context, ApiError.From(ErrorCode.TerminalDisabled)).ConfigureAwait(false);
            return;
        }

        var deviceKey = context.Request.Query["deviceKey"].ToString();
        if (!string.IsNullOrWhiteSpace(terminal.DeviceKey)
            && !string.Equals(terminal.DeviceKey, deviceKey, StringComparison.Ordinal))
        {
            logger.LogWarning("KdsHub 拒绝连接：terminalId={TerminalId} 的 deviceKey 不匹配", terminalId);
            await RejectAsync(context, ApiError.From(ErrorCode.Unauthorized, "DeviceKeyMismatch")).ConfigureAwait(false);
            return;
        }

        await next(context).ConfigureAwait(false);
    }

    private static Task RejectAsync(HttpContext context, ApiError error)
    {
        context.Response.StatusCode = error.HttpStatus;
        return context.Response.WriteAsJsonAsync(error);
    }
}
