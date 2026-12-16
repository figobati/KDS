namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 打印机配置（§9.17）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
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
    public string PaperWidth { get; set; } = null!;
    public string Encoding { get; set; } = null!;
    public string RenderMode { get; set; } = null!;
    public bool IsEnabled { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
