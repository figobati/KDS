namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>OperationLog</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.12）。
/// </summary>
public sealed class OperationLogConfiguration : IEntityTypeConfiguration<OperationLog>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<OperationLog> builder)
    {
        builder.ToTable("OperationLog");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.TerminalId);
        builder.Property(x => x.OperatorName).HasMaxLength(64);
        builder.Property(x => x.Action).IsRequired().HasMaxLength(32);
        builder.Property(x => x.OrderId);
        builder.Property(x => x.DetailId);
        builder.Property(x => x.Stage).HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.FromStage).HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.ToStage).HasConversion<string>().HasMaxLength(16);
        builder.Property(x => x.FromStatus).HasMaxLength(16);
        builder.Property(x => x.ToStatus).HasMaxLength(16);
        builder.Property(x => x.Qty).HasPrecision(18, 3);
        builder.Property(x => x.VersionAt);
        builder.Property(x => x.IsUndoable).HasDefaultValue(false);
        builder.Property(x => x.RevertedAt);
        builder.Property(x => x.RevertedBy).HasMaxLength(64);
        builder.Property(x => x.BatchUid);
        builder.Property(x => x.RedoOfOperationUid);
        builder.Property(x => x.RedoAt);
        builder.Property(x => x.ClientEventId);
        builder.Property(x => x.BeforeState).HasMaxLength(200);
        builder.Property(x => x.AfterState).HasMaxLength(200);
        builder.Property(x => x.Result).IsRequired().HasMaxLength(16).HasDefaultValue("Success");
        builder.Property(x => x.Remark);
        builder.Property(x => x.WarningCodes).HasMaxLength(200);
        builder.Property(x => x.BusinessDate);
        builder.Property(x => x.OccurredAt);
        builder.Property(x => x.CreatedAt);

        builder.HasIndex(x => new { x.OrderId, x.CreatedAt }, "IX_OperationLog_Order");
        builder.HasIndex(x => new { x.TerminalId, x.CreatedAt }, "IX_OperationLog_Terminal");
        builder.HasIndex(x => new { x.TerminalId, x.BusinessDate, x.CreatedAt }, "IX_OperationLog_Biz");
        builder.HasIndex(x => new { x.BusinessDate, x.Action }, "IX_OperationLog_Biz_Action");
        builder.HasIndex(x => new { x.TerminalId, x.BusinessDate, x.IsUndoable, x.RevertedAt }, "IX_OperationLog_Undo");
        builder.HasIndex(x => x.ClientEventId, "UX_OperationLog_ClientEventId").IsUnique().HasFilter("\"ClientEventId\" IS NOT NULL");
        builder.HasIndex(x => x.BatchUid, "IX_OperationLog_Batch");
    }
}
