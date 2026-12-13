using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// §4.3 R1–R13：档口反选（D1）与命中集合解析。
/// 公式：<c>(类型命中 AND NOT 黑名单) OR (类型未命中 AND 白名单)</c>，黑名单优先。
/// </summary>
public sealed class StationMatcherTests
{
    private static readonly Guid TypeA = Fixture.Id(1);
    private static readonly Guid TypeB = Fixture.Id(2);
    private static readonly Guid Item1 = Fixture.Id(101);
    private static readonly Guid Item2 = Fixture.Id(102);

    private static readonly ItemIdentity ItemOfTypeA = new(Item1, TypeA);
    private static readonly ItemIdentity ItemOfTypeB = new(Item1, TypeB);

    [Fact]
    public void R1_TypeIncluded_NoBlacklist_Belongs()
    {
        // R1：类型批量纳入
        var rule = Fixture.Rule(Fixture.Id(11), includeTypes: [TypeA]);

        Assert.True(StationMatcher.BelongsTo(rule, ItemOfTypeA), "R1 类型命中且未被剔除 → 归属");
    }

    [Fact]
    public void R2_TypeIncluded_ItemExcluded_NotBelongs()
    {
        // R2：类型纳入但被剔除
        var rule = Fixture.Rule(Fixture.Id(11), includeTypes: [TypeA], excludeItems: [Item1]);

        Assert.False(StationMatcher.BelongsTo(rule, ItemOfTypeA), "R2 黑名单剔除 → 不归属");
    }

    [Fact]
    public void R3_TypeIncluded_ItemBothExcludedAndIncluded_BlacklistWins_NotBelongs()
    {
        // R3（最易错）：黑名单优先于白名单——D1 唯一口径
        var rule = Fixture.Rule(
            Fixture.Id(11),
            includeTypes: [TypeA],
            excludeItems: [Item1],
            includeItems: [Item1]);

        Assert.False(
            StationMatcher.BelongsTo(rule, ItemOfTypeA),
            "R3 同时进黑白名单时必须判不归属（黑名单优先，白名单不能翻盘）");
    }

    [Fact]
    public void R4_TypeIncluded_ItemAlsoWhitelisted_Belongs()
    {
        // R4：白名单冗余，不改变结果
        var rule = Fixture.Rule(Fixture.Id(11), includeTypes: [TypeA], includeItems: [Item1]);

        Assert.True(StationMatcher.BelongsTo(rule, ItemOfTypeA), "R4 类型已命中，白名单只是冗余 → 仍归属");
    }

    [Fact]
    public void R5_TypeMissed_ItemWhitelisted_Belongs()
    {
        // R5：跨类型单独追加
        var rule = Fixture.Rule(Fixture.Id(11), includeTypes: [TypeA], includeItems: [Item2]);

        Assert.True(
            StationMatcher.BelongsTo(rule, new ItemIdentity(Item2, TypeB)),
            "R5 类型未命中但品项在白名单 → 归属");
    }

    [Fact]
    public void R6_TypeMissed_ItemBlacklistedAndWhitelisted_Belongs()
    {
        // R6（反直觉，必须锁死）：黑名单只在"类型命中"分支生效；
        // 类型未命中时走白名单分支，黑名单不参与判定 → 归属。
        var rule = Fixture.Rule(
            Fixture.Id(11),
            includeTypes: [TypeA],
            excludeItems: [Item1],
            includeItems: [Item1]);

        Assert.True(
            StationMatcher.BelongsTo(rule, ItemOfTypeB),
            "R6 类型未命中时黑名单不生效，公式结果必须是归属");
    }

    [Fact]
    public void R7_TypeMissed_ItemBlacklisted_NotBelongs()
    {
        // R7：类型未命中 + 只在黑名单
        var rule = Fixture.Rule(Fixture.Id(11), includeTypes: [TypeA], excludeItems: [Item1]);

        Assert.False(StationMatcher.BelongsTo(rule, ItemOfTypeB), "R7 白名单为空 → 不归属");
    }

