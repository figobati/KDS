using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;

namespace Kds.Core.Tests;

/// <summary>
/// 状态机用例共用样本。时间一律写死，符合「Core 零 IO、由调用方传 now」铁律（设计 §0.4）。
/// </summary>
internal static class TestData
{
    /// <summary>参与档口匹配的唯一档口（多数用例只关心「有没有屏」，不关心是哪块）。</summary>
    public static readonly Guid Station1 = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public static readonly Guid Terminal1 = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public static readonly Guid Detail1 = Guid.Parse("33333333-3333-3333-3333-333333333333");

    public static readonly Guid Order1 = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public static readonly Guid Table1 = Guid.Parse("55555555-5555-5555-5555-555555555555");

    /// <summary>固定「现在」= 2026-12-13 12:00:00 +08:00。</summary>
    public static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.FromHours(8));

    public static IReadOnlySet<Guid> MatchedStations => new HashSet<Guid> { Station1 };

    public static LineSnapshot Line(
        WorkflowStage stage = WorkflowStage.Pending,
        StageStatus status = StageStatus.Waiting,
        int version = 1,
        decimal qty = 3m,
        decimal completedQty = 0m,
        decimal cancelledQty = 0m,
        DateTimeOffset? producedAt = null,
        Guid? currentStationId = null)
        => new(
            DetailId: Detail1,
            OrderId: Order1,
            TableId: Table1,
            LineNo: 1,
            Qty: qty,
            CompletedQty: completedQty,
            CancelledQty: cancelledQty,
            QtyStepSnapshot: 1m,
            WorkflowStage: stage,
            StageStatus: status,
            StagePathSnapshot: "Prep,Cook,Expo",
            Version: version,
            GiftQty: null,
            IsRush: false,
            IsRemind: false,
            IsHold: false,
            NotifyState: NotifyState.Placed,
            LastFireAt: Now.AddMinutes(-5),
            ProducedAt: producedAt,
            TotalTimeoutSeconds: 900,
            CurrentStationId: currentStationId);

    public static OperationSnapshot Operation(
        WorkflowStage? fromStage = WorkflowStage.Prep,
        WorkflowStage? toStage = WorkflowStage.Cook,
        DateTimeOffset? occurredAt = null,
        DateTimeOffset? revertedAt = null,
        Guid? terminalId = null,
        string? operatorName = "张师傅",
        int? versionAt = 1)
        => new(
            Uid: Guid.Parse("66666666-6666-6666-6666-666666666666"),
            DetailId: Detail1,
            TerminalId: terminalId ?? Terminal1,
            OperatorName: operatorName,
            FromStage: fromStage,
            ToStage: toStage,
            FromStatus: StageStatus.Waiting,
            ToStatus: StageStatus.Completed,
            Qty: 3m,
            VersionAt: versionAt,
            OccurredAt: occurredAt ?? Now.AddSeconds(-30),
            RevertedAt: revertedAt,
            RedoOfOperationUid: null);

    public static UndoCommand Command(
        int expectedVersion = 1,
        Guid? terminalId = null,
        string? operatorName = "张师傅",
        DateTimeOffset? occurredAt = null)
        => new(
            OperationUid: Guid.Parse("66666666-6666-6666-6666-666666666666"),
            TerminalId: terminalId ?? Terminal1,
            OperatorName: operatorName,
            ExpectedVersion: expectedVersion,
            ClientEventId: Guid.Parse("77777777-7777-7777-7777-777777777777"),
            OccurredAt: occurredAt ?? Now);

    public static UndoOptions Options(
        bool enableUndo = true,
        int undoWindowSeconds = 120,
        UndoScope scope = UndoScope.PerDetail,
        bool requireSameOperator = true)
        => new(enableUndo, undoWindowSeconds, scope, requireSameOperator, PrintVoidSlip: false);

    /// <summary>
    /// 档口承接探针：<c>Serve(Cook, Expo)</c> = 该档口同时承接 Cook / Expo 两站。
    /// </summary>
    public sealed class StageProbe : IServedStageProbe
    {
        private readonly Dictionary<Stage, HashSet<Guid>> _served = [];

        public StageProbe Serve(params Stage[] stages) => Serve(Station1, stages);

        public StageProbe Serve(Guid stationId, params Stage[] stages)
        {
            foreach (var stage in stages)
            {
                if (!_served.TryGetValue(stage, out var stations))
                {
                    stations = [];
                    _served[stage] = stations;
                }

                stations.Add(stationId);
            }

            return this;
        }

        public bool IsServed(Guid stationId, Stage stage)
            => _served.TryGetValue(stage, out var stations) && stations.Contains(stationId);
    }
}
