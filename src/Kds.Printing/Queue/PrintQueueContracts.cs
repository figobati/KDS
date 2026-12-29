namespace Kds.Printing.Queue;

using System.Data.Common;

/// <summary>
/// 打印队列的连接工厂（端口）：每次调用开一条新连接（执行器独立事务，不进调用方 EF 事务）。
/// <para>实现见 <c>Kds.Infrastructure.Printing.PrintQueueConnectionFactory</c>（按 <c>KdsDbContext</c> 的 provider / 连接串解析）。</para>
/// </summary>
public interface IPrintQueueConnectionFactory
{
    /// <summary>数据库方言（决定领单/退避/清理 SQL 的方言分支）。</summary>
    PrintQueueDialect Dialect { get; }

    /// <summary>打开一条已连接的新数据库连接（调用方负责 Dispose）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<DbConnection> OpenAsync(CancellationToken cancellationToken = default);
}

/// <summary>打印机配置在队列执行侧的只读投影（<c>PrinterConfig</c> 行）。</summary>
public sealed record PrintQueuePrinter
{
    /// <summary>打印机主键。</summary>
    public required Guid Uid { get; init; }

    /// <summary>门店标识。</summary>
    public string StoreId { get; init; } = string.Empty;

    /// <summary>打印机名（备打提示行 <c>print.banner.fallback</c> 的 <c>{printer}</c>）。</summary>
    public string PrinterName { get; init; } = string.Empty;

    /// <summary>连接类型：<c>Network</c> / <c>Usb</c> / <c>Bluetooth</c>。</summary>
    public string ConnectionType { get; init; } = "Network";

    /// <summary>网络打印机主机（<c>Network</c> 必填）。</summary>
    public string? PrinterHost { get; init; }

    /// <summary>网络打印机端口（空按 9100）。</summary>
    public int? PrinterPort { get; init; }

    /// <summary>终端执行通道（空 = MasterDirect）。</summary>
    public Guid? ExecutorTerminalId { get; init; }

    /// <summary>备打打印机（<c>PrinterConfig.FallbackPrinterId</c>）。</summary>
    public Guid? FallbackPrinterId { get; init; }

    /// <summary>纸张宽度（<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>）。</summary>
    public string PaperWidth { get; init; } = "Mm58";

    /// <summary>渲染模式（<c>Image</c> / <c>EscPos</c>）。</summary>
    public string RenderMode { get; init; } = "Image";

    /// <summary>启用。</summary>
    public bool IsEnabled { get; init; } = true;

    /// <summary>软删。</summary>
    public bool IsDeleted { get; init; }

    /// <summary>清空队列时间点（按打印机记）：<c>CreatedAt &lt; QueueClearedAt</c> 的 <c>Pending</c> 在 claim 时就地作废。</summary>
    public DateTimeOffset? QueueClearedAt { get; init; }

    /// <summary>启用且未软删（「可用」= 配置可用；网络连通性在执行时按 TCP 结果判定）。</summary>
    public bool IsAvailable => IsEnabled && !IsDeleted;

    /// <summary>网络打印机实际端口（空按 9100）。</summary>
    public int EffectivePort => PrinterPort ?? 9100;

    /// <summary>
    /// 串行化键（设计 §8.1）：<c>Network = "NET:{PrinterHost}:{PrinterPort}"</c>（同 IP 多行配置共享一个队列）；
    /// <c>Usb</c> / <c>Bluetooth = "DEV:{PrinterUid}"</c>。同一 <c>BusyKey</c> 同一时刻最多 1 条 <c>Printing</c>。
    /// </summary>
    public string BusyKey => BuildBusyKey(ConnectionType, PrinterHost, EffectivePort, Uid);

    /// <summary>构造串行化键。</summary>
    /// <param name="connectionType">连接类型。</param>
    /// <param name="host">网络打印机主机。</param>
    /// <param name="port">网络打印机端口（已归一，空按 9100）。</param>
    /// <param name="printerUid">打印机主键（Usb/Bluetooth 用）。</param>
    public static string BuildBusyKey(string? connectionType, string? host, int port, Guid printerUid)
        => string.Equals(connectionType, "Network", StringComparison.OrdinalIgnoreCase)
            ? $"NET:{host}:{port}"
            : $"DEV:{printerUid}";
}

/// <summary>已领取（或领单阶段顺带作废）的候选行（领单 SQL 的最小列集）。</summary>
public sealed record PrintCandidateRow
{
    /// <summary>任务主键。</summary>
    public Guid Uid { get; init; }

