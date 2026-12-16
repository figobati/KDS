namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 会话（屏无感登录令牌哈希 + 终端绑定）（§9.15f）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class UserSession
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public Guid UserId { get; set; }
    public string TokenHash { get; set; } = null!;
    public string SessionType { get; set; } = null!;
    public Guid? TerminalId { get; set; }
    public string? DeviceKey { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public string? RevokedReason { get; set; }
    public int RotationCount { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
