namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>OrderHeader</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.3）。
/// </summary>
public sealed class OrderHeaderConfiguration : IEntityTypeConfiguration<OrderHeader>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OrderHeader> builder)
    {
        builder.ToTable("OrderHeader");
        builder.HasKey(x => x.OrderId);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.PosOrderNo).IsRequired().HasMaxLength(64);
        builder.Property(x => x.OrderType).HasConversion<string>().IsRequired().HasMaxLength(16).HasDefaultValue(OrderType.DineIn);
        builder.Property(x => x.GuestCount);
        builder.Property(x => x.TableUids);
        builder.Property(x => x.PosSource).HasMaxLength(64);
        builder.Property(x => x.IsSharedTable).HasDefaultValue(false);
        builder.Property(x => x.IsHeld).HasDefaultValue(false);
        builder.Property(x => x.OrderCreateTime);
        builder.Property(x => x.ReceivedAt);
        builder.Property(x => x.CompletedAt);
        builder.Property(x => x.BusinessDate);
        builder.Property(x => x.MealPeriod).HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.Remark);
        builder.Property(x => x.NoticeName).HasMaxLength(200);
        builder.Property(x => x.NoticeAt);
        builder.Property(x => x.OrderStatus).HasConversion<string>().IsRequired().HasMaxLength(32).HasDefaultValue(OrderStatus.Normal);
        builder.Property(x => x.Version).IsConcurrencyToken().HasDefaultValue(0);
        builder.Property(x => x.HqUploadedAt);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.PosOrderNo }, "UX_OrderHeader_Store_PosNo").IsUnique();
        builder.HasIndex(x => x.BusinessDate, "IX_OrderHeader_BusinessDate");
        builder.HasIndex(x => x.HqUploadedAt, "IX_OrderHeader_HqPending").HasFilter("\"HqUploadedAt\" IS NULL");
    }
}
