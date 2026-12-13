namespace Kds.Core.Domain.Enums;

/// <summary>订单类型（设计文档 §2.1.6；以 <c>schema/common.schema.json</c> 为准）。</summary>
public enum OrderType
{
    /// <summary>堂食。</summary>
    DineIn = 0,

    /// <summary>外卖。</summary>
    Takeaway = 1,

    /// <summary>自提。</summary>
    Pickup = 2,
}

/// <summary>销售方式（设计文档 §2.1.6）：称重菜恒不参与归集（05 §4.5.1）。</summary>
public enum SaleMode
{
    /// <summary>按份。</summary>
    ByPiece = 0,

    /// <summary>按重量。</summary>
    ByWeight = 1,
}
