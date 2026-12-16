namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>DishItem</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.5）。
/// </summary>
public sealed class DishItemConfiguration : IEntityTypeConfiguration<DishItem>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DishItem> builder)
    {
        builder.ToTable("DishItem");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.ItemCode).IsRequired().HasMaxLength(64);
        builder.Property(x => x.ItemName).IsRequired();
        builder.Property(x => x.SearchIndex).HasMaxLength(200);
        builder.Property(x => x.DishTypeId);
        builder.Property(x => x.SaleMode).HasConversion<string>().IsRequired().HasMaxLength(16).HasDefaultValue(SaleMode.ByPiece);
        builder.Property(x => x.QtyStep).HasPrecision(18, 3).HasDefaultValue(1m);
        builder.Property(x => x.Unit).HasMaxLength(16);
        builder.Property(x => x.TotalTimeoutSeconds);
        builder.Property(x => x.StageStandardSeconds);
        builder.Property(x => x.IsEnabled).HasDefaultValue(true);
        builder.Property(x => x.SortOrder).HasDefaultValue(0);
        builder.Property(x => x.DefaultSpec).HasMaxLength(100);
        builder.Property(x => x.Price).HasPrecision(18, 3);
        builder.Property(x => x.IsSoldOut).HasDefaultValue(false);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.ItemCode }, "UX_DishItem_Code").IsUnique();
        builder.HasIndex(x => new { x.StoreId, x.DishTypeId }, "IX_DishItem_Type");
    }
}
