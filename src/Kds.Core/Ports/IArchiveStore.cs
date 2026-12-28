namespace Kds.Core.Ports;

/// <summary>
/// 归档卷存储抽象（PRD 07 §8.2 骨架 + 3 个加法方法；设计 <c>docs/Design/archive-businessday-logs.md</c> §4.2）。
/// <para>
/// <c>Sqlite</c> / <c>SqlServer</c> 两套实现（<c>Kds.Infrastructure.Archive</c>），业务层只认本接口、不感知引擎。
/// 卷库不在 <c>KdsDbContext</c> 模型内（实现内部用原生 SQL，D23 显式例外）；主库写路径仍走 EF Core。
/// </para>
/// </summary>
public interface IArchiveStore
{
    /// <summary>卷引擎标识：<c>Sqlite</c> / <c>SqlServer</c>（写 <c>ArchiveVolume.Engine</c>）。</summary>
    string Engine { get; }

    /// <summary>打开或创建某月卷（幂等；建目录/卷文件或归档库 + 卷内 4 表 + <c>ArchiveMeta</c> 空行）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>卷信息（<c>Created</c> 表示本次是否新建）。</returns>
    Task<ArchiveVolumeInfo> OpenOrCreateAsync(string volumeMonth, CancellationToken ct);

    /// <summary>幂等写卷（单事务）：把该批 <c>OrderHeader</c> / <c>OrderDetail</c> / <c>OperationLog</c> 写入卷（已存在则忽略）。</summary>
    /// <param name="req">批次请求（卷月 / 门店 / 订单 ID 列表 / 营业日范围 / 时刻）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>实际写入与已存在的行数统计。</returns>
    Task<MoveBatchResult> MoveBatchAsync(MoveBatchRequest req, CancellationToken ct);

    /// <summary>卷内该批 <c>OrderId</c> 的行数（校验用；头/明细分别计）。</summary>
    /// <param name="volumeMonth">卷月份 <c>yyyy-MM</c>。</param>
    /// <param name="orderIds">本批订单 ID。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>卷内该批计数。</returns>
    Task<ArchiveCounts> CountBatchAsync(string volumeMonth, IReadOnlyList<Guid> orderIds, CancellationToken ct);

    /// <summary>删除主库存量（后置；SQLite 实现可抛 <see cref="NotSupportedException"/> 或返回 0，由编排层用 EF 执行）。</summary>
    /// <param name="req">批次请求。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>删除行数。</returns>
    Task<int> DeleteBatchAsync(MoveBatchRequest req, CancellationToken ct);

    /// <summary>封卷六步（幂等）：建 4 个 <c>IX_Archive_*</c> 索引 → ANALYZE → integrity_check → Checksum → ArchiveMeta（+ 可选 VACUUM）。</summary>
    /// <param name="volume">卷描述（月份 / 门店 / 路径或库名 / 引擎）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>封卷结果（调用方据它写 <c>ArchiveVolume.Status = Sealed</c>）。</returns>
    Task<SealResult> SealAsync(ArchiveVolumeDescriptor volume, CancellationToken ct);

    /// <summary>完整性校验（封卷后巡检 / 手动重校验）：重算 Checksum 与 integrity_check，与卷内 <c>ArchiveMeta</c> 比对。</summary>
    /// <param name="volume">卷描述。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>校验结果（失败码见 <see cref="ArchiveVerifyFailureCodes"/>）。</returns>
    Task<ArchiveVerifyResult> VerifyAsync(ArchiveVolumeDescriptor volume, CancellationToken ct);

    /// <summary>只读查询会话（≤ 3 卷；用完 <see cref="IAsyncDisposable.DisposeAsync"/> 关闭全部连接；<paramref name="months"/> 为空或 &gt; 3 抛 <see cref="ArgumentException"/>）。</summary>
    /// <param name="months">卷月份列表（<c>yyyy-MM</c>）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>只读会话（主库连接上禁止 <c>ATTACH</c>，D13）。</returns>
    Task<ArchiveQuerySession> OpenReadSessionAsync(IReadOnlyList<string> months, CancellationToken ct);

    /// <summary>单卷只读查询（PRD 骨架方法；等价 <see cref="OpenReadSessionAsync"/> 单卷的便捷重载，内部走同一实现）。</summary>
    /// <typeparam name="T">行投影类型。</typeparam>
    /// <param name="request">查询请求。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>行流。</returns>
    IAsyncEnumerable<T> QueryAsync<T>(ArchiveQueryRequest request, CancellationToken ct);
}

