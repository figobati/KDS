namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 语音播报模板（可编辑，场景 × 语言）（§9.15a）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class VoiceTemplate
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public string TemplateKind { get; set; } = null!;
    public string Lang { get; set; } = null!;
    public string Body { get; set; } = null!;
    public string? Variables { get; set; }
    public int Version { get; set; }
    public bool IsEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public string? PreviousBody { get; set; }
    public bool? PreviousIsEnabled { get; set; }
}
