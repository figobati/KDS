namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>OrderTableRel</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.8）。
/// </summary>
public sealed class OrderTableRelConfiguration : IEntityTypeConfiguration<OrderTableRel>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OrderTableRel> builder)
    {
        builder.ToTable("OrderTableRel");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.OrderId);
        builder.Property(x => x.TableId);
        builder.Property(x => x.TableCodeSnapshot).HasMaxLength(64);
        builder.Property(x => x.SortOrderSnapshot);
        builder.Property(x => x.AreaNameSnapshot).HasMaxLength(200);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(16).HasDefaultValue("Active");
        builder.Property(x => x.OpenedAt);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.OrderId, x.TableId }, "UX_OrderTableRel_Order_Table").IsUnique();
        builder.HasIndex(x => new { x.TableId, x.Status }, "IX_OrderTableRel_Table");
        builder.HasIndex(x => x.OrderId, "IX_OrderTableRel_Order");

        builder.HasOne<OrderHeader>().WithMany().HasForeignKey(x => x.OrderId).HasConstraintName("FK_OrderTableRel_Order").OnDelete(DeleteBehavior.Restrict);
    }
}
