namespace Kds.Infrastructure.Printing;

using Kds.Core.Ports;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Printing.Queue;
using Kds.Printing.Snapshot;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

/// <summary>
/// 打印任务入队实现（<see cref="IPrintTaskSink"/>，设计 §9.1 / §D10 / §C5）：
/// 在划单写事务内（与调用方共用同一个 <see cref="KdsDbContext"/>，因而落在同一个事务里）完成
/// 「一次批量读 → 路由/聚合 → 裁剪快照 → RenderMode 裁决 → 幂等 INSERT」。
/// <para>
/// <b>零渲染、零网络</b>：本类只写 <c>PrintJob</c> 行（<c>Pending</c>, <c>PrintIndex=1</c>）+ 按 <c>Cancel</c>
/// hint 作废未打印任务；渲染与发送在队列执行卡（<c>PrintDispatcher</c> / <c>Tcp9100Sender</c>）。
/// </para>
/// <para>
/// <b>幂等</b>：重复 INSERT 命中唯一索引 <c>UX_PrintJob_Idempotency (IdempotencyKey, PrintIndex)</c> → 静默跳过（B10）；
/// 唯一索引是唯一真源，不做「先查后插」预判。
/// </para>
/// <para>
/// <b>基线说明</b>：仓内尚无 <c>IUnitOfWork</c> 抽象（现有写路径服务 <c>LineCommandService</c> / <c>PosEventService</c>
/// 都是直接 <c>KdsDbContext.Database.BeginTransactionAsync()</c>）；本实现即以「同一个 scoped <c>KdsDbContext</c>」等价承载
/// 「在划单写事务内」这一约束：Dapper 批量读复用同一连接（有活动事务时自动参与），INSERT / UPDATE 走 EF 同一事务。
/// </para>
/// </summary>
public sealed class PrintTaskSink : IPrintTaskSink
{
    private readonly KdsDbContext _db;
    private readonly PrintJobFactory _factory;
    private readonly TimeProvider _clock;

    /// <summary>构造入队实现。</summary>
    /// <param name="db">门店运行库上下文（与划单写路径同一个 scoped 实例）。</param>
    /// <param name="factory">任务工厂（路由 / 聚合 / 快照 / 裁决）。</param>
    /// <param name="clock">Master 时钟（快照 <c>PrintTime</c> / 行 <c>CreatedAt</c>）。</param>
    public PrintTaskSink(KdsDbContext db, PrintJobFactory factory, TimeProvider clock)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    /// <inheritdoc />
    public async Task EnqueueAsync(IReadOnlyList<PrintTaskHint> hints, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hints);
        if (hints.Count == 0)
            return;

        // ① 一次批量读（禁 N+1，红线 7）：同一连接 + 当前事务（划单写事务内必须显式挂事务）
        var rows = await SnapshotReader
            .ReadAsync(
                _db.Database.GetDbConnection(),
                SnapshotQuery.FromHints(hints),
                _db.Database.CurrentTransaction?.GetDbTransaction(),
                cancellationToken)
            .ConfigureAwait(false);

        // ② 纯内存：路由 → 拆单/聚合 → 裁剪快照 → RenderMode 裁决 → 幂等键
        var now = PrintSnapshotBuilder.TruncateToSeconds(_clock.GetLocalNow());
        var plan = _factory.Plan(rows, hints, now);

        // ③ 作废（Kind=Cancel：Pending/Failed → Cancelled + SOURCE_REVOKED；Success 不动，B17）
        foreach (var cancel in plan.Cancels)
            await ApplyCancelAsync(cancel, now, cancellationToken).ConfigureAwait(false);

        // ④ 幂等 INSERT（Pending, PrintIndex=1, ExecutorTerminalId=Printer 通道）
        foreach (var draft in plan.Jobs)
            await InsertAsync(draft, cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyCancelAsync(PrintJobCancel cancel, DateTimeOffset now, CancellationToken cancellationToken)
    {
        const string pending = PrintJobStatuses.Pending;
        const string failed = PrintJobStatuses.Failed;

        var query = _db.PrintJobs.Where(job =>
            job.StoreId == cancel.StoreId
            && job.DetailId == cancel.DetailId
            && (job.Status == pending || job.Status == failed));

        if (!cancel.AnyStage)
            query = query.Where(job => job.Stage == cancel.Stage);

        // 单条条件 UPDATE（乐观锁口径，§红线 2）
        await query
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(job => job.Status, PrintJobStatuses.Cancelled)
                    .SetProperty(job => job.ErrorCode, PrintJobErrorCodes.SourceRevoked)
                    .SetProperty(job => job.UpdatedAt, now),
                cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task InsertAsync(PrintJobDraft draft, CancellationToken cancellationToken)
    {
        var entity = ToEntity(draft);
        _db.PrintJobs.Add(entity);
        try
        {
            await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (IsIdempotencyConflict(ex))
        {
            // 幂等命中（同一划单请求重发 / 双击只出一张，B10）：静默跳过，不报错
            _db.Entry(entity).State = EntityState.Detached;
        }
    }

    private static PrintJob ToEntity(PrintJobDraft draft) => new()
    {
        Uid = draft.Uid,
        StoreId = draft.StoreId,
        DetailId = draft.DetailId,
        OrderId = draft.OrderId,
        StationId = draft.StationId,
        Stage = draft.Stage,
        Trigger = draft.Trigger,
        PrinterId = draft.PrinterId,
        ExecutorTerminalId = draft.ExecutorTerminalId,
        TemplateId = draft.TemplateId,
        TemplateVersion = draft.TemplateVersion,
        RenderMode = draft.RenderMode,
        RenderModeSource = draft.RenderModeSource,
        ContentSnapshot = draft.ContentSnapshot,
        PrintIndex = draft.PrintIndex,
        IdempotencyKey = draft.IdempotencyKey,
        Status = draft.Status,
        Priority = draft.Priority,
        RetryCount = 0,
        LeaseUntil = null,
        ErrorCode = null,
        ErrorMessage = null,
        LastPrinterId = null,
        ElapsedMs = null,
        SourceJobId = null,
        TableId = draft.TableId,
        TableCodeSnapshot = draft.TableCodeSnapshot,
        ItemNameSnapshot = draft.ItemNameSnapshot,
        CompletedAt = null,
        CreatedAt = draft.CreatedAt,
        UpdatedAt = draft.CreatedAt,
    };

    /// <summary>
    /// 是否为幂等唯一索引冲突（<c>UX_PrintJob_Idempotency (IdempotencyKey, PrintIndex)</c>）：
    /// SQLite <c>SQLITE_CONSTRAINT_UNIQUE</c>（19）且消息指向 <c>PrintJob.IdempotencyKey</c>；
    /// SQL Server 2601/2627 且消息指到 <c>UX_PrintJob_Idempotency</c>。其它约束错误照常抛出。
    /// </summary>
    private static bool IsIdempotencyConflict(DbUpdateException exception)
    {
        for (Exception? current = exception.InnerException; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite
                && sqlite.SqliteErrorCode == 19
                && sqlite.Message.Contains("PrintJob.IdempotencyKey", StringComparison.Ordinal))
            {
                return true;
            }

            if (current is SqlException sql
                && sql.Number is 2601 or 2627
                && sql.Message.Contains("UX_PrintJob_Idempotency", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