    /// <summary>路由目标打印机。</summary>
    public Guid PrinterId { get; init; }

    /// <summary>累计失败次数（决定退避与 DeadLetter）。</summary>
    public int RetryCount { get; init; }

    /// <summary>优先级（生成时写死，§8.1）。</summary>
    public int Priority { get; init; }

    /// <summary>创建时刻（清空队列判定 <c>CreatedAt &lt; QueueClearedAt</c>）。</summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>最后更新时间（退避基准）。</summary>
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>实际执行者（备打切换后非空）。</summary>
    public Guid? LastPrinterId { get; init; }

    /// <summary>打印机清空队列时间点（<c>PrinterConfig.QueueClearedAt</c>；无配置行为 null）。</summary>
    public DateTimeOffset? QueueClearedAt { get; init; }
}

/// <summary>已领取任务（渲染 + 发送所需的全部字段）。</summary>
public sealed record ClaimedPrintJob
{
    /// <summary>任务主键。</summary>
    public required Guid Uid { get; init; }

    /// <summary>门店标识。</summary>
    public required string StoreId { get; init; }

    /// <summary>路由目标打印机（<c>PrinterId</c> 恒为路由原值）。</summary>
    public required Guid PrinterId { get; init; }

    /// <summary>实际执行者（备打切换后非空；<c>LastPrinterId ?? PrinterId</c> = 本次执行者）。</summary>
    public Guid? LastPrinterId { get; init; }

    /// <summary>生效渲染模式（<c>Image</c> / <c>EscPos</c>，任务生成时裁决）。</summary>
    public required string RenderMode { get; init; }

    /// <summary>渲染模式裁决原因（<c>Printer</c> / <c>ForcedByFont</c> / …，由 <c>PrintJobFactory</c> 落库）。</summary>
    public string RenderModeSource { get; init; } = "Printer";

    /// <summary><c>ContentSnapshot</c> JSON（§9.3）。</summary>
    public required string ContentSnapshot { get; init; }

    /// <summary>打印序号（补打标识）。</summary>
    public int PrintIndex { get; init; } = 1;

    /// <summary>触发点（<c>OnStageComplete</c> / <c>Test</c> / …）。</summary>
    public string Trigger { get; init; } = string.Empty;

    /// <summary>累计失败次数。</summary>
    public int RetryCount { get; init; }

    /// <summary>优先级。</summary>
    public int Priority { get; init; }

    /// <summary>创建时刻。</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>最后更新时刻。</summary>
    public DateTimeOffset UpdatedAt { get; init; }
}

/// <summary>失败回执写入后的任务状态（<c>Failed</c> / <c>DeadLetter</c>）。</summary>
/// <param name="Applied">条件 UPDATE 是否命中（<c>Status='Printing'</c> 且存在）。</param>
/// <param name="Status">回执后的状态。</param>
/// <param name="RetryCount">回执后的 <c>RetryCount</c>。</param>
public sealed record PrintFailureUpdate(bool Applied, string? Status, int RetryCount);

/// <summary>
/// 打印队列存取端口（数据层；SQL 文本见 <see cref="PrintClaimSql"/>，Dapper 实现见 <see cref="PrintQueueStore"/>）。
/// <para>所有时间谓词按 <see cref="PrintQueueRules"/> 的退避表 / 租约 / 60 天口径；写库时间一律秒级。</para>
/// </summary>
public interface IPrintQueueStore
{
    /// <summary>解析门店标识（<c>StoreConfig</c> 单行表；无配置返回 null）。</summary>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<string?> ResolveStoreIdAsync(CancellationToken cancellationToken = default);

