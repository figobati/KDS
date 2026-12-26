namespace Kds.Infrastructure.Persistence.Entities;

/// <summary>
/// 打印规则（阶段 × 档口 → 打印机 + 模板）（§9.18）
/// <para>字段与 <c>docs/Prd/KDS-DDL-SQLite.sql</c> / <c>KDS-DDL-SqlServer.sql</c> 逐列对齐；配置见同名 Configuration。</para>
/// </summary>
public sealed class PrintRule
{
    public Guid Uid { get; set; }
    public string StoreId { get; set; } = null!;
    public Guid StationId { get; set; }

    /// <summary>
    /// 目标阶段：<c>Prep</c> / <c>Cook</c> / <c>Expo</c>，或 <c>*</c>（二态门店 <c>EnableWorkflowState=false</c> 时匹配划单的 <c>Stage=null</c>）。
    /// <para>
    /// 值为字符串而非 <see cref="Kds.Core.Domain.Enums.Stage"/>：<c>*</c> 不是工序阶段，塞不进工序枚举；
    /// 值域与匹配规则统一走 <c>Kds.Printing.Rules.PrintRuleStage</c>（列定义未变：TEXT / nvarchar(16) NOT NULL）。
    /// </para>
    /// </summary>
    public string Stage { get; set; } = null!;

    /// <summary><c>OnStageEnter</c> / <c>OnStageComplete</c> / <c>OnOrderDone</c> / <c>OnItemCancel</c> / <c>OnRemind</c> / <c>None</c>。</summary>
    public string Trigger { get; set; } = null!;
    public Guid? TemplateId { get; set; }
    public Guid? PrinterId { get; set; }

    /// <summary>主语言（可空；空 ⇒ 生效值取 <c>StoreConfig.MainLang</c>）。模板语言无关，语言在绑定层选（设计 D5）。</summary>
    public string? PrimaryLang { get; set; }

    /// <summary>副语言（模板 <c>LangMode=Dual</c> 时必填，且 ≠ 生效主语言；单语时忽略）。</summary>
    public string? SecondaryLang { get; set; }

    public int Copies { get; set; }
    public bool IsEnabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public bool IsDeleted { get; set; }
}
