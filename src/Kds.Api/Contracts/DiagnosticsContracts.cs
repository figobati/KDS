namespace Kds.Api.Contracts;

using System.Text.Json.Serialization;
using Kds.Core.Domain.Enums;

/// <summary>
/// <c>GET /api/Admin/Logs</c> 通用响应（设计 <c>docs/Design/archive-businessday-logs.md</c> §10.1）：
/// <c>{ ErrorCode:"OK", Kind, FromDate, ToDate, Page, PageSize, Total, Items }</c>。
/// </summary>
/// <typeparam name="T">行 DTO（Operation 或 Event）。</typeparam>
/// <param name="ErrorCode">固定 <c>OK</c>。</param>
/// <param name="Kind"><c>Operation</c> | <c>Event</c>。</param>
/// <param name="FromDate">起始营业日（<c>yyyy-MM-dd</c>）。</param>
/// <param name="ToDate">结束营业日（<c>yyyy-MM-dd</c>）。</param>
/// <param name="Page">页码（≥1）。</param>
/// <param name="PageSize">每页条数（1..200）。</param>
/// <param name="Total">命中总行数。</param>
/// <param name="Items">当前页行。</param>
public sealed record AdminLogsResponse<T>(
    string ErrorCode,
    string Kind,
    string FromDate,
    string ToDate,
    int Page,
    int PageSize,
    long Total,
    IReadOnlyList<T> Items);

/// <summary><c>Logs?kind=Operation</c> 行 DTO（<c>OperationLog</c> 现有列，无 <c>TraceId</c>；§10.1）。</summary>
/// <param name="Uid">主键。</param>
/// <param name="BusinessDate">营业日。</param>
/// <param name="CreatedAt">落库时刻。</param>
/// <param name="OccurredAt">发生时刻。</param>
/// <param name="TerminalId">终端标识。</param>
/// <param name="OperatorName">操作人。</param>
/// <param name="Action">动作名。</param>
/// <param name="Result">结果（<c>Success</c> / <c>Rejected</c>）。</param>
/// <param name="OrderId">订单标识。</param>
/// <param name="DetailId">明细标识。</param>
/// <param name="Stage">工序。</param>
/// <param name="FromStage">原工序。</param>
/// <param name="ToStage">目标工序。</param>
/// <param name="Qty">份数。</param>
/// <param name="VersionAt">版本号。</param>
/// <param name="Remark">备注。</param>
/// <param name="AfterState">操作后状态摘要。</param>
/// <param name="BeforeState">操作前状态摘要。</param>
/// <param name="WarningCodes">运行期告警 / 降级码（分号分隔；无 = <see langword="null"/>）。设计 stage-no-station-degradation §4.5。</param>
public sealed record AdminOperationLogDto(
    Guid Uid,
    DateOnly? BusinessDate,
    DateTimeOffset CreatedAt,
    DateTimeOffset OccurredAt,
    Guid? TerminalId,
    string? OperatorName,
    string Action,
    string Result,
    Guid? OrderId,
    Guid? DetailId,
    WorkflowStage? Stage,
    WorkflowStage? FromStage,
    WorkflowStage? ToStage,
    decimal? Qty,
    int? VersionAt,
    string? Remark,
    string? AfterState,
    string? BeforeState,
    string? WarningCodes = null);

/// <summary>
/// <c>Logs?kind=Event</c> 行 DTO（§10.1）。<c>Payload</c> 默认不返回（<c>null</c> 且序列化时省略）；
/// <c>includePayload=true</c> 时返回截前 8KB 且脱敏后的载荷。
/// </summary>
public sealed record AdminEventLogDto
{
    /// <summary>主键。</summary>
    public Guid Uid { get; init; }

    /// <summary>入站事件幂等键。</summary>
    public Guid EventId { get; init; }

    /// <summary>事件类型（<c>Order.Create</c> 等）。</summary>
    public string EventType { get; init; } = string.Empty;

    /// <summary>POS 来源。</summary>
    public string? PosSource { get; init; }

    /// <summary>协议版本。</summary>
    public string? ProtocolVersion { get; init; }

