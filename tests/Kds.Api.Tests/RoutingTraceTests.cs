namespace Kds.Api.Tests;

using System.Net;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Core.Engine;
using Kds.Core.Reference;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Kds.Api.Tests.RoutingTestSupport;

/// <summary>
/// 品项可见性追溯 <c>GET /api/Admin/Routing/Trace</c> 验收（设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c>
/// §4.1–§4.4 / §13 B 组 B28–B36；§14 卡 3）。
/// </summary>
/// <remarks>
/// 全部走真宿主（<see cref="KdsApiTestHost"/>）；断言读原始 JSON 锁字段名（§4.2 输出结构）。
/// </remarks>
public sealed class RoutingTraceTests
{
    // ═══════════════════════════ B28 ═══════════════════════════

    [Fact]
    public async Task B28_Normal_trace_returns_full_structure_and_matched_by_and_table_scope()
    {
        var typeId = Guid.NewGuid();
        var dishId = Guid.NewGuid();
        var stationType = Guid.NewGuid(); // TypeInclude（sort 1）
        var stationItem = Guid.NewGuid(); // ItemInclude（sort 2）
        var scrCook1 = Guid.NewGuid();
        var scrCook2 = Guid.NewGuid();
        var scrPrep1 = Guid.NewGuid();
        var scrPrep2 = Guid.NewGuid();
        var scrExpo1 = Guid.NewGuid();
        var scrExpo2 = Guid.NewGuid();
        var table1 = Guid.NewGuid();
        var table2 = Guid.NewGuid();

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;

        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, typeId, "HOT", "Prep,Cook,Expo", typeName: "热菜"));
            db.DishItems.Add(NewDish(storeId, dishId, "FOOD001", typeId, name: "宫保鸡丁"));
            db.Stations.Add(NewStation(storeId, stationType, "T1-ST-HTC01", includeTypeIds: Csv(typeId), sortOrder: 1, name: "热菜切配1"));
            db.Stations.Add(NewStation(storeId, stationItem, "T1-ST-HTC03", includeItemIds: Csv(dishId), sortOrder: 2, name: "热菜制作2"));
            db.DiningTables.Add(NewTable(storeId, table1, "A05", "大厅", sortOrder: 5, tableName: "5号桌"));
            db.DiningTables.Add(NewTable(storeId, table2, "A06", "大厅", sortOrder: 6, tableName: "6号桌"));

            // Cook 两块屏：制作屏1 指定两桌；制作屏2 不限桌台
            db.TerminalConfigs.AddRange(
                NewScreen(storeId, scrCook1, "T1-SCR-COOK-01", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationType], tableIds: [table1, table2], name: "制作屏1"),
                NewScreen(storeId, scrCook2, "T1-SCR-COOK-02", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationItem], name: "制作屏2"),
                NewScreen(storeId, scrPrep1, "T1-SCR-PREP-01", TerminalType.Station, Stage.Prep, "Prep", stationIds: [stationType], name: "切配屏1"),
                NewScreen(storeId, scrPrep2, "T1-SCR-PREP-02", TerminalType.Station, Stage.Prep, "Prep", stationIds: [stationItem], name: "切配屏2"),
                NewScreen(storeId, scrExpo1, "T1-SCR-EXPO-01", TerminalType.Station, Stage.Expo, "Expo", stationIds: [stationType], name: "传菜屏1"),
                NewScreen(storeId, scrExpo2, "T1-SCR-EXPO-02", TerminalType.Station, Stage.Expo, "Expo", stationIds: [stationItem], name: "传菜屏2"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        // 制作屏1 在线（SignalR 连接登记），制作屏2 离线
        host.Services.GetRequiredService<TerminalPresenceService>().Register("conn-b28", scrCook1);

        using var doc = await GetJsonAsync(host.Client, $"{TracePath}?itemCode=FOOD001");
        var root = doc.RootElement;
        Assert.Equal("OK", RoutingJson.Text(root, "ErrorCode"));
        var item = RoutingJson.Prop(root, "Item");

        // 顶层逐字段
        Assert.Equal(dishId, RoutingJson.Uid(item, "ItemUid"));
        Assert.Equal("FOOD001", RoutingJson.Text(item, "ItemCode"));
        Assert.Equal("宫保鸡丁", RoutingJson.Text(item, "DishName"));
        Assert.Equal(typeId, RoutingJson.Uid(item, "DishTypeId"));
        Assert.Equal("热菜", RoutingJson.Text(item, "DishTypeName"));
        Assert.True(RoutingJson.Flag(item, "IsEnabled"));
        Assert.False(RoutingJson.Flag(item, "IsSoldOut"));
        Assert.Equal(["Prep", "Cook", "Expo"], RoutingJson.Strings(item, "StagePath"));
        Assert.Equal("DishTypeDefault", RoutingJson.Text(item, "StagePathSource"));
        Assert.Empty(RoutingJson.Strings(item, "Warnings"));
        var checkedAt = RoutingJson.Prop(item, "CheckedAt").GetDateTimeOffset();
        Assert.Equal(TimeSpan.Zero, checkedAt.Offset - TimeZoneInfo.Local.GetUtcOffset(checkedAt));
        Assert.Equal(0, checkedAt.Ticks % TimeSpan.TicksPerSecond);
        Assert.True(RoutingJson.Long(item, "CacheRevision") > 0);

        var stages = RoutingJson.Items(item, "Stages");
        Assert.Equal(3, stages.Count);
        Assert.Equal(["Prep", "Cook", "Expo"], stages.Select(s => RoutingJson.Text(s, "Stage")).ToList());

        // Cook 阶段：2 档口（TypeInclude 在前、ItemInclude 在后）
        var cook = stages[1];
        var matched = RoutingJson.Items(cook, "MatchedStations");
        Assert.Equal(2, matched.Count);
        Assert.Equal(stationType, RoutingJson.Uid(matched[0], "StationId"));
        Assert.Equal("T1-ST-HTC01", RoutingJson.Text(matched[0], "StationCode"));
        Assert.Equal("热菜切配1", RoutingJson.Text(matched[0], "StationName"));
        Assert.Equal(1, RoutingJson.Int(matched[0], "SortOrder"));
        Assert.Equal("TypeInclude", RoutingJson.Text(matched[0], "MatchedBy"));
        Assert.Equal(stationItem, RoutingJson.Uid(matched[1], "StationId"));
        Assert.Equal("T1-ST-HTC03", RoutingJson.Text(matched[1], "StationCode"));
        Assert.Equal("热菜制作2", RoutingJson.Text(matched[1], "StationName"));
        Assert.Equal(2, RoutingJson.Int(matched[1], "SortOrder"));
        Assert.Equal("ItemInclude", RoutingJson.Text(matched[1], "MatchedBy"));
        Assert.Empty(RoutingJson.Items(cook, "ExcludedStations"));

        // Cook 接收屏：两块，按 (TerminalName, TerminalId) 升序
        var screens = RoutingJson.Items(cook, "ReceivingScreens");
        Assert.Equal(2, screens.Count);
        Assert.Equal(scrCook1, RoutingJson.Uid(screens[0], "TerminalId"));
        Assert.Equal("T1-SCR-COOK-01", RoutingJson.Text(screens[0], "TerminalCode"));
        Assert.Equal("制作屏1", RoutingJson.Text(screens[0], "TerminalName"));
        Assert.Equal("Cook", RoutingJson.Text(screens[0], "Role"));
        Assert.Equal("Station", RoutingJson.Text(screens[0], "Type"));
        Assert.True(RoutingJson.Flag(screens[0], "Online"));
        Assert.True(RoutingJson.Flag(screens[0], "EnableOperate"));
        Assert.Equal("A05,A06", RoutingJson.Text(screens[0], "TableScope"));
        Assert.Equal(["A05", "A06"], RoutingJson.Strings(screens[0], "TableScopeTables"));
        Assert.Empty(RoutingJson.Strings(screens[0], "TableScopeAreas"));

        Assert.Equal(scrCook2, RoutingJson.Uid(screens[1], "TerminalId"));
        Assert.Equal("制作屏2", RoutingJson.Text(screens[1], "TerminalName"));
        Assert.False(RoutingJson.Flag(screens[1], "Online"));
        Assert.Equal("All", RoutingJson.Text(screens[1], "TableScope"));
        Assert.Empty(RoutingJson.Strings(screens[1], "TableScopeTables"));
        Assert.Empty(RoutingJson.Strings(screens[1], "TableScopeAreas"));

        // Cook Warnings：同阶段两个非综合屏档口 → MULTI_STATION_SAME_STAGE
        Assert.Contains("MULTI_STATION_SAME_STAGE", RoutingJson.Strings(cook, "Warnings"));
        Assert.DoesNotContain("STAGE_NO_STATION", RoutingJson.Strings(cook, "Warnings"));
        Assert.DoesNotContain("ROLE_NO_SCREEN", RoutingJson.Strings(cook, "Warnings"));
    }

    [Fact]
    public async Task B28b_Trace_table_scope_includes_area_fragment_when_screen_binds_areas()
    {
        var typeId = Guid.NewGuid();
        var dishId = Guid.NewGuid();
        var stationId = Guid.NewGuid();
        var screenId = Guid.NewGuid();

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, typeId, "HOT", "Cook"));
            db.DishItems.Add(NewDish(storeId, dishId, "A001", typeId));
            db.Stations.Add(NewStation(storeId, stationId, "S1", includeTypeIds: Csv(typeId)));
            db.TerminalConfigs.Add(NewScreen(
                storeId,
                screenId,
                "SCR-1",
                TerminalType.Station,
                Stage.Cook,
                "Cook",
                stationIds: [stationId],
                areaIds: "大厅, 包间",
                name: "制作屏"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        using var doc = await GetJsonAsync(host.Client, $"{TracePath}?itemCode=A001");
        var stage = RoutingJson.Items(RoutingJson.Prop(doc.RootElement, "Item"), "Stages")[0];
        var screenEl = RoutingJson.Items(stage, "ReceivingScreens")[0];
        var areas = RoutingJson.Strings(screenEl, "TableScopeAreas");
        // 区域来自快照投影（TerminalState.TableAreaIds 为集合，序由 Builder 归一）；只锁集合与 TableScope 拼装格式
        Assert.Equal(2, areas.Count);
        Assert.Contains("大厅", areas);
        Assert.Contains("包间", areas);
        Assert.Equal(string.Join(",", areas.Select(a => $"区域:{a}")), RoutingJson.Text(screenEl, "TableScope"));
        Assert.Empty(RoutingJson.Strings(screenEl, "TableScopeTables"));
    }

    // ═══════════════════════════ B29 ═══════════════════════════

    [Fact]
    public async Task B29_Excluded_station_lists_type_include_exclude_reason()
    {
        var typeId = Guid.NewGuid();
        var dishId = Guid.NewGuid();
        var stationOk = Guid.NewGuid();
        var stationExcluded = Guid.NewGuid();

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, typeId, "HOT", "Cook"));
            db.DishItems.Add(NewDish(storeId, dishId, "D001", typeId));
            db.Stations.Add(NewStation(storeId, stationOk, "S-OK", includeTypeIds: Csv(typeId), sortOrder: 0, name: "热菜档"));
            db.Stations.Add(NewStation(storeId, stationExcluded, "S-EX", includeTypeIds: Csv(typeId), excludeItemIds: Csv(dishId), sortOrder: 1, name: "凉菜档"));
            db.TerminalConfigs.Add(NewScreen(storeId, Guid.NewGuid(), "SCR-1", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationOk], name: "制作屏"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        using var doc = await GetJsonAsync(host.Client, $"{TracePath}?itemCode=D001");
        var stageEl = RoutingJson.Items(RoutingJson.Prop(doc.RootElement, "Item"), "Stages")[0];
        var matched = RoutingJson.Items(stageEl, "MatchedStations");
        Assert.Single(matched);
        Assert.Equal(stationOk, RoutingJson.Uid(matched[0], "StationId"));
        Assert.DoesNotContain(matched, x => RoutingJson.Uid(x, "StationId") == stationExcluded);

        var excluded = RoutingJson.Items(stageEl, "ExcludedStations");
        var entry = Assert.Single(excluded);
        Assert.Equal(stationExcluded, RoutingJson.Uid(entry, "StationId"));
        Assert.Equal("凉菜档", RoutingJson.Text(entry, "StationName"));
        Assert.Equal("TypeIncludeExclude", RoutingJson.Text(entry, "Reason"));
    }

    // ═══════════════════════════ B30 ═══════════════════════════

    [Fact]
    public async Task B30_Matched_station_without_screen_for_stage_is_filtered_and_warns_role_no_screen()
    {
        var typeId = Guid.NewGuid();
        var dishId = Guid.NewGuid();
        var stationId = Guid.NewGuid();

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, typeId, "HOT", "Prep,Cook,Expo"));
            db.DishItems.Add(NewDish(storeId, dishId, "D001", typeId));
            db.Stations.Add(NewStation(storeId, stationId, "S1", includeTypeIds: Csv(typeId)));
            // 只给 Cook / Expo 屏，Prep 无屏
            db.TerminalConfigs.AddRange(
                NewScreen(storeId, Guid.NewGuid(), "SCR-COOK", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationId], name: "制作屏"),
                NewScreen(storeId, Guid.NewGuid(), "SCR-EXPO", TerminalType.Station, Stage.Expo, "Expo", stationIds: [stationId], name: "传菜屏"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        using var doc = await GetJsonAsync(host.Client, $"{TracePath}?itemCode=D001");
        var stages = RoutingJson.Items(RoutingJson.Prop(doc.RootElement, "Item"), "Stages");
        Assert.Equal(3, stages.Count);

        var prep = stages[0];
        Assert.Equal("Prep", RoutingJson.Text(prep, "Stage"));
        Assert.Empty(RoutingJson.Items(prep, "MatchedStations"));
        Assert.Empty(RoutingJson.Items(prep, "ExcludedStations"));
        Assert.Contains("ROLE_NO_SCREEN", RoutingJson.Strings(prep, "Warnings"));

        var cook = stages[1];
        var matched = RoutingJson.Items(cook, "MatchedStations");
        Assert.Equal(stationId, RoutingJson.Uid(Assert.Single(matched), "StationId"));
        Assert.Empty(RoutingJson.Items(cook, "ExcludedStations"));
        Assert.DoesNotContain("ROLE_NO_SCREEN", RoutingJson.Strings(cook, "Warnings"));
    }

    // ═══════════════════════════ B31 ═══════════════════════════

    [Fact]
    public async Task B31_Unknown_item_code_returns_404_ITEM_NOT_FOUND_with_chinese_message()
    {
        await using var host = await StartConfiguredAsync();

        var error = await GetErrorAsync(host.Client, $"{TracePath}?itemCode=NOT-EXIST", HttpStatusCode.NotFound);

        Assert.Equal("ITEM_NOT_FOUND", error.ErrorCode);
        Assert.Equal("ItemNotFound:NOT-EXIST", error.Reason);
        Assert.Contains("品项不存在", error.ErrorMessage);
        Assert.Contains("NOT-EXIST", error.ErrorMessage);
    }

    [Fact]
    public void Error_code_ITEM_NOT_FOUND_is_registered_with_404_and_chinese_text()
    {
        Assert.Equal("ITEM_NOT_FOUND", ErrorCode.ItemNotFound.ToWireName());
        Assert.Equal(404, ErrorCodeHttpStatus.Map("ITEM_NOT_FOUND"));
        Assert.Equal(404, ApiError.From(ErrorCode.ItemNotFound).HttpStatus);
        Assert.Equal("品项不存在", ErrorCodeText.Describe(ErrorCode.ItemNotFound));
    }

    // ═══════════════════════════ B32 ═══════════════════════════

    [Fact]
    public async Task B32_Invalid_arguments_return_400_with_specific_reason()
    {
        var dishId = Guid.NewGuid();
        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, Guid.NewGuid(), "T", "Cook"));
            db.DishItems.Add(NewDish(storeId, dishId, "D001", null));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        // 两者都缺（含全空白 itemCode 视为未提供）
        var required = await GetErrorAsync(host.Client, TracePath, HttpStatusCode.BadRequest);
        Assert.Equal("VALIDATION_FAILED", required.ErrorCode);
        Assert.Equal("ItemKeyRequired", required.Reason);

        var blank = await GetErrorAsync(host.Client, $"{TracePath}?itemCode=%20%20", HttpStatusCode.BadRequest);
        Assert.Equal("VALIDATION_FAILED", blank.ErrorCode);
        Assert.Equal("ItemKeyRequired", blank.Reason);

        // 两者都给
        var ambiguous = await GetErrorAsync(host.Client, $"{TracePath}?itemCode=D001&itemUid={dishId}", HttpStatusCode.BadRequest);
        Assert.Equal("VALIDATION_FAILED", ambiguous.ErrorCode);
        Assert.Equal("ItemKeyAmbiguous", ambiguous.Reason);

        // itemCode 65 字符
        var tooLong = await GetErrorAsync(host.Client, $"{TracePath}?itemCode={new string('A', 65)}", HttpStatusCode.BadRequest);
        Assert.Equal("VALIDATION_FAILED", tooLong.ErrorCode);
        Assert.Equal("ItemCodeTooLong", tooLong.Reason);

        // itemUid 非 GUID
        var badUid = await GetErrorAsync(host.Client, $"{TracePath}?itemUid=not-a-guid", HttpStatusCode.BadRequest);
        Assert.Equal("VALIDATION_FAILED", badUid.ErrorCode);
        Assert.Equal("InvalidItemUid", badUid.Reason);
    }

    // ═══════════════════════════ B33 ═══════════════════════════

    [Fact]
    public async Task B33_Item_uid_lookup_matches_code_lookup_and_soft_deleted_item_is_404()
    {
        var typeId = Guid.NewGuid();
        var dishId = Guid.NewGuid();
        var deletedId = Guid.NewGuid();
        var stationId = Guid.NewGuid();

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, typeId, "HOT", "Cook"));
            db.DishItems.Add(NewDish(storeId, dishId, "D001", typeId, name: "宫保鸡丁"));
            db.DishItems.Add(NewDish(storeId, deletedId, "D-GONE", typeId, name: "已删品项", deleted: true));
            db.Stations.Add(NewStation(storeId, stationId, "S1", includeTypeIds: Csv(typeId)));
            db.TerminalConfigs.Add(NewScreen(storeId, Guid.NewGuid(), "SCR-1", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationId], name: "制作屏"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        using var byCode = await GetJsonAsync(host.Client, $"{TracePath}?itemCode=D001");
        using var byUid = await GetJsonAsync(host.Client, $"{TracePath}?itemUid={dishId}");

        var codeItem = RoutingJson.Prop(byCode.RootElement, "Item");
        var uidItem = RoutingJson.Prop(byUid.RootElement, "Item");
        Assert.Equal(RoutingJson.Text(codeItem, "ItemCode"), RoutingJson.Text(uidItem, "ItemCode"));
        Assert.Equal(RoutingJson.Uid(codeItem, "ItemUid"), RoutingJson.Uid(uidItem, "ItemUid"));
        Assert.Equal(RoutingJson.Text(codeItem, "DishName"), RoutingJson.Text(uidItem, "DishName"));
        Assert.Equal(
            RoutingJson.Items(codeItem, "Stages").Count,
            RoutingJson.Items(uidItem, "Stages").Count);

        // 软删品项 → 404
        var deletedByUid = await GetErrorAsync(host.Client, $"{TracePath}?itemUid={deletedId}", HttpStatusCode.NotFound);
        Assert.Equal("ITEM_NOT_FOUND", deletedByUid.ErrorCode);
        Assert.Equal($"ItemNotFound:{deletedId}", deletedByUid.Reason);

        var deletedByCode = await GetErrorAsync(host.Client, $"{TracePath}?itemCode=D-GONE", HttpStatusCode.NotFound);
        Assert.Equal("ITEM_NOT_FOUND", deletedByCode.ErrorCode);
        Assert.Equal("ItemNotFound:D-GONE", deletedByCode.Reason);
    }

    // ═══════════════════════════ B34 ═══════════════════════════

    [Fact]
    public async Task B34_Disabled_item_trace_warns_item_disabled_and_still_computes_matched_stations()
    {
        var typeId = Guid.NewGuid();
        var dishId = Guid.NewGuid();
        var stationId = Guid.NewGuid();

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, typeId, "HOT", "Cook"));
            db.DishItems.Add(NewDish(storeId, dishId, "D-OFF", typeId, enabled: false, name: "停用品项"));
            db.Stations.Add(NewStation(storeId, stationId, "S1", includeTypeIds: Csv(typeId)));
            db.TerminalConfigs.Add(NewScreen(storeId, Guid.NewGuid(), "SCR-1", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationId], name: "制作屏"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        using var doc = await GetJsonAsync(host.Client, $"{TracePath}?itemCode=D-OFF");
        var item = RoutingJson.Prop(doc.RootElement, "Item");
        Assert.False(RoutingJson.Flag(item, "IsEnabled"));
        Assert.Contains("ITEM_DISABLED", RoutingJson.Strings(item, "Warnings"));

        var stage = RoutingJson.Items(item, "Stages")[0];
        var matched = RoutingJson.Items(stage, "MatchedStations");
        Assert.Equal(stationId, RoutingJson.Uid(Assert.Single(matched), "StationId"));
        Assert.Equal("TypeInclude", RoutingJson.Text(matched[0], "MatchedBy"));
    }

    // ═══════════════════════════ B35（与引擎同源） ═══════════════════════════

    [Fact]
    public async Task B35_Trace_matched_stations_first_equals_engine_ResolveCurrentStation_for_every_stage()
    {
        var typeId = Guid.NewGuid();
        var dishId = Guid.NewGuid();
        var station1 = Guid.NewGuid(); // sort 1，全阶段有屏
        var station2 = Guid.NewGuid(); // sort 2，只 Cook 有屏（Prep/Expo 被过滤）

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, typeId, "HOT", "Prep,Cook,Expo"));
            db.DishItems.Add(NewDish(storeId, dishId, "FOOD001", typeId));
            db.Stations.Add(NewStation(storeId, station1, "ST1", includeTypeIds: Csv(typeId), sortOrder: 1, name: "档口1"));
            db.Stations.Add(NewStation(storeId, station2, "ST2", includeTypeIds: Csv(typeId), sortOrder: 2, name: "档口2"));
            db.TerminalConfigs.AddRange(
                NewScreen(storeId, Guid.NewGuid(), "P1", TerminalType.Station, Stage.Prep, "Prep", stationIds: [station1], name: "切配1"),
                NewScreen(storeId, Guid.NewGuid(), "C1", TerminalType.Station, Stage.Cook, "Cook", stationIds: [station1], name: "制作1"),
                NewScreen(storeId, Guid.NewGuid(), "E1", TerminalType.Station, Stage.Expo, "Expo", stationIds: [station1], name: "传菜1"),
                NewScreen(storeId, Guid.NewGuid(), "C2", TerminalType.Station, Stage.Cook, "Cook", stationIds: [station2], name: "制作2"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        using var doc = await GetJsonAsync(host.Client, $"{TracePath}?itemCode=FOOD001");
        var item = RoutingJson.Prop(doc.RootElement, "Item");

        var master = host.Services.GetRequiredService<MasterSnapshot>();
        var probe = new EngineProbeAdapter(master);
        var rules = StationMatcher.Match(master.Stations.Select(s => s.Rule), new ItemIdentity(dishId, typeId));

        foreach (var stageEl in RoutingJson.Items(item, "Stages"))
        {
            var stage = Enum.Parse<Stage>(RoutingJson.Text(stageEl, "Stage"));
            var engineStation = StationMatcher.ResolveCurrentStation(rules, stage, probe).StationId;
            var traceMatched = RoutingJson.Items(stageEl, "MatchedStations");
            var traceFirst = traceMatched.Count == 0 ? (Guid?)null : RoutingJson.Uid(traceMatched[0], "StationId");

            Assert.True(
                engineStation == traceFirst,
                $"阶段 {stage}：Trace 首条档口 {traceFirst?.ToString() ?? "null"} ≠ 引擎 ResolveCurrentStation {engineStation?.ToString() ?? "null"}（两套口径分叉）");
        }

        // Prep 阶段：station2 无 Prep 屏 → 只 station1；Cook 阶段：两站都承接，首条仍须 == 引擎主档口
        var stages = RoutingJson.Items(item, "Stages");
        Assert.Equal(station1, RoutingJson.Uid(Assert.Single(RoutingJson.Items(stages[0], "MatchedStations")), "StationId"));
        var cookMatched = RoutingJson.Items(stages[1], "MatchedStations");
        Assert.Equal(2, cookMatched.Count);
        Assert.Equal(station1, RoutingJson.Uid(cookMatched[0], "StationId"));
    }

    // ═══════════════════════════ B36（权限） ═══════════════════════════

    [Fact]
    public async Task B36_Anonymous_gets_401_and_reader_roles_get_200()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        using (var anonymous = host.CreateAnonymousClient())
        {
            var anonymousTrace = await GetErrorAsync(anonymous, $"{TracePath}?itemCode=X", HttpStatusCode.Unauthorized);
            Assert.Equal("AUTH_REQUIRED", anonymousTrace.ErrorCode);

            var anonymousMatrix = await GetErrorAsync(anonymous, MatrixPath, HttpStatusCode.Unauthorized);
            Assert.Equal("AUTH_REQUIRED", anonymousMatrix.ErrorCode);

            var anonymousExport = await GetErrorAsync(anonymous, ExportPath, HttpStatusCode.Unauthorized);
            Assert.Equal("AUTH_REQUIRED", anonymousExport.ErrorCode);
        }

        await host.SeedAccountAsync("viewer-routing-q", Password, accountType: "Admin", role: "Viewer");
        using var client = host.CreateAnonymousClient();
        client.DefaultRequestHeaders.Add(Kds.Api.Auth.AuthConstants.CsrfHeaderName, Kds.Api.Auth.AuthConstants.CsrfHeaderValue);
        using (var login = await client.PostAsync(
                   "/api/Auth/Login",
                   System.Net.Http.Json.JsonContent.Create(new AuthLoginRequest("viewer-routing-q", Password), options: ApiJson.Options)))
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }

        using var matrix = await GetJsonAsync(client, MatrixPath);
        Assert.Equal("OK", RoutingJson.Text(matrix.RootElement, "ErrorCode"));
        using var export = await client.GetAsync(ExportPath);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
    }

    /// <summary>桥接 <see cref="Kds.Core.Engine.IServedStageProbe"/>（Engine 探针）到 <see cref="MasterSnapshot"/> 的内存拓扑（与 LineCommandService.EngineProbe 同口径）。</summary>
    private sealed class EngineProbeAdapter(MasterSnapshot snapshot) : Kds.Core.Engine.IServedStageProbe
    {
        public bool IsServed(Guid stationId, Stage stage) => snapshot.IsServed(stationId, stage);
    }
}
