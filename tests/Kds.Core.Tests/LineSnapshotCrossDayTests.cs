using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 归档/营业日/日志-卡 8（设计 <c>docs/Design/archive-businessday-logs.md</c> §9.7 / B42）：
/// <see cref="LineSnapshot"/> 尾部加 <c>IsCrossDay</c>/<c>CrossDayDays</c>，带默认值，既有构造零改动。
/// </summary>
public sealed class LineSnapshotCrossDayTests
{
    private static readonly Guid DetailId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid OrderId = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid TableId = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void Legacy_positional_construction_still_compiles_and_defaults_cross_day_to_false_and_zero()
    {
        // 既有 21 参构造（不传新字段）：必须仍能编译，且两个新字段取默认值
        var line = new LineSnapshot(
            DetailId, OrderId, TableId, 1, 3m, 0m, 0m, 1m,
            WorkflowStage.Prep, StageStatus.Waiting, "Prep,Cook,Expo", 1,
            null, false, false, false, NotifyState.Placed, Now.AddMinutes(-5), null, 900, null);

        Assert.False(line.IsCrossDay);
        Assert.Equal(0, line.CrossDayDays);
    }

    [Fact]
    public void Cross_day_fields_are_settable_by_named_arguments()
    {
        var line = new LineSnapshot(
            DetailId: DetailId,
            OrderId: OrderId,
            TableId: TableId,
            LineNo: 1,
            Qty: 3m,
            CompletedQty: 0m,
            CancelledQty: 0m,
            QtyStepSnapshot: 1m,
            WorkflowStage: WorkflowStage.Prep,
            StageStatus: StageStatus.Waiting,
            StagePathSnapshot: "Prep,Cook,Expo",
            Version: 1,
            GiftQty: null,
            IsRush: false,
            IsRemind: false,
            IsHold: false,
            NotifyState: NotifyState.Placed,
            LastFireAt: Now.AddMinutes(-5),
            ProducedAt: null,
            TotalTimeoutSeconds: 900,
            CurrentStationId: null,
            IsCrossDay: true,
            CrossDayDays: 2);

        Assert.True(line.IsCrossDay);
        Assert.Equal(2, line.CrossDayDays);
        // 派生量不受新字段影响
        Assert.Equal(3m, line.RemainingQty);
        Assert.False(line.IsTerminal);
    }

    [Fact]
    public void Cross_day_fields_are_tail_positional_parameters()
    {
        var line = new LineSnapshot(
            DetailId, OrderId, TableId, 1, 3m, 0m, 0m, 1m,
            WorkflowStage.Cook, StageStatus.Waiting, "Prep,Cook,Expo", 1,
            null, false, false, false, NotifyState.Placed, Now.AddMinutes(-5), null, 900, null,
            true, 3);

        Assert.True(line.IsCrossDay);
        Assert.Equal(3, line.CrossDayDays);
    }

    [Fact]
    public void Default_valued_LineSnapshot_has_equal_records()
    {
        var legacy = new LineSnapshot(
            DetailId, OrderId, TableId, 1, 3m, 0m, 0m, 1m,
            WorkflowStage.Prep, StageStatus.Waiting, "Prep,Cook,Expo", 1,
            null, false, false, false, NotifyState.Placed, Now.AddMinutes(-5), null, 900, null);
        var explicitDefaults = legacy with { IsCrossDay = false, CrossDayDays = 0 };

        Assert.Equal(legacy, explicitDefaults);
        Assert.Equal(0, (int)default(LineSnapshot).CrossDayDays);
    }
}
