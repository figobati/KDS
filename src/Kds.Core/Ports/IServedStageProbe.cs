namespace Kds.Core.Ports;

using Kds.Core.Domain.Enums;

/// <summary>
/// 某阶段在给定档口集合下是否有屏承接（设计 §2.5）：由 Master 预计算的拓扑，热路径 0 查库。
/// </summary>
public interface IServedStageProbe
{
    /// <summary>该档口是否承接该工序。</summary>
    /// <param name="stationId">档口标识（来自行快照的 <c>MatchedStationIds</c>）。</param>
    /// <param name="stage">工序。</param>
    bool IsServed(Guid stationId, Stage stage);
}
