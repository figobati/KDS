using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Kds.Workflow.Display;
using Xunit;

namespace Kds.Workflow.Tests;

/// <summary>
/// 铁律 E3：策略**返回结果而非抛异常**。空输入 / 屏配置缺陷 / 数据缺字段一律降级为
/// 「空结果 + 警告码」，绝不 <c>throw</c>（设备上抛异常 = 白屏，比少显示几行严重得多）。
/// </summary>
public sealed class DisplayAssemblerNoThrowTests
{
    private static readonly Guid TableA = DisplayFixture.TableA;
    private static readonly Guid OrderA = DisplayFixture.OrderA;

    private static Guid Detail(int n) => DisplayFixture.Id(801 + n);

    [Fact]
    public void N1_NullRows_ReturnsEmptyResult()
    {
        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.TableMode, rows: null));

        Assert.Empty(result.Rows);
        Assert.Empty(result.Cards);
        Assert.Equal(0, result.SourceRowCount);
        Assert.Equal(0, result.FilteredOutCount);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void N2_EmptyRows_ReturnsEmptyResult()
    {
        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, []));

        Assert.Empty(result.Cards);
        Assert.Equal(0, result.SourceRowCount);
    }

    [Fact]
    public void N3_ScreenWithNoVisibleStage_Warns_AndYieldsNoCards()
    {
        var screen = DisplayFixture.Screen(
            TerminalType.Station,
            EffectiveStageSet.Empty,
            stationIds: [DisplayFixture.StationA]);
        var rows = new[] { DisplayFixture.Row(Detail(1), OrderA, TableA) };

        var result = DisplayAssembler.Assemble(DisplayFixture.Request(screen, DisplayViewMode.TableMode, rows));

        Assert.Empty(result.Cards);
        Assert.Contains(result.Warnings, static w => w.Code == DisplayWarningCodes.ScreenNoVisibleStage);
    }

    [Fact]
    public void N4_StationScreenWithoutStationIds_Warns_ScreenNoStation()
    {
        // 非综合屏未绑档口 = 永远无数据（V6）；必须显式告警，不能静默空屏
        var screen = DisplayFixture.Screen(
            TerminalType.Station,
            DisplayFixture.Stages(Stage.Cook));
        var rows = new[] { DisplayFixture.Row(Detail(1), OrderA, TableA) };

        var result = DisplayAssembler.Assemble(DisplayFixture.Request(screen, DisplayViewMode.TableMode, rows));

        Assert.Empty(result.Cards);
        Assert.Contains(result.Warnings, static w => w.Code == DisplayWarningCodes.ScreenNoStation);
        Assert.Equal(ErrorCode.ScreenNoStation.ToWireName(), DisplayWarningCodes.ScreenNoStation);
    }

    [Fact]
    public void N5_CompositeScreenWithoutStations_NoWarning_AndRowsVisible()
    {
        // 与 N4 语义相反：综合屏未绑档口 = 档口维度不约束（V7）
        var screen = DisplayFixture.Screen(
            TerminalType.Composite,
            DisplayFixture.Stages(Stage.Cook));
        var rows = new[] { DisplayFixture.Row(Detail(1), OrderA, TableA, matchedStations: []) };

        var result = DisplayAssembler.Assemble(DisplayFixture.Request(screen, DisplayViewMode.DishMode, rows));

        Assert.Single(result.Cards);
        Assert.DoesNotContain(result.Warnings, static w => w.Code == DisplayWarningCodes.ScreenNoStation);
    }

    [Fact]
    public void N6_EmptyMergeBaseName_Warns_AndDoesNotThrow()
    {
        // 主名解析为空（LocalizedText 全空）→ 菜品模式只能落成一张无名卡，必须告警
        var rows = new[]
        {
            DisplayFixture.Row(Detail(1), OrderA, TableA, name: string.Empty),
            DisplayFixture.Row(Detail(2), OrderA, TableA, name: string.Empty),
        };

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(DisplayFixture.CookScreen(), DisplayViewMode.DishMode, rows));

        var card = Assert.Single(result.Cards);
        Assert.Equal(2, card.RowCount);
        Assert.Contains(result.Warnings, static w => w.Code == EngineWarningCodes.MergeNameEmpty);
    }

    [Fact]
    public void N7_DefaultRow_DoesNotThrow_AndIsFilteredOut()
    {
        // 结构体默认值（DetailId=Guid.Empty、Stage=0 非法工序、MergeBaseName=null）不得炸
        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(
                DisplayFixture.CookScreen(),
                DisplayViewMode.DishMode,
                [default]));

        Assert.Empty(result.Cards);
        Assert.Equal(1, result.FilteredOutCount);
    }

    [Fact]
    public void N8_NullMatchedStations_OnCompositeScreen_DoesNotThrow()
    {
        var screen = DisplayFixture.Screen(TerminalType.Composite, DisplayFixture.Stages(Stage.Cook));
        var row = new DisplayRow(
            Line: DisplayFixture.Line(Detail(1), OrderA, TableA, Stage.Cook),
            Merge: DisplayFixture.Merge(Detail(1), OrderA),
            Stage: Stage.Cook,
            MatchedStationIds: null!,
            AreaName: null);

        var result = DisplayAssembler.Assemble(
            DisplayFixture.Request(screen, DisplayViewMode.TableMode, [row]));

        // 综合屏档口维度不约束 → 行仍可见；不得因 null 集合抛异常
        Assert.Single(result.Cards);
    }
}
