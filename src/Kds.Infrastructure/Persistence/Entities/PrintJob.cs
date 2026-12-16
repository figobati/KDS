namespace Kds.Infrastructure.Persistence.Entities;

using Kds.Core.Domain.Enums;

/// <summary>
/// 打印任务（每执行终端独立队列）（§9.20）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class PrintJob
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public Guid? DetailId { get; set; }
    public Guid? OrderId { get; set; }
    public Guid? StationId { get; set; }
    public Stage? Stage { get; set; }
    public string Trigger { get; set; } = null!;
    public Guid PrinterId { get; set; }
    public Guid? ExecutorTerminalId { get; set; }
    public Guid? TemplateId { get; set; }
    public int? TemplateVersion { get; set; }
    public string RenderMode { get; set; } = null!;
    public string ContentSnapshot { get; set; } = null!;
    public int PrintIndex { get; set; }
    public string IdempotencyKey { get; set; } = null!;
    public string Status { get; set; } = null!;
    public int Priority { get; set; }
    public int RetryCount { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
