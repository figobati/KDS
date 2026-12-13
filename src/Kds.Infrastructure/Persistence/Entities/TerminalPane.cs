namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 屏内分区（V1.1 功能预留；V1 建表但不开入口）（§9.21）
/// <para>V1.1 预留表：V1 建表但不开放配置入口，运行时 PaneLayout 恒为 Single，业务行数恒为 0（§9.21）</para>
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class TerminalPane
{
    public Guid Uid { get; set; }
    public Guid TerminalId { get; set; }
    public int PaneIndex { get; set; }
    public string StationIds { get; set; } = null!;
    public string? PaneTitle { get; set; }
    public string SortMode { get; set; } = null!;
    public decimal WidthWeight { get; set; }
    public string? DefaultFilter { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public bool IsDeleted { get; set; }
}