/// <summary>卷打开/创建结果（<c>OpenOrCreateAsync</c>）。</summary>
/// <param name="VolumeMonth">卷月份 <c>yyyy-MM</c>。</param>
/// <param name="FilePath">SQLite：相对数据根的卷文件路径；SQL Server：归档库名。</param>
/// <param name="Engine"><c>Sqlite</c> / <c>SqlServer</c>。</param>
/// <param name="Created">本次调用是否新建了卷。</param>
public sealed record ArchiveVolumeInfo(string VolumeMonth, string? FilePath, string Engine, bool Created);

/// <summary>卷定位描述（封卷 / 校验入参）。</summary>
/// <param name="VolumeMonth">卷月份 <c>yyyy-MM</c>。</param>
/// <param name="StoreId">门店 ID。</param>
/// <param name="FilePath">SQLite：相对数据根的卷文件路径；SQL Server：归档库名。</param>
/// <param name="Engine"><c>Sqlite</c> / <c>SqlServer</c>。</param>
public sealed record ArchiveVolumeDescriptor(string VolumeMonth, string StoreId, string? FilePath, string Engine);

/// <summary>写卷批次请求（<c>MoveBatchAsync</c> / <c>DeleteBatchAsync</c>）。</summary>
/// <param name="VolumeMonth">卷月份 <c>yyyy-MM</c>（单批不跨月）。</param>
/// <param name="StoreId">门店 ID。</param>
/// <param name="OrderIds">本批订单 ID（≤ BatchSize，默认 200）。</param>
/// <param name="BatchMinBusinessDate">本批最小营业日。</param>
/// <param name="BatchMaxBusinessDate">本批最大营业日。</param>
/// <param name="Now">本次 MOVE 时刻（用于卷内审计列）。</param>
public sealed record MoveBatchRequest(
    string VolumeMonth,
    string StoreId,
    IReadOnlyList<Guid> OrderIds,
    DateOnly BatchMinBusinessDate,
    DateOnly BatchMaxBusinessDate,
    DateTimeOffset Now);

/// <summary>写卷结果（<c>MoveBatchAsync</c>）。</summary>
/// <param name="VolumeMonth">卷月份 <c>yyyy-MM</c>。</param>
/// <param name="HeaderRowsInserted">本次新写入的 <c>OrderHeader</c> 行数。</param>
/// <param name="HeaderRowsAlreadyPresent">卷内已存在（幂等忽略）的 <c>OrderHeader</c> 行数。</param>
/// <param name="DetailRowsInserted">本次新写入的 <c>OrderDetail</c> 行数。</param>
/// <param name="DetailRowsAlreadyPresent">卷内已存在（幂等忽略）的 <c>OrderDetail</c> 行数。</param>
/// <param name="OperationLogRowsInserted">本次新写入的 <c>OperationLog</c> 行数。</param>
public sealed record MoveBatchResult(
    string VolumeMonth,
    int HeaderRowsInserted,
    int HeaderRowsAlreadyPresent,
    int DetailRowsInserted,
    int DetailRowsAlreadyPresent,
    int OperationLogRowsInserted);

/// <summary>卷内行数计数（<c>CountBatchAsync</c> / 只读会话按营业日计数）。</summary>
/// <param name="HeaderCount">订单头行数。</param>
/// <param name="DetailCount">订单明细行数。</param>
public sealed record ArchiveCounts(int HeaderCount, int DetailCount);

/// <summary>封卷结果（<c>SealAsync</c>）。</summary>
/// <param name="VolumeMonth">卷月份 <c>yyyy-MM</c>。</param>
/// <param name="RowCountOrder">卷内订单头行数（<c>COUNT(*)</c>）。</param>
/// <param name="RowCountDetail">卷内订单明细行数（<c>COUNT(*)</c>）。</param>
/// <param name="SizeBytes">卷体字节数（SQLite = 文件长度；SQL Server = 数据文件字节）。</param>
/// <param name="Checksum">64 字符小写 hex（<see cref="Kds.Core.Archive.ArchiveChecksum"/>）。</param>
/// <param name="SealedAt">封卷时刻（秒级）。</param>
public sealed record SealResult(
    string VolumeMonth,
    int RowCountOrder,
    int RowCountDetail,
    long SizeBytes,
    string Checksum,
    DateTimeOffset SealedAt);

/// <summary>卷校验结果（<c>VerifyAsync</c>）。</summary>
/// <param name="Ok">校验通过。</param>
/// <param name="FailureCode">失败码（见 <see cref="ArchiveVerifyFailureCodes"/>）；通过为 null。</param>
/// <param name="Detail">失败细节（人读）；通过可为 null。</param>
public sealed record ArchiveVerifyResult(bool Ok, string? FailureCode, string? Detail);

