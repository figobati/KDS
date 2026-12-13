namespace Kds.Core.Domain.Enums;

/// <summary>
/// 通知状态号段（设计文档 §2.1.6）：10 间隔、**只增不改**，禁止存 int 以外的自定义值。
/// </summary>
public enum NotifyState
{
    /// <summary>未知。</summary>
    Unknown = 0,

    /// <summary>已下单（未起菜）。</summary>
    Placed = 10,

    /// <summary>已起菜（计时起点）。</summary>
    Fired = 20,

    /// <summary>等叫（已用时长归 0，05 §4.4.1）。</summary>
    Held = 30,

    /// <summary>制作完成（超时定格）。</summary>
    Produced = 40,

    /// <summary>已退菜。</summary>
    Cancelled = 50,

    /// <summary>已报损。</summary>
    Voided = 60,

    /// <summary>已清理。</summary>
    Closed = 70,
}
