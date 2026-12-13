using Kds.Core.Domain;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Kds.Workflow.Display;

namespace Kds.Workflow.Tests;

/// <summary>
/// 组装顺序用例的输入构造器（对应设计 §6.5「组装顺序（过滤→分组→MergeKey）」）。
/// 约定：除「变化项」外其余完全相同；默认走 Station 屏 + Cook 工序 + 命中 StationA 的常规可见路径。
/// </summary>
internal static class DisplayFixture
{
    public static readonly Guid StationA = Id(11);
    public static readonly Guid StationB = Id(12);

    public static readonly Guid TableA = Id(201);
    public static readonly Guid TableB = Id(202);

    public static readonly Guid OrderA = Guid.Parse("aaaaaaaa-0000-4000-8000-000000000001");
    public static readonly Guid OrderB = Guid.Parse("bbbbbbbb-0000-4000-8000-000000000002");

    private static readonly IReadOnlySet<Guid> NoIds = new HashSet<Guid>();

    private static readonly IReadOnlySet<string> NoAreas =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>稳定 Guid：00000000-0000-0000-0000-{n:D12}。</summary>
    public static Guid Id(int n) => Guid.Parse($"00000000-0000-0000-0000-{n:D12}");

    public static IReadOnlySet<Guid> Ids(params Guid[] items) => new HashSet<Guid>(items);

    public static IReadOnlySet<string> Areas(params string[] names) =>
        new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

    public static EffectiveStageSet Stages(params Stage[] stages) => EffectiveStageSet.Of(stages);

    /// <summary>屏三维范围；默认 Station 屏 + 全部工序 + 空档口（用例须显式给档口，见 V6）。</summary>
    public static ScreenScope Screen(
        TerminalType type = TerminalType.Station,
        EffectiveStageSet? stages = null,
        Guid[]? stationIds = null,
        Guid[]? tableIds = null,
        string[]? tableAreas = null) =>
        new(
            Id(900),
            type,
            stages ?? EffectiveStageSet.Full,
            stationIds is null ? NoIds : Ids(stationIds),
            tableIds is null ? NoIds : Ids(tableIds),
            tableAreas is null ? NoAreas : Areas(tableAreas));

    /// <summary>屏级 7 项合并条件；默认全开（能合就合）。</summary>
    public static MergeRule Rule(
        bool diffOrder = true,
        bool diffFlavor = true,
        bool dineInTakeaway = true,
        bool comboAndNormal = true,
        bool timeout = true,
        bool rush = true,
        bool hold = true) =>
        new(diffOrder, diffFlavor, dineInTakeaway, comboAndNormal, timeout, rush, hold);

    /// <summary>行快照；<paramref name="workflowStage"/> 缺省按工序推导（已完成视图显式传 Done/Cancelled）。</summary>
    public static LineSnapshot Line(
        Guid detailId,
        Guid orderId,
        Guid tableId,
        Stage stage,
        WorkflowStage? workflowStage = null,
        decimal qty = 1m,
        decimal completedQty = 0m,
        decimal cancelledQty = 0m,
        int lineNo = 1) =>
        new(
            DetailId: detailId,
            OrderId: orderId,
            TableId: tableId,
            LineNo: lineNo,
            Qty: qty,
            CompletedQty: completedQty,
            CancelledQty: cancelledQty,
            QtyStepSnapshot: 1m,
            WorkflowStage: workflowStage ?? ToWorkflowStage(stage),
            StageStatus: StageStatus.Waiting,
            StagePathSnapshot: "Prep>Cook>Expo",
            Version: 1,
            GiftQty: null,
            IsRush: false,
            IsRemind: false,
            IsHold: false,
            NotifyState: NotifyState.Fired,
            LastFireAt: null,
            ProducedAt: null,
            TotalTimeoutSeconds: 0,
            CurrentStationId: null);

    public static MergeKeyInput Merge(
        Guid detailId,
        Guid orderId,
        string name = "可乐",
        string? spec = null,
        string? taste = null,
        string? method = null,
        OrderType orderType = OrderType.DineIn,
        bool isComboItem = false,
        bool isTimeoutNow = false,
        bool isRushOrRemind = false,
        bool isHold = false,
        SaleMode saleMode = SaleMode.ByPiece,
        bool singlePortion = false) =>
        new(
            DetailId: detailId,
            MergeBaseName: name,
            Spec: spec,
            Taste: taste,
            Method: method,
            OrderId: orderId,
            OrderType: orderType,
            IsComboItem: isComboItem,
            IsTimeoutNow: isTimeoutNow,
            IsRushOrRemind: isRushOrRemind,
            IsHold: isHold,
            SaleMode: saleMode,
            SinglePortion: singlePortion);

    /// <summary>
    /// 组装输入行。<paramref name="matchedStations"/> 缺省 = 命中 <see cref="StationA"/>
    /// （Station 屏用例的常规可见路径）；要造不可见行传 <see cref="StationB"/>。
    /// </summary>
    public static DisplayRow Row(
        Guid detailId,
        Guid orderId,
        Guid tableId,
        Stage stage = Stage.Cook,
        string name = "可乐",
        string? spec = null,
        string? taste = null,
        string? method = null,
        decimal qty = 1m,
        decimal completedQty = 0m,
        decimal cancelledQty = 0m,
        WorkflowStage? workflowStage = null,
        Guid[]? matchedStations = null,
        string? area = null,
        SaleMode saleMode = SaleMode.ByPiece,
        OrderType orderType = OrderType.DineIn,
        bool isTimeoutNow = false) =>
        new(
            Line: Line(
                detailId,
                orderId,
                tableId,
                stage,
                workflowStage,
                qty,
                completedQty,
                cancelledQty),
            Merge: Merge(
                detailId,
                orderId,
                name,
                spec,
                taste,
                method,
                orderType: orderType,
                isTimeoutNow: isTimeoutNow,
                saleMode: saleMode),
            Stage: stage,
            MatchedStationIds: Ids(matchedStations ?? [StationA]),
            AreaName: area);

    public static DisplayAssemblyRequest Request(
        ScreenScope screen,
        DisplayViewMode view,
        IReadOnlyList<DisplayRow>? rows,
        bool singlePortion = false,
        MergeRule? baseRule = null,
        MergeRuleByStage? stageOverrides = null,
        DisplayRowsetKind kind = DisplayRowsetKind.Pending) =>
        new(screen, view, rows)
        {
            SinglePortion = singlePortion,
            BaseRule = baseRule ?? MergeRule.AllOn,
            StageOverrides = stageOverrides,
            Kind = kind,
        };

    /// <summary>Cook 单工序档口屏（Station + 可见 {Cook} + 绑定 StationA）。</summary>
    public static ScreenScope CookScreen(Guid[]? tableIds = null, string[]? tableAreas = null) =>
        Screen(
            TerminalType.Station,
            Stages(Stage.Cook),
            stationIds: [StationA],
            tableIds: tableIds,
            tableAreas: tableAreas);

    private static WorkflowStage ToWorkflowStage(Stage stage) => stage switch
    {
        Stage.Prep => WorkflowStage.Prep,
        Stage.Cook => WorkflowStage.Cook,
        Stage.Expo => WorkflowStage.Expo,
        _ => WorkflowStage.Cook,
    };
}