/// <summary><c>ArchiveVerifyResult.FailureCode</c> 取值闭集（设计 §4.2）。</summary>
public static class ArchiveVerifyFailureCodes
{
    /// <summary>完整性检查失败（SQLite <c>PRAGMA integrity_check</c> ≠ ok / SQL Server DBCC CHECKDB 有错）。</summary>
    public const string IntegrityCheckFailed = "IntegrityCheckFailed";

    /// <summary>重算 Checksum 与 <c>ArchiveMeta.Checksum</c> / <c>ArchiveVolume.Checksum</c> 不一致。</summary>
    public const string ChecksumMismatch = "ChecksumMismatch";

    /// <summary><c>ArchiveMeta.SchemaVersion &gt; ArchiveSchemaVersion.Current</c>。</summary>
    public const string SchemaTooNew = "SchemaTooNew";

    /// <summary><c>ArchiveMeta</c> 行缺失或字段缺失（按 <c>Corrupted</c> 处理）。</summary>
    public const string MetaMissing = "MetaMissing";
}

/// <summary>单卷只读查询请求（PRD 骨架 <c>QueryAsync&lt;T&gt;</c> / <c>QueryOrdersAsync</c>）。</summary>
/// <param name="VolumeMonth">卷月份 <c>yyyy-MM</c>。</param>
/// <param name="FromBusinessDate">营业日起（含）。</param>
/// <param name="ToBusinessDate">营业日止（含）。</param>
/// <param name="PosOrderNo">POS 单号精确匹配（可选；走了 <c>IX_Archive_Order_No</c>）。</param>
/// <param name="LineNo">行号过滤（可选）。</param>
/// <param name="Limit">返回行上限。</param>
public sealed record ArchiveQueryRequest(
    string VolumeMonth,
    DateOnly FromBusinessDate,
    DateOnly ToBusinessDate,
    string? PosOrderNo,
    int? LineNo,
    int Limit);

/// <summary>报表明细归档段筛选条件（设计 §7.1；<c>Type</c> ∈ <c>Cancel|Remind|Timeout|Void|All</c>）。</summary>
/// <param name="Type">报表类型（归一化后）。</param>
/// <param name="MealPeriod">餐别枚举名（null = 全部）。</param>
/// <param name="Keyword">已 Trim 的关键字（null/空 = 不过滤）。</param>
public sealed record ArchiveDetailFilter(string Type, string? MealPeriod = null, string? Keyword = null);

/// <summary>报表明细归档段分页查询（按营业日区间必带，禁止全卷扫描）。</summary>
/// <param name="FromBusinessDate">营业日起（含）。</param>
/// <param name="ToBusinessDate">营业日止（含）。</param>
/// <param name="Filter">筛选条件。</param>
/// <param name="Skip">跳过行数。</param>
/// <param name="Take">取行数。</param>
public sealed record ArchiveDetailQuery(
    DateOnly FromBusinessDate,
    DateOnly ToBusinessDate,
    ArchiveDetailFilter Filter,
    int Skip,
    int Take);

/// <summary>报表明细归档段全量汇总（不随页变；对应报表 <c>Summary</c>）。</summary>
/// <param name="Count">全量筛选行数。</param>
/// <param name="Qty">全量筛选份数合计（按 <see cref="ArchiveDetailFilter.Type"/> 口径）。</param>
/// <param name="Amount">金额合计（无金额样本 → null，缺失 ≠ 0）。</param>
/// <param name="AmountCount">金额样本行数。</param>
public sealed record ArchiveDetailSummary(int Count, decimal Qty, decimal? Amount, int AmountCount);

/// <summary>卷内订单头行（<c>Archive/Query</c> 与 <c>QueryOrdersAsync</c> 的投影）。</summary>
/// <param name="OrderId">订单 ID。</param>
/// <param name="PosOrderNo">POS 单号。</param>
/// <param name="OrderType">订单类型枚举名（DineIn / Takeaway / Pickup）。</param>
/// <param name="GuestCount">客数。</param>
/// <param name="TableUids">桌台 UID 列表（冗余投影）。</param>
/// <param name="OrderCreateTime">POS 点菜时间。</param>
/// <param name="CompletedAt">整单完成时间。</param>
/// <param name="BusinessDate">营业日。</param>
/// <param name="MealPeriod">餐段枚举名。</param>
/// <param name="OrderStatus">订单状态枚举名。</param>
/// <param name="Version">乐观锁版本。</param>
/// <param name="Remark">备注。</param>
/// <param name="NoticeName">整桌通知名。</param>
/// <param name="NoticeAt">整桌通知时刻。</param>
/// <param name="TotalLines">该单明细行数。</param>
/// <param name="TotalQty">该单份数合计。</param>
public sealed record ArchiveOrderRow(
    Guid OrderId,
    string PosOrderNo,
    string? OrderType,
    int? GuestCount,
    string? TableUids,
    DateTimeOffset? OrderCreateTime,
    DateTimeOffset? CompletedAt,
    DateOnly BusinessDate,
    string? MealPeriod,
    string? OrderStatus,
    int Version,
    string? Remark,
    string? NoticeName,
    DateTimeOffset? NoticeAt,
    int TotalLines,
    decimal TotalQty);

