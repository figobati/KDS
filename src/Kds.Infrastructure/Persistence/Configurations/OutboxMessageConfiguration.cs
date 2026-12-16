namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>OutboxMessage</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.14）。
/// </summary>
public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessage");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.TargetKind).IsRequired().HasMaxLength(8).HasDefaultValue("Pos");
        builder.Property(x => x.EventType).IsRequired().HasMaxLength(64);
        builder.Property(x => x.Payload).IsRequired();
        builder.Property(x => x.IdempotencyKey).IsRequired().HasMaxLength(128);
        builder.Property(x => x.Status).IsRequired().HasMaxLength(16).HasDefaultValue("Pending");
        builder.Property(x => x.RetryCount).HasDefaultValue(0);
        builder.Property(x => x.NextRetryAt);
        builder.Property(x => x.LastError);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.SentAt);

        builder.HasIndex(x => x.IdempotencyKey, "UX_Outbox_IdempotencyKey").IsUnique();
        builder.HasIndex(x => new { x.Status, x.NextRetryAt }, "IX_Outbox_Status");
        builder.HasIndex(x => new { x.Status, x.CreatedAt }, "IX_Outbox_DeadLetter");
    }
}
