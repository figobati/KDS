using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// §4.3 V1–V7、V11：行可见性三维（工序 × 档口 × 区域/桌台）。
/// 判定式（03 §2.11.5 / 本卡 §4.2）：
///   ① Stage ∈ 有效可见工序
///   ② 综合屏且未绑档口 → 不约束；否则 MatchedStationIds ∩ StationIds ≠ ∅
///   ③ 桌台范围两列都空 → 不限；否则 TableId ∈ TableIds 或 AreaName ∈ TableAreaIds（**并集**）
/// </summary>
public sealed class RowVisibilityTests
{
    private static readonly Guid StationA = Fixture.Id(11);
    private static readonly Guid StationB = Fixture.Id(12);
    private static readonly Guid TableA = Fixture.Id(201);
    private static readonly Guid TableB = Fixture.Id(202);

    private static ScreenScope StationScreen(
        Guid[]? stationIds = null,
        Guid[]? tableIds = null,
        string[]? tableAreas = null,
        EffectiveStageSet? stages = null) =>
        Fixture.Screen(
            TerminalType.Station,
            stages ?? EffectiveStageSet.Full,
            Fixture.Ids(stationIds ?? [StationA]),
            tableIds is null ? null : Fixture.Ids(tableIds),
            tableAreas is null ? null : Fixture.Areas(tableAreas));

