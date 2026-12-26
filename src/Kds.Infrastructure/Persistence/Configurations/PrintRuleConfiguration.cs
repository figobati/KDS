namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>PrintRule</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.18）。
/// </summary>
public sealed class PrintRuleConfiguration : IEntityTypeConfiguration<PrintRule>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PrintRule> builder)
    {
        builder.ToTable("PrintRule");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.StationId);

        // Stage 值域 Prep / Cook / Expo / *（二态门店）；列定义不变（TEXT / nvarchar(16) NOT NULL），校验走 Kds.Printing.Rules.PrintRuleStage
        builder.Property(x => x.Stage).IsRequired().HasMaxLength(16);

        builder.Property(x => x.Trigger).IsRequired().HasMaxLength(32).HasDefaultValue("OnStageComplete");
        builder.Property(x => x.TemplateId);
        builder.Property(x => x.PrinterId);
        builder.Property(x => x.PrimaryLang).HasMaxLength(16);
        builder.Property(x => x.SecondaryLang).HasMaxLength(16);
        builder.Property(x => x.Copies).HasDefaultValue(1);
        builder.Property(x => x.IsEnabled).HasDefaultValue(true);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StationId, x.Stage }, "UX_PrintRule_Station_Stage").IsUnique();
    }
}
