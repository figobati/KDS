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

    /// <summary>渲染模式裁决原因：<c>Printer</c>（默认）/ <c>ForcedByFont</c> / <c>ForcedByLang</c> / <c>ForcedByEncoding</c> / <c>ForcedByGraphics</c>。</summary>
    public string RenderModeSource { get; set; } = "Printer";

    public string ContentSnapshot { get; set; } = null!;
    public int PrintIndex { get; set; }
    public string IdempotencyKey { get; set; } = null!;
    public string Status { get; set; } = null!;
    public int Priority { get; set; }
    public int RetryCount { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }

    /// <summary>任务级错误码（独立于 HTTP 错误码，§9.8）：<c>PRINTER_OFFLINE</c> / <c>LEASE_EXPIRED</c> / <c>QUEUE_CLEARED</c> / …</summary>
    public string? ErrorCode { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>实际执行者（备打切换后 ≠ <see cref="PrinterId"/>；<c>PrinterId</c> 恒为路由目标）。</summary>
    public Guid? LastPrinterId { get; set; }

    /// <summary>单次执行耗时（毫秒，来自执行端回执）。</summary>
    public int? ElapsedMs { get; set; }

    /// <summary>补打溯源：被补打任务的 <c>Uid</c>（原自动任务为空，§9.7）。</summary>
    public Guid? SourceJobId { get; set; }

    /// <summary>桌台 <c>Uid</c>（打印记录按桌台筛选）。</summary>
    public Guid? TableId { get; set; }

    /// <summary>桌台号快照（打印记录「按桌台查」用调用方现成值，不回查）。</summary>
    public string? TableCodeSnapshot { get; set; }

    /// <summary>品项名快照（打印记录「按品项查」用调用方现成值，不回查）。</summary>
    public string? ItemNameSnapshot { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
