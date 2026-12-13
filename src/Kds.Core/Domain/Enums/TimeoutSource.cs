namespace Kds.Core.Domain.Enums;

/// <summary>
/// 超时阈值的来源（设计文档 §3.6 / 05 §4.4.2 三级追溯：菜品 → 类别 → 门店）。
/// 号段按「回退层级」排列，越大越靠近品项。
/// </summary>
public enum TimeoutSource
{
    /// <summary>门店默认（最终兜底，必填）。</summary>
    Store = 0,

    /// <summary>类别默认（<c>DishType.DefaultTotalTimeoutSeconds</c>）。</summary>
    Type = 1,

    /// <summary>菜品特例（<c>DishItem.TotalTimeoutSeconds</c>）。</summary>
    Item = 2,
}
