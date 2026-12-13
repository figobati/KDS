namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>TerminalPane</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.21）。
/// </summary>
public sealed class TerminalPaneConfiguration : IEntityTypeConfiguration<TerminalPane>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<TerminalPane> builder)
    {
        builder.ToTable("TerminalPane");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.TerminalId);
        builder.Property(x => x.PaneIndex);
        builder.Property(x => x.StationIds).IsRequired();
        builder.Property(x => x.PaneTitle).HasMaxLength(64);
        builder.Property(x => x.SortMode).IsRequired().HasMaxLength(32).HasDefaultValue("WaitDuration");
        builder.Property(x => x.WidthWeight).HasPrecision(5, 2).HasDefaultValue(1.0m);
        builder.Property(x => x.DefaultFilter);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.TerminalId, x.PaneIndex }, "UX_TerminalPane_Index").IsUnique();
    }
}