    /// <summary>源时间戳。</summary>
    public DateTimeOffset? SourceTimestamp { get; init; }

    /// <summary>接收时刻。</summary>
    public DateTimeOffset ReceivedAt { get; init; }

    /// <summary>处理完成时刻。</summary>
    public DateTimeOffset? ProcessedAt { get; init; }

    /// <summary>处理状态（<c>Pending</c> / <c>Processed</c> / <c>Failed</c> / <c>Ignored</c>）。</summary>
    public string ProcessStatus { get; init; } = string.Empty;

    /// <summary>错误码。</summary>
    public string? ErrorCode { get; init; }

    /// <summary>错误消息。</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>链路追踪标识。</summary>
    public string? TraceId { get; init; }

    /// <summary>原始载荷（仅 <c>includePayload=true</c>；截前 8KB 且脱敏）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Payload { get; init; }
}

/// <summary>
/// <c>GET /api/Admin/Db/Status</c> 响应（设计 §10.5；只读，绝不 <c>VACUUM</c>/<c>SHRINK</c>/<c>CHECKPOINT</c>）。
/// </summary>
/// <param name="ErrorCode">固定 <c>OK</c>。</param>
/// <param name="CheckedAt">检查时刻。</param>
/// <param name="Engine"><c>Sqlite</c> | <c>SqlServer</c>。</param>
/// <param name="ProviderVersion">引擎版本（SQLite <c>sqlite_version()</c> / SQL Server <c>ProductVersion</c>）。</param>
/// <param name="DatabaseName">库名。</param>
/// <param name="DataFilePath">数据文件路径（SQLite 路径 / SQL Server 库名，不含任何凭据）。</param>
/// <param name="FileSizeBytes">数据文件字节数。</param>
/// <param name="PageSizeBytes">页大小（SQLite <c>page_size</c> / SQL Server 8192）。</param>
/// <param name="PageCount">页数（SQL Server 不扫 <c>dm_db_index_physical_stats</c>，为 <c>null</c>）。</param>
/// <param name="FreePageCount">空闲页数（仅 SQLite）。</param>
/// <param name="FragmentationPercent">碎片百分比（仅 SQLite）。</param>
/// <param name="JournalMode">SQLite 日志模式（<c>wal</c> / <c>delete</c>）。</param>
/// <param name="WalSizeBytes">SQLite WAL 文件字节数。</param>
/// <param name="AutoVacuum">SQLite <c>auto_vacuum</c> 值。</param>
/// <param name="RecoveryMode">SQL Server 恢复模式。</param>
/// <param name="LdfSizeBytes">SQL Server 事务日志字节数。</param>
/// <param name="LdfSpaceUsedPercent">SQL Server 事务日志使用百分比。</param>
/// <param name="LogReuseWaitDesc">SQL Server 日志复用等待原因。</param>
/// <param name="LastBackupAt">备份目录最新文件时间（UTC）。</param>
/// <param name="BackupFileCount">备份目录匹配文件数。</param>
/// <param name="Connection">当前连接摘要（设计 routing-selfcheck-and-dbsetup.md §10.8；只给 Provider/Source/FileStatus，不含 server/database/用户名/连接串）。</param>
public sealed record DbStatusResponse(
    string ErrorCode,
    DateTimeOffset CheckedAt,
    string Engine,
    string ProviderVersion,
    string DatabaseName,
    string DataFilePath,
    long FileSizeBytes,
    long PageSizeBytes,
    long? PageCount,
    long? FreePageCount,
    double? FragmentationPercent,
    string? JournalMode,
    long? WalSizeBytes,
    int? AutoVacuum,
    string? RecoveryMode,
    long? LdfSizeBytes,
    double? LdfSpaceUsedPercent,
    string? LogReuseWaitDesc,
    DateTimeOffset? LastBackupAt,
    int BackupFileCount,
    DbConnectionSummary? Connection = null);

