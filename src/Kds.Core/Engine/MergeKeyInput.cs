using Kds.Core.Domain.Enums;

namespace Kds.Core.Engine;

/// <summary>
/// 归集输入（设计文档 §3.1）：一行（POS 一个 <c>LineNo</c>）参与归集所需的全部字段。
/// 全部由调用方传入内存现成值，策略内**零 IO、零配置读取**。
/// </summary>
/// <param name="DetailId">明细行主键（称重菜 / 拆单份时的唯一键来源）。</param>
/// <param name="MergeBaseName">主语言名，已由 <see cref="MergeBaseNameResolver"/> 解析（不是屏语言）。</param>
/// <param name="Spec">规格（恒参与归集，不可配）。</param>
/// <param name="Taste">口味。</param>
/// <param name="Method">做法。</param>
/// <param name="OrderId">订单主键。</param>
/// <param name="OrderType">订单类型（堂食 / 外卖 / 自提）。</param>
/// <param name="IsComboItem">是否套餐子项。</param>
/// <param name="IsTimeoutNow">实时超时判定结果（<see cref="TimeoutPolicy"/>，不是落库位 <c>IsTimeout</c>）。</param>
/// <param name="IsRushOrRemind">催菜 ∨ 叫菜（PRD 的 <c>#IsRushOrRemind</c>；M12 最容易漏叫菜）。</param>
/// <param name="IsHold">是否等叫。</param>
/// <param name="SaleMode">销售方式；称重菜恒不合并。</param>
/// <param name="SinglePortion">屏端「拆成单份」开关；开启即一行一卡。</param>
public readonly record struct MergeKeyInput(
    Guid DetailId,
    string MergeBaseName,
    string? Spec,
    string? Taste,
    string? Method,
    Guid OrderId,
    OrderType OrderType,
    bool IsComboItem,
    bool IsTimeoutNow,
    bool IsRushOrRemind,
    bool IsHold,
    SaleMode SaleMode,
    bool SinglePortion);
