namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>EventLog</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.13）。
/// </summary>
public sealed class EventLogConfiguration : IEntityTypeConfiguration<EventLog>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<EventLog> builder)
    {
        builder.ToTable("EventLog");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.EventId);
        builder.Property(x => x.EventType).IsRequired().HasMaxLength(64);
        builder.Property(x => x.PosSource).HasMaxLength(64);
        builder.Property(x => x.Payload).IsRequired();
        builder.Property(x => x.ProtocolVersion).HasMaxLength(16);
        builder.Property(x => x.SourceTimestamp);
        builder.Property(x => x.TraceId).HasMaxLength(64);
        builder.Property(x => x.ProcessStatus).IsRequired().HasMaxLength(16).HasDefaultValue("Pending");
        builder.Property(x => x.ErrorCode).HasMaxLength(64);
        builder.Property(x => x.ErrorMessage);
        builder.Property(x => x.ReceivedAt);
        builder.Property(x => x.ProcessedAt);
        builder.Property(x => x.CreatedAt);

        builder.HasIndex(x => x.EventId, "UX_EventLog_EventId").IsUnique();
        builder.HasIndex(x => new { x.EventType, x.ReceivedAt }, "IX_EventLog_Type_Time");
        builder.HasIndex(x => x.ReceivedAt, "IX_EventLog_Time");
    }
}
