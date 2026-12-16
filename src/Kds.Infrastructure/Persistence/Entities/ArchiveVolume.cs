namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// ArchiveVolume
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class ArchiveVolume
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string VolumeMonth { get; set; } = null!;
    public DateOnly? BusinessDateFrom { get; set; }
    public DateOnly? BusinessDateTo { get; set; }
    public string? FileName { get; set; }
    public string? FilePath { get; set; }
    public string Engine { get; set; } = null!;
    public int? RowCount { get; set; }
    public long? SizeBytes { get; set; }
    public string? Checksum { get; set; }
    public string Status { get; set; } = null!;
    public DateOnly? LastMovedBusinessDate { get; set; }
    public DateTimeOffset? SealedAt { get; set; }
    public DateTimeOffset? HqUploadedAt { get; set; }
    public int? HqRecordCount { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
