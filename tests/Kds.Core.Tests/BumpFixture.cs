using Kds.Core;
using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Ports;
using Kds.Core.Reference;

namespace Kds.Core.Tests;

/// <summary>
/// 划单 / 撤单用例的输入构造器（设计 §5.1）。
/// </summary>
/// <remarks>
/// 复用 <see cref="TestData"/> 的固定 Guid 与 <c>LineSnapshot</c> 默认值，只覆盖「本用例要变的列」，
/// 其余列保持完全一致；时间一律写死，符合「Core 零 IO、由调用方传 now」铁律（设计 §6.4 E1）。
/// </remarks>
internal static class BumpFixture
{
    /// <summary>固定「现在」。</summary>
    public static readonly DateTimeOffset Now = TestData.Now;

    /// <summary>幂等键默认值。</summary>
    public static readonly Guid ClientEvent = Guid.Parse("88888888-8888-8888-8888-888888888888");

    /// <summary>划单命令。</summary>
    public static BumpCommand Command(
        Stage? stage = Stage.Prep,
        decimal qty = 3m,
        int expectedVersion = 1,
        Guid? terminalId = null,
        string? operatorName = "张师傅",
        Guid? clientEventId = null)
        => new(
            DetailId: TestData.Detail1,
            Stage: stage,
            Qty: qty,
            ExpectedVersion: expectedVersion,
            TerminalId: terminalId ?? TestData.Terminal1,
            OperatorName: operatorName,
            ClientEventId: clientEventId ?? ClientEvent,
            OccurredAt: Now);

    /// <summary>行快照（默认 Prep 工序、待处理、3 份、步长 1、版本 1）。</summary>
    public static LineSnapshot Line(
        WorkflowStage stage = WorkflowStage.Prep,
        StageStatus status = StageStatus.Waiting,
        decimal qty = 3m,
        decimal completedQty = 0m,
        decimal cancelledQty = 0m,
        decimal qtyStep = 1m,
        int version = 1,
        DateTimeOffset? producedAt = null,
        DateTimeOffset? lastFireAt = null,
        int totalTimeoutSeconds = 900)
        => TestData.Line(stage, status, version, qty, completedQty, cancelledQty, producedAt) with
        {
            QtyStepSnapshot = qtyStep,
            LastFireAt = lastFireAt ?? Now.AddMinutes(-5),
            TotalTimeoutSeconds = totalTimeoutSeconds,
        };

    /// <summary>划单上下文（默认三态、档口屏可操作、全部工序可见、三站都有屏承接）。</summary>
    public static BumpContext Context(
        bool enableOperate = true,
        bool enableWorkflowState = true,
        SaleMode saleMode = SaleMode.ByPiece,
        EffectiveStageSet? visibleStages = null,
        string stagePath = "Prep,Cook,Expo",
        IServedStageProbe? served = null,
        Guid[]? matchedStationIds = null,
        DateTimeOffset? now = null,
        IReadOnlySet<Guid>? processedClientEventIds = null,
        DateTimeOffset? orderCreateTime = null)
        => new()
        {
            EnableOperate = enableOperate,
            EnableWorkflowState = enableWorkflowState,
            FlowMode = FlowMode.Auto,
            VisibleStages = visibleStages ?? EffectiveStageSet.Full,
            Path = StagePathParser.Normalize(stagePath),
            MatchedStationIds = matchedStationIds is null
                ? TestData.MatchedStations
                : new HashSet<Guid>(matchedStationIds),
            Served = served ?? AllServed(),
            SaleMode = saleMode,
            OrderCreateTime = orderCreateTime,
            Now = now ?? Now,
            ProcessedClientEventIds = processedClientEventIds,
        };

    /// <summary>三个工序都有屏承接的探针。</summary>
    public static TestData.StageProbe AllServed() => Serving(Stage.Prep, Stage.Cook, Stage.Expo);

    /// <summary>只有给定工序有屏承接的探针。</summary>
    public static TestData.StageProbe Serving(params Stage[] stages) => new TestData.StageProbe().Serve(stages);

    /// <summary>批量划单条目。</summary>
    public static BatchItem Item(decimal qty = 3m, int expectedVersion = 1, Guid? detailId = null)
        => new(detailId ?? TestData.Detail1, qty, expectedVersion);

    /// <summary>批量划单的一行（条目 + 行快照 + 上下文）。</summary>
    public static BatchLine BatchLine(BatchItem item, LineSnapshot line, BumpContext? context = null)
        => new(item, line, context ?? Context());

    /// <summary>整卡划单命令。</summary>
    public static BatchBumpCommand BatchCommand(
        BumpScope scope = BumpScope.Card,
        string? cardKey = "44444444-4444-4444-4444-444444444444:55555555-5555-5555-5555-555555555555",
        IReadOnlyList<BatchItem>? items = null,
        Stage? stage = Stage.Prep,
        Guid? clientEventId = null)
        => new(
            Scope: scope,
            CardKey: cardKey,
            Items: items ?? [],
            Stage: stage,
            TerminalId: TestData.Terminal1,
            OperatorName: "张师傅",
            ClientEventId: clientEventId ?? ClientEvent,
            OccurredAt: Now);
}
