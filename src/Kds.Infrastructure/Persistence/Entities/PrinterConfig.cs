namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 打印机配置（§9.17）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// <para><c>FallbackPrinterId</c> 指向同表另一行（自引用）：不加外键、不做级联，成环校验在保存期做（§16.6 <c>FallbackCycle</c>）。</para>
/// </summary>
public sealed class PrinterConfig
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string PrinterName { get; set; } = null!;
    public string? Model { get; set; }
    public string ConnectionType { get; set; } = null!;
    public string? PrinterHost { get; set; }
    public int? PrinterPort { get; set; }
    public Guid? ExecutorTerminalId { get; set; }
    public Guid? OwnerStationId { get; set; }

    /// <summary>备打打印机（主打印机持续失败时接管；<c>PrinterId</c> 恒为路由目标，实际执行者写 <c>PrintJob.LastPrinterId</c>）。</summary>
    public Guid? FallbackPrinterId { get; set; }

    /// <summary>纸张宽度值域：<c>Mm58</c> / <c>Mm76</c> / <c>Mm80</c>（校验见 <c>Kds.Printing.Rules.PrintPaperWidth</c>）。</summary>
    public string PaperWidth { get; set; } = null!;
    public string Encoding { get; set; } = null!;
    public string RenderMode { get; set; } = null!;
    public bool IsEnabled { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>清空队列时间点（按打印机记，秒级）：<c>CreatedAt</c> 早于该点的 <c>Pending</c> 任务 claim 时就地 <c>Cancelled</c>，不删行。</summary>
    public DateTimeOffset? QueueClearedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