/// <summary>卷内订单明细行（<c>Archive/Query</c> Lines、报表明细归档段共用投影；设计 §7.3）。</summary>
public sealed record ArchiveDetailRow(
    Guid DetailId,
    Guid OrderId,
    string PosOrderNo,
    int LineNo,
    Guid? DishItemId,
    string DishName,
    string? Spec,
    string? Taste,
    string? Method,
    decimal Qty,
    decimal CompletedQty,
    decimal CancelledQty,
    decimal VoidQty,
    decimal QtyStepSnapshot,
    string Unit,
    string? WorkflowStage,
    string? StageStatus,
    bool IsGift,
    decimal GiftQty,
    bool IsRush,
    bool IsRemind,
    int RemindCount,
    bool IsTimeout,
    int TotalTimeoutSeconds,
    int? TimeoutSeconds,
    int? ProducedSeconds,
    DateTimeOffset? ProducedAt,
    DateTimeOffset? OrderCreateTime,
    DateTimeOffset? CancelAt,
    string? CancelBy,
    string? CancelReason,
    DateTimeOffset? VoidAt,
    int? VoidReasonCode,
    string? VoidRemark,
    string? VoidBy,
    DateTimeOffset? RemindAt,
    string? RemindBy,
    DateOnly BusinessDate,
    string? MealPeriod,
    string? TableNo,
    string? WaiterName,
    decimal? UnitPrice,
    decimal? Amount,
    int? ElapsedSeconds,
    bool IsCrossDay,
    int CrossDayDays,
    int Version,
    bool IsDeleted);

/// <summary>
/// 只读查询会话（设计 §4.2 / D13）：每卷一条只读连接（≤ 3 卷），
/// <c>await using</c> 作用域内完成查询后 <see cref="DisposeAsync"/> 立即关闭全部连接；**禁止**在主库连接上 <c>ATTACH</c>。
/// <para>具体实现在 <c>Kds.Infrastructure.Archive</c>（Sqlite / SqlServer），本抽象由卡 1 定型、后续卡只实现不改签名。</para>
/// </summary>
public abstract class ArchiveQuerySession : IAsyncDisposable
{
    /// <summary>已挂载卷月份（≤ 3，与请求顺序一致）。</summary>
    public abstract IReadOnlyList<string> Months { get; }

    /// <summary>按营业日区间 + 筛选条件计数（报表归档段 <c>Count</c>；<c>DetailCount</c> 为过滤后明细行数，<c>HeaderCount</c> 为命中订单数）。</summary>
    /// <param name="from">营业日起（含）。</param>
    /// <param name="to">营业日止（含）。</param>
    /// <param name="filter">筛选条件。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>计数。</returns>
    public abstract Task<ArchiveCounts> CountByBusinessDateAsync(
        DateOnly from,
        DateOnly to,
        ArchiveDetailFilter filter,
        CancellationToken ct);

    /// <summary>按营业日区间 + 筛选条件全量汇总（报表归档段 <c>Sum</c>）。</summary>
    /// <param name="from">营业日起（含）。</param>
    /// <param name="to">营业日止（含）。</param>
    /// <param name="filter">筛选条件。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>全量汇总（不随页变）。</returns>
    public abstract Task<ArchiveDetailSummary> SumByBusinessDateAsync(
        DateOnly from,
        DateOnly to,
        ArchiveDetailFilter filter,
        CancellationToken ct);

    /// <summary>按单号或营业日区间查订单头（必带 <c>PosOrderNo</c> 或日期区间，禁止全卷扫描）。</summary>
    /// <param name="request">查询请求。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>订单头行。</returns>
    public abstract Task<IReadOnlyList<ArchiveOrderRow>> QueryOrdersAsync(ArchiveQueryRequest request, CancellationToken ct);

    /// <summary>报表明细投影 + 分页查询（区间必带，走 <c>IX_Archive_Detail_Time</c>）。</summary>
    /// <param name="query">分页与筛选。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>明细行。</returns>
    public abstract Task<IReadOnlyList<ArchiveDetailRow>> QueryDetailsAsync(ArchiveDetailQuery query, CancellationToken ct);

    /// <summary>关闭全部卷连接（等价 DETACH）。</summary>
    /// <returns>异步释放。</returns>
    public abstract ValueTask DisposeAsync();
}
