namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>PrintJob</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.20）。
/// </summary>
public sealed class PrintJobConfiguration : IEntityTypeConfiguration<PrintJob>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PrintJob> builder)
    {
        builder.ToTable("PrintJob");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.DetailId);
        builder.Property(x => x.OrderId);
        builder.Property(x => x.StationId);
        builder.Property(x => x.Stage).HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.Trigger).IsRequired().HasMaxLength(32);
        builder.Property(x => x.PrinterId);
        builder.Property(x => x.ExecutorTerminalId);
        builder.Property(x => x.TemplateId);
        builder.Property(x => x.TemplateVersion);
        builder.Property(x => x.RenderMode).IsRequired().HasMaxLength(16).HasDefaultValue("Image");
        builder.Property(x => x.RenderModeSource).IsRequired().HasMaxLength(24).HasDefaultValue("Printer");
        builder.Property(x => x.ContentSnapshot).IsRequired();
        builder.Property(x => x.PrintIndex).HasDefaultValue(1);
        builder.Property(x => x.IdempotencyKey).IsRequired().HasMaxLength(160);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(16).HasDefaultValue("Pending");
        builder.Property(x => x.Priority).HasDefaultValue(0);
        builder.Property(x => x.RetryCount).HasDefaultValue(0);
        builder.Property(x => x.LeaseUntil);
        builder.Property(x => x.ErrorCode).HasMaxLength(32);
        builder.Property(x => x.ErrorMessage);
        builder.Property(x => x.LastPrinterId);
        builder.Property(x => x.ElapsedMs);
        builder.Property(x => x.SourceJobId);
        builder.Property(x => x.TableId);
        builder.Property(x => x.TableCodeSnapshot).HasMaxLength(64);
        builder.Property(x => x.ItemNameSnapshot).HasMaxLength(200);
        builder.Property(x => x.CompletedAt);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.UpdatedAt);

        builder.HasIndex(x => new { x.ExecutorTerminalId, x.Status, x.Priority, x.CreatedAt }, "IX_PrintJob_Queue").IsDescending(false, false, true, false);
        builder.HasIndex(x => new { x.IdempotencyKey, x.PrintIndex }, "UX_PrintJob_Idempotency").IsUnique();
        builder.HasIndex(x => new { x.PrinterId, x.Status }, "IX_PrintJob_Printer");
        builder.HasIndex(x => x.CreatedAt, "IX_PrintJob_Created");
        builder.HasIndex(x => x.SourceJobId, "IX_PrintJob_Source");
        builder.HasIndex(x => new { x.Status, x.CreatedAt }, "IX_PrintJob_Status");
    }
}
