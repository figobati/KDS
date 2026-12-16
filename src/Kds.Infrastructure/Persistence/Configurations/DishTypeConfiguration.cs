namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>DishType</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.6）。
/// </summary>
public sealed class DishTypeConfiguration : IEntityTypeConfiguration<DishType>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DishType> builder)
    {
        builder.ToTable("DishType");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.TypeCode).IsRequired().HasMaxLength(64);
        builder.Property(x => x.TypeName).IsRequired();
        builder.Property(x => x.ParentTypeId);
        builder.Property(x => x.SortOrder).HasDefaultValue(0);
        builder.Property(x => x.DefaultStagePath).HasMaxLength(50);
        builder.Property(x => x.DefaultStageStandardSeconds);
        builder.Property(x => x.DefaultTotalTimeoutSeconds);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.TypeCode }, "UX_DishType_Code").IsUnique();
    }
}