    /// <summary>读取本店全部打印机配置（含停用/软删行，由调用方按 <c>IsAvailable</c> 判定）。</summary>
    /// <param name="storeId">门店标识。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<PrintQueuePrinter>> LoadPrintersAsync(string storeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// 原子领取下一条 MasterDirect 任务（设计 §8.1）：候选顺序 <c>Priority DESC, CreatedAt ASC, Uid ASC</c>；
    /// <c>CreatedAt &lt; QueueClearedAt</c> 的候选就地 <c>Cancelled + QUEUE_CLEARED</c> 后继续下一候选；
    /// <c>BusyKey</c> 忙的候选跳过；条件 UPDATE 命中 1 行即领到（<c>Status=Printing</c>、<c>LeaseUntil=now+120s</c>）。
    /// </summary>
    /// <param name="storeId">门店标识。</param>
    /// <param name="printers">本店打印机配置（算 <c>BusyKey</c> 用）。</param>
    /// <param name="now">当前时刻（秒级）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>领到的任务；无候选返回 null。</returns>
    Task<ClaimedPrintJob?> ClaimNextAsync(
        string storeId,
        IReadOnlyList<PrintQueuePrinter> printers,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// 原子领取下一条「终端通道」任务（设计 §9.5 E1：<c>ExecutorTerminalId = terminalId</c> 的 <c>Pending</c>）：
    /// 候选顺序 / 清空队列就地作废 / BusyKey 守卫 / 条件 UPDATE 定胜负 与 <see cref="ClaimNextAsync"/> 完全同口径，
    /// 只是候选条件由 <c>ExecutorTerminalId IS NULL</c> 换成 <c>ExecutorTerminalId = terminalId</c>。
    /// </summary>
    /// <param name="storeId">门店标识。</param>
    /// <param name="terminalId">执行终端 <c>Uid</c>。</param>
    /// <param name="printers">本店打印机配置（算 <c>BusyKey</c> 用）。</param>
    /// <param name="now">当前时刻（秒级）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>领到的任务；无候选返回 null。</returns>
    Task<ClaimedPrintJob?> ClaimNextForTerminalAsync(
        string storeId,
        Guid terminalId,
        IReadOnlyList<PrintQueuePrinter> printers,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    /// <summary>租约过期回收（<c>Printing AND LeaseUntil &lt; now</c>）：<c>RetryCount+1</c>、<c>LEASE_EXPIRED</c>、<c>LeaseUntil=NULL</c>。</summary>
    /// <param name="now">当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>回收条数。</returns>
    Task<int> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>备打切换：<c>Failed</c> + <c>RetryCount&gt;=1</c> + <c>UpdatedAt &lt;= now-60s</c> + 备打可用 → <c>LastPrinterId=FallbackPrinterId, Pending, UpdatedAt=now</c>。</summary>
    /// <param name="now">当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>切换条数。</returns>
    Task<int> SwitchToFallbackAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>退避到期：<c>Failed</c> + <c>RetryCount &lt; 5</c> + <c>UpdatedAt + Backoff(RetryCount) &lt;= now</c> → <c>Pending</c>（<c>UpdatedAt</c> 不改）。</summary>
    /// <param name="now">当前时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>提升条数。</returns>
    Task<int> PromoteRetryableFailedAsync(DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>成功回执：<c>Status=Success, CompletedAt=now, ErrorCode=null, ErrorMessage=null, ElapsedMs, LastPrinterId=实际执行者, LeaseUntil=null</c>。</summary>
    /// <param name="jobUid">任务主键。</param>
    /// <param name="actualPrinterId">实际执行打印机（<c>LastPrinterId ?? PrinterId</c>）。</param>
    /// <param name="elapsedMs">单次执行耗时（毫秒）。</param>
    /// <param name="now">回执时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>条件 UPDATE 是否命中（<c>Status='Printing'</c>）。</returns>
    Task<bool> MarkSuccessAsync(Guid jobUid, Guid actualPrinterId, int elapsedMs, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>失败回执：<c>RetryCount+1</c>、<c>ErrorCode</c>、<c>ErrorMessage</c>（≤500 截断）、<c>LeaseUntil=null</c>、<c>ElapsedMs</c>；达到上限 5 → <c>DeadLetter</c>。</summary>
    /// <param name="jobUid">任务主键。</param>
    /// <param name="errorCode">任务级错误码（白名单，§9.8）。</param>
    /// <param name="errorMessage">错误信息（调用方截断到 ≤500）。</param>
    /// <param name="elapsedMs">单次执行耗时（毫秒）。</param>
    /// <param name="now">回执时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<PrintFailureUpdate> MarkFailedAsync(
        Guid jobUid,
        string errorCode,
        string? errorMessage,
        int elapsedMs,
        DateTimeOffset now,
        CancellationToken cancellationToken = default);

    /// <summary>60 天清理单批：删 <c>Status IN ('Success','Cancelled') AND CreatedAt &lt; cutoff</c> 至多 <paramref name="batchSize"/> 行。</summary>
    /// <param name="cutoff">截止时刻（<c>now - 60d</c>）。</param>
    /// <param name="batchSize">单批上限（≤500）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>本批删除行数。</returns>
    Task<int> DeleteExpiredAsync(DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken = default);

    /// <summary>诊断/测试：满足清理条件的行数。</summary>
    /// <param name="cutoff">截止时刻。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<int> CountRetentionCandidatesAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);
}
