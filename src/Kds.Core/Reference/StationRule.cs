using System.Collections.Frozen;

namespace Kds.Core.Reference;

/// <summary>
/// 档口反选规则（07 §9.10 内存投影，只读参考快照）。
/// </summary>
/// <remarks>
/// 三列都是"空集 = 空集"，**不是**"空 = 全部"（v7.7 起档口无 <c>Role</c>，只回答"显示哪些品项"）。
/// 判定口径全部在 <see cref="Engine.StationMatcher"/>，本类型只承载数据。
/// </remarks>
/// <param name="StationId">档口 <c>Station.Uid</c>。</param>
/// <param name="SortOrder">排序序号，越小越先承接（同序号按 <see cref="StationId"/> 稳定排序）。</param>
/// <param name="IncludeTypeIds">类型白名单：按品类整类纳入。</param>
/// <param name="ExcludeItemIds">品项黑名单：从"类型命中"分支里剔除单个品项。</param>
/// <param name="IncludeItemIds">品项白名单：跨类型单独追加单个品项。</param>
/// <param name="IsEnabled">档口是否启用（停用档口不参与路由）。</param>
public readonly record struct StationRule(
    Guid StationId,
    int SortOrder,
    IReadOnlySet<Guid> IncludeTypeIds,
    IReadOnlySet<Guid> ExcludeItemIds,
    IReadOnlySet<Guid> IncludeItemIds,
    bool IsEnabled)
{
    private static readonly IReadOnlySet<Guid> NoIds = FrozenSet<Guid>.Empty;

    /// <summary>投影构造器：三列允许传 <see langword="null"/>（等价空集），供 Master 配置投影使用。</summary>
    /// <param name="stationId">档口 <c>Station.Uid</c>。</param>
    /// <param name="sortOrder">排序序号。</param>
    /// <param name="includeTypeIds">类型白名单。</param>
    /// <param name="excludeItemIds">品项黑名单。</param>
    /// <param name="includeItemIds">品项白名单。</param>
    /// <param name="isEnabled">是否启用。</param>
    /// <returns>投影后的档口规则。</returns>
    public static StationRule Create(
        Guid stationId,
        int sortOrder = 0,
        IEnumerable<Guid>? includeTypeIds = null,
        IEnumerable<Guid>? excludeItemIds = null,
        IEnumerable<Guid>? includeItemIds = null,
        bool isEnabled = true) =>
        new(
            stationId,
            sortOrder,
            ToSet(includeTypeIds),
            ToSet(excludeItemIds),
            ToSet(includeItemIds),
            isEnabled);

    private static IReadOnlySet<Guid> ToSet(IEnumerable<Guid>? ids) =>
        ids is null ? NoIds : ids as IReadOnlySet<Guid> ?? new HashSet<Guid>(ids);
}
