using Kds.Core.Domain.Enums;
using Kds.Core.Reference;

namespace Kds.Core.Engine;

/// <summary>
/// 行可见性判定（三维：工序 × 档口 × 区域/桌台，PRD 03 §2.11.5 / 本卡 §4.2）。
/// </summary>
/// <remarks>
/// <para>
/// 判定式（逐字）：
/// <c>r 出现在 p 上 ⟺ Stage(r) ∈ 有效工序(p) ∧ 档口命中 ∧ 桌台范围命中</c>。
/// </para>
/// <para>
/// 三处空值语义各不同：档口屏未绑档口 = 永远无数据；综合屏未绑档口 = 不约束；
/// 桌台范围两列都空 = 全店（<b>并集</b>，不是交集）。
/// </para>
/// <para>过滤落在明细行、分组之前、0 查库（红线 1）。纯函数，不抛异常。</para>
/// </remarks>
public static class RowVisibility
{
    /// <summary>
    /// 判断明细行是否出现在该屏上。
    /// </summary>
    /// <param name="screen">屏的三维范围。</param>
    /// <param name="line">明细行的三个维度取值。</param>
    /// <returns>可见返回 <see langword="true"/>。</returns>
    public static bool IsVisible(in ScreenScope screen, in LineVisibilityInput line) =>
        Evaluate(screen, line).IsVisible;

    /// <summary>
    /// 判定并给出原因（正常被范围过滤掉不是错误，此时 <see cref="ErrorCode"/> 为 <see cref="ErrorCode.OK"/>）。
    /// </summary>
    /// <param name="screen">屏的三维范围。</param>
    /// <param name="line">明细行的三个维度取值。</param>
    /// <returns>可见性判定结果。</returns>
    public static VisibilityDecision Evaluate(in ScreenScope screen, in LineVisibilityInput line)
    {
        // ① 工序
        if (!screen.VisibleStages.Contains(line.CurrentStage))
        {
            return VisibilityDecision.NotVisible(ErrorCode.STAGE_NOT_VISIBLE);
        }

        // ② 档口
        var stationDecision = CheckStations(screen, line);
        if (!stationDecision.IsVisible)
        {
            return stationDecision;
        }

        // ③ 区域/桌台（并集）
        return CheckTableScope(screen, line);
    }

    /// <summary>区域名归一化：只去首尾空白；比较一律序数忽略大小写（v7.11）。</summary>
    /// <param name="area">原始区域名。</param>
    /// <returns>Trim 后的区域名；<see langword="null"/> 原样返回。</returns>
    public static string? NormalizeArea(string? area) => area?.Trim();

    private static VisibilityDecision CheckStations(in ScreenScope screen, in LineVisibilityInput line)
    {
        if (!screen.HasStationScope)
        {
            // 综合屏：档口维度不约束（与档口屏语义相反）；档口屏：永远无数据。
            return screen.Type == TerminalType.Composite
                ? VisibilityDecision.Visible
                : VisibilityDecision.NotVisible(ErrorCode.SCREEN_NO_STATION);
        }

        if (line.MatchedStationIds is not null)
        {
            foreach (var stationId in line.MatchedStationIds)
            {
                if (screen.StationIds.Contains(stationId))
                {
                    return VisibilityDecision.Visible;
                }
            }
        }

        return VisibilityDecision.NotVisible(ErrorCode.OK);
    }

    private static VisibilityDecision CheckTableScope(in ScreenScope screen, in LineVisibilityInput line)
    {
        if (!screen.HasTableScope)
        {
            // 两列都空 = 不限桌台（全店），外卖/自提（TableId = Guid.Empty）同样可见。
            return VisibilityDecision.Visible;
        }

        // 并集：桌台命中即可，不要求区域也命中。
        if (screen.TableIds is { Count: > 0 } tableIds && tableIds.Contains(line.TableId))
        {
            return VisibilityDecision.Visible;
        }

        if (screen.TableAreaIds is { Count: > 0 } tableAreas && line.AreaName is not null)
        {
            var area = NormalizeArea(line.AreaName);
            if (!string.IsNullOrEmpty(area))
            {
                foreach (var configured in tableAreas)
                {
                    if (string.Equals(NormalizeArea(configured), area, StringComparison.OrdinalIgnoreCase))
                    {
                        return VisibilityDecision.Visible;
                    }
                }
            }
        }

        return VisibilityDecision.NotVisible(ErrorCode.OK);
    }
}

/// <summary>
/// 行可见性判定入参：明细行在三个维度上的取值（全部来自 Master 内存投影，0 查库）。
/// </summary>
/// <param name="DetailId">明细行 <c>OrderDetail.Uid</c>。</param>
/// <param name="CurrentStage">当前工序。</param>
/// <param name="MatchedStationIds">反选命中档口集合（<see cref="StationMatcher.Match"/> 的结果）。</param>
/// <param name="TableId">明细行桌台；外卖/自提为 <see cref="Guid.Empty"/>（哨兵，不用 null）。</param>
/// <param name="AreaName">桌台区域名快照；无区域/外卖为 <see langword="null"/>。</param>
public readonly record struct LineVisibilityInput(
    Guid DetailId,
    Stage CurrentStage,
    IReadOnlySet<Guid> MatchedStationIds,
    Guid TableId,
    string? AreaName);

/// <summary>
/// 行可见性判定结果（策略返回结果而非抛异常，设计 §6.4 E3）。
/// </summary>
/// <param name="IsVisible">是否可见。</param>
/// <param name="ErrorCode">
/// 不可见的原因码：工序不可见 → <see cref="ErrorCode.STAGE_NOT_VISIBLE"/>；
/// 档口屏未绑档口 → <see cref="ErrorCode.SCREEN_NO_STATION"/>；
/// 仅被档口交集/桌台范围正常过滤 → <see cref="ErrorCode.OK"/>（不是错误）。
/// </param>
public readonly record struct VisibilityDecision(bool IsVisible, ErrorCode ErrorCode)
{
    /// <summary>可见。</summary>
    public static VisibilityDecision Visible => new(true, ErrorCode.OK);

    /// <summary>不可见。</summary>
    /// <param name="errorCode">原因码；正常范围过滤用 <see cref="ErrorCode.OK"/>。</param>
    /// <returns>判定结果。</returns>
    public static VisibilityDecision NotVisible(ErrorCode errorCode = ErrorCode.OK) => new(false, errorCode);
}
