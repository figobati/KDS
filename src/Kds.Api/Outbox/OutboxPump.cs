namespace Kds.Api.Outbox;

using Kds.Api.Configuration;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>一次投递批次的统计（诊断 / 测试断言用）。</summary>
/// <param name="Scanned">本批取出的待发行数。</param>
/// <param name="Delivered">投递成功条数（<c>Status → Sent</c>）。</param>
/// <param name="Retried">失败待重试条数（<c>Status → Failed</c>，已排下次重试）。</param>
/// <param name="DeadLettered">重试超限转死信条数（<c>Status → DeadLetter</c>）。</param>
public sealed record OutboxDeliveryReport(int Scanned, int Delivered, int Retried, int DeadLettered)
{
    /// <summary>空批次。</summary>
    public static OutboxDeliveryReport Empty { get; } = new(0, 0, 0, 0);
}

/// <summary>
/// Outbox 轮询投递器（PRD 07 §9.14：<c>Pending</c>/<c>Failed</c> 由发送器消费；
/// 失败按指数退避重试，最多 10 次，超限转 <c>DeadLetter</c>）。
/// </summary>
/// <remarks>
/// <para>
/// <b>本卡的「已投递」标记</b>：DDL 的 <c>OutboxMessage</c> 没有 <c>ProcessedAt</c> 列，
/// 只有 <c>Status</c> + <c>SentAt</c>（<c>docs/Prd/KDS-DDL-SQLite.sql</c> §9.14，本卡红线禁止改 DDL）。
/// 因此「已投递」= <c>Status = Sent</c> + <c>SentAt = 投递时刻</c>，语义与任务卡的 <c>ProcessedAt</c> 等价。
/// </para>
/// <para>
/// 投递器与业务请求共用 SQLite 库，故：**单进程内串行**（<see cref="SemaphoreSlim"/> 抢不到就跳过本轮，
/// 不排队堆积）、**按 <c>CreatedAt</c> 小批取**（默认 50 条），避免长事务把写锁占住。
/// </para>
/// <para>
/// 投递动作在业务事务**之外**（业务写完才轮到这里），因此 POS 不可达不影响划单（PRD 08 §10.4 ④）。
/// </para>
/// </remarks>
public sealed class OutboxPump(
    IServiceScopeFactory scopes,
    IOutboxTransport transport,
    KdsApiOptions options,
    TimeProvider clock,
    ILogger<OutboxPump> logger)
{
    /// <summary>最大重试次数（PRD 07 §9.14：最多 10 次）。</summary>
    public const int MaxAttempts = 10;

    /// <summary>指数退避上限（PRD 07 §9.14：1s/2s/4s…上限 5 分钟）。</summary>
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>取一批待发回执投递并落状态（可由后台循环调用，也可由测试显式调用一次）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本批统计。</returns>
    public async Task<OutboxDeliveryReport> DeliverPendingAsync(CancellationToken cancellationToken = default)
    {
        if (!await _gate.WaitAsync(TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
        {
            // 上一轮还没跑完（SQLite 写锁只有一把，并行只会互相等）→ 本轮跳过
            return OutboxDeliveryReport.Empty;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<KdsDbContext>();
            var now = TruncateToSeconds(clock.GetUtcNow());

            var batch = await SelectBatchAsync(db, now, cancellationToken).ConfigureAwait(false);

            if (batch.Count == 0)
            {
                return OutboxDeliveryReport.Empty;
            }

            var delivered = 0;
            var retried = 0;
            var deadLettered = 0;

            foreach (var message in batch)
            {
                var error = await transport.DeliverAsync(message, cancellationToken).ConfigureAwait(false);
                if (error is null)
                {
                    message.Status = OutboxStatuses.Sent;
                    message.SentAt = now;
                    message.LastError = null;
                    message.NextRetryAt = null;
                    delivered++;
                    continue;
                }

                message.RetryCount++;
                message.LastError = error;

                if (message.RetryCount >= MaxAttempts)
                {
                    message.Status = OutboxStatuses.DeadLetter;
                    message.NextRetryAt = null;
                    deadLettered++;
                    logger.LogError(
                        "回执转死信：EventType={EventType} IdempotencyKey={IdempotencyKey} retries={Retries} error={Error}",
                        message.EventType,
                        message.IdempotencyKey,
                        message.RetryCount,
                        error);
                    continue;
                }

                message.Status = OutboxStatuses.Failed;
                message.NextRetryAt = now + BackoffFor(message.RetryCount);
                retried++;
            }

            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

            logger.LogInformation(
                "Outbox 投递批次：scanned={Scanned} delivered={Delivered} retried={Retried} deadLetter={DeadLetter}",
                batch.Count,
                delivered,
                retried,
                deadLettered);

            return new OutboxDeliveryReport(batch.Count, delivered, retried, deadLettered);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 取一批待发回执：先按状态索引取候选，再在内存里按 <c>NextRetryAt</c> 过滤。
    /// </summary>
    /// <remarks>
    /// <c>NextRetryAt</c> 是 <c>datetimeoffset</c>，SQLite provider 不翻译它的比较运算
    /// （AGENTS.md「双引擎」：SQL 差异不能靠业务层 <c>if</c> 分支，靠这里一次性抹平）。
    /// 候选量由 <c>IX_Outbox_Status</c> 前缀裁到几倍批大小，内存过滤不构成 N+1 也不构成全表扫。
    /// </remarks>
    private async Task<List<Infrastructure.Persistence.Entities.OutboxMessage>> SelectBatchAsync(
        Kds.Infrastructure.Persistence.KdsDbContext db,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var candidates = await db.OutboxMessages
            .Where(message => message.Status == OutboxStatuses.Pending || message.Status == OutboxStatuses.Failed)
            // 不要在这里加 OrderBy(CreatedAt)：SQLite provider 直接抛
            // NotSupportedException（"SQLite does not support expressions of type 'DateTimeOffset' in ORDER BY clauses"），
            // 投递器会整轮异常。排序统一在内存里做（下面 Sort），候选集由 Take 裁到几倍批大小。
            .Take(options.OutboxBatchSize * 4)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        candidates.Sort(static (left, right) => left.CreatedAt.CompareTo(right.CreatedAt));

        var batch = new List<Infrastructure.Persistence.Entities.OutboxMessage>(options.OutboxBatchSize);
        foreach (var message in candidates)
        {
            if (message.NextRetryAt is { } nextRetryAt && nextRetryAt > now)
            {
                continue;
            }

            batch.Add(message);
            if (batch.Count == options.OutboxBatchSize)
            {
                break;
            }
        }

        return batch;
    }

    /// <summary>第 n 次失败后的退避时长：1s / 2s / 4s … 上限 5 分钟（PRD 07 §9.14）。</summary>
    /// <param name="attempt">已失败次数（≥ 1）。</param>
    public static TimeSpan BackoffFor(int attempt)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 16);
        var seconds = Math.Pow(2, exponent);
        var backoff = TimeSpan.FromSeconds(seconds);
        return backoff > MaxBackoff ? MaxBackoff : backoff;
    }

    /// <summary>写库时间统一秒级精度（AGENTS.md 双引擎约定：SQLite 文本时间禁止混精度）。</summary>
    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks - (value.UtcTicks % TimeSpan.TicksPerSecond);
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
}
