namespace Kds.Infrastructure.Persistence.Entities;

using Kds.Core.Domain.Enums;

/// <summary>
/// 打印规则（阶段 × 档口 → 打印机 + 模板）（§9.18）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class PrintRule
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public Guid StationId { get; set; }
    public Stage Stage { get; set; }
    public string Trigger { get; set; } = null!;
    public Guid? TemplateId { get; set; }
    public Guid? PrinterId { get; set; }
    public int Copies { get; set; }
    public bool IsEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