    [Fact]
    public void R8_NoTypeNoBlacklistNoWhitelist_NotBelongs()
    {
        // R8：三列全空集
        var rule = Fixture.Rule(Fixture.Id(11));

        Assert.False(StationMatcher.BelongsTo(rule, ItemOfTypeA), "R8 空集合 = 空集 → 不归属");
    }

    [Fact]
    public void R9_AllThreeColumnsNull_NotBelongs()
    {
        // R9：三字段全 null（默认构造的档口规则）→ 全部不归属（不是"全部归属"）
        var rule = new StationRule(Fixture.Id(11), 0, null!, null!, null!, true);

        Assert.False(
            StationMatcher.BelongsTo(rule, ItemOfTypeA),
            "R9 空/缺省列必须当空集，绝不能当成全部");
        Assert.False(StationMatcher.BelongsTo(rule, ItemOfTypeB), "R9 反向确认：另一个类型同样不归属");
    }

    [Fact]
    public void R10_EmptyDishTypeId_ItemWhitelisted_Belongs()
    {
        // R10：临时菜/无类型品项（DishTypeId = Guid.Empty）走"类型未命中 + 白名单"分支
        var item = new ItemIdentity(Item1, Guid.Empty);
        var rule = Fixture.Rule(Fixture.Id(11), includeTypes: [TypeA], includeItems: [Item1]);

        Assert.True(StationMatcher.BelongsTo(rule, item), "R10 无类型品项可被白名单单独纳入");
    }

    [Fact]
    public void R10b_EmptyDishTypeId_OnlyTypeIncluded_NotBelongs()
    {
        // R10 反例：无类型品项 + 只有类型列 → 类型未命中 → 不归属
        var rule = Fixture.Rule(Fixture.Id(11), includeTypes: [TypeA]);
        var item = new ItemIdentity(Item1, Guid.Empty);

        Assert.False(StationMatcher.BelongsTo(rule, item), "R10b DishTypeId=Guid.Empty 不会凭空命中类型列");
    }

    [Fact]
    public void R11_MatchTwoStations_OrdersBySortOrder_AndPicksSmallest()
    {
        // R11：命中 2 个档口，SortOrder 3 与 1 → Match 返回 [档口1, 档口3]，CurrentStation=档口1
        var stationSort3 = Fixture.Rule(Fixture.Id(13), sortOrder: 3, includeTypes: [TypeA]);
        var stationSort1 = Fixture.Rule(Fixture.Id(11), sortOrder: 1, includeTypes: [TypeA]);
        var stations = new[] { stationSort3, stationSort1 }; // 故意乱序传入

        var matched = StationMatcher.Match(stations, ItemOfTypeA);

        Assert.Equal([stationSort1, stationSort3], matched.ToArray());
        var resolution = StationMatcher.ResolveCurrentStation(
            matched, Stage.Cook, new AllServedProbe());
        Assert.Equal(stationSort1.StationId, resolution.StationId);
        Assert.Equal(ErrorCode.OK, resolution.ErrorCode);
    }

    [Fact]
    public void R11b_MatchSameSortOrder_BreaksTieByStationId()
    {
        // R11 稳定排序补充：SortOrder 相同时按 StationId 升序，保证多次调用结果一致
        var lowId = Fixture.Rule(Fixture.Id(3), sortOrder: 0, includeTypes: [TypeA]);
        var highId = Fixture.Rule(Fixture.Id(5), sortOrder: 0, includeTypes: [TypeA]);

        var matched = StationMatcher.Match([highId, lowId], ItemOfTypeA);

        Assert.Equal([lowId, highId], matched.ToArray());
    }

    [Fact]
    public void R11c_Match_SkipsDisabledAndUnmatchedStations()
    {
        // 反例：停用档口与未命中档口都不得进入命中集合
        var disabled = Fixture.Rule(Fixture.Id(11), includeTypes: [TypeA], isEnabled: false);
        var unmatched = Fixture.Rule(Fixture.Id(12), includeTypes: [TypeB]);
        var hit = Fixture.Rule(Fixture.Id(13), includeTypes: [TypeA]);

        var matched = StationMatcher.Match([disabled, unmatched, hit], ItemOfTypeA);

        Assert.Equal([hit], matched.ToArray());
    }

