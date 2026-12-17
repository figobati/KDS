namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 登录日志（只追加，保留 180 天）（§9.15e）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class LoginLog
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string EventType { get; set; } = null!;
    public string UserName { get; set; } = null!;
    public Guid? UserId { get; set; }
    public bool Success { get; set; }
    public string? FailReason { get; set; }
    public string? IpAddress { get; set; }
    public string? UserAgent { get; set; }
    public string? SessionId { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
}
