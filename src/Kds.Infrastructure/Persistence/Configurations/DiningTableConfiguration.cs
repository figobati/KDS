namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>DiningTable</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.7）。
/// </summary>
public sealed class DiningTableConfiguration : IEntityTypeConfiguration<DiningTable>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DiningTable> builder)
    {
        builder.ToTable("DiningTable");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.ExternalTableId).HasMaxLength(64);
        builder.Property(x => x.TableCode).IsRequired().HasMaxLength(64);
        builder.Property(x => x.TableName);
        builder.Property(x => x.AreaName).HasMaxLength(200);
        builder.Property(x => x.SeatCount);
        builder.Property(x => x.SortOrder).HasDefaultValue(0);
        builder.Property(x => x.IsEnabled).HasDefaultValue(true);
        builder.Property(x => x.IsAutoCreated).HasDefaultValue(false);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.TableCode }, "UX_DiningTable_Code").IsUnique();
        builder.HasIndex(x => new { x.StoreId, x.ExternalTableId }, "UX_DiningTable_External").IsUnique().HasFilter("\"ExternalTableId\" IS NOT NULL");
        builder.HasIndex(x => new { x.StoreId, x.SortOrder }, "IX_DiningTable_Sort");
    }
}
