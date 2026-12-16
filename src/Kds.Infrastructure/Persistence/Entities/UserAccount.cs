namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 账号（管理端登录账号 + 作业屏人员名单，一张表两类）（§9.15d）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class UserAccount
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string UserName { get; set; } = null!;
    public string DisplayName { get; set; } = null!;
    public string AccountType { get; set; } = null!;
    public string? Role { get; set; }
    public string? PasswordHash { get; set; }
    public string? PasswordSalt { get; set; }
    public int? PasswordIterations { get; set; }
    public bool MustChangePassword { get; set; }
    public DateTimeOffset? PasswordUpdatedAt { get; set; }
    public bool IsEnabled { get; set; }
    public bool IsRosterVisible { get; set; }
    public string? Phone { get; set; }
    public int FailedLoginCount { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    public string? Remark { get; set; }
    public string? Position { get; set; }
    public string Source { get; set; } = null!;
    public string? ExternalId { get; set; }
    public DateTimeOffset? SyncedAt { get; set; }
    public bool RoleOverriddenByAdmin { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
