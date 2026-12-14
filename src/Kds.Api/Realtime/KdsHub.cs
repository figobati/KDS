namespace Kds.Api.Realtime;

using Kds.Api.Snapshot;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

/// <summary>
/// 终端实时推送 Hub（PRD 08 §10.5：<c>/hub/KdsHub?terminalId=...&amp;lang=...&amp;deviceKey=...</c>，传输 SignalR）。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么是 SignalR 而不是裸 WebSocket</b>：PRD 08 §10.5 明确写了 Hub 地址与身份参数、
/// PRD 06 §10 把 <c>Transport.Mode</c> 定为 <c>SignalR</c>（默认）/ <c>MQTT</c>（可配），
/// 任务卡的口径是「除非 PRD 明确要求 SignalR —— 按 PRD 口径」，故走 SignalR。
/// 服务端 SignalR 在 ASP.NET Core 共享框架内，**不新增任何 NuGet 依赖**。
/// </para>
/// <para>
/// <b>连接 = 一群一屏</b>：每块屏只加入自己的组 <see cref="GroupFor"/>，推送按组发送，
/// 因此「只推该屏可见增量、不广播无关屏」是**结构保证**而不是靠调用方自觉。
/// </para>
/// <para>
/// <b>鉴权</b>：<c>terminalId</c> 必须存在且未停用；若该屏配置了 <c>DeviceKey</c>，
/// 则连接的 <c>deviceKey</c> 必须一致，否则 <see cref="HubCallerContext.Abort"/>。
/// 未配置 <c>DeviceKey</c> 的屏放行（与现有 REST 端点同口径：本卡不改已有鉴权语义，
/// 全量 deviceKey 强校验留给鉴权专项卡）。
/// </para>
/// <para>全程吃内存投影，0 次 DB 查询（红线 1）。</para>
/// <para>
/// <b>在线状态</b>：连接建立成功后登记进 <see cref="TerminalPresenceService"/>，断开时注销；
/// 管理端 <c>GET /api/Admin/terminals</c> 的 <c>IsOnline</c> 就来自这里（只认 SignalR 连接，不另设心跳）。
/// </para>
/// </remarks>
public sealed class KdsHub(
    MasterSnapshot snapshot,
    TerminalPresenceService presence,
    ILogger<KdsHub> logger) : Hub
{
    /// <summary>Hub 路径（PRD 08 §10.5）。</summary>
    public const string Path = "/hub/KdsHub";

    /// <summary>推送动作：某菜品某工序划单（PRD 08 §10.5 推送方法表）。</summary>
    public const string ActionLineCompleted = "LineCompleted";

    /// <summary>推送动作：单行撤销（PRD 08 §10.5 推送方法表）。</summary>
    public const string ActionLineReverted = "LineReverted";

    /// <summary>组名前缀（一屏一组，禁止跨组广播）。</summary>
    public const string GroupPrefix = "terminal:";

    /// <summary>某块屏的组名。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    public static string GroupFor(Guid terminalId) => GroupPrefix + terminalId.ToString("N");

    /// <inheritdoc />
    public override async Task OnConnectedAsync()
    {
        var request = Context.GetHttpContext()?.Request;
        var rawTerminalId = request?.Query["terminalId"].ToString();

        if (!Guid.TryParse(rawTerminalId, out var terminalId)
            || !snapshot.TryGetTerminal(terminalId, out var terminal)
            || !terminal.IsEnabled)
        {
            logger.LogWarning("KdsHub 拒绝连接：terminalId={TerminalId} 不存在或已停用", rawTerminalId);
            Context.Abort();
            return;
        }

        var deviceKey = request?.Query["deviceKey"].ToString();
        if (!string.IsNullOrWhiteSpace(terminal.DeviceKey)
            && !string.Equals(terminal.DeviceKey, deviceKey, StringComparison.Ordinal))
        {
            logger.LogWarning("KdsHub 拒绝连接：terminalId={TerminalId} 的 deviceKey 不匹配", terminalId);
            Context.Abort();
            return;
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupFor(terminalId)).ConfigureAwait(false);

        // 在线口径 = 连接存在（本卡红线）：登记在入组成功之后，避免「入组失败但仍算在线」
        presence.Register(Context.ConnectionId, terminalId);

        logger.LogInformation(
            "KdsHub 已连接：terminalId={TerminalId} connectionId={ConnectionId}",
            terminalId,
            Context.ConnectionId);

        await base.OnConnectedAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        // 计数 -1；归零即该屏离线。未登记过的连接（握手被拒 / Abort）在这里是 no-op
        presence.Unregister(Context.ConnectionId);

        logger.LogInformation(
            "KdsHub 已断开：connectionId={ConnectionId} reason={Reason}",
            Context.ConnectionId,
            exception?.Message ?? "client-closed");

        await base.OnDisconnectedAsync(exception).ConfigureAwait(false);
    }
}