    [Fact]
    public void R12_OnlyOneMatchedStationServesStage_PicksThatStation()
    {
        // R12：命中 2 档口，仅档口3 在该工序有屏 → CurrentStation=档口3（候选 = "本工序有屏承接"）
        var station1 = Fixture.Rule(Fixture.Id(11), sortOrder: 1, includeTypes: [TypeA]);
        var station3 = Fixture.Rule(Fixture.Id(13), sortOrder: 3, includeTypes: [TypeA]);
        var matched = StationMatcher.Match([station1, station3], ItemOfTypeA);

        var probe = new ServedProbe((station3.StationId, Stage.Expo));
        var resolution = StationMatcher.ResolveCurrentStation(matched, Stage.Expo, probe);

        Assert.Equal(station3.StationId, resolution.StationId);
        Assert.Equal(ErrorCode.OK, resolution.ErrorCode);
    }

    [Fact]
    public void R13_NoMatchedStation_ReturnsNullWithStageNoStation()
    {
        // R13：命中 0 档口 → CurrentStationId=null + STAGE_NO_STATION（禁止静默当完成）
        var matched = StationMatcher.Match(
            [Fixture.Rule(Fixture.Id(11), includeTypes: [TypeB])], ItemOfTypeA);

        Assert.Empty(matched);

        var resolution = StationMatcher.ResolveCurrentStation(matched, Stage.Prep, new AllServedProbe());

        Assert.Null(resolution.StationId);
        Assert.False(resolution.IsResolved);
        Assert.Equal(ErrorCode.STAGE_NO_STATION, resolution.ErrorCode);
    }

    [Fact]
    public void R13b_MatchedButNoScreenServesStage_SkipsStageWithoutErrorCode()
    {
        // R13 补充：有命中档口但本工序没有任何屏承接 → 该工序跳过（不是 API 错误，路由自检另报 ROLE_NO_SCREEN）
        var station1 = Fixture.Rule(Fixture.Id(11), sortOrder: 1, includeTypes: [TypeA]);
        var matched = StationMatcher.Match([station1], ItemOfTypeA);

        var resolution = StationMatcher.ResolveCurrentStation(matched, Stage.Expo, new ServedProbe());

        Assert.Null(resolution.StationId);
        Assert.Equal(ErrorCode.OK, resolution.ErrorCode);
        Assert.Equal("NoServedScreen", resolution.Reason);
    }

    [Fact]
    public void Match_EmptyInput_ReturnsEmptyList()
    {
        // 防御：空输入不抛异常
        Assert.Empty(StationMatcher.Match([], ItemOfTypeA));
        Assert.Empty(StationMatcher.Match(null, ItemOfTypeA));
    }

    [Fact]
    public void ResolveStationId_ContractWrapper_MatchesDecisionResult()
    {
        // 设计 §4.1 原签名（Guid?）保留：null = 该工序跳过，非空 = 主档口
        var station1 = Fixture.Rule(Fixture.Id(11), sortOrder: 1, includeTypes: [TypeA]);
        var matched = StationMatcher.Match([station1], ItemOfTypeA);

        Assert.Equal(
            station1.StationId,
            StationMatcher.ResolveStationId(matched, Stage.Cook, new AllServedProbe()));
        Assert.Null(StationMatcher.ResolveStationId([], Stage.Cook, new AllServedProbe()));
        Assert.Null(StationMatcher.ResolveStationId(matched, Stage.Cook, served: null));
    }

    private sealed class AllServedProbe : IServedStageProbe
    {
        public bool IsServed(Guid stationId, Stage stage) => true;
    }

    private sealed class ServedProbe(params (Guid StationId, Stage Stage)[] pairs) : IServedStageProbe
    {
        private readonly HashSet<(Guid, Stage)> _served = [.. pairs];

        public bool IsServed(Guid stationId, Stage stage) => _served.Contains((stationId, stage));
    }
}
