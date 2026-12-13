using Kds.Core.Domain.Enums;

namespace Kds.Core.Engine;

/// <summary>
/// 拓扑探针：(档口, 工序) 是否有启用屏承接（02 §2.5）。
/// </summary>
/// <remarks>
/// Core 零 IO、零静态可变状态（设计 §6.4 E1）：探针由 Workflow 层用内存快照实现后传入，
/// 策略本身不查库、不读配置。
/// </remarks>
public interface IServedStageProbe
{
    /// <summary>该档口在该工序上是否有屏承接。</summary>
    /// <param name="stationId">档口 Uid。</param>
    /// <param name="stage">工序。</param>
    /// <returns>有屏承接返回 <see langword="true"/>。</returns>
    bool IsServed(Guid stationId, Stage stage);
}
