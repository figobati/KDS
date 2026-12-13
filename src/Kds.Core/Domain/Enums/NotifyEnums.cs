namespace Kds.Core.Domain.Enums;

/// <summary>通知单状态号段（设计 §2.1.6 / PRD 03 §2.16.1）：10 间隔，只增不改。</summary>
public enum NotifyState
{
    /// <summary>未知（POS 未给）。</summary>
    Unknown = 0,

    /// <summary>已下单。</summary>
    Placed = 10,

    /// <summary>已起菜。</summary>
    Fired = 20,

    /// <summary>等叫。</summary>
    Held = 30,

    /// <summary>已出品。</summary>
    Produced = 40,

    /// <summary>已退菜。</summary>
    Cancelled = 50,

    /// <summary>已报损。</summary>
    Voided = 60,

    /// <summary>已清理。</summary>
    Closed = 70,
}

/// <summary>通知单标记位（设计 §2.1.6）：与状态正交。</summary>
[Flags]
public enum NotifyFlags
{
    /// <summary>无标记。</summary>
    None = 0,

    /// <summary>催菜。</summary>
    Remind = 1,

    /// <summary>加急。</summary>
    Rush = 2,

    /// <summary>赠菜。</summary>
    Gift = 4,

    /// <summary>预订。</summary>
    Booked = 8,
}

/// <summary>报损原因号段（设计 §2.1.6）：10 间隔，只增不改。</summary>
public enum VoidReasonCode
{
    /// <summary>未指定。</summary>
    Unspecified = 0,

    /// <summary>上错菜。</summary>
    WrongDish = 10,

    /// <summary>客人不要了。</summary>
    CustomerReject = 20,

    /// <summary>太慢。</summary>
    TooLate = 30,

    /// <summary>打翻 / 掉落。</summary>
    Dropped = 40,

    /// <summary>品质问题。</summary>
    QualityIssue = 50,

    /// <summary>客人已走。</summary>
    GuestLeft = 60,

    /// <summary>操作失误。</summary>
    OperatorError = 70,

    /// <summary>其它。</summary>
    Other = 99,
}
