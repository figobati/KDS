namespace Kds.Core.Domain.Enums;

/// <summary>流转模式（设计 §2.1.6）。V1 只实现 <see cref="Auto"/>；读到 <see cref="Manual"/> 按 Auto 运行并告警（S15）。</summary>
public enum FlowMode
{
    /// <summary>自动流转（V1）。</summary>
    Auto = 0,

    /// <summary>手动流转（V2）。</summary>
    Manual = 1,
}

/// <summary>终端类型（设计 §2.1.6）：单工序档口屏 / 复合屏。</summary>
public enum TerminalType
{
    /// <summary>单工序档口。</summary>
    Station = 0,

    /// <summary>复合屏（多档口 / 多工序）。</summary>
    Composite = 1,
}

/// <summary>订单类型（设计 §2.1.6 / §7 待裁决 1：以 schema/common.schema.json 为准）。</summary>
public enum OrderType
{
    /// <summary>堂食。</summary>
    DineIn = 0,

    /// <summary>外带。</summary>
    Takeaway = 1,

    /// <summary>自提。</summary>
    Pickup = 2,
}

/// <summary>售卖方式（设计 §2.1.6）：按份 / 称重。</summary>
public enum SaleMode
{
    /// <summary>按份。</summary>
    ByPiece = 0,

    /// <summary>称重。</summary>
    ByWeight = 1,
}

/// <summary>餐段（设计 §2.1.6 / PRD 03 §2.13.3）。</summary>
public enum MealPeriod
{
    /// <summary>早餐。</summary>
    Breakfast = 0,

    /// <summary>午餐。</summary>
    Lunch = 1,

    /// <summary>晚餐。</summary>
    Dinner = 2,

    /// <summary>夜宵。</summary>
    LateNight = 3,

    /// <summary>非营业时段。</summary>
    Closed = 4,
}

/// <summary>撤销范围（设计 §2.1.6 / §5.5）。</summary>
public enum UndoScope
{
    /// <summary>按明细撤销（可撤该行任意未越过的操作）。</summary>
    PerDetail = 0,

    /// <summary>只能撤本屏最后一条操作。</summary>
    LastActionOnly = 1,
}

/// <summary>订单状态（设计 §2.1.6）。</summary>
public enum OrderStatus
{
    /// <summary>正常。</summary>
    Normal = 0,

    /// <summary>部分退菜。</summary>
    PartlyCancelled = 1,

    /// <summary>整单退菜。</summary>
    AllCancelled = 2,

    /// <summary>已归档。</summary>
    Archived = 3,
}
