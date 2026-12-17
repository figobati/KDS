namespace Kds.Infrastructure.Persistence.Configurations;

using Kds.Infrastructure.Persistence.Entities;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

/// <summary>
/// <c>LoginLog</c> 表配置：表名 / 列名 / 类型 / 默认值 / 索引 / 外键，逐项对齐 DDL（§9.15e）。
/// </summary>
public sealed class LoginLogConfiguration : IEntityTypeConfiguration<LoginLog>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<LoginLog> builder)
    {
        builder.ToTable("LoginLog");
        builder.HasKey(x => x.Uid);

        builder.Property(x => x.StoreId).IsRequired().HasMaxLength(StoreIdRules.DbMaxLength);
        builder.Property(x => x.EventType).IsRequired().HasMaxLength(16).HasDefaultValue("Login");
        builder.Property(x => x.UserName).IsRequired().HasMaxLength(64);
        builder.Property(x => x.UserId);
        builder.Property(x => x.Success);
        builder.Property(x => x.FailReason).HasMaxLength(32);
        builder.Property(x => x.IpAddress).HasMaxLength(45);
        builder.Property(x => x.UserAgent).HasMaxLength(300);
        builder.Property(x => x.SessionId).HasMaxLength(64);
        builder.Property(x => x.OccurredAt);

        builder.HasIndex(x => new { x.StoreId, x.UserName, x.OccurredAt }, "IX_LoginLog_User_Time");
        builder.HasIndex(x => new { x.StoreId, x.Success, x.OccurredAt }, "IX_LoginLog_Fail");
    }
}