    [Fact]
    public void V1_NoTableScope_AnyTableVisible()
    {
        // V1：TableIds 空 + TableAreaIds 空 = 不限（全店）
        var screen = StationScreen();

        Assert.True(
            RowVisibility.IsVisible(screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableA)),
            "V1 范围两列全空 → 任意桌可见");
        Assert.True(
            RowVisibility.IsVisible(screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), Guid.Empty)),
            "V1 边界：两列全空时外卖单（TableId=Guid.Empty）同样可见");
    }

    [Fact]
    public void V2_TableNotInScope_Invisible()
    {
        // V2：TableIds={A}，行 TableId=B，区域列空 → 不可见
        var screen = StationScreen(tableIds: [TableA]);

        var decision = RowVisibility.Evaluate(
            screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableB));

        Assert.False(decision.IsVisible);
        Assert.Equal(ErrorCode.OK, decision.ErrorCode);
    }

    [Fact]
    public void V3_AreaMatch_TrimsAndIgnoresCase()
    {
        // V3：区域命中（Trim + 忽略大小写）
        var screen = StationScreen(tableAreas: ["hall 1"]);

        Assert.True(
            RowVisibility.IsVisible(
                screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableA, "  HALL 1  ")),
            "V3 区域名 Trim 后忽略大小写比较 → 可见");
    }

    [Fact]
    public void V4_TableIdsOrAreaIds_UnionNotIntersection()
    {
        // V4（最易错）：桌台范围是并集——桌台命中即可，不要求区域也命中
        var screen = StationScreen(tableIds: [TableB], tableAreas: ["hall 2"]);

        var decision = RowVisibility.Evaluate(
            screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableB, "hall 1"));

        Assert.True(decision.IsVisible, "V4 桌台命中 + 区域不命中 → 仍可见（并集，不是交集）");
        Assert.Equal(ErrorCode.OK, decision.ErrorCode);
    }

    [Fact]
    public void V4b_AreaHitWithTableMiss_Visible()
    {
        // V4 反向：桌台不命中但区域命中 → 可见
        var screen = StationScreen(tableIds: [TableB], tableAreas: ["hall 1"]);

        Assert.True(
            RowVisibility.IsVisible(
                screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableA, "hall 1")),
            "V4b 并集的另一半：区域命中即可见");
    }

    [Fact]
    public void V5_Takeaway_WhenScopeRestricted_Invisible()
    {
        // V5：范围非空时，外带行（TableId=Guid.Empty）不可见
        var screen = StationScreen(tableIds: [TableA], tableAreas: ["hall 1"]);

        var decision = RowVisibility.Evaluate(
            screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), Guid.Empty));

        Assert.False(decision.IsVisible, "V5 Guid.Empty ∉ TableIds → 外卖行不在本屏");
        Assert.Equal(ErrorCode.OK, decision.ErrorCode);
    }

    [Fact]
    public void V5b_Takeaway_ExplicitlyBoundTableEmpty_Visible()
    {
        // V5 补充：若配置显式把 Guid.Empty 绑进 TableIds，则按普通桌台命中处理（不加特例）
        var screen = StationScreen(tableIds: [Guid.Empty]);

        Assert.True(
            RowVisibility.IsVisible(
                screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), Guid.Empty)),
            "V5b 无特例：Guid.Empty 显式在范围内即可见");
    }

    [Fact]
    public void V6_StationScreenWithoutStation_InvisibleWithScreenNoStation()
    {
        // V6：Station 屏未绑任何档口 → 永远无数据（SCREEN_NO_STATION）
        var screen = StationScreen(stationIds: []);

        var decision = RowVisibility.Evaluate(
            screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableA));

        Assert.False(decision.IsVisible);
        Assert.Equal(ErrorCode.SCREEN_NO_STATION, decision.ErrorCode);
    }

    [Fact]
    public void V7_CompositeWithoutStation_StationDimensionUnconstrained()
    {
        // V7：综合屏 + StationIds 空 → 档口维度不约束（与 V6 语义相反）
        var screen = Fixture.Screen(
            TerminalType.Composite,
            EffectiveStageSet.Full,
            stationIds: Fixture.Ids());

        Assert.True(
            RowVisibility.IsVisible(
                screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableA)),
            "V7 综合屏不绑档口也能看到全部菜品");
    }

    [Fact]
    public void CompositeWithStations_StillRequiresIntersection()
    {
        // 03 §2.11.5 括注：综合屏只有在 StationIds 为空时才不约束档口
        var screen = Fixture.Screen(
            TerminalType.Composite,
            EffectiveStageSet.Full,
            stationIds: Fixture.Ids(StationB));

        Assert.False(
            RowVisibility.IsVisible(
                screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableA)),
            "综合屏绑了档口就要按档口过滤");
        Assert.True(
            RowVisibility.IsVisible(
                screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationB), TableA)),
            "命中绑定档口 → 可见");
    }

    [Fact]
    public void V11_StageNotInEffectiveStages_InvisibleWithStageNotVisible()
    {
        // V11：请求工序 ∉ 有效工序 → STAGE_NOT_VISIBLE（403），不下发
        var screen = StationScreen(stages: Fixture.Stages(Stage.Prep));

        var decision = RowVisibility.Evaluate(
            screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableA));

        Assert.False(decision.IsVisible);
        Assert.Equal(ErrorCode.STAGE_NOT_VISIBLE, decision.ErrorCode);
    }

    [Fact]
    public void V11b_StageVisibleButNoStationMatch_Invisible()
    {
        // ② 档口维度反例：工序可见但命中档口与本屏绑定档口无交集
        var screen = StationScreen(stationIds: [StationB]);

        var decision = RowVisibility.Evaluate(
            screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableA));

        Assert.False(decision.IsVisible);
        Assert.Equal(ErrorCode.OK, decision.ErrorCode);
    }

    [Fact]
    public void MultiStationRow_AnyIntersection_Visible()
    {
        // 一行可命中多档口：命中集合与屏绑定集合有任一交集即可见
        var screen = StationScreen(stationIds: [StationB]);

        Assert.True(
            RowVisibility.IsVisible(
                screen,
                Fixture.Line(Stage.Cook, Fixture.Ids(StationA, StationB), TableA)),
            "MatchedStationIds 多值时按交集判可见");
    }

    [Fact]
    public void AreaScopeWithNullAreaName_Invisible()
    {
        // 边界：只配了区域、行无区域名（外卖）→ 不可见
        var screen = StationScreen(tableAreas: ["hall 1"]);

        Assert.False(
            RowVisibility.IsVisible(
                screen, Fixture.Line(Stage.Cook, Fixture.Ids(StationA), TableA, areaName: null)),
            "行无区域名时区域维度无法命中");
    }

    [Fact]
    public void NormalizeArea_TrimsOnly()
    {
        Assert.Equal("hall 1", RowVisibility.NormalizeArea("  hall 1  "));
        Assert.Null(RowVisibility.NormalizeArea(null));
        Assert.Equal(string.Empty, RowVisibility.NormalizeArea("   "));
    }
}
