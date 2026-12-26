namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>DailyDimStat</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.23）。
/// </summary>
public sealed class DailyDimStatConfiguration : IEntityTypeConfiguration<DailyDimStat>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<DailyDimStat> builder)
    {
        builder.ToTable("DailyDimStat");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.StatDate);
        builder.Property(x => x.Dimension).IsRequired().HasMaxLength(32);
        builder.Property(x => x.DimKey).IsRequired().HasMaxLength(120);
        builder.Property(x => x.DimNameSnapshot).HasMaxLength(200);
        builder.Property(x => x.OrderCount).HasDefaultValue(0);
        builder.Property(x => x.DetailCount).HasDefaultValue(0);
        builder.Property(x => x.TotalQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.OutputQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.CancelledQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.CancelledAmount).HasPrecision(18, 4).HasDefaultValue(0m);
        builder.Property(x => x.CancelledAmountCount).HasDefaultValue(0);
        builder.Property(x => x.RemindCount).HasDefaultValue(0);
        builder.Property(x => x.RemindQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.TimeoutQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.VoidQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.VoidAmount).HasPrecision(18, 4).HasDefaultValue(0m);
        builder.Property(x => x.VoidAmountCount).HasDefaultValue(0);
        builder.Property(x => x.AvgElapsedSeconds);
        builder.Property(x => x.SumElapsedSeconds).HasDefaultValue(0);
        builder.Property(x => x.ElapsedCount).HasDefaultValue(0);
        builder.Property(x => x.P50ElapsedSeconds);
        builder.Property(x => x.P90ElapsedSeconds);
        builder.Property(x => x.TimeoutCount).HasDefaultValue(0);
        builder.Property(x => x.CancelledCount).HasDefaultValue(0);
        builder.Property(x => x.DoneCount).HasDefaultValue(0);
        builder.Property(x => x.GiftCount).HasDefaultValue(0);
        builder.Property(x => x.GiftQty).HasPrecision(18, 3).HasDefaultValue(0m);
        builder.Property(x => x.HqUploadedAt);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CalcVersion).HasDefaultValue(1);

        builder.HasIndex(x => new { x.StoreId, x.StatDate, x.Dimension, x.DimKey }, "UX_DailyDimStat").IsUnique();
        builder.HasIndex(x => new { x.Dimension, x.DimKey, x.StatDate }, "IX_DailyDimStat_Dim");
    }
}
