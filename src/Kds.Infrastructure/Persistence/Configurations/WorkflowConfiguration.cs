namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>Workflow</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.11）。
/// </summary>
public sealed class WorkflowConfiguration : IEntityTypeConfiguration<Workflow>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Workflow> builder)
    {
        builder.ToTable("Workflow");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.Scope).IsRequired().HasMaxLength(16).HasDefaultValue("Item");
        builder.Property(x => x.ScopeId);
        builder.Property(x => x.StagePath).IsRequired().HasMaxLength(50).HasDefaultValue("Prep,Cook,Expo");
        builder.Property(x => x.StageStandardSeconds);
        builder.Property(x => x.IsEnabled).HasDefaultValue(true);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.Scope, x.ScopeId }, "UX_Workflow_Scope").IsUnique();
    }
}
