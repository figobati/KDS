namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 档口主配置（§9.9）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class Station
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string StationCode { get; set; } = null!;
    public string Name { get; set; } = null!;
    public int SortOrder { get; set; }
    public string? IncludeTypeIds { get; set; }
    public string? ExcludeItemIds { get; set; }
    public string? IncludeItemIds { get; set; }
    public bool IsEnabled { get; set; }
    public bool EnableVoice { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
