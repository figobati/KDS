namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>OrderDetailStageLog</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.21a）。
/// </summary>
public sealed class OrderDetailStageLogConfiguration : IEntityTypeConfiguration<OrderDetailStageLog>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OrderDetailStageLog> builder)
    {
        builder.ToTable("OrderDetailStageLog");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.DetailId);
        builder.Property(x => x.OrderId);
        builder.Property(x => x.BusinessDate);
        builder.Property(x => x.Stage).HasConversion<string>().IsRequired().HasMaxLength(16);
        builder.Property(x => x.EnterAt);
        builder.Property(x => x.ExitAt);
        builder.Property(x => x.ElapsedSeconds);
        builder.Property(x => x.WaitSeconds);
        builder.Property(x => x.StationId);
        builder.Property(x => x.OperatorName).HasMaxLength(64);
        builder.Property(x => x.EnterSource).IsRequired().HasMaxLength(16).HasDefaultValue("Auto");
        builder.Property(x => x.ExitReason).HasMaxLength(16);
        builder.Property(x => x.IsReverted).HasDefaultValue(false);
        builder.Property(x => x.CreatedAt);

        builder.HasIndex(x => new { x.DetailId, x.Stage }, "UX_StageLog_Detail_Stage").IsUnique();
        builder.HasIndex(x => new { x.BusinessDate, x.Stage }, "IX_StageLog_Biz_Stage");
        builder.HasIndex(x => new { x.BusinessDate, x.StationId, x.Stage }, "IX_StageLog_Station");

        builder.HasOne<OrderDetail>().WithMany().HasForeignKey(x => x.DetailId).HasConstraintName("FK_StageLog_Detail").OnDelete(DeleteBehavior.Restrict);
    }
}
