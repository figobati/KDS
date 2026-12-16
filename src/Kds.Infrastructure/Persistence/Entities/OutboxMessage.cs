namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 出站回执待发表（§9.14）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class OutboxMessage
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string TargetKind { get; set; } = null!;
    public string EventType { get; set; } = null!;
    public string Payload { get; set; } = null!;
    public string IdempotencyKey { get; set; } = null!;
    public string Status { get; set; } = null!;
    public int RetryCount { get; set; }
    public DateTimeOffset? NextRetryAt { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? SentAt { get; set; }
}
