namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>ScreenLangPack</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.15）。
/// </summary>
public sealed class ScreenLangPackConfiguration : IEntityTypeConfiguration<ScreenLangPack>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ScreenLangPack> builder)
    {
        builder.ToTable("ScreenLangPack");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.TerminalId);
        builder.Property(x => x.Lang).IsRequired().HasMaxLength(16);
        builder.Property(x => x.PackJson).IsRequired();
        builder.Property(x => x.Version).HasDefaultValue(1);
        builder.Property(x => x.UpdatedAt);

        builder.HasIndex(x => new { x.StoreId, x.TerminalId, x.Lang }, "UX_ScreenLangPack").IsUnique();
    }
}
