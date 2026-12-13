using Kds.Core.Domain.Enums;
using Kds.Core.Reference;

namespace Kds.Core.Engine;

/// <summary>
/// 档口反选判定（D1，唯一口径）。
/// </summary>
/// <remarks>
/// <para>判定式：<c>(类型命中 AND NOT 黑名单) OR (类型未命中 AND 白名单)</c>，黑名单优先。</para>
/// <para>
/// 最易跑偏两点，测试必须锁死：
/// ① 同时进黑白名单时 → 不归属（黑名单优先）；
/// ② 类型**未**命中时黑名单根本不参与判定，此时品项若在白名单里 → 归属。
/// </para>
/// <para>纯内存判定，0 次 IO（设计 §6.4 E1）；不抛异常，未命中即返回空/未解析结果。</para>
/// </remarks>
public static class StationMatcher
{
    /// <summary>
    /// 判断品项是否归属该档口。
    /// </summary>
    /// <param name="rule">档口反选规则（三列空集 = 空集，不是"全部"）。</param>
    /// <param name="item">品项身份（Uid + 品类 Uid）。</param>
    /// <returns>归属返回 <see langword="true"/>。</returns>
    public static bool BelongsTo(in StationRule rule, in ItemIdentity item)
    {
        var typeIncluded = rule.IncludeTypeIds is not null && rule.IncludeTypeIds.Contains(item.DishTypeId);
        var itemExcluded = rule.ExcludeItemIds is not null && rule.ExcludeItemIds.Contains(item.ItemId);
        var itemIncluded = rule.IncludeItemIds is not null && rule.IncludeItemIds.Contains(item.ItemId);

        return (typeIncluded && !itemExcluded) || (!typeIncluded && itemIncluded);
    }

    /// <summary>
    /// 所有命中档口，按 (SortOrder, StationId) 升序稳定返回。
    /// </summary>
    /// <param name="enabledStations">候选档口（停用档口会被跳过，传 <see langword="null"/> 视为空）。</param>
    /// <param name="item">品项身份。</param>
    /// <returns>命中档口列表；无命中返回空列表（不抛异常）。</returns>
    public static IReadOnlyList<StationRule> Match(IEnumerable<StationRule>? enabledStations, in ItemIdentity item)
    {
        if (enabledStations is null)
        {
            return [];
        }

        // in 参数不能进 lambda，先拷到本地（ItemIdentity 是两个 Guid 的值类型，拷贝零成本）
        var identity = item;

        return enabledStations
            .Where(station => station.IsEnabled && BelongsTo(station, identity))
            .OrderBy(station => station.SortOrder)
            .ThenBy(station => station.StationId)
            .ToArray();
    }

    /// <summary>
    /// 当前阶段主档口 = 命中集合中"本工序有屏承接"的第一个（SortOrder 最小）。
    /// </summary>
    /// <param name="matched"><see cref="Match"/> 的结果（乱序传入也会按 (SortOrder, StationId) 重排）。</param>
    /// <param name="stage">当前工序。</param>
    /// <param name="served">拓扑探针；<see langword="null"/> 视为"无屏承接"。</param>
    /// <returns>
    /// 命中 0 档口 → <see cref="ErrorCode.StageNoStation"/>（禁止静默当完成）；
    /// 有命中档口但本工序无屏承接 → 工序跳过（<see cref="ErrorCode.Ok"/> + 原因 <c>NoServedScreen</c>）。
    /// </returns>
    public static StationResolution ResolveCurrentStation(
        IReadOnlyList<StationRule>? matched,
        Stage stage,
        IServedStageProbe? served)
    {
        if (matched is null || matched.Count == 0)
        {
            return StationResolution.Unresolved(ErrorCode.StageNoStation, StationResolution.NoMatchedStation);
        }

        if (served is null)
        {
            return StationResolution.Unresolved(ErrorCode.Ok, StationResolution.NoServedScreen);
        }

        foreach (var rule in matched.OrderBy(r => r.SortOrder).ThenBy(r => r.StationId))
        {
            if (rule.IsEnabled && served.IsServed(rule.StationId, stage))
            {
                return StationResolution.Resolved(rule.StationId);
            }
        }

        return StationResolution.Unresolved(ErrorCode.Ok, StationResolution.NoServedScreen);
    }

    /// <summary>
    /// 契约薄包装（设计 §4.1 原签名）：只要主档口 Id，<see langword="null"/> = 该工序跳过。
    /// </summary>
    /// <param name="matched"><see cref="Match"/> 的结果。</param>
    /// <param name="stage">当前工序。</param>
    /// <param name="served">拓扑探针。</param>
    /// <returns>主档口 Uid；无档口承接返回 <see langword="null"/>。</returns>
    public static Guid? ResolveStationId(
        IReadOnlyList<StationRule>? matched,
        Stage stage,
        IServedStageProbe? served) =>
        ResolveCurrentStation(matched, stage, served).StationId;
}

/// <summary>
/// 当前主档口解析结果（策略返回结果而非抛异常，设计 §6.4 E3）。
/// </summary>
/// <param name="StationId">主档口；<see langword="null"/> = 无档口承接，该工序跳过。</param>
/// <param name="ErrorCode">业务错误码；仅有 0 命中档口时是 <see cref="Kds.Core.Domain.Enums.ErrorCode.StageNoStation"/>。</param>
/// <param name="Reason">机器可读补充原因（<c>NoMatchedStation</c> / <c>NoServedScreen</c>）。</param>
public readonly record struct StationResolution(Guid? StationId, ErrorCode ErrorCode, string? Reason = null)
{
    /// <summary>0 命中档口：品项全程无屏（配置错误，自检 <c>StageNoStation</c>）。</summary>
    public const string NoMatchedStation = "NoMatchedStation";

    /// <summary>有命中档口，但本工序没有任何屏承接（该工序跳过，自检 <c>ROLE_NO_SCREEN</c>）。</summary>
    public const string NoServedScreen = "NoServedScreen";

    /// <summary>是否解析出主档口。</summary>
    public bool IsResolved => StationId.HasValue;

    /// <summary>构造已解析结果。</summary>
    /// <param name="stationId">主档口。</param>
    /// <returns>解析结果。</returns>
    public static StationResolution Resolved(Guid stationId) => new(stationId, ErrorCode.Ok);

    /// <summary>构造未解析结果。</summary>
    /// <param name="errorCode">业务错误码。</param>
    /// <param name="reason">机器可读原因。</param>
    /// <returns>未解析结果。</returns>
    public static StationResolution Unresolved(ErrorCode errorCode, string? reason = null) =>
        new(null, errorCode, reason);
}
