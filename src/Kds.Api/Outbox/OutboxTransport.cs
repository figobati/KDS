namespace Kds.Api.Outbox;

using Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 出站投递通道（本卡只给日志实现；接真实 POS / MQTT / 总部上报时换实现，业务侧一行不改）。
/// </summary>
/// <remarks>
/// 返回 <see langword="null"/> = 投递成功（<c>Status → Sent</c> + 写 <c>SentAt</c>）；
/// 返回非空字符串 = 失败原因（进 <c>LastError</c>，按 §9.14 指数退避重试，超限转 <c>DeadLetter</c>）。
/// </remarks>
public interface IOutboxTransport
{
    /// <summary>投递一条待发回执。</summary>
    /// <param name="message">Outbox 行（已含 payload / 幂等键 / 目标）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>成功返回 <see langword="null"/>；失败返回错误原因。</returns>
    Task<string?> DeliverAsync(OutboxMessage message, CancellationToken cancellationToken = default);
}

/// <summary>
/// 本卡的投递实现：只记账不真发（不接 POS / MQTT，任务卡明确「最小实现」）。
/// </summary>
/// <remarks>
/// 语义上等价于「对端永远可达」，因此本实现下所有 Pending 都会被标记为 <c>Sent</c>；
/// 这样「写消息 + 标记已投递」这条链路是**真跑通**的，而不是把状态位焊死。
/// </remarks>
public sealed class LoggedOutboxTransport(ILogger<LoggedOutboxTransport> logger) : IOutboxTransport
{
    /// <inheritdoc />
    public Task<string?> DeliverAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        logger.LogInformation(
            "回执出队（未接真实 POS/MQTT）：EventType={EventType} TargetKind={TargetKind} IdempotencyKey={IdempotencyKey} bytes={Bytes}",
            message.EventType,
            message.TargetKind,
            message.IdempotencyKey,
            message.Payload.Length);

        return Task.FromResult<string?>(null);
    }
}
