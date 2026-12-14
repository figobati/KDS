namespace Kds.Api.Realtime;

using Microsoft.Extensions.Logging;

/// <summary>
/// 终端在线状态跟踪（内存，0 查库）：<b>SignalR 连接存在即在线，断开即离线</b>。
/// </summary>
/// <remarks>
/// <para>
/// <b>为什么按连接计数而不是布尔</b>：同一块屏可能开多个 tab / 多个进程各连一个 Hub
/// （现场调试、双屏同码很常见）。布尔位会在第一个连接断开时把屏判成离线，
/// 而屏上其实还有活连接——管理端就会把一块正在出单的屏标成「未上报」。
/// 计数归零才算离线，是唯一不会误判的口径。
/// </para>
/// <para>
/// <b>为什么记 <c>connectionId → terminalId</c> 映射</b>：
/// <see cref="Microsoft.AspNetCore.SignalR.Hub.OnDisconnectedAsync"/> 只给 <c>ConnectionId</c>，
/// 拿不到连接时的 query 参数；更关键的是「从未登记过的连接」不能减计数——
/// 被握手闸门拒绝 / 被 <c>Context.Abort()</c> 的连接同样会回调 OnDisconnectedAsync，
/// 若无条件 -1 会把计数压成负数，该屏就永远显示离线。查不到映射 = 从未上线，直接忽略。
/// </para>
/// <para>
/// <b>不引入心跳</b>：连接存活由 SignalR 自己的 keepalive/ping 判活，断开（含掉线）必然回调；
/// 额外心跳只会带来第二份真值和新的超时口径（本卡红线：在线只来自 SignalR 连接）。
/// </para>
/// <para>线程安全：SignalR 回调会在不同线程并发执行，所有状态操作都在同一把锁内完成。</para>
/// </remarks>
public sealed class TerminalPresenceService(TimeProvider timeProvider, ILogger<TerminalPresenceService> logger)
{
    private readonly object _gate = new();

    /// <summary>连接 → 终端（断开时据此定位计数；未登记则忽略）。</summary>
    private readonly Dictionary<string, Guid> _connectionTerminals = new(StringComparer.Ordinal);

    /// <summary>终端 → 在线快照（计数归零即移除，字典不会无界增长）。</summary>
    private readonly Dictionary<Guid, TerminalPresence> _presences = new();

    /// <summary>当前在线屏数量（概览 / 日志 / 测试用）。</summary>
    public int OnlineTerminalCount
    {
        get
        {
            lock (_gate)
            {
                return _presences.Count;
            }
        }
    }

    /// <summary>登记一个新连接（连接计数 +1，刷新最后连接时间）。</summary>
    /// <param name="connectionId">SignalR 连接 ID。</param>
    /// <param name="terminalId">该连接声明的终端 <c>Uid</c>。</param>
    /// <returns>登记后的在线快照。</returns>
    public TerminalPresence Register(string connectionId, Guid terminalId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        TerminalPresence presence;
        bool wentOnline;

        lock (_gate)
        {
            // 同一 connectionId 重复登记（协议上不该发生）：先按老终端退掉，保证计数不虚高
            if (_connectionTerminals.TryGetValue(connectionId, out var previousTerminal))
            {
                if (previousTerminal == terminalId)
                {
                    return _presences[terminalId];
                }

                DecrementLocked(previousTerminal);
            }

            _connectionTerminals[connectionId] = terminalId;

            var now = timeProvider.GetUtcNow();
            wentOnline = !_presences.TryGetValue(terminalId, out var existing);
            presence = wentOnline
                ? new TerminalPresence(1, now, LastDisconnectedAt: null)
                : existing with { ConnectionCount = existing.ConnectionCount + 1, LastConnectedAt = now };

            _presences[terminalId] = presence;
        }

        if (wentOnline)
        {
            logger.LogInformation(
                "终端上线：terminalId={TerminalId} connectionId={ConnectionId}",
                terminalId,
                connectionId);
        }
        else
        {
            logger.LogInformation(
                "终端新增连接：terminalId={TerminalId} connectionId={ConnectionId} connections={Connections}",
                terminalId,
                connectionId,
                presence.ConnectionCount);
        }

        return presence;
    }

    /// <summary>注销一个连接（计数 -1；归零即该屏离线）。</summary>
    /// <param name="connectionId">SignalR 连接 ID。</param>
    /// <returns>
    /// 注销后的在线快照；<c>null</c> = 该屏已经没有连接（离线），或该连接从未登记
    /// （不算离线事件，也不减计数）。
    /// </returns>
    public TerminalPresence? Unregister(string connectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionId);

        Guid terminalId;
        TerminalPresence? remaining;

        lock (_gate)
        {
            if (!_connectionTerminals.Remove(connectionId, out terminalId))
            {
                return null;
            }

            remaining = DecrementLocked(terminalId);
        }

        if (remaining is null)
        {
            logger.LogInformation(
                "终端离线：terminalId={TerminalId} connectionId={ConnectionId}",
                terminalId,
                connectionId);
        }
        else
        {
            logger.LogInformation(
                "终端仍有连接：terminalId={TerminalId} connectionId={ConnectionId} connections={Connections}",
                terminalId,
                connectionId,
                remaining.Value.ConnectionCount);
        }

        return remaining;
    }

    /// <summary>某块屏当前是否在线（至少存在一个 SignalR 连接）。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    public bool IsOnline(Guid terminalId)
    {
        lock (_gate)
        {
            return _presences.ContainsKey(terminalId);
        }
    }

    /// <summary>取某块屏的在线快照（诊断 / 测试用）。</summary>
    /// <param name="terminalId">终端 <c>Uid</c>。</param>
    /// <returns>在线快照；离线返回 <c>null</c>。</returns>
    public TerminalPresence? GetPresence(Guid terminalId)
    {
        lock (_gate)
        {
            return _presences.TryGetValue(terminalId, out var presence) ? presence : null;
        }
    }

    /// <summary>计数 -1；归零则移除条目（<b>调用方必须已持锁</b>）。</summary>
    private TerminalPresence? DecrementLocked(Guid terminalId)
    {
        if (!_presences.TryGetValue(terminalId, out var presence))
        {
            return null;
        }

        var next = presence.ConnectionCount - 1;
        if (next <= 0)
        {
            _presences.Remove(terminalId);
            return null;
        }

        var updated = presence with { ConnectionCount = next, LastDisconnectedAt = timeProvider.GetUtcNow() };
        _presences[terminalId] = updated;
        return updated;
    }
}

/// <summary>一块屏的在线快照（连接计数支持多连接，归零即离线）。</summary>
/// <param name="ConnectionCount">当前在线连接数（同一屏多 tab 各算一个）。</param>
/// <param name="LastConnectedAt">最近一次连接建立时间（UTC）。</param>
/// <param name="LastDisconnectedAt">最近一次连接断开时间（UTC）；当前在线且未减过连接为 <c>null</c>。</param>
public readonly record struct TerminalPresence(
    int ConnectionCount,
    DateTimeOffset LastConnectedAt,
    DateTimeOffset? LastDisconnectedAt)
{
    /// <summary>在线 = 至少有一个连接。</summary>
    public bool Online => ConnectionCount > 0;
}
