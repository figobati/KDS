namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>VoiceTemplate</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.15a）。
/// </summary>
public sealed class VoiceTemplateConfiguration : IEntityTypeConfiguration<VoiceTemplate>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<VoiceTemplate> builder)
    {
        builder.ToTable("VoiceTemplate");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.TemplateKind).IsRequired().HasMaxLength(32);
        builder.Property(x => x.Lang).IsRequired().HasMaxLength(16).HasDefaultValue("zh-CN");
        builder.Property(x => x.Body).IsRequired().HasMaxLength(500);
        builder.Property(x => x.Variables).HasMaxLength(200);
        builder.Property(x => x.Version).HasDefaultValue(1);
        builder.Property(x => x.IsEnabled).HasDefaultValue(true);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.PreviousBody).HasMaxLength(500);
        builder.Property(x => x.PreviousIsEnabled);

        builder.HasIndex(x => new { x.StoreId, x.TemplateKind, x.Lang }, "UX_VoiceTemplate").IsUnique();
    }
}
