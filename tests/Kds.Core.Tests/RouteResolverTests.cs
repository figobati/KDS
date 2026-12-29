using Kds.Core.Domain.Enums;
using Kds.Core.Routing;
using System.Diagnostics;
using Xunit;

namespace Kds.Core.Tests;

/// <summary>
/// 路由自检 10 项 / 品项可见性追溯 / 路由矩阵四态（纯函数层）。
/// 设计依据：<c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §3.2 / §3.3 / §3.6 / §4.3 / §5.1 / §13 B1–B25、B37。
/// </summary>
public sealed class RouteResolverTests
{
    private static readonly Guid TypeHot = Fixture.Id(1);
    private static readonly Guid TypeCold = Fixture.Id(2);

    // —— 构造工具（只用于本文件）——

    private static string Csv(params Guid[] ids) => string.Join(',', ids);

    private static RouteStation Station(
        int id,
        int sortOrder = 0,
        Guid[]? includeTypes = null,
        Guid[]? excludeItems = null,
        Guid[]? includeItems = null,
        bool enabled = true,
        bool deleted = false,
        string? name = null) =>
        new(
            Fixture.Rule(Fixture.Id(id), sortOrder, includeTypes, excludeItems, includeItems, enabled),
            $"ST-{id}",
            name ?? $"档口{id}",
            deleted);

    private static RouteItem Item(
        Guid? typeId = null,
        string? stagePath = null,
        bool enabled = true,
        bool soldOut = false,
        bool deleted = false,
        int id = 101,
        string? code = null,
        string? name = null) =>
        new(
            Fixture.Id(id),
            code ?? $"FOOD{id}",
            name ?? $"菜品{id}",
            typeId ?? TypeHot,
            "热菜",
            stagePath,
            enabled,
            soldOut,
            deleted);

    private static RouteScreen Screen(
        int id,
        TerminalType type = TerminalType.Station,
        Stage? role = null,
        string? visibleStages = null,
        Guid[]? stations = null,
        Guid[]? tables = null,
        string? areas = null,
        bool enabled = true,
        bool deleted = false,
        string paneLayout = RoutePaneLayouts.Single,
        string? name = null,
        bool online = true,
        bool enableOperate = true) =>
        new(
            Fixture.Id(900 + id),
            $"SCR-{id}",
            name ?? $"屏幕{id}",
            type,
            role,
            visibleStages,
            stations is null ? null : Csv(stations),
            tables is null ? null : Csv(tables),
            areas,
            enabled,
            deleted,
            paneLayout,
            enableOperate,
            online);

    private static RouteTable Table(
        int id,
        string code,
        string? area = null,
        int sortOrder = 0,
        bool enabled = true,
        bool autoCreated = false,
        bool deleted = false,
        string? name = null) =>
        new(Fixture.Id(700 + id), code, name ?? $"桌{code}", area, sortOrder, enabled, autoCreated, deleted);

    private static RoutePane Pane(Guid terminalId, int paneIndex, Guid[]? stations = null, int id = 0, bool deleted = false) =>
        new(Fixture.Id(600 + id), terminalId, paneIndex, stations is null ? null : Csv(stations), deleted);

    private static RouteModel Model(
        IEnumerable<RouteScreen>? screens = null,
        IEnumerable<RouteStation>? stations = null,
        IEnumerable<RouteItem>? items = null,
        IEnumerable<RouteTable>? tables = null,
        IEnumerable<RoutePane>? panes = null) =>
        new(
            screens?.ToArray() ?? [],
            stations?.ToArray() ?? [],
            items?.ToArray() ?? [],
            tables?.ToArray() ?? [],
            panes?.ToArray() ?? []);

    private static RoutingFinding[] Of(IReadOnlyList<RoutingFinding> findings, string code) =>
        findings.Where(f => f.Code == code).ToArray();

    private static RoutingFinding Single(IReadOnlyList<RoutingFinding> findings, string code) =>
        Assert.Single(findings, f => f.Code == code);

    private static string[] Codes(IReadOnlyList<RoutingFinding> findings) =>
        findings.Select(f => f.Code).Distinct().ToArray();

    // ================= 自检 10 项（§3.3 / §13 A 组） =================

    [Fact]
    public void B1_EmptyModel_NoFindings()
    {
        // 空配置（无屏无档口无品项无桌台）：10 项全通过，不抛
        Assert.Empty(RouteResolver.EvaluateSelfCheck(RouteModel.Empty));
        Assert.Empty(RouteResolver.EvaluateSelfCheck(Model()));
        Assert.Empty(RouteResolver.EvaluateSelfCheck(RouteResolver.Compile(null)));
    }

    [Fact]
    public void B2_NoScreens_ReportsStationRoleAndTableNoScreen()
    {
        var station = Station(11, includeTypes: [TypeHot], name: "热菜制作2");
        var item = Item(); // 默认 StagePath = Prep,Cook,Expo
        var table = Table(1, "A01");
        var findings = RouteResolver.EvaluateSelfCheck(Model(stations: [station], items: [item], tables: [table]));

        // #1 STATION_NO_SCREEN：Error；StationCount=1；ItemCount=命中该档口的启用品项数（信息性）
        var stationFinding = Single(findings, RoutingSelfCheckCodes.StationNoScreen);
        Assert.Equal(RoutingLevels.Error, stationFinding.Level);
        Assert.Equal(RoutingSelfCheckCodes.Category, stationFinding.Category);
        Assert.Equal(RoutingActions.ConfigStation, stationFinding.Action);
        Assert.Equal(1, stationFinding.Impact.StationCount);
        Assert.Equal(1, stationFinding.Impact.ItemCount);
        Assert.Equal(0, stationFinding.Impact.ScreenCount);
        var stationRef = Assert.Single(stationFinding.Refs);
        Assert.Equal(RoutingRefKinds.Station, stationRef.Kind);
        Assert.Equal(station.StationId, stationRef.Uid);
        Assert.Equal("热菜制作2", stationRef.Name);

        // #3 ROLE_NO_SCREEN：Error；pair 读法（品项 × 阶段），3 个阶段各 1 条
        var roleFindings = Of(findings, RoutingSelfCheckCodes.RoleNoScreen);
        Assert.Equal(3, roleFindings.Length);
        Assert.Equal(
            new[] { "Prep", "Cook", "Expo" },
            roleFindings.Select(f => Assert.Single(f.Refs, r => r.Kind == RoutingRefKinds.Stage).Name).ToArray());
        Assert.All(roleFindings, f =>
        {
            Assert.Equal(RoutingLevels.Error, f.Level);
            Assert.Equal(RoutingActions.ConfigTerminal, f.Action);
            Assert.Equal(1, f.Impact.ItemCount);
            Assert.Equal(0, f.Impact.ScreenCount);
            Assert.Contains(f.Refs, r => r.Kind == RoutingRefKinds.Item && r.Uid == item.ItemId);
        });

        // #8 TABLE_NO_SCREEN：Warn
        var tableFinding = Single(findings, RoutingSelfCheckCodes.TableNoScreen);
        Assert.Equal(RoutingLevels.Warn, tableFinding.Level);
        Assert.Equal(RoutingActions.ConfigTable, tableFinding.Action);
        Assert.Equal(1, tableFinding.Impact.TableCount);
        Assert.Equal(0, tableFinding.Impact.ScreenCount);
        Assert.Equal(table.TableId, Assert.Single(tableFinding.Refs).Uid);

        // §3.4 明确不做 ROLE_MISMATCH
        Assert.DoesNotContain(findings, f => f.Code == "ROLE_MISMATCH");
        Assert.Equal(
            new[]
            {
                RoutingSelfCheckCodes.StationNoScreen,
                RoutingSelfCheckCodes.RoleNoScreen,
                RoutingSelfCheckCodes.TableNoScreen,
            },
            Codes(findings));
    }

