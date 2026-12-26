namespace Kds.Api.Outbox;

/// <summary>
/// POS 能力位（设计 <c>docs/Design/sold-out-void.md</c> D9 / C7 / §9.3）。
/// </summary>
/// <remarks>
/// <para>
/// 绑定 <c>Kds:Pos:Capabilities</c>（<c>appsettings.json</c>），不进 DB、0 迁移（D9：V1 无适配器配置页承载）。
/// 与 PRD 08 §10.9「未声明 = 不支持」的偏差按 C7 / Q3 裁决：<b>V1 缺省值 = 全开</b>，仅显式 <see langword="false"/> 才降级；
/// 适配器配置页落地后再翻默认。
/// </para>
/// <para>
/// 预留（V1 不接线）：<c>SupportsPartialComplete</c> / <c>SupportsNotify</c> / <c>SupportsItemUndo</c> / <c>SupportsToppingComplete</c>。
/// </para>
/// </remarks>
public sealed class PosCapabilities
{
    /// <summary>POS 是否支持「做不了」回执（<c>Item.UnableToCook</c>；D9：V1 默认全开）。</summary>
    public bool SupportsUnableToCook { get; set; } = true;

    /// <summary>POS 是否支持沽清回执（<c>Item.SoldOutRequest</c>；<see langword="false"/> → 本地生效不入队）。</summary>
    public bool SupportsSoldOut { get; set; } = true;
}
