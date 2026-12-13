using Kds.Core.Domain.Enums;

namespace Kds.Core.Reference;

/// <summary>
/// 一块屏的三维显示范围（PRD 03 §2.11.5 / 本卡 §4.2）：工序 × 档口 × 区域/桌台。
/// </summary>
/// <remarks>
/// 空值语义**不对称**，这是最容易配错的地方：
/// <list type="bullet">
/// <item><see cref="StationIds"/> 空 = 不绑任何档口 → 档口屏永远无数据（<c>SCREEN_NO_STATION</c>）；综合屏则不约束。</item>
/// <item><see cref="TableIds"/> + <see cref="TableAreaIds"/> 都空 = 不限桌台（全店）；任一非空即按并集过滤。</item>
/// </list>
/// </remarks>
/// <param name="TerminalId">终端 <c>TerminalConfig.Uid</c>。</param>
/// <param name="Type">终端类型。</param>
/// <param name="VisibleStages">有效可见工序（已由 <see cref="Engine.EffectiveStages.Resolve"/> 推导）。</param>
/// <param name="StationIds">绑定档口集合。</param>
/// <param name="TableIds">指定桌台集合（v7.9）。</param>
/// <param name="TableAreaIds">指定区域集合（v7.11，与桌台是**并集**）。</param>
public readonly record struct ScreenScope(
    Guid TerminalId,
    TerminalType Type,
    EffectiveStageSet VisibleStages,
    IReadOnlySet<Guid> StationIds,
    IReadOnlySet<Guid> TableIds,
    IReadOnlySet<string> TableAreaIds)
{
    /// <summary>是否绑定了档口。</summary>
    public bool HasStationScope => StationIds is not null && StationIds.Count > 0;

    /// <summary>是否配置了桌台范围（桌台列或区域列任一非空即"非全店"）。</summary>
    public bool HasTableScope =>
        (TableIds is not null && TableIds.Count > 0)
        || (TableAreaIds is not null && TableAreaIds.Count > 0);
}