    [Fact]
    public void B3_HealthyConfig_AllPass()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item(stagePath: "Cook");
        var screen = Screen(1, visibleStages: "Cook", stations: [station.StationId]);
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [screen], stations: [station], items: [item]));
        Assert.Empty(findings);
    }

    [Fact]
    public void B4_StageNoStation_DoesNotAlsoReportRoleNoScreen()
    {
        // C5 互斥：空命中只报 #2，不报 #3
        var station = Station(11, includeTypes: [TypeCold], name: "凉菜档");
        var screen = Screen(1, visibleStages: "Prep", stations: [station.StationId]);
        var item = Item(typeId: TypeHot);
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [screen], stations: [station], items: [item]));

        var finding = Assert.Single(findings);
        Assert.Equal(RoutingSelfCheckCodes.StageNoStation, finding.Code);
        Assert.Equal(RoutingLevels.Error, finding.Level);
        Assert.Equal(RoutingActions.ConfigStation, finding.Action);
        Assert.Equal(1, finding.Impact.ItemCount);
        Assert.Equal(item.ItemId, Assert.Single(finding.Refs).Uid);
    }

    [Fact]
    public void B5_DisabledStation_NotScanned_ItemFindsNoStation()
    {
        var station = Station(11, includeTypes: [TypeHot], enabled: false);
        var item = Item();
        var findings = RouteResolver.EvaluateSelfCheck(Model(stations: [station], items: [item]));

        // 停用档口不扫（不报 STATION_NO_SCREEN）；启用品项命中为空 → STAGE_NO_STATION
        var finding = Assert.Single(findings);
        Assert.Equal(RoutingSelfCheckCodes.StageNoStation, finding.Code);
    }

    [Fact]
    public void B6_BlacklistWins_TypeIncludeExclude_And_ItemInclude_Classification()
    {
        var exclude = Station(11, sortOrder: 1, includeTypes: [TypeHot], excludeItems: [Fixture.Id(101)], name: "凉菜档");
        var typeInclude = Station(12, sortOrder: 2, includeTypes: [TypeHot], name: "热菜档");
        var itemInclude = Station(13, sortOrder: 3, includeItems: [Fixture.Id(101)], name: "特色档");
        var unmatched = Station(14, sortOrder: 4, name: "空规则档");
        var item = Item(stagePath: "Cook");
        var identity = item.Identity;

        // 命中规则来源：TypeInclude / ItemInclude / null（不另写归属判定，走 StationMatcher.BelongsTo）
        Assert.Equal(RouteMatchSources.TypeInclude, RouteResolver.MatchedBy(typeInclude.Rule, identity));
        Assert.Equal(RouteMatchSources.ItemInclude, RouteResolver.MatchedBy(itemInclude.Rule, identity));
        Assert.Null(RouteResolver.MatchedBy(exclude.Rule, identity)); // 黑名单优先 → 不命中
        Assert.Null(RouteResolver.MatchedBy(unmatched.Rule, identity));

        // 排除原因仅「类型命中且被品项黑名单剔除」
        Assert.Equal(RouteMatchSources.TypeIncludeExclude, RouteResolver.ExcludedBy(exclude.Rule, identity));
        Assert.Null(RouteResolver.ExcludedBy(typeInclude.Rule, identity));
        Assert.Null(RouteResolver.ExcludedBy(itemInclude.Rule, identity));

        // 追溯：命中两台（各带一种 MatchedBy）+ ExcludedStations 带 TypeIncludeExclude
        var screen = Screen(1, visibleStages: "Cook", stations: [exclude.StationId, typeInclude.StationId, itemInclude.StationId]);
        var model = Model(
            screens: [screen],
            stations: [itemInclude, exclude, unmatched, typeInclude],
            items: [item]);

        var trace = RouteResolver.ResolveItemTrace(model, item);
        var cook = Assert.Single(trace.Stages);
        Assert.Equal(Stage.Cook, cook.Stage);
        Assert.Equal(
            new[]
            {
                (typeInclude.StationId, RouteMatchSources.TypeInclude),
                (itemInclude.StationId, RouteMatchSources.ItemInclude),
            },
            cook.MatchedStations.Select(s => (s.StationId, s.MatchedBy)).ToArray());
        var excluded = Assert.Single(cook.ExcludedStations);
        Assert.Equal(exclude.StationId, excluded.StationId);
        Assert.Equal("凉菜档", excluded.StationName);
        Assert.Equal(RouteMatchSources.TypeIncludeExclude, excluded.Reason);
        Assert.Single(cook.ReceivingScreens);
    }

    [Fact]
    public void B7_RoleNoScreen_PerMissingStage_AndTraceWarning()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item(); // Prep,Cook,Expo
        var prepScreen = Screen(1, visibleStages: "Prep", stations: [station.StationId]);
        var model = Model(screens: [prepScreen], stations: [station], items: [item]);

        var findings = RouteResolver.EvaluateSelfCheck(model);
        var roleFindings = Of(findings, RoutingSelfCheckCodes.RoleNoScreen);
        Assert.Equal(2, roleFindings.Length);
        Assert.Equal(
            new[] { "Cook", "Expo" },
            roleFindings.Select(f => Assert.Single(f.Refs, r => r.Kind == RoutingRefKinds.Stage).Name).ToArray());
        Assert.DoesNotContain(findings, f => f.Code == RoutingSelfCheckCodes.StationNoScreen);

        var trace = RouteResolver.ResolveItemTrace(model, item);
        Assert.DoesNotContain(RouteTraceWarnings.RoleNoScreen, trace.Stages[0].Warnings); // Prep 有屏
        Assert.Contains(RouteTraceWarnings.RoleNoScreen, trace.Stages[1].Warnings);       // Cook 无屏
        Assert.Contains(RouteTraceWarnings.RoleNoScreen, trace.Stages[2].Warnings);       // Expo 无屏
        Assert.Equal(new[] { Stage.Prep, Stage.Cook, Stage.Expo }, trace.StagePath);
    }

    [Fact]
    public void B8_EmptyVisibleStages_DerivedFromRole()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item(); // Prep,Cook,Expo
        var cookScreen = Screen(1, role: Stage.Cook, visibleStages: null, stations: [station.StationId]);
        var model = Model(screens: [cookScreen], stations: [station], items: [item]);

        // 有效可见工序 = {Cook}（与 EffectiveStages.Resolve 同）：矩阵 Skipped，缺 Prep/Expo
        var cell = RouteResolver.BuildMatrixCell(model, item, station);
        Assert.Equal(RouteCellState.Skipped, cell.State);
        Assert.Equal(new[] { Stage.Cook }, cell.ServedStages.ToArray());
        Assert.Equal(new[] { Stage.Prep, Stage.Expo }, cell.MissingStages.ToArray());

        var trace = RouteResolver.ResolveItemTrace(model, item);
        Assert.Empty(trace.Stages[0].ReceivingScreens); // Prep 不收到
        Assert.Single(trace.Stages[1].ReceivingScreens); // Cook 收到
        Assert.Empty(trace.Stages[2].ReceivingScreens); // Expo 不收到
    }

    [Fact]
    public void B9_Composite_NoRoleNoStages_SeesAllStages()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item();
        var composite = Screen(1, type: TerminalType.Composite, visibleStages: null, stations: [station.StationId]);
        var model = Model(screens: [composite], stations: [station], items: [item]);

        // 综合屏 VisibleStages 空 = 全集 → 3 阶段都有屏承接 → ROLE_NO_SCREEN 不报
        Assert.Empty(RouteResolver.EvaluateSelfCheck(model));

        var cell = RouteResolver.BuildMatrixCell(model, item, station);
        Assert.Equal(RouteCellState.Active, cell.State);
        Assert.Equal(new[] { Stage.Prep, Stage.Cook, Stage.Expo }, cell.ServedStages.ToArray());

        var trace = RouteResolver.ResolveItemTrace(model, item);
        Assert.All(trace.Stages, stage => Assert.Single(stage.ReceivingScreens));
    }

    [Fact]
    public void B10_MultiStationSameStage_OneScreenTwoStations()
    {
        var s1 = Station(11, sortOrder: 1, includeTypes: [TypeHot], name: "热菜制作1");
        var s2 = Station(12, sortOrder: 2, includeItems: [Fixture.Id(101)], name: "热菜制作2");
        var item = Item(stagePath: "Cook");
        var screen = Screen(1, visibleStages: "Cook", stations: [s1.StationId, s2.StationId], name: "制作屏1");
        var model = Model(screens: [screen], stations: [s1, s2], items: [item]);

        var finding = Assert.Single(RouteResolver.EvaluateSelfCheck(model));
        Assert.Equal(RoutingSelfCheckCodes.MultiStationSameStage, finding.Code);
        Assert.Equal(RoutingLevels.Error, finding.Level);
        Assert.Equal(RoutingActions.ConfigStation, finding.Action);
        Assert.Equal(1, finding.Impact.ItemCount);
        Assert.Equal(2, finding.Impact.StationCount);
        Assert.Equal(1, finding.Impact.ScreenCount);
        Assert.Equal(
            new[]
            {
                (RoutingRefKinds.Item, (Guid?)item.ItemId, "菜品101"),
                (RoutingRefKinds.Stage, (Guid?)null, "Cook"),
                (RoutingRefKinds.Station, (Guid?)s1.StationId, "热菜制作1"),
                (RoutingRefKinds.Station, (Guid?)s2.StationId, "热菜制作2"),
            },
            finding.Refs.Select(r => (r.Kind, r.Uid, r.Name)).ToArray());
    }

    [Fact]
    public void B11_MultiStationSameStage_SetReading_TwoDifferentScreens()
    {
        var s1 = Station(11, sortOrder: 1, includeTypes: [TypeHot]);
        var s2 = Station(12, sortOrder: 2, includeItems: [Fixture.Id(101)]);
        var item = Item(stagePath: "Cook");
        var screen1 = Screen(1, visibleStages: "Cook", stations: [s1.StationId]);
        var screen2 = Screen(2, visibleStages: "Cook", stations: [s2.StationId]);

        // C4 集合读法：两块不同屏各绑一档口，同工序仍算「多个档口同时看到」
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [screen1, screen2], stations: [s1, s2], items: [item]));
        var finding = Assert.Single(findings);
        Assert.Equal(RoutingSelfCheckCodes.MultiStationSameStage, finding.Code);
        Assert.Equal(2, finding.Impact.StationCount);
        Assert.Equal(2, finding.Impact.ScreenCount);

        // 第二块屏只看 Expo（不在品项路径 Cook 内）→ 只剩 s1 承接 Cook → 不报
        var other = Screen(2, visibleStages: "Expo", stations: [s2.StationId]);
        var findings2 = RouteResolver.EvaluateSelfCheck(Model(screens: [screen1, other], stations: [s1, s2], items: [item]));
        Assert.DoesNotContain(findings2, f => f.Code == RoutingSelfCheckCodes.MultiStationSameStage);
    }

    [Fact]
    public void B12_CompositeScreen_DoesNotTriggerMultiStation()
    {
        var s1 = Station(11, sortOrder: 1, includeTypes: [TypeHot]);
        var s2 = Station(12, sortOrder: 2, includeItems: [Fixture.Id(101)]);
        var item = Item(stagePath: "Cook");
        var composite = Screen(1, type: TerminalType.Composite, visibleStages: "Cook", stations: [s1.StationId, s2.StationId]);
        var model = Model(screens: [composite], stations: [s1, s2], items: [item]);

        Assert.Empty(RouteResolver.EvaluateSelfCheck(model));

        // 综合屏参与 Served（引擎现状 §5.1 注）：矩阵两档口都 Active
        Assert.Equal(RouteCellState.Active, RouteResolver.BuildMatrixCell(model, item, s1).State);
        Assert.Equal(RouteCellState.Active, RouteResolver.BuildMatrixCell(model, item, s2).State);
    }

    [Fact]
    public void B13_SameStationTwoScreens_IsNormal()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item(stagePath: "Cook");
        var screens = new[]
        {
            Screen(1, visibleStages: "Cook", stations: [station.StationId]),
            Screen(2, visibleStages: "Cook", stations: [station.StationId]),
        };
        Assert.Empty(RouteResolver.EvaluateSelfCheck(Model(screens: screens, stations: [station], items: [item])));
    }

    [Fact]
    public void B14_ScreenNoStation_NonCompositeOnly()
    {
        var stationScreen = Screen(1, visibleStages: "Cook", stations: null);
        var composite = Screen(2, type: TerminalType.Composite, visibleStages: "Cook", stations: null);
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [stationScreen, composite]));

        var finding = Assert.Single(findings);
        Assert.Equal(RoutingSelfCheckCodes.ScreenNoStation, finding.Code);
        Assert.Equal(RoutingLevels.Warn, finding.Level);
        Assert.Equal(RoutingActions.ConfigTerminal, finding.Action);
        Assert.Equal(1, finding.Impact.ScreenCount);
        var screenRef = Assert.Single(finding.Refs);
        Assert.Equal(RoutingRefKinds.Screen, screenRef.Kind);
        Assert.Equal(stationScreen.TerminalId, screenRef.Uid);
    }

    [Fact]
    public void B15_ScreenDisabledButBound_OnlyWhenStationBecomesScreenless()
    {
        var s1 = Station(11, sortOrder: 1, name: "档口甲");
        var s2 = Station(12, sortOrder: 2, name: "档口乙");
        var screenA = Screen(1, visibleStages: "Cook", stations: [s1.StationId], enabled: false, name: "停用屏A");
        var screenB = Screen(2, visibleStages: "Cook", stations: [s2.StationId], enabled: false, name: "停用屏B");
        var screenC = Screen(3, visibleStages: "Cook", stations: [s2.StationId], enabled: true, name: "启用屏C");
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [screenA, screenB, screenC], stations: [s1, s2]));

        // 只报 A（s1 无其他启用屏）；B 不报（s2 有启用屏 C）
        var finding = Single(findings, RoutingSelfCheckCodes.ScreenDisabledButBound);
        Assert.Equal(RoutingLevels.Warn, finding.Level);
        Assert.Equal(RoutingActions.ConfigTerminal, finding.Action);
        Assert.Equal(1, finding.Impact.ScreenCount);
        Assert.Equal(1, finding.Impact.StationCount);
        Assert.Equal(2, finding.Refs.Count);
        Assert.Equal((RoutingRefKinds.Screen, (Guid?)screenA.TerminalId), (finding.Refs[0].Kind, finding.Refs[0].Uid));
        Assert.Equal((RoutingRefKinds.Station, (Guid?)s1.StationId), (finding.Refs[1].Kind, finding.Refs[1].Uid));

        // s1 没有任何启用屏 → 同时报 STATION_NO_SCREEN（§3.3 注：两条不互斥）
        Assert.Equal(
            new[] { RoutingSelfCheckCodes.StationNoScreen, RoutingSelfCheckCodes.ScreenDisabledButBound },
            Codes(findings));
    }

    [Fact]
    public void B16_TableScopeEmpty_CoversWholeStore()
    {
        var table = Table(1, "A01");
        var composite = Screen(1, type: TerminalType.Composite, visibleStages: "Cook");
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [composite], tables: [table]));
        Assert.DoesNotContain(findings, f => f.Code == RoutingSelfCheckCodes.TableNoScreen);
        Assert.Empty(findings);
    }

    [Fact]
    public void B17_TableNoScreen_TableIdsExcludesTable()
    {
        var a01 = Table(1, "A01", sortOrder: 1);
        var a02 = Table(2, "A02", sortOrder: 2, name: "二号桌");
        var composite = Screen(1, type: TerminalType.Composite, visibleStages: "Cook", tables: [a02.TableId]);
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [composite], tables: [a01, a02]));

        var finding = Assert.Single(findings);
        Assert.Equal(RoutingSelfCheckCodes.TableNoScreen, finding.Code);
        Assert.Equal(RoutingLevels.Warn, finding.Level);
        Assert.Equal(RoutingActions.ConfigTable, finding.Action);
        Assert.Equal(1, finding.Impact.TableCount);
        Assert.Equal(0, finding.Impact.ScreenCount);
        var tableRef = Assert.Single(finding.Refs);
        Assert.Equal(RoutingRefKinds.Table, tableRef.Kind);
        Assert.Equal(a01.TableId, tableRef.Uid);
    }

    [Fact]
    public void B18_DisabledTable_NotReported()
    {
        var disabledTable = Table(1, "A01", enabled: false);
        Assert.Empty(RouteResolver.EvaluateSelfCheck(Model(tables: [disabledTable])));
    }

    [Theory]
    [InlineData(" 大厅 ", "大厅")]
    [InlineData(" hall ", "HALL")]
    [InlineData("大厅", " 大厅 ")]
    public void B19_TableCoveredByArea_TrimIgnoreCase(string tableArea, string screenAreas)
    {
        var table = Table(1, "A01", area: tableArea);
        var composite = Screen(1, type: TerminalType.Composite, visibleStages: "Cook", areas: screenAreas);
        Assert.Empty(RouteResolver.EvaluateSelfCheck(Model(screens: [composite], tables: [table])));
    }

    [Fact]
    public void B20_DisabledScreen_DoesNotCoverTable()
    {
        var station = Station(11);
        var table = Table(1, "A01");
        var screen = Screen(1, visibleStages: "Cook", stations: [station.StationId], tables: [table.TableId], enabled: false);
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [screen], stations: [station], tables: [table]));

        Assert.Equal(
            new[]
            {
                RoutingSelfCheckCodes.StationNoScreen,
                RoutingSelfCheckCodes.ScreenDisabledButBound,
                RoutingSelfCheckCodes.TableNoScreen,
            },
            Codes(findings));
        Assert.Equal(table.TableId, Assert.Single(Single(findings, RoutingSelfCheckCodes.TableNoScreen).Refs).Uid);
    }

    [Fact]
    public void B21_AutoCreatedTable_InfoOnly()
    {
        var table = Table(1, "A01", autoCreated: true, name: "自动桌1");
        var composite = Screen(1, type: TerminalType.Composite, visibleStages: "Cook");
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [composite], tables: [table]));

        var finding = Assert.Single(findings);
        Assert.Equal(RoutingSelfCheckCodes.AutoCreatedTable, finding.Code);
        Assert.Equal(RoutingLevels.Info, finding.Level);
        Assert.Equal(RoutingActions.ConfigTable, finding.Action);
        Assert.Equal(1, finding.Impact.TableCount);
        Assert.Equal("自动桌1", Assert.Single(finding.Refs).Name);
        Assert.DoesNotContain(findings, f => f.Level == RoutingLevels.Warn);
    }

    [Fact]
    public void B22_PaneStationOverlap()
    {
        var station = Station(11, includeTypes: [TypeHot], name: "热菜档");
        var screen = Screen(1, visibleStages: "Prep", stations: [station.StationId], paneLayout: "Split2");
        var panes = new[]
        {
            Pane(screen.TerminalId, 0, [station.StationId], id: 1),
            Pane(screen.TerminalId, 1, [station.StationId], id: 2),
        };
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [screen], stations: [station], panes: panes));

        var finding = Assert.Single(findings);
        Assert.Equal(RoutingSelfCheckCodes.PaneStationOverlap, finding.Code);
        Assert.Equal(RoutingLevels.Error, finding.Level);
        Assert.Equal(RoutingActions.ConfigTerminal, finding.Action);
        Assert.Equal(1, finding.Impact.ScreenCount);
        Assert.Equal(1, finding.Impact.StationCount);
        Assert.Equal(
            new[] { (RoutingRefKinds.Screen, (Guid?)screen.TerminalId), (RoutingRefKinds.Station, (Guid?)station.StationId) },
            finding.Refs.Select(r => (r.Kind, r.Uid)).ToArray());
    }

    [Fact]
    public void B23_PaneCoverageGap()
    {
        var s1 = Station(11, sortOrder: 1);
        var s2 = Station(12, sortOrder: 2);
        var s3 = Station(13, sortOrder: 3, name: "汤档");
        var screen = Screen(1, visibleStages: "Prep", stations: [s1.StationId, s2.StationId, s3.StationId], paneLayout: "Split3");
        var panes = new[]
        {
            Pane(screen.TerminalId, 0, [s1.StationId], id: 1),
            Pane(screen.TerminalId, 1, [s2.StationId], id: 2),
            Pane(screen.TerminalId, 2, null, id: 3),
        };
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [screen], stations: [s1, s2, s3], panes: panes));

        var finding = Assert.Single(findings);
        Assert.Equal(RoutingSelfCheckCodes.PaneCoverageGap, finding.Code);
        Assert.Equal(RoutingLevels.Error, finding.Level);
        Assert.Equal(RoutingActions.ConfigTerminal, finding.Action);
        Assert.Equal(1, finding.Impact.ScreenCount);
        Assert.Equal(1, finding.Impact.StationCount);
        Assert.Equal(
            new[] { (RoutingRefKinds.Screen, (Guid?)screen.TerminalId), (RoutingRefKinds.Station, (Guid?)s3.StationId) },
            finding.Refs.Select(r => (r.Kind, r.Uid)).ToArray());
    }

    [Fact]
    public void B24_SinglePaneLayout_NeverReportsPaneItems()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item(stagePath: "Cook");
        var screen = Screen(1, visibleStages: "Cook", stations: [station.StationId]); // 默认 PaneLayout = Single
        var findings = RouteResolver.EvaluateSelfCheck(Model(screens: [screen], stations: [station], items: [item]));
        Assert.Empty(findings);
        Assert.DoesNotContain(findings, f => f.Code.StartsWith("PANE_", StringComparison.Ordinal));
    }

    [Fact]
    public void B25_DisabledItem_NotInSelfCheck_TraceStillWorks()
    {
        var station = Station(11, includeTypes: [TypeCold]);
        var screen = Screen(1, visibleStages: "Cook", stations: [station.StationId]);
        var item = Item(enabled: false, typeId: TypeHot); // 停用且无命中
        var model = Model(screens: [screen], stations: [station], items: [item]);

        // ActiveItems 排除停用品项 → 不报 STAGE_NO_STATION
        Assert.Empty(RouteResolver.EvaluateSelfCheck(model));

        // 追溯仍可查：item 级 ITEM_DISABLED；阶段按配置展开（Matched(i)==∅ → STAGE_NO_STATION，无接收屏 → ROLE_NO_SCREEN）
        var trace = RouteResolver.ResolveItemTrace(model, item);
        Assert.Contains(RouteTraceWarnings.ItemDisabled, trace.Warnings);
        Assert.False(trace.IsEnabled);
        Assert.All(trace.Stages, stage =>
        {
            Assert.Contains(RouteTraceWarnings.StageNoStation, stage.Warnings);
            Assert.Contains(RouteTraceWarnings.RoleNoScreen, stage.Warnings);
            Assert.Empty(stage.MatchedStations);
        });
    }

    [Fact]
    public void SelfCheckCatalog_TenCodes_FixedOrder_WithLevelAndAction()
    {
        Assert.Equal(
            new[]
            {
                "STATION_NO_SCREEN",
                "STAGE_NO_STATION",
                "ROLE_NO_SCREEN",
                "MULTI_STATION_SAME_STAGE",
                "SCREEN_NO_STATION",
                "SCREEN_DISABLED_BUT_BOUND",
                "AUTO_CREATED_TABLE",
                "TABLE_NO_SCREEN",
                "PANE_STATION_OVERLAP",
                "PANE_COVERAGE_GAP",
            },
            RoutingSelfCheckCodes.All.ToArray());

        Assert.Equal(RoutingLevels.Error, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.StationNoScreen));
        Assert.Equal(RoutingLevels.Error, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.StageNoStation));
        Assert.Equal(RoutingLevels.Error, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.RoleNoScreen));
        Assert.Equal(RoutingLevels.Error, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.MultiStationSameStage));
        Assert.Equal(RoutingLevels.Warn, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.ScreenNoStation));
        Assert.Equal(RoutingLevels.Warn, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.ScreenDisabledButBound));
        Assert.Equal(RoutingLevels.Info, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.AutoCreatedTable));
        Assert.Equal(RoutingLevels.Warn, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.TableNoScreen));
        Assert.Equal(RoutingLevels.Error, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.PaneStationOverlap));
        Assert.Equal(RoutingLevels.Error, RoutingSelfCheckCodes.LevelOf(RoutingSelfCheckCodes.PaneCoverageGap));

        Assert.Equal(RoutingActions.ConfigStation, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.StationNoScreen));
        Assert.Equal(RoutingActions.ConfigStation, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.StageNoStation));
        Assert.Equal(RoutingActions.ConfigTerminal, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.RoleNoScreen));
        Assert.Equal(RoutingActions.ConfigStation, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.MultiStationSameStage));
        Assert.Equal(RoutingActions.ConfigTerminal, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.ScreenNoStation));
        Assert.Equal(RoutingActions.ConfigTerminal, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.ScreenDisabledButBound));
        Assert.Equal(RoutingActions.ConfigTable, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.AutoCreatedTable));
        Assert.Equal(RoutingActions.ConfigTable, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.TableNoScreen));
        Assert.Equal(RoutingActions.ConfigTerminal, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.PaneStationOverlap));
        Assert.Equal(RoutingActions.ConfigTerminal, RoutingSelfCheckCodes.ActionOf(RoutingSelfCheckCodes.PaneCoverageGap));

        Assert.Equal(string.Empty, RoutingSelfCheckCodes.LevelOf("ROLE_MISMATCH")); // §3.4 明确不做
    }

    // ================= 品项可见性追溯（§4.3 / §13 B 组） =================

    [Fact]
    public void B28_Trace_MatchedBy_TableScope_AndMultiStationWarning()
    {
        var s1 = Station(11, sortOrder: 1, includeTypes: [TypeHot], name: "热菜制作1");
        var s2 = Station(12, sortOrder: 2, includeItems: [Fixture.Id(101)], name: "热菜制作2");
        var item = Item(code: "FOOD001", name: "宫保鸡丁");
        var t05 = Table(1, "A05", sortOrder: 1);
        var t06 = Table(2, "A06", sortOrder: 2);
        var cook1 = Screen(1, visibleStages: "Cook", stations: [s1.StationId, s2.StationId], tables: [t06.TableId, t05.TableId], name: "制作屏A");
        var cook2 = Screen(2, visibleStages: "Cook", stations: [s1.StationId, s2.StationId], name: "制作屏B");
        var model = Model(screens: [cook1, cook2], stations: [s1, s2], items: [item], tables: [t05, t06]);

        var trace = RouteResolver.ResolveItemTrace(model, item);

        Assert.Equal(item.ItemId, trace.ItemUid);
        Assert.Equal("FOOD001", trace.ItemCode);
        Assert.Equal("宫保鸡丁", trace.DishName);
        Assert.Equal(TypeHot, trace.DishTypeId);
        Assert.Equal("热菜", trace.DishTypeName);
        Assert.True(trace.IsEnabled);
        Assert.False(trace.IsSoldOut);
        Assert.Equal(new[] { Stage.Prep, Stage.Cook, Stage.Expo }, trace.StagePath);
        Assert.Equal(RouteStagePathSources.DishTypeDefault, trace.StagePathSource);
        Assert.Empty(trace.Warnings);
        Assert.Equal(new[] { Stage.Prep, Stage.Cook, Stage.Expo }, trace.Stages.Select(s => s.Stage).ToArray());

        var cook = trace.Stages[1];
        Assert.Equal(
            new[]
            {
                (s1.StationId, RouteMatchSources.TypeInclude, "ST-11", 1),
                (s2.StationId, RouteMatchSources.ItemInclude, "ST-12", 2),
            },
            cook.MatchedStations.Select(s => (s.StationId, s.MatchedBy, s.StationCode, s.SortOrder)).ToArray());
        Assert.Empty(cook.ExcludedStations);
        Assert.Equal(2, cook.ReceivingScreens.Count);

        // 按 (TerminalName, TerminalId) 升序：制作屏A 在前
        var first = cook.ReceivingScreens[0];
        Assert.Equal("制作屏A", first.TerminalName);
        Assert.Equal(cook1.TerminalId, first.TerminalId);
        Assert.Equal("SCR-1", first.TerminalCode);
        Assert.Equal(TerminalType.Station, first.Type);
        Assert.Null(first.Role);
        Assert.True(first.Online);
        Assert.True(first.EnableOperate);
        Assert.Equal("A05,A06", first.TableScope); // 按 DiningTable.SortOrder 拼 TableCode
        Assert.Equal(new[] { "A05", "A06" }, first.TableScopeTables.ToArray());
        Assert.Empty(first.TableScopeAreas);

        var second = cook.ReceivingScreens[1];
        Assert.Equal("制作屏B", second.TerminalName);
        Assert.Equal(RouteTableScopes.All, second.TableScope); // TableIds 空 = 全店
        Assert.Empty(second.TableScopeTables);
        Assert.Empty(second.TableScopeAreas);

        // MULTI_STATION_SAME_STAGE（C4：Cook 上两档口都被非综合屏覆盖）
        Assert.Contains(RouteTraceWarnings.MultiStationSameStage, cook.Warnings);
        // Prep / Expo 无屏 → ROLE_NO_SCREEN
        Assert.Contains(RouteTraceWarnings.RoleNoScreen, trace.Stages[0].Warnings);
        Assert.Contains(RouteTraceWarnings.RoleNoScreen, trace.Stages[2].Warnings);
    }

    [Fact]
    public void B30_Trace_StageFiltersMatchedStationsWithoutScreen_AndWarnsRoleNoScreen()
    {
        var station = Station(11, sortOrder: 1, includeTypes: [TypeHot], name: "热菜档");
        var item = Item(); // Prep,Cook,Expo
        var cookScreen = Screen(1, visibleStages: "Cook", stations: [station.StationId]);
        var model = Model(screens: [cookScreen], stations: [station], items: [item]);

        var trace = RouteResolver.ResolveItemTrace(model, item);

        var prep = trace.Stages[0];
        Assert.Empty(prep.MatchedStations);     // 本阶段无屏的命中档口被过滤（§4.3）
        Assert.Empty(prep.ExcludedStations);     // 不是反选排除
        Assert.Empty(prep.ReceivingScreens);
        Assert.Contains(RouteTraceWarnings.RoleNoScreen, prep.Warnings);
        Assert.DoesNotContain(RouteTraceWarnings.StageNoStation, prep.Warnings); // Matched(i) 非空

        var cook = trace.Stages[1];
        Assert.Equal(station.StationId, Assert.Single(cook.MatchedStations).StationId);
        Assert.DoesNotContain(RouteTraceWarnings.MultiStationSameStage, cook.Warnings);
    }

    [Fact]
    public void Trace_NoMatchedStation_StageWarningsFollowSection43()
    {
        var item = Item(typeId: TypeHot);
        var trace = RouteResolver.ResolveItemTrace(Model(items: [item]), item);

        // §4.3 逐字段口径：STAGE_NO_STATION 每阶段都带；ROLE_NO_SCREEN 判据是该阶段 ReceivingScreens==∅
        // （与自检 #3 的「Matched(i)≠∅」互斥口径不同，trace 按 §4.3 原文实现）
        Assert.All(trace.Stages, stage =>
        {
            Assert.Contains(RouteTraceWarnings.StageNoStation, stage.Warnings);
            Assert.Contains(RouteTraceWarnings.RoleNoScreen, stage.Warnings);
            Assert.Empty(stage.MatchedStations);
            Assert.Empty(stage.ReceivingScreens);
        });
    }

    [Fact]
    public void C3_StagePath_FromDishTypeDefault_NormalizedByStagePathParser()
    {
        Assert.Equal(new[] { Stage.Prep, Stage.Cook, Stage.Expo }, RouteResolver.StagePath(Item(stagePath: null)));
        Assert.Equal(new[] { Stage.Prep, Stage.Cook, Stage.Expo }, RouteResolver.StagePath(Item(stagePath: "  ")));
        Assert.Equal(new[] { Stage.Prep, Stage.Expo }, RouteResolver.StagePath(Item(stagePath: "Expo,Prep")));
        Assert.Equal(new[] { Stage.Cook }, RouteResolver.StagePath(Item(stagePath: "Cook,Cook")));
        Assert.Equal(new[] { Stage.Expo }, RouteResolver.StagePath(Item(stagePath: "Wok"))); // StagePathParser：全非法 → [Expo]

        var item = Item(stagePath: "Prep,Expo");
        var trace = RouteResolver.ResolveItemTrace(Model(), item);
        Assert.Equal(new[] { Stage.Prep, Stage.Expo }, trace.StagePath);
        Assert.Equal(RouteStagePathSources.DishTypeDefault, trace.StagePathSource);
        Assert.Equal(2, trace.Stages.Count);
    }

    [Fact]
    public void Trace_TableScope_TablesAreasUnion_AndAreaOnly()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item(stagePath: "Cook");
        var tA = Table(1, "A05", sortOrder: 1);
        var tB = Table(2, "A06", sortOrder: 2);
        var both = Screen(1, visibleStages: "Cook", stations: [station.StationId], tables: [tB.TableId, tA.TableId], areas: "大厅, 包间", name: "屏1");
        var areaOnly = Screen(2, visibleStages: "Cook", stations: [station.StationId], areas: "露台", name: "屏2");
        var model = Model(screens: [both, areaOnly], stations: [station], items: [item], tables: [tA, tB]);

        var screens = Assert.Single(RouteResolver.ResolveItemTrace(model, item).Stages).ReceivingScreens;
        Assert.Equal(2, screens.Count);

        Assert.Equal("A05,A06,区域:大厅,区域:包间", screens[0].TableScope); // 桌台按 SortOrder；区域按配置序
        Assert.Equal(new[] { "A05", "A06" }, screens[0].TableScopeTables.ToArray());
        Assert.Equal(new[] { "大厅", "包间" }, screens[0].TableScopeAreas.ToArray());

        Assert.Equal("区域:露台", screens[1].TableScope);
        Assert.Empty(screens[1].TableScopeTables);
        Assert.Equal(new[] { "露台" }, screens[1].TableScopeAreas.ToArray());
    }

    [Fact]
    public void EmptyStationIds_IsNotAllStations_WhileEmptyTableIds_IsAllTables()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item(stagePath: "Cook");
        var stationScreenNoStations = Screen(1, visibleStages: "Cook", stations: null);
        var composite = Screen(2, type: TerminalType.Composite, visibleStages: "Cook", stations: null);

        // StationIds 空 = 不绑任何档口 → 档口屏永远收不到（与 TableIds 空 = 全店相反）
        Assert.Empty(RouteResolver.BuildReceivingScreens(Stage.Cook, [station], [stationScreenNoStations]));
        // 综合屏未绑档口 = 不约束（可收）
        var receiving = RouteResolver.BuildReceivingScreens(Stage.Cook, [station], [stationScreenNoStations, composite]);
        Assert.Equal(composite.TerminalId, Assert.Single(receiving).TerminalId);

        // 自检：档口屏无档口 → SCREEN_NO_STATION；TableIds/TableAreaIds 都空 = 覆盖全店 → 无 TABLE_NO_SCREEN
        var table = Table(1, "A01");
        var stationScreen = Screen(3, visibleStages: "Cook", stations: [station.StationId]);
        var findings = RouteResolver.EvaluateSelfCheck(Model(
            screens: [stationScreen, stationScreenNoStations, composite],
            stations: [station],
            items: [item],
            tables: [table]));
        Assert.Equal(new[] { RoutingSelfCheckCodes.ScreenNoStation }, Codes(findings));
    }

    [Fact]
    public void Trace_ReceivingScreens_TruncatedAt200_WithWarning()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item(stagePath: "Cook");
        var screens = Enumerable.Range(1, 201)
            .Select(i => Screen(i, visibleStages: "Cook", stations: [station.StationId], name: $"屏{i:D3}"))
            .ToArray();

        var trace = RouteResolver.ResolveItemTrace(Model(screens: screens, stations: [station], items: [item]), item);
        var cook = Assert.Single(trace.Stages);
        Assert.Equal(RouteResolver.MaxReceivingScreens, cook.ReceivingScreens.Count);
        Assert.Equal("屏001", cook.ReceivingScreens[0].TerminalName);
        Assert.Equal("屏200", cook.ReceivingScreens[^1].TerminalName); // 先排序再截断
        Assert.Contains(RouteTraceWarnings.ScreenListTruncated, trace.Warnings);

        var trace200 = RouteResolver.ResolveItemTrace(Model(screens: screens.Take(200).ToArray(), stations: [station], items: [item]), item);
        Assert.Equal(200, Assert.Single(trace200.Stages).ReceivingScreens.Count);
        Assert.DoesNotContain(RouteTraceWarnings.ScreenListTruncated, trace200.Warnings);
    }

    [Fact]
    public void Trace_MatchedStations_TruncatedAt200()
    {
        var stations = Enumerable.Range(1, 201)
            .Select(i => Station(100 + i, sortOrder: i, includeTypes: [TypeHot], name: $"档口{i:D3}"))
            .ToArray();
        var screen = Screen(1, visibleStages: "Cook", stations: stations.Select(s => s.StationId).ToArray());
        var item = Item(stagePath: "Cook");
        var trace = RouteResolver.ResolveItemTrace(
            Model(screens: [screen], stations: stations, items: [item]),
            item);

        var cook = Assert.Single(trace.Stages);
        Assert.Equal(RouteResolver.MaxMatchedStations, cook.MatchedStations.Count);
        Assert.Equal("档口001", cook.MatchedStations[0].StationName);
        Assert.Equal(RouteMatchSources.TypeInclude, cook.MatchedStations[0].MatchedBy);
    }

    [Fact]
    public void Trace_ExcludedStations_CappedAt20()
    {
        var stations = Enumerable.Range(1, 21)
            .Select(i => Station(100 + i, sortOrder: i, includeTypes: [TypeHot], excludeItems: [Fixture.Id(101)], name: $"档口{i:D2}"))
            .ToArray();
        var item = Item(stagePath: "Cook");
        var trace = RouteResolver.ResolveItemTrace(Model(stations: stations, items: [item]), item);

        var cook = Assert.Single(trace.Stages);
        Assert.Equal(RouteResolver.MaxExcludedStations, cook.ExcludedStations.Count);
        Assert.All(cook.ExcludedStations, e => Assert.Equal(RouteMatchSources.TypeIncludeExclude, e.Reason));
    }

    [Fact]
    public void Trace_ItemWarnings_DisabledAndSoldOut()
    {
        var item = Item(stagePath: "Cook", enabled: false, soldOut: true);
        var trace = RouteResolver.ResolveItemTrace(Model(), item);
        Assert.Equal(
            new[] { RouteTraceWarnings.ItemDisabled, RouteTraceWarnings.ItemSoldOut },
            trace.Warnings.ToArray());
    }

    [Fact]
    public void Trace_CompositeScreen_ReceivesWithoutStationBinding()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item(stagePath: "Cook");
        var composite = Screen(1, type: TerminalType.Composite, visibleStages: "Cook", stations: null);
        var trace = RouteResolver.ResolveItemTrace(Model(screens: [composite], stations: [station], items: [item]), item);

        // 综合屏不受档口交集约束：ReceivingScreens 仍含它；ReceivingScreens≠∅ → 不报 ROLE_NO_SCREEN
        var cook = Assert.Single(trace.Stages);
        Assert.Equal(composite.TerminalId, Assert.Single(cook.ReceivingScreens).TerminalId);
        Assert.DoesNotContain(RouteTraceWarnings.RoleNoScreen, cook.Warnings);
    }

    // ================= 矩阵四态（§5.1 / §13 B37） =================

    [Fact]
    public void B37_MatrixCell_FourStates_MutuallyExclusive()
    {
        var a = Station(11, sortOrder: 1, includeTypes: [TypeHot], name: "档口A");
        var b = Station(12, sortOrder: 2, includeTypes: [TypeHot], name: "档口B");
        var c = Station(13, sortOrder: 3, includeTypes: [TypeHot], name: "档口C");
        var d = Station(14, sortOrder: 4, includeTypes: [TypeCold], name: "档口D");
        var item = Item(code: "FOOD001", name: "宫保鸡丁"); // 默认 Path = Prep,Cook,Expo

        var full = Screen(1, visibleStages: "Prep,Cook,Expo", stations: [a.StationId], name: "A屏");
        var cookOnly = Screen(2, visibleStages: "Cook", stations: [b.StationId], name: "B屏");
        var model = Model(screens: [full, cookOnly], stations: [a, b, c, d], items: [item]);

        var cellA = RouteResolver.BuildMatrixCell(model, item, a);
        Assert.Equal(a.StationId, cellA.StationId);
        Assert.Equal(RouteCellState.Active, cellA.State);
        Assert.Equal(RouteMatchSources.TypeInclude, cellA.MatchedBy);
        Assert.Equal(new[] { Stage.Prep, Stage.Cook, Stage.Expo }, cellA.ServedStages.ToArray());
        Assert.Empty(cellA.MissingStages);

        var cellB = RouteResolver.BuildMatrixCell(model, item, b);
        Assert.Equal(RouteCellState.Skipped, cellB.State);
        Assert.Equal(RouteMatchSources.TypeInclude, cellB.MatchedBy);
        Assert.Equal(new[] { Stage.Cook }, cellB.ServedStages.ToArray());
        Assert.Equal(new[] { Stage.Prep, Stage.Expo }, cellB.MissingStages.ToArray());

        var cellC = RouteResolver.BuildMatrixCell(model, item, c);
        Assert.Equal(RouteCellState.ActiveNoScreen, cellC.State);
        Assert.Equal(RouteMatchSources.TypeInclude, cellC.MatchedBy);
        Assert.Empty(cellC.ServedStages);
        Assert.Equal(new[] { Stage.Prep, Stage.Cook, Stage.Expo }, cellC.MissingStages.ToArray());

        var cellD = RouteResolver.BuildMatrixCell(model, item, d);
        Assert.Equal(RouteCellState.None, cellD.State);
        Assert.Null(cellD.MatchedBy);
        Assert.Empty(cellD.ServedStages);
        Assert.Empty(cellD.MissingStages);

        // 四态互斥：1 品项 × 4 档口，每格只落一态
        var states = new[] { cellA.State, cellB.State, cellC.State, cellD.State };
        Assert.Equal(4, states.Distinct().Count());

        // RouteContext 预编译入口与 RouteModel 入口结果一致（唯一真源）
        var context = RouteResolver.Compile(model);
        Assert.Equal(RouteCellState.Active, RouteResolver.BuildMatrixCell(context, item, a).State);
        Assert.Equal(RouteCellState.Skipped, RouteResolver.BuildMatrixCell(context, item, b).State);
        Assert.Equal(RouteCellState.ActiveNoScreen, RouteResolver.BuildMatrixCell(context, item, c).State);
        Assert.Equal(RouteCellState.None, RouteResolver.BuildMatrixCell(context, item, d).State);
    }

    [Fact]
    public void BuildMatrixCell_MatchedBy_ItemInclude_And_DisabledOrDeletedStationIsNone()
    {
        var itemInclude = Station(11, sortOrder: 1, includeItems: [Fixture.Id(101)]);
        var disabled = Station(12, sortOrder: 2, includeTypes: [TypeHot], enabled: false);
        var deleted = Station(13, sortOrder: 3, includeTypes: [TypeHot], deleted: true);
        var item = Item(stagePath: "Cook");
        var screen = Screen(1, visibleStages: "Cook", stations: [itemInclude.StationId, disabled.StationId, deleted.StationId]);
        var model = Model(screens: [screen], stations: [itemInclude, disabled, deleted], items: [item]);

        var cell = RouteResolver.BuildMatrixCell(model, item, itemInclude);
        Assert.Equal(RouteCellState.Active, cell.State);
        Assert.Equal(RouteMatchSources.ItemInclude, cell.MatchedBy);

        // 停用/删除档口不在 Matched(i) 内 → None（与 StationMatcher.Match 同口径）
        Assert.Equal(RouteCellState.None, RouteResolver.BuildMatrixCell(model, item, disabled).State);
        Assert.Equal(RouteCellState.None, RouteResolver.BuildMatrixCell(model, item, deleted).State);
    }

    [Fact]
    public void BuildMatrixCell_EmptyModel_IsNone()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item();
        var cell = RouteResolver.BuildMatrixCell(RouteModel.Empty, item, station);
        Assert.Equal(RouteCellState.None, cell.State);
        Assert.Null(cell.MatchedBy);
        Assert.Empty(cell.ServedStages);
        Assert.Empty(cell.MissingStages);
    }

    [Fact]
    public void BuildReceivingScreens_NullInputs_ReturnEmpty()
    {
        Assert.Empty(RouteResolver.BuildReceivingScreens(Stage.Cook, null, null));
        Assert.Empty(RouteResolver.BuildReceivingScreens(Stage.Cook, null, [Screen(1, visibleStages: "Cook", stations: [Fixture.Id(11)])]));
    }

    [Fact]
    public void Compile_NullModel_IsEmptyContext()
    {
        var station = Station(11, includeTypes: [TypeHot]);
        var item = Item();
        Assert.Empty(RouteResolver.EvaluateSelfCheck(RouteResolver.Compile(null)));
        Assert.Equal(3, RouteResolver.ResolveItemTrace(RouteResolver.Compile(null), item).Stages.Count); // 仍按 Path 展开
        Assert.Equal(RouteCellState.None, RouteResolver.BuildMatrixCell(RouteResolver.Compile(null), item, station).State);
    }

    [Fact]
    public void ParseGuidSet_And_ParseAreaList_AreLenient()
    {
        // 规范化格式 ,a,b, 与裸 a,b 等价；非法项丢弃不抛
        var a = Fixture.Id(1);
        var b = Fixture.Id(2);
        Assert.Equal(new[] { a, b }, RouteResolver.ParseGuidSet($",{a},{b},").OrderBy(x => x).ToArray());
        Assert.Equal(new[] { a, b }, RouteResolver.ParseGuidSet($"{b},{a},not-a-guid").OrderBy(x => x).ToArray());
        Assert.Empty(RouteResolver.ParseGuidSet(null));
        Assert.Empty(RouteResolver.ParseGuidSet("  ,  "));

        Assert.Equal(new[] { "大厅", "包间" }, RouteResolver.ParseAreaList(" 大厅 , 包间 ,,大厅").ToArray());
        Assert.Empty(RouteResolver.ParseAreaList(null));
        Assert.Empty(RouteResolver.ParseAreaList(" , "));
    }

    [Fact]
    public void Scale_2000Items_50Stations_50Screens_UnderLooseThreshold()
    {
        // 设计 §3.5 规模：2000 品项 × 50 档口 × 50 屏（宽松阈值 < 1000ms；纯内存 0 IO；Compile 一次后复用）
        var stations = Enumerable.Range(1, 50)
            .Select(i => Station(1000 + i, sortOrder: i, includeTypes: [TypeHot], name: $"档口{i:D2}"))
            .ToArray();
        var items = Enumerable.Range(1, 2000)
            .Select(i => Item(id: 10_000 + i, code: $"FOOD{i:D5}", name: $"菜品{i}"))
            .ToArray();
        var screens = Enumerable.Range(1, 50)
            .Select(i => Screen(i, visibleStages: "Prep,Cook,Expo", stations: [stations[i - 1].StationId], name: $"屏{i:D2}"))
            .ToArray();
        var model = Model(screens: screens, stations: stations, items: items);

        var swCompile = Stopwatch.StartNew();
        var context = RouteResolver.Compile(model);
        swCompile.Stop();
        var swSelf = Stopwatch.StartNew();
        var findings = RouteResolver.EvaluateSelfCheck(context);
        swSelf.Stop();
        var swMatrix = Stopwatch.StartNew();
        var stateTally = new int[4];
        foreach (var item in items)
        {
            foreach (var station in stations)
            {
                stateTally[(int)RouteResolver.BuildMatrixCell(context, item, station).State]++;
            }
        }

        swMatrix.Stop();

        Assert.Equal(2000 * 50, stateTally.Sum());
        Assert.Equal(2000 * 50, stateTally[(int)RouteCellState.Active]);
        Assert.Equal(2000 * 3, findings.Count); // 每品项 × 3 工序：MULTI_STATION_SAME_STAGE（最坏规模）
        var elapsed = swCompile.ElapsedMilliseconds + swSelf.ElapsedMilliseconds + swMatrix.ElapsedMilliseconds;

        // 算法量级哨兵：设计 §3.5 的「< 1000ms 宽松阈值」由卡 2 的 RoutingCache 重建单测（独占进程）断言；
        // 本纯函数单测在全量并行跑（Api/Infra 测试同机抢 CPU）时墙钟不可靠，阈值放到 5000ms 只拦量级回归
        // （单跑实测：Compile 22ms + SelfCheck 290ms + Matrix 10 万格 85ms ≈ 0.4s，仍在 1000ms 内）。
        Assert.True(elapsed < 5000, $"Compile {swCompile.ElapsedMilliseconds}ms + SelfCheck {swSelf.ElapsedMilliseconds}ms + Matrix(10 万格) {swMatrix.ElapsedMilliseconds}ms = {elapsed}ms（应 < 5000ms）");
    }
}
