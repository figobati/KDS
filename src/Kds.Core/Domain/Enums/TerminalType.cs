namespace Kds.Core.Domain.Enums;

/// <summary>
/// 终端类型（PRD 03 §2.11.5）：决定"档口维度"是否参与行可见性判定。
/// </summary>
public enum TerminalType
{
    /// <summary>档口屏：必须绑定档口，未绑 = 永远无数据（<c>SCREEN_NO_STATION</c>）。</summary>
    Station = 0,

    /// <summary>综合屏：<c>StationIds</c> 为空时档口维度不约束（绑定了仍按档口过滤）。</summary>
    Composite = 1,
}
