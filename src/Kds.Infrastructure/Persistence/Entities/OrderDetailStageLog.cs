namespace Kds.Infrastructure.Persistence.Entities;

using Kds.Core.Domain.Enums;

/// <summary>
/// 明细阶段时间线（每阶段一行，不可变）（§9.21a）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class OrderDetailStageLog
{
    public Guid Uid { get; set; }
    public Guid DetailId { get; set; }
    public Guid OrderId { get; set; }
    public DateOnly BusinessDate { get; set; }
    public Stage Stage { get; set; }
    public DateTimeOffset EnterAt { get; set; }
    public DateTimeOffset? ExitAt { get; set; }
    public int? ElapsedSeconds { get; set; }
    public int? WaitSeconds { get; set; }
    public Guid? StationId { get; set; }
    public string? OperatorName { get; set; }
    public string EnterSource { get; set; } = null!;
    public string? ExitReason { get; set; }
    public bool IsReverted { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
