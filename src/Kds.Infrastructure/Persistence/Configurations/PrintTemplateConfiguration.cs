namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>PrintTemplate</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.19）。
/// </summary>
public sealed class PrintTemplateConfiguration : IEntityTypeConfiguration<PrintTemplate>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PrintTemplate> builder)
    {
        builder.ToTable("PrintTemplate");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.TemplateName).IsRequired().HasMaxLength(200);
        builder.Property(x => x.TemplateKind).IsRequired().HasMaxLength(32).HasDefaultValue("ItemSlip");
        builder.Property(x => x.TasteLayout).IsRequired().HasMaxLength(16).HasDefaultValue("OwnLine");
        builder.Property(x => x.BodyJson).IsRequired();
        builder.Property(x => x.FontBindingsJson).IsRequired().HasDefaultValue("{}");
        builder.Property(x => x.LangMode).IsRequired().HasMaxLength(8).HasDefaultValue("Single");
        builder.Property(x => x.PrimaryLang).HasMaxLength(16);
        builder.Property(x => x.SecondaryLang).HasMaxLength(16);
        builder.Property(x => x.DualLayout).IsRequired().HasMaxLength(16).HasDefaultValue("SecondLine");
        builder.Property(x => x.Variables);
        builder.Property(x => x.Version).HasDefaultValue(1);
        builder.Property(x => x.IsDefault).HasDefaultValue(false);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.TemplateKind }, "IX_PrintTemplate_Kind");

        // 过滤唯一索引：每类模板最多一个默认（SQLite 部分索引 / SQL Server 筛选索引，两引擎同一 WHERE 语法）
        builder.HasIndex(x => new { x.StoreId, x.TemplateKind }, "UX_PrintTemplate_Default")
            .IsUnique()
            .HasFilter("IsDefault = 1 AND IsDeleted = 0");
    }
}
