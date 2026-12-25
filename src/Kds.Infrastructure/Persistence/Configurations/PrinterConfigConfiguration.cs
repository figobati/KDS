namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>PrinterConfig</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.17）。
/// </summary>
public sealed class PrinterConfigConfiguration : IEntityTypeConfiguration<PrinterConfig>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PrinterConfig> builder)
    {
        builder.ToTable("PrinterConfig");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.PrinterName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.Model).HasMaxLength(100);
        builder.Property(x => x.ConnectionType).IsRequired().HasMaxLength(16).HasDefaultValue("Network");
        builder.Property(x => x.PrinterHost).HasMaxLength(64);
        builder.Property(x => x.PrinterPort).HasDefaultValue(9100);
        builder.Property(x => x.ExecutorTerminalId);
        builder.Property(x => x.OwnerStationId);
        builder.Property(x => x.FallbackPrinterId);
        builder.Property(x => x.PaperWidth).IsRequired().HasMaxLength(8).HasDefaultValue("Mm58");
        builder.Property(x => x.Encoding).IsRequired().HasMaxLength(32).HasDefaultValue("GB18030");
        builder.Property(x => x.RenderMode).IsRequired().HasMaxLength(16).HasDefaultValue("Image");
        builder.Property(x => x.IsEnabled).HasDefaultValue(true);
        builder.Property(x => x.LastSeenAt);
        builder.Property(x => x.QueueClearedAt);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.OwnerStationId }, "IX_PrinterConfig_Station");
        builder.HasIndex(x => x.ExecutorTerminalId, "IX_PrinterConfig_Executor");
    }
}
