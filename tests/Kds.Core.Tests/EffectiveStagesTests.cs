using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// §4.3 V8–V10 + §4.2：有效可见工序推导。
/// 口径：<c>VisibleStages</c> 非空 → 取之；空 → 按 <c>Role</c> 推导；综合屏空 → 全集。
/// </summary>
public sealed class EffectiveStagesTests
{
    [Fact]
    public void V8_EmptyVisibleStages_RoleCook_YieldsCookOnly()
    {
        // V8
        var stages = EffectiveStages.Resolve(TerminalType.Station, Stage.Cook, visibleStagesCsv: "");

        Assert.Equal([Stage.Cook], stages.Stages.OrderBy(s => s).ToArray());
        Assert.True(stages.Contains(Stage.Cook));
        Assert.False(stages.Contains(Stage.Prep));
    }

    [Fact]
    public void V8b_NullVisibleStages_RolePrep_YieldsPrepOnly()
    {
        // V8 补充：null 与 "" 同义
        var stages = EffectiveStages.Resolve(TerminalType.Station, Stage.Prep, visibleStagesCsv: null);

        Assert.Equal([Stage.Prep], stages.Stages.OrderBy(s => s).ToArray());
    }

    [Fact]
    public void V9_VisibleStagesWinsOverRole()
    {
        // V9：VisibleStages 优先于 Role
        var stages = EffectiveStages.Resolve(TerminalType.Station, Stage.Cook, "Prep,Cook");

        Assert.Equal([Stage.Prep, Stage.Cook], stages.Stages.OrderBy(s => s).ToArray());
        Assert.False(stages.Contains(Stage.Expo), "Role=Cook 不得把 Expo 带回来");
    }

    [Fact]
    public void V10_EmptyVisibleStages_NoRole_Composite_YieldsAllStages()
    {
        // V10：综合屏空 → 全集
        var stages = EffectiveStages.Resolve(TerminalType.Composite, role: null, visibleStagesCsv: "");

        Assert.Equal(
            [Stage.Prep, Stage.Cook, Stage.Expo],
            stages.Stages.OrderBy(s => s).ToArray());
    }

    [Fact]
    public void StationScreen_EmptyVisibleStagesAndNoRole_HasNoVisibleStage()
    {
        // 反例（配置缺失）：非综合屏既无 VisibleStages 又无 Role → 空集，不是全集
        var stages = EffectiveStages.Resolve(TerminalType.Station, role: null, visibleStagesCsv: null);

        Assert.True(stages.IsEmpty, "非综合屏缺省不得当全集——否则会让不该看的工序出现在屏上");
    }

    [Fact]
    public void VisibleStages_TrimsTokensAndIgnoresCase()
    {
        var stages = EffectiveStages.Resolve(TerminalType.Station, role: null, " prep , EXPO ");

        Assert.Equal([Stage.Prep, Stage.Expo], stages.Stages.OrderBy(s => s).ToArray());
    }

    [Fact]
    public void VisibleStages_DropsUnknownAndDuplicates()
    {
        var stages = EffectiveStages.Resolve(TerminalType.Station, role: null, "Prep,Wok,Prep,Cook");

        Assert.Equal([Stage.Prep, Stage.Cook], stages.Stages.OrderBy(s => s).ToArray());
    }

    [Fact]
    public void VisibleStages_AllInvalid_FallsBackToRole()
    {
        // 全非法值 → 当空处理，回落 Role 推导（不把屏变成全黑）
        var stages = EffectiveStages.Resolve(TerminalType.Station, Stage.Expo, "xx,yy");

        Assert.Equal([Stage.Expo], stages.Stages.OrderBy(s => s).ToArray());
    }
}
