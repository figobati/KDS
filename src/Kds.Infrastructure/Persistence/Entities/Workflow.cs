namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 品项自定义工序流程（§9.11）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class Workflow
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string Scope { get; set; } = null!;
    public Guid ScopeId { get; set; }
    public string StagePath { get; set; } = null!;
    public string? StageStandardSeconds { get; set; }
    public bool IsEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
