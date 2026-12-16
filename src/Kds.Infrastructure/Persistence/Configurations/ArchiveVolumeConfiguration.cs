namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>ArchiveVolume</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9）。
/// </summary>
public sealed class ArchiveVolumeConfiguration : IEntityTypeConfiguration<ArchiveVolume>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ArchiveVolume> builder)
    {
        builder.ToTable("ArchiveVolume");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.VolumeMonth).IsRequired().HasMaxLength(7);
        builder.Property(x => x.BusinessDateFrom);
        builder.Property(x => x.BusinessDateTo);
        builder.Property(x => x.FileName).HasMaxLength(200);
        builder.Property(x => x.FilePath).HasMaxLength(500);
        builder.Property(x => x.Engine).IsRequired().HasMaxLength(16).HasDefaultValue("Sqlite");
        builder.Property(x => x.RowCount);
        builder.Property(x => x.SizeBytes);
        builder.Property(x => x.Checksum).HasMaxLength(128);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(16).HasDefaultValue("Writing");
        builder.Property(x => x.LastMovedBusinessDate);
        builder.Property(x => x.SealedAt);
        builder.Property(x => x.HqUploadedAt);
        builder.Property(x => x.HqRecordCount);
        builder.Property(x => x.DeletedAt);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.UpdatedAt);

        builder.HasIndex(x => new { x.StoreId, x.VolumeMonth }, "UX_ArchiveVolume_Month").IsUnique();
    }
}
