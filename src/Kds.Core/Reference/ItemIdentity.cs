namespace Kds.Core.Reference;

/// <summary>
/// 品项身份：档口反选判定只需要"品项 Uid + 品类 Uid"二元组（07 §9.10 内存投影）。
/// </summary>
/// <param name="ItemId">品项 <c>DishItem.Uid</c>。</param>
/// <param name="DishTypeId">品类 <c>DishType.Uid</c>；临时菜 / 无类型品项为 <see cref="Guid.Empty"/>。</param>
public readonly record struct ItemIdentity(Guid ItemId, Guid DishTypeId);
