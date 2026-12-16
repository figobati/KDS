namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>Station</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.9）。
/// </summary>
public sealed class StationConfiguration : IEntityTypeConfiguration<Station>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Station> builder)
    {
        builder.ToTable("Station");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.StationCode).IsRequired().HasMaxLength(64);
        builder.Property(x => x.Name).IsRequired();
        builder.Property(x => x.SortOrder).HasDefaultValue(0);
        builder.Property(x => x.IncludeTypeIds);
        builder.Property(x => x.ExcludeItemIds);
        builder.Property(x => x.IncludeItemIds);
        builder.Property(x => x.IsEnabled).HasDefaultValue(true);
        builder.Property(x => x.EnableVoice).HasDefaultValue(true);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.StationCode }, "UX_Station_Code").IsUnique();
    }
}
