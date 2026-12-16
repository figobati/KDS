namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 原始事件日志（POS 入站全量留存，可重放）（§9.13）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class EventLog
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public Guid EventId { get; set; }
    public string EventType { get; set; } = null!;
    public string? PosSource { get; set; }
    public string Payload { get; set; } = null!;
    public string? ProtocolVersion { get; set; }
    public DateTimeOffset? SourceTimestamp { get; set; }
    public string? TraceId { get; set; }
    public string ProcessStatus { get; set; } = null!;
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
