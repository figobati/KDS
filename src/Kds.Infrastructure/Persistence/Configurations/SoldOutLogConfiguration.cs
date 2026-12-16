namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>SoldOutLog</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.15b）。
/// </summary>
public sealed class SoldOutLogConfiguration : IEntityTypeConfiguration<SoldOutLog>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SoldOutLog> builder)
    {
        builder.ToTable("SoldOutLog");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.DishItemId);
        builder.Property(x => x.DishTypeId);
        builder.Property(x => x.DishNameSnapshot).HasMaxLength(200);
        builder.Property(x => x.SoldOutType).IsRequired().HasMaxLength(16).HasDefaultValue("UntilManual");
        builder.Property(x => x.LimitQty).HasPrecision(18, 3);
        builder.Property(x => x.SoldQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.ReasonCode).HasDefaultValue(0);
        builder.Property(x => x.Remark).HasMaxLength(200);
        builder.Property(x => x.StartAt);
        builder.Property(x => x.EndAt);
        builder.Property(x => x.EndReason).HasMaxLength(16);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(16).HasDefaultValue("Requested");
        builder.Property(x => x.RequestedBy).HasMaxLength(64);
        builder.Property(x => x.RequestedFrom).IsRequired().HasMaxLength(8).HasDefaultValue("Kds");
        builder.Property(x => x.ApprovedBy).HasMaxLength(64);
        builder.Property(x => x.ApprovedAt);
        builder.Property(x => x.BusinessDate);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.DishItemId, x.Status }, "IX_SoldOutLog_Item_Active");
        builder.HasIndex(x => new { x.StoreId, x.BusinessDate }, "IX_SoldOutLog_Biz");
        builder.HasIndex(x => new { x.Status, x.EndAt }, "IX_SoldOutLog_Status_End");
    }
}
