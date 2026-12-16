namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>UserSession</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.15f）。
/// </summary>
public sealed class UserSessionConfiguration : IEntityTypeConfiguration<UserSession>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<UserSession> builder)
    {
        builder.ToTable("UserSession");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.UserId);
        builder.Property(x => x.TokenHash).IsRequired().HasMaxLength(64);
        builder.Property(x => x.SessionType).IsRequired().HasMaxLength(16).HasDefaultValue("Admin");
        builder.Property(x => x.TerminalId);
        builder.Property(x => x.DeviceKey).HasMaxLength(200);
        builder.Property(x => x.ExpiresAt);
        builder.Property(x => x.LastSeenAt);
        builder.Property(x => x.RevokedAt);
        builder.Property(x => x.RevokedReason).HasMaxLength(32);
        builder.Property(x => x.RotationCount).HasDefaultValue(0);
        builder.Property(x => x.IpAddress).HasMaxLength(45);
        builder.Property(x => x.UserAgent).HasMaxLength(300);
        builder.Property(x => x.CreatedAt);

        builder.HasIndex(x => x.TokenHash, "UX_UserSession_TokenHash").IsUnique();
        builder.HasIndex(x => new { x.UserId, x.RevokedAt }, "IX_UserSession_User");
        builder.HasIndex(x => new { x.TerminalId, x.RevokedAt }, "IX_UserSession_Terminal");

        builder.HasOne<UserAccount>().WithMany().HasForeignKey(x => x.UserId).HasConstraintName("FK_UserSession_User").OnDelete(DeleteBehavior.Restrict);
    }
}
