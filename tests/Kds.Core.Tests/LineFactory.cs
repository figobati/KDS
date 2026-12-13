using Kds.Core.Domain.Enums;
using Kds.Core.Engine;

namespace Kds.Core.Tests;

/// <summary>
/// MergeKey / TimeoutPolicy 用例的输入构造器。
/// 约定（设计文档 §3.5）：除「变化列」外其余完全相同。
/// </summary>
internal static class LineFactory
{
    public static readonly Guid OrderA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    public static readonly Guid OrderB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    public static readonly Guid DetailA = Guid.Parse("dddddddd-0000-4000-8000-00000000000a");
    public static readonly Guid DetailB = Guid.Parse("eeeeeeee-0000-4000-8000-00000000000b");

    /// <summary>标准行：名「可乐」、无规格/口味/做法、Order A、堂食、非套餐、未超时、未催、未等叫、按份。</summary>
    public static MergeKeyInput Create(
        string? mergeBaseName = "可乐",
        string? spec = null,
        string? taste = null,
        string? method = null,
        Guid? orderId = null,
        OrderType orderType = OrderType.DineIn,
        bool isComboItem = false,
        bool isTimeoutNow = false,
        bool isRushOrRemind = false,
        bool isHold = false,
        SaleMode saleMode = SaleMode.ByPiece,
        bool singlePortion = false,
        Guid? detailId = null)
        => new(
            DetailId: detailId ?? DetailA,
            MergeBaseName: mergeBaseName ?? string.Empty,
            Spec: spec,
            Taste: taste,
            Method: method,
            OrderId: orderId ?? OrderA,
            OrderType: orderType,
            IsComboItem: isComboItem,
            IsTimeoutNow: isTimeoutNow,
            IsRushOrRemind: isRushOrRemind,
            IsHold: isHold,
            SaleMode: saleMode,
            SinglePortion: singlePortion);

    public static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.FromHours(8));

    public static LineTimeoutInput Timeout(
        DateTimeOffset? lastFireAt,
        DateTimeOffset? producedAt = null,
        int? producedSeconds = null,
        bool isHold = false,
        WorkflowStage stage = WorkflowStage.Prep,
        NotifyState notifyState = NotifyState.Fired,
        bool treatPlacedAsFired = false,
        DateTimeOffset? orderCreateTime = null)
        => new(
            DetailId: DetailA,
            LastFireAt: lastFireAt,
            OrderCreateTime: orderCreateTime ?? Now.AddHours(-1),
            ProducedAt: producedAt,
            ProducedSeconds: producedSeconds,
            IsHold: isHold,
            Stage: stage,
            NotifyState: notifyState,
            TreatPlacedAsFired: treatPlacedAsFired);
}
