namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 叫号记录（§9.15c）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class CallLog
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public Guid? OrderId { get; set; }
    public Guid? TableId { get; set; }
    public string? TableCodeSnapshot { get; set; }
    public Guid? TerminalId { get; set; }
    public Guid? PlayTerminalId { get; set; }
    public string? OperatorName { get; set; }
    public string TriggerSource { get; set; } = null!;
    public string? RenderedText { get; set; }
    public string? TemplateKind { get; set; }
    public string? Lang { get; set; }
    public string? TtsProvider { get; set; }
    public string SpeakResult { get; set; } = null!;
    public string? SkipReason { get; set; }
    public string? ErrorMessage { get; set; }
    public DateOnly BusinessDate { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