/// <summary>
/// 当前连接摘要（设计 §10.8 / §10.9）：只给 <c>Provider</c> + <c>Source</c> + <c>FileStatus</c>，
/// <b>不含</b> server / database / 用户名 / 连接串（避免内网拓扑与凭据外泄）。
/// </summary>
/// <param name="Provider">EF Core provider（<c>Sqlite</c> / <c>SqlServer</c>）。</param>
/// <param name="Source">连接来源（<c>Environment</c> / <c>ConnectionFile</c> / <c>Config</c> / <c>Default</c>）。</param>
/// <param name="FileStatus"><c>connection.json</c> 读取状态（<c>None</c> / <c>Ok</c> / <c>Invalid</c> / <c>DecryptFailed</c> / <c>Unreadable</c>）。</param>
public sealed record DbConnectionSummary(
    string Provider,
    string Source,
    string FileStatus);

/// <summary>
/// 诊断包 <c>db-meta.json</c> 载荷：§10.5 <c>Db/Status</c> 同构 + 各表 <c>COUNT(*)</c>（§10.3）。
/// </summary>
/// <param name="CheckedAt">检查时刻。</param>
/// <param name="Engine">引擎。</param>
/// <param name="ProviderVersion">版本。</param>
/// <param name="DatabaseName">库名。</param>
/// <param name="DataFilePath">数据文件路径（不含凭据）。</param>
/// <param name="FileSizeBytes">数据文件字节数。</param>
/// <param name="PageSizeBytes">页大小。</param>
/// <param name="PageCount">页数。</param>
/// <param name="FreePageCount">空闲页数。</param>
/// <param name="FragmentationPercent">碎片百分比。</param>
/// <param name="JournalMode">日志模式。</param>
/// <param name="WalSizeBytes">WAL 大小。</param>
/// <param name="AutoVacuum"><c>auto_vacuum</c>。</param>
/// <param name="RecoveryMode">恢复模式。</param>
/// <param name="LdfSizeBytes">LDF 大小。</param>
/// <param name="LdfSpaceUsedPercent">LDF 使用率。</param>
/// <param name="LogReuseWaitDesc">日志复用等待原因。</param>
/// <param name="LastBackupAt">最近备份时刻。</param>
/// <param name="BackupFileCount">备份文件数。</param>
/// <param name="TableCounts">各表行数（8 张表）。</param>
public sealed record DbMetaResponse(
    DateTimeOffset CheckedAt,
    string Engine,
    string ProviderVersion,
    string DatabaseName,
    string DataFilePath,
    long FileSizeBytes,
    long PageSizeBytes,
    long? PageCount,
    long? FreePageCount,
    double? FragmentationPercent,
    string? JournalMode,
    long? WalSizeBytes,
    int? AutoVacuum,
    string? RecoveryMode,
    long? LdfSizeBytes,
    double? LdfSpaceUsedPercent,
    string? LogReuseWaitDesc,
    DateTimeOffset? LastBackupAt,
    int BackupFileCount,
    IReadOnlyDictionary<string, long> TableCounts);

/// <summary>诊断包 <c>config-snapshot.json</c> 中的档口摘要行（§10.3：<c>Station</c> 摘要）。</summary>
/// <param name="Uid">主键。</param>
/// <param name="StationCode">档口编码。</param>
/// <param name="Name">档口名。</param>
/// <param name="SortOrder">排序。</param>
/// <param name="IsEnabled">是否启用。</param>
/// <param name="EnableVoice">是否启用语音。</param>
public sealed record StationSnapshotDto(
    Guid Uid,
    string StationCode,
    string Name,
    int SortOrder,
    bool IsEnabled,
    bool EnableVoice);

/// <summary>诊断包生成结果（同步流式 ZIP，≤50MB；§10.3）。</summary>
/// <param name="Content">ZIP 字节。</param>
/// <param name="FileName">下载文件名（<c>kds-diag-{yyyyMMdd-HHmm}.zip</c>）。</param>
/// <param name="FileCount">ZIP 内文件数。</param>
/// <param name="Truncated">是否因 50MB 上限跳过日志文件。</param>
/// <param name="Bytes">ZIP 字节数。</param>
public sealed record DiagnosticsPackageResult(
    byte[] Content,
    string FileName,
    int FileCount,
    bool Truncated,
    long Bytes);
