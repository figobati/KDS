namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>UserAccount</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.15d）。
/// </summary>
public sealed class UserAccountConfiguration : IEntityTypeConfiguration<UserAccount>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<UserAccount> builder)
    {
        builder.ToTable("UserAccount");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.UserName).IsRequired().HasMaxLength(64);
        builder.Property(x => x.DisplayName).IsRequired().HasMaxLength(64);
        builder.Property(x => x.AccountType).IsRequired().HasMaxLength(16).HasDefaultValue("Admin");
        builder.Property(x => x.Role).HasMaxLength(16);
        builder.Property(x => x.PasswordHash).HasMaxLength(256);
        builder.Property(x => x.PasswordSalt).HasMaxLength(64);
        builder.Property(x => x.PasswordIterations);
        builder.Property(x => x.MustChangePassword).HasDefaultValue(false);
        builder.Property(x => x.PasswordUpdatedAt);
        builder.Property(x => x.IsEnabled).HasDefaultValue(true);
        builder.Property(x => x.IsRosterVisible).HasDefaultValue(true);
        builder.Property(x => x.Phone).HasMaxLength(32);
        builder.Property(x => x.FailedLoginCount).HasDefaultValue(0);
        builder.Property(x => x.LockedUntil);
        builder.Property(x => x.LastLoginAt);
        builder.Property(x => x.Remark).HasMaxLength(200);
        builder.Property(x => x.Position).HasMaxLength(32);
        builder.Property(x => x.Source).IsRequired().HasMaxLength(8).HasDefaultValue("Local");
        builder.Property(x => x.ExternalId).HasMaxLength(64);
        builder.Property(x => x.SyncedAt);
        builder.Property(x => x.RoleOverriddenByAdmin).HasDefaultValue(false);
        builder.Property(x => x.CreatedAt);
        builder.Property(x => x.CreatedBy).HasMaxLength(64);
        builder.Property(x => x.UpdatedAt);
        builder.Property(x => x.UpdatedBy).HasMaxLength(64);
        builder.Property(x => x.IsDeleted).HasDefaultValue(false);

        builder.HasIndex(x => new { x.StoreId, x.UserName }, "UX_UserAccount_Name").IsUnique();
        builder.HasIndex(x => new { x.StoreId, x.AccountType, x.IsEnabled }, "IX_UserAccount_Type");
        builder.HasIndex(x => new { x.StoreId, x.Role }, "IX_UserAccount_Role");
        builder.HasIndex(x => new { x.StoreId, x.ExternalId }, "UX_UserAccount_External").IsUnique().HasFilter("\"ExternalId\" IS NOT NULL");
    }
}
