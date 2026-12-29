namespace Kds.Api.Tests;

using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kds.Api.Routing;
using Kds.Core.Domain.Enums;
using Xunit;
using static Kds.Api.Tests.RoutingTestSupport;

/// <summary>
/// 路由矩阵 <c>GET /api/Admin/Routing/Matrix</c> 与 <c>GET /api/Admin/Routing/Matrix/Export</c> 验收
/// （设计 <c>docs/Design/routing-selfcheck-and-dbsetup.md</c> §5.1–§5.4 / §13 B 组 B37–B46；§14 卡 3）。
/// </summary>
public sealed class RoutingMatrixTests
{
    // ═══════════════════════════ B37 ═══════════════════════════

    private static async Task<(KdsApiTestHost Host, Guid StationA, Guid StationB, Guid StationC, Guid StationD, Guid DishId, Guid TypeId)> StartFourStateFixtureAsync()
    {
        var typeId = Guid.NewGuid();
        var otherTypeId = Guid.NewGuid();
        var dishId = Guid.NewGuid();
        var stationA = Guid.NewGuid();
        var stationB = Guid.NewGuid();
        var stationC = Guid.NewGuid();
        var stationD = Guid.NewGuid();

        var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.AddRange(
                NewType(storeId, typeId, "HOT", "Prep,Cook,Expo", typeName: "热菜"),
                NewType(storeId, otherTypeId, "COLD", "Cook", typeName: "凉菜"));
            db.DishItems.Add(NewDish(storeId, dishId, "FOOD001", typeId, name: "宫保鸡丁"));
            db.Stations.AddRange(
                NewStation(storeId, stationA, "ST-A", includeTypeIds: Csv(typeId), sortOrder: 0, name: "档口A"),
                NewStation(storeId, stationB, "ST-B", includeTypeIds: Csv(typeId), sortOrder: 1, name: "档口B"),
                NewStation(storeId, stationC, "ST-C", includeTypeIds: Csv(typeId), sortOrder: 2, name: "档口C"),
                NewStation(storeId, stationD, "ST-D", includeTypeIds: Csv(otherTypeId), sortOrder: 3, name: "档口D"));
            // A：全阶段有屏 → Active；B：只有 Cook 屏 → Skipped；共享屏再覆盖 A+B 的 Cook → MULTI；C 无屏 → ActiveNoScreen
            db.TerminalConfigs.AddRange(
                NewScreen(storeId, Guid.NewGuid(), "SCR-A", TerminalType.Station, null, "Prep,Cook,Expo", stationIds: [stationA], name: "A屏"),
                NewScreen(storeId, Guid.NewGuid(), "SCR-B", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationB], name: "B屏"),
                NewScreen(storeId, Guid.NewGuid(), "SCR-SHARED", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationA, stationB], name: "共享屏"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);
        return (host, stationA, stationB, stationC, stationD, dishId, typeId);
    }

    [Fact]
    public async Task B37_Four_states_are_mutually_exclusive_and_abnormal_reflects_row()
    {
        var fixture = await StartFourStateFixtureAsync();
        await using var host = fixture.Host;

        using var doc = await GetJsonAsync(host.Client, MatrixPath);
        var root = doc.RootElement;
        Assert.Equal("OK", RoutingJson.Text(root, "ErrorCode"));
        var item = RoutingJson.Prop(root, "Item");

        Assert.Equal(1, RoutingJson.Int(item, "Total"));
        Assert.Equal(1, RoutingJson.Int(item, "Page"));
        Assert.Equal(50, RoutingJson.Int(item, "PageSize"));
        Assert.True(RoutingJson.Long(item, "CacheRevision") > 0);
        var calculatedAt = RoutingJson.Prop(item, "CalculatedAt").GetDateTimeOffset();
        Assert.Equal(0, calculatedAt.Ticks % TimeSpan.TicksPerSecond);

        // 列：启用档口按 (SortOrder, StationId)
        var stations = RoutingJson.Items(item, "Stations");
        Assert.Equal(
            [fixture.StationA, fixture.StationB, fixture.StationC, fixture.StationD],
            stations.Select(s => RoutingJson.Uid(s, "StationId")).ToList());
        Assert.Equal(["ST-A", "ST-B", "ST-C", "ST-D"], stations.Select(s => RoutingJson.Text(s, "StationCode")).ToList());
        Assert.Equal(["档口A", "档口B", "档口C", "档口D"], stations.Select(s => RoutingJson.Text(s, "StationName")).ToList());
        Assert.Equal([0, 1, 2, 3], stations.Select(s => RoutingJson.Int(s, "SortOrder")).ToList());

        var row = Assert.Single(RoutingJson.Items(item, "Rows"));
        Assert.Equal(fixture.DishId, RoutingJson.Uid(row, "ItemUid"));
        Assert.Equal("FOOD001", RoutingJson.Text(row, "ItemCode"));
        Assert.Equal("宫保鸡丁", RoutingJson.Text(row, "ItemName"));
        Assert.Equal(fixture.TypeId, RoutingJson.Uid(row, "DishTypeId"));
        Assert.Equal("热菜", RoutingJson.Text(row, "DishTypeName"));
        Assert.True(RoutingJson.Flag(row, "IsEnabled"));
        Assert.False(RoutingJson.Flag(row, "IsSoldOut"));
        Assert.Equal(["Prep", "Cook", "Expo"], RoutingJson.Strings(row, "StagePath"));

        var cells = RoutingJson.Items(row, "Cells");
        Assert.Equal(4, cells.Count);

        var cellA = RoutingJson.CellFor(row, fixture.StationA);
        Assert.Equal("Active", RoutingJson.Text(cellA, "State"));
        Assert.Equal("TypeInclude", RoutingJson.Text(cellA, "MatchedBy"));
        Assert.Equal(["Prep", "Cook", "Expo"], RoutingJson.Strings(cellA, "ServedStages"));
        Assert.Empty(RoutingJson.Strings(cellA, "MissingStages"));

        var cellB = RoutingJson.CellFor(row, fixture.StationB);
        Assert.Equal("Skipped", RoutingJson.Text(cellB, "State"));
        Assert.Equal("TypeInclude", RoutingJson.Text(cellB, "MatchedBy"));
        Assert.Equal(["Cook"], RoutingJson.Strings(cellB, "ServedStages"));
        Assert.Equal(["Prep", "Expo"], RoutingJson.Strings(cellB, "MissingStages"));

        var cellC = RoutingJson.CellFor(row, fixture.StationC);
        Assert.Equal("ActiveNoScreen", RoutingJson.Text(cellC, "State"));
        Assert.Equal("TypeInclude", RoutingJson.Text(cellC, "MatchedBy"));
        Assert.Empty(RoutingJson.Strings(cellC, "ServedStages"));
        Assert.Equal(["Prep", "Cook", "Expo"], RoutingJson.Strings(cellC, "MissingStages"));

        var cellD = RoutingJson.CellFor(row, fixture.StationD);
        Assert.Equal("None", RoutingJson.Text(cellD, "State"));
        Assert.Null(RoutingJson.NullableText(cellD, "MatchedBy"));
        Assert.Empty(RoutingJson.Strings(cellD, "ServedStages"));
        Assert.Empty(RoutingJson.Strings(cellD, "MissingStages"));

        // 四态互斥：每格恰一态，四态各出现一次
        var states = cells.Select(c => RoutingJson.Text(c, "State")).ToList();
        Assert.Equal(["Active", "Skipped", "ActiveNoScreen", "None"], states);

        Assert.Equal(
            ["MULTI_STATION_SAME_STAGE", "ACTIVE_NO_SCREEN", "SKIPPED_STAGE"],
            RoutingJson.Strings(row, "Abnormal"));
        Assert.Equal("Error", RoutingJson.Text(row, "MaxSeverity"));
    }

    // ═══════════════════════════ B38 ═══════════════════════════

    [Fact]
    public async Task B38_Only_abnormal_returns_sold_out_and_skipped_but_not_normal_row()
    {
        var typeHot = Guid.NewGuid();
        var typeCold = Guid.NewGuid();
        var stationHot = Guid.NewGuid();
        var stationCold = Guid.NewGuid();

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.AddRange(
                NewType(storeId, typeHot, "HOT", "Cook", typeName: "热菜"),
                NewType(storeId, typeCold, "COLD", "Prep,Cook,Expo", typeName: "凉菜"));
            db.DishItems.AddRange(
                NewDish(storeId, Guid.NewGuid(), "N1", typeHot, name: "正常菜"),
                NewDish(storeId, Guid.NewGuid(), "S1", typeHot, soldOut: true, name: "沽清菜"),
                NewDish(storeId, Guid.NewGuid(), "K1", typeCold, name: "跳工序菜"));
            db.Stations.AddRange(
                NewStation(storeId, stationHot, "ST-H", includeTypeIds: Csv(typeHot), sortOrder: 0, name: "热菜档"),
                NewStation(storeId, stationCold, "ST-C", includeTypeIds: Csv(typeCold), sortOrder: 1, name: "凉菜档"));
            // 热菜档：Cook 屏（覆盖 单阶段路径 Cook）→ Active；凉菜档：只有 Cook 屏 → 3 阶段路径缺 Prep/Expo → Skipped
            db.TerminalConfigs.AddRange(
                NewScreen(storeId, Guid.NewGuid(), "SCR-H", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationHot], name: "热菜屏"),
                NewScreen(storeId, Guid.NewGuid(), "SCR-C", TerminalType.Station, Stage.Cook, "Cook", stationIds: [stationCold], name: "凉菜屏"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        // 全量：3 行
        using var all = await GetJsonAsync(host.Client, MatrixPath);
        Assert.Equal(3, RoutingJson.Int(RoutingJson.Prop(all.RootElement, "Item"), "Total"));

        // onlyAbnormal=true：沽清 + Skipped 两行，正常行不返
        using var doc = await GetJsonAsync(host.Client, $"{MatrixPath}?onlyAbnormal=true");
        var item = RoutingJson.Prop(doc.RootElement, "Item");
        Assert.Equal(2, RoutingJson.Int(item, "Total"));
        var rows = RoutingJson.Items(item, "Rows");
        Assert.Equal(["K1", "S1"], rows.Select(r => RoutingJson.Text(r, "ItemCode")).ToList());

        var skipped = rows[0];
        Assert.Equal(["SKIPPED_STAGE"], RoutingJson.Strings(skipped, "Abnormal"));
        Assert.Equal("Warn", RoutingJson.Text(skipped, "MaxSeverity"));

        var soldOut = rows[1];
        Assert.Equal(["SOLD_OUT"], RoutingJson.Strings(soldOut, "Abnormal"));
        Assert.Equal("Info", RoutingJson.Text(soldOut, "MaxSeverity"));
        Assert.True(RoutingJson.Flag(soldOut, "IsSoldOut"));
        Assert.DoesNotContain(rows, r => RoutingJson.Text(r, "ItemCode") == "N1");
    }

    // ═══════════════════════════ B39 ═══════════════════════════

    [Fact]
    public async Task B39_Filters_keyword_typeIds_stationIds_role_keep_total_and_column_semantics()
    {
        var typeHot = Guid.NewGuid();
        var typeCold = Guid.NewGuid();
        var station1 = Guid.NewGuid();
        var station2 = Guid.NewGuid();
        var station3 = Guid.NewGuid();

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.AddRange(
                NewType(storeId, typeHot, "HOT", "Cook", typeName: "热菜"),
                NewType(storeId, typeCold, "COLD", "Prep,Cook,Expo", typeName: "凉菜"));
            db.DishItems.AddRange(
                NewDish(storeId, Guid.NewGuid(), "FOOD001", typeHot, name: "宫保鸡丁"),
                NewDish(storeId, Guid.NewGuid(), "FOOD002", typeHot, name: "鱼香肉丝"),
                NewDish(storeId, Guid.NewGuid(), "COLD001", typeCold, name: "凉拌黄瓜"));
            db.Stations.AddRange(
                NewStation(storeId, station1, "ST1", includeTypeIds: Csv(typeHot), sortOrder: 0, name: "档口1"),
                NewStation(storeId, station2, "ST2", includeTypeIds: Csv(typeCold), sortOrder: 1, name: "档口2"),
                NewStation(storeId, station3, "ST3", includeTypeIds: Csv(typeHot), sortOrder: 2, name: "档口3"));
            db.TerminalConfigs.AddRange(
                NewScreen(storeId, Guid.NewGuid(), "SCR-1", TerminalType.Station, Stage.Cook, "Cook", stationIds: [station1], name: "屏1"),
                NewScreen(storeId, Guid.NewGuid(), "SCR-2", TerminalType.Station, Stage.Cook, "Cook", stationIds: [station2], name: "屏2"),
                NewScreen(storeId, Guid.NewGuid(), "SCR-3", TerminalType.Station, Stage.Prep, "Prep", stationIds: [station3], name: "屏3"));
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        // 基线：3 行 3 列
        using (var baseline = await GetJsonAsync(host.Client, MatrixPath))
        {
            var item = RoutingJson.Prop(baseline.RootElement, "Item");
            Assert.Equal(3, RoutingJson.Int(item, "Total"));
            Assert.Equal(
                [station1, station2, station3],
                RoutingJson.Items(item, "Stations").Select(s => RoutingJson.Uid(s, "StationId")).ToList());
        }

        // keyword（不区分大小写，按 ItemName / ItemCode 包含）
        using (var keyword = await GetJsonAsync(host.Client, $"{MatrixPath}?keyword={Enc("宫保")}"))
        {
            var item = RoutingJson.Prop(keyword.RootElement, "Item");
            Assert.Equal(1, RoutingJson.Int(item, "Total"));
            Assert.Equal("FOOD001", RoutingJson.Text(Assert.Single(RoutingJson.Items(item, "Rows")), "ItemCode"));
        }

        using (var keywordCode = await GetJsonAsync(host.Client, $"{MatrixPath}?keyword=food"))
        {
            var item = RoutingJson.Prop(keywordCode.RootElement, "Item");
            Assert.Equal(2, RoutingJson.Int(item, "Total"));
            Assert.All(
                RoutingJson.Items(item, "Rows"),
                r => Assert.StartsWith("FOOD", RoutingJson.Text(r, "ItemCode")));
        }

        // typeIds：精确匹配，不展开子品类
        using (var typeIds = await GetJsonAsync(host.Client, $"{MatrixPath}?typeIds={typeHot},{typeCold}"))
        {
            var item = RoutingJson.Prop(typeIds.RootElement, "Item");
            Assert.Equal(3, RoutingJson.Int(item, "Total"));
        }

        using (var oneType = await GetJsonAsync(host.Client, $"{MatrixPath}?typeIds={typeCold}"))
        {
            var item = RoutingJson.Prop(oneType.RootElement, "Item");
            Assert.Equal(1, RoutingJson.Int(item, "Total"));
            Assert.Equal("COLD001", RoutingJson.Text(Assert.Single(RoutingJson.Items(item, "Rows")), "ItemCode"));
        }

        // stationIds：只筛列，不改四态（Skipped 仍按完整 StagePath 算）
        using (var stationFilter = await GetJsonAsync(host.Client, $"{MatrixPath}?stationIds={station2}"))
        {
            var item = RoutingJson.Prop(stationFilter.RootElement, "Item");
            Assert.Equal(3, RoutingJson.Int(item, "Total"));
            var stations = RoutingJson.Items(item, "Stations");
            Assert.Equal([station2], stations.Select(s => RoutingJson.Uid(s, "StationId")).ToList());

            var coldRow = RoutingJson.Items(item, "Rows").Single(r => RoutingJson.Text(r, "ItemCode") == "COLD001");
            var coldCell = Assert.Single(RoutingJson.Items(coldRow, "Cells"));
            Assert.Equal(station2, RoutingJson.Uid(coldCell, "StationId"));
            Assert.Equal("Skipped", RoutingJson.Text(coldCell, "State"));
            Assert.Equal(["Cook"], RoutingJson.Strings(coldCell, "ServedStages"));
            Assert.Equal(["Prep", "Expo"], RoutingJson.Strings(coldCell, "MissingStages"));

            var hotRow = RoutingJson.Items(item, "Rows").Single(r => RoutingJson.Text(r, "ItemCode") == "FOOD001");
            Assert.Equal("None", RoutingJson.Text(Assert.Single(RoutingJson.Items(hotRow, "Cells")), "State"));
        }

        // role=Cook：只筛列（存在启用屏、该屏 SeesStage(Cook)、且绑定该档口）→ 档口3 只有 Prep 屏被剔除
        using (var role = await GetJsonAsync(host.Client, $"{MatrixPath}?role=Cook"))
        {
            var item = RoutingJson.Prop(role.RootElement, "Item");
            Assert.Equal(3, RoutingJson.Int(item, "Total"));
            Assert.Equal(
                [station1, station2],
                RoutingJson.Items(item, "Stations").Select(s => RoutingJson.Uid(s, "StationId")).ToList());
        }

        // 大小写不敏感 role
        using (var roleLower = await GetJsonAsync(host.Client, $"{MatrixPath}?role=cook"))
        {
            Assert.Equal(
                [station1, station2],
                RoutingJson.Items(RoutingJson.Prop(roleLower.RootElement, "Item"), "Stations")
                    .Select(s => RoutingJson.Uid(s, "StationId")).ToList());
        }

        // 组合：typeIds + stationIds + role
        using (var combined = await GetJsonAsync(host.Client, $"{MatrixPath}?typeIds={typeCold}&stationIds={station2}&role=Cook"))
        {
            var item = RoutingJson.Prop(combined.RootElement, "Item");
            Assert.Equal(1, RoutingJson.Int(item, "Total"));
            Assert.Equal([station2], RoutingJson.Items(item, "Stations").Select(s => RoutingJson.Uid(s, "StationId")).ToList());
            var row = Assert.Single(RoutingJson.Items(item, "Rows"));
            Assert.Equal("Skipped", RoutingJson.Text(Assert.Single(RoutingJson.Items(row, "Cells")), "State"));
        }
    }

    // ═══════════════════════════ B40 ═══════════════════════════

    [Fact]
    public async Task B40_Paging_and_sort_default_vs_code_and_page_size_clamp()
    {
        const int itemCount = 120;
        var typeHot = Guid.NewGuid();
        var typeError = Guid.NewGuid();
        var station = Guid.NewGuid();

        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.AddRange(
                NewType(storeId, typeHot, "HOT", "Cook", sortOrder: 0, typeName: "热菜"),
                NewType(storeId, typeError, "ERR", "Cook", sortOrder: 1, typeName: "异常类"));
            db.Stations.Add(NewStation(storeId, station, "ST1", includeTypeIds: Csv(typeHot), sortOrder: 0, name: "档口1"));
            db.TerminalConfigs.Add(NewScreen(storeId, Guid.NewGuid(), "SCR-1", TerminalType.Station, Stage.Cook, "Cook", stationIds: [station], name: "屏1"));

            // 名称与编码反序（默认排序按品名 → ITEM119 在前；sort=code → ITEM000 在前）
            var dishes = new List<Kds.Infrastructure.Persistence.Entities.DishItem>(itemCount + 1);
            for (var i = 0; i < itemCount; i++)
            {
                dishes.Add(NewDish(storeId, Guid.NewGuid(), $"ITEM{i:D3}", typeHot, name: $"名称{119 - i:D3}"));
            }

            // 无匹配档口的异常行（NO_STATION，Error）编码 ZERR → 默认排序首行，sort=code 末行
            dishes.Add(NewDish(storeId, Guid.NewGuid(), "ZERR", typeError, name: "异常菜"));
            db.DishItems.AddRange(dishes);
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        // 默认排序：首行 = 异常最严重（Error）
        using var firstPageDoc = await GetJsonAsync(host.Client, $"{MatrixPath}?page=1&pageSize=50");
        var firstPageItem = RoutingJson.Prop(firstPageDoc.RootElement, "Item");
        Assert.Equal(itemCount + 1, RoutingJson.Int(firstPageItem, "Total"));
        var firstPageRows = RoutingJson.Items(firstPageItem, "Rows");
        Assert.Equal(50, firstPageRows.Count);
        Assert.Equal("ZERR", RoutingJson.Text(firstPageRows[0], "ItemCode"));
        Assert.Equal("Error", RoutingJson.Text(firstPageRows[0], "MaxSeverity"));
        Assert.Contains("NO_STATION", RoutingJson.Strings(firstPageRows[0], "Abnormal"));
        // 其余正常行按品名升序 → 名称000 = ITEM119
        Assert.Equal("ITEM119", RoutingJson.Text(firstPageRows[1], "ItemCode"));
        Assert.Equal("ITEM118", RoutingJson.Text(firstPageRows[2], "ItemCode"));

        // sort=code：按 ItemCode 升序（全量 121 行，pageSize=200）
        using var codeDoc = await GetJsonAsync(host.Client, $"{MatrixPath}?sort=code&page=1&pageSize=200");
        var codeItem = RoutingJson.Prop(codeDoc.RootElement, "Item");
        Assert.Equal(itemCount + 1, RoutingJson.Int(codeItem, "Total"));
        var allCodes = RoutingJson.Items(codeItem, "Rows").Select(r => RoutingJson.Text(r, "ItemCode")).ToList();
        Assert.Equal(itemCount + 1, allCodes.Count);
        Assert.Equal("ITEM000", allCodes[0]);
        Assert.Equal("ITEM119", allCodes[^2]);
        Assert.Equal("ZERR", allCodes[^1]);
        Assert.Equal(allCodes.OrderBy(c => c, StringComparer.Ordinal).ToList(), allCodes);

        // 分页：page=2&pageSize=50 → 与全量切片一致
        using var secondPageDoc = await GetJsonAsync(host.Client, $"{MatrixPath}?sort=code&page=2&pageSize=50");
        var secondPageItem = RoutingJson.Prop(secondPageDoc.RootElement, "Item");
        Assert.Equal(2, RoutingJson.Int(secondPageItem, "Page"));
        Assert.Equal(50, RoutingJson.Int(secondPageItem, "PageSize"));
        Assert.Equal(itemCount + 1, RoutingJson.Int(secondPageItem, "Total"));
        var secondPageCodes = RoutingJson.Items(secondPageItem, "Rows").Select(r => RoutingJson.Text(r, "ItemCode")).ToList();
        Assert.Equal(allCodes.Skip(50).Take(50).ToList(), secondPageCodes);

        // pageSize=500 夹到 200
        using var clamped = await GetJsonAsync(host.Client, $"{MatrixPath}?pageSize=500");
        var clampedItem = RoutingJson.Prop(clamped.RootElement, "Item");
        Assert.Equal(200, RoutingJson.Int(clampedItem, "PageSize"));
        Assert.Equal(itemCount + 1, RoutingJson.Int(clampedItem, "Total"));
        Assert.Equal(itemCount + 1, RoutingJson.Items(clampedItem, "Rows").Count);
    }

    // ═══════════════════════════ B41 ═══════════════════════════

    [Fact]
    public async Task B41_Invalid_arguments_return_400_with_specific_reasons()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        foreach (var (query, reason) in new[]
                 {
                     ("page=0", "InvalidPage"),
                     ("pageSize=0", "InvalidPageSize"),
                     ("role=Fry", "InvalidRole"),
                     ("typeIds=x", "InvalidTypeIds"),
                     ("stationIds=x", "InvalidStationIds"),
                     ("sort=weird", "InvalidSort"),
                     ($"keyword={new string('K', 65)}", "KeywordTooLong"),
                 })
        {
            var error = await GetErrorAsync(host.Client, $"{MatrixPath}?{query}", HttpStatusCode.BadRequest);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal(reason, error.Reason);
        }
    }

    // ═══════════════════════════ B42 ═══════════════════════════

    [Fact]
    public async Task B42_No_match_returns_200_empty_rows_not_404()
    {
        await using var host = await StartConfiguredAsync();

        using var doc = await GetJsonAsync(host.Client, $"{MatrixPath}?keyword={Enc("不存在的菜")}");
        Assert.Equal("OK", RoutingJson.Text(doc.RootElement, "ErrorCode"));
        var item = RoutingJson.Prop(doc.RootElement, "Item");
        Assert.Equal(0, RoutingJson.Int(item, "Total"));
        Assert.Empty(RoutingJson.Items(item, "Rows"));
    }

    // ═══════════════════════════ B43 ═══════════════════════════

    [Fact]
    public async Task B43_Export_returns_csv_with_bom_crlf_symbols_legend_and_headers()
    {
        var fixture = await StartFourStateFixtureAsync();
        await using var host = fixture.Host;

        using var response = await host.Client.GetAsync(ExportPath, HttpCompletionOption.ResponseHeadersRead);
        var body = await response.Content.ReadAsByteArrayAsync();
        var rawText = Encoding.UTF8.GetString(body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv; charset=utf-8", response.Content.Headers.ContentType?.ToString());
        var disposition = response.Content.Headers.ContentDisposition?.ToString() ?? string.Empty;
        Assert.Contains("attachment;", disposition);
        var fileName = response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? string.Empty;
        Assert.Matches(new Regex(@"^routing-matrix-\d{8}-\d{6}\.csv$"), fileName);
        Assert.Equal("1", Assert.Single(response.Headers.GetValues("X-Kds-RowCount")));
        Assert.Equal("4", Assert.Single(response.Headers.GetValues("X-Kds-StationCount")));
        Assert.True(response.Headers.CacheControl?.NoStore);

        // UTF-8 BOM
        Assert.True(body.Length > 3);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, body[..3]);

        // CRLF（不得出现孤立 LF）
        var text = Encoding.UTF8.GetString(body, 3, body.Length - 3);
        Assert.DoesNotContain("\n", text.Replace("\r\n", string.Empty));
        Assert.EndsWith("\r\n", text);
        var lines = text.Split("\r\n").ToList();
        if (lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        Assert.Equal("品项编码,品项名称,品类,工序路径,是否沽清,异常说明,档口A,档口B,档口C,档口D", lines[0]);
        Assert.Equal(1 + 1 + 2, lines.Count);

        var cells = lines[1].Split(',');
        Assert.Equal(
            [
                "FOOD001",
                "宫保鸡丁",
                "热菜",
                "Prep>Cook>Expo",
                "否",
                "同一工序命中多个档口 ; 命中但档口没有可用屏幕 ; 部分工序没有屏幕承接",
                "●",
                "◐",
                "●!",
                "○",
            ],
            cells);

        Assert.Equal("#图例,● 命中且生效,◐ 命中但部分工序被跳过,○ 未命中,●! 命中但该档口没有任何可用屏幕", lines[^2]);
        Assert.Matches(
            new Regex(@"^#导出时间,\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[+-]\d{2}:\d{2},自检通过标准,Error=0$"),
            lines[^1]);
    }

    // ═══════════════════════════ B44 ═══════════════════════════

    [Fact]
    public async Task B44_Export_over_2000_items_returns_400_ExportTooLarge_and_matrix_still_works()
    {
        const int itemCount = 2001;
        var typeId = Guid.NewGuid();
        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, typeId, "BIG", "Cook"));
            var dishes = new List<Kds.Infrastructure.Persistence.Entities.DishItem>(itemCount);
            for (var i = 0; i < itemCount; i++)
            {
                dishes.Add(NewDish(storeId, Guid.NewGuid(), $"ITM{i:D4}", typeId, name: $"品项{i:D4}"));
            }

            db.DishItems.AddRange(dishes);
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        var error = await GetErrorAsync(host.Client, ExportPath, HttpStatusCode.BadRequest);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("ExportTooLarge", error.Reason);

        using var rawResponse = await host.Client.GetAsync(ExportPath);
        Assert.Equal(HttpStatusCode.BadRequest, rawResponse.StatusCode);
        Assert.DoesNotContain("text/csv", rawResponse.Content.Headers.ContentType?.ToString() ?? string.Empty);
        var bytes = await rawResponse.Content.ReadAsByteArrayAsync();
        Assert.NotEqual(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);

        // Matrix 分页仍可用
        using var matrix = await GetJsonAsync(host.Client, $"{MatrixPath}?page=1&pageSize=10");
        var item = RoutingJson.Prop(matrix.RootElement, "Item");
        Assert.Equal(itemCount, RoutingJson.Int(item, "Total"));
        Assert.Equal(10, RoutingJson.Items(item, "Rows").Count);
    }

    // ═══════════════════════════ B45 ═══════════════════════════

    [Fact]
    public async Task B45_Export_with_51_stations_returns_400_StationCountExceeded()
    {
        var typeId = Guid.NewGuid();
        await using var host = await StartConfiguredAsync();
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(NewType(storeId, typeId, "HOT", "Cook"));
            db.DishItems.Add(NewDish(storeId, Guid.NewGuid(), "D001", typeId, name: "菜"));
            var stations = new List<Kds.Infrastructure.Persistence.Entities.Station>(51);
            for (var i = 0; i < 51; i++)
            {
                stations.Add(NewStation(storeId, Guid.NewGuid(), $"ST{i:D2}", includeTypeIds: Csv(typeId), sortOrder: i, name: $"档口{i:D2}"));
            }

            db.Stations.AddRange(stations);
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        var error = await GetErrorAsync(host.Client, ExportPath, HttpStatusCode.BadRequest);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("StationCountExceeded", error.Reason);

        // Matrix 仍可返回 51 列（限制只在导出）
        using var matrix = await GetJsonAsync(host.Client, MatrixPath);
        var item = RoutingJson.Prop(matrix.RootElement, "Item");
        Assert.Equal(51, RoutingJson.Items(item, "Stations").Count);
    }

    // ═══════════════════════════ B46（流式写出） ═══════════════════════════

    [Fact]
    public async Task B46_Export_writer_streams_2000x50_without_building_whole_table_string()
    {
        const int rowCount = 2000;
        const int stationCount = 50;

        var stations = Enumerable.Range(0, stationCount)
            .Select(i => new RoutingMatrixCsvColumn(Guid.NewGuid(), $"档口{i:D2}"))
            .ToList();
        var rows = Enumerable.Range(0, rowCount)
            .Select(i => new RoutingMatrixCsvRow(
                $"ITEM{i:D4}",
                $"品项{i:D4}",
                "热菜",
                "Prep>Cook>Expo",
                IsSoldOut: i % 7 == 0,
                AbnormalText: i % 7 == 0 ? "已沽清" : string.Empty,
                CellSymbols: Enumerable.Repeat("●", stationCount).ToList()))
            .ToList();
        var data = new RoutingMatrixCsvData(stations, rows, new DateTimeOffset(2026, 12, 29, 10, 15, 0, TimeSpan.FromHours(8)));

        var counting = new CountingWriteStream();
        await RoutingQueryService.WriteMatrixCsvAsync(counting, data, CancellationToken.None);

        // 分批写出：write 调用次数 > 行数 / 100（禁止整表拼串后一次写出）
        Assert.True(
            counting.WriteCallCount > rowCount / 100,
            $"CSV 流式写出 write 调用次数只有 {counting.WriteCallCount}，应 > {rowCount / 100}（疑似整表拼串）");

        var bytes = counting.ToArray();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        Assert.DoesNotContain("\n", text.Replace("\r\n", string.Empty));
        var lines = text.Split("\r\n").Where((_, index) => index < text.Split("\r\n").Length - 1).ToList();
        Assert.Equal(1 + rowCount + 2, lines.Count);
        Assert.Equal(
            "品项编码,品项名称,品类,工序路径,是否沽清,异常说明," + string.Join(",", stations.Select(s => s.StationName)),
            lines[0]);
        Assert.StartsWith("ITEM0000,品项0000,热菜,Prep>Cook>Expo,是,已沽清,", lines[1]);
        Assert.EndsWith(string.Join(",", Enumerable.Repeat("●", stationCount)), lines[1]);
        Assert.StartsWith("#图例,", lines[^2]);
        Assert.StartsWith("#导出时间,", lines[^1]);
    }

    private sealed class CountingWriteStream : Stream
    {
        private readonly MemoryStream _inner = new();

        public int WriteCallCount { get; private set; }

        public byte[] ToArray() => _inner.ToArray();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            _inner.Flush();
            return Task.CompletedTask;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteCallCount++;
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            WriteCallCount++;
            _inner.Write(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            WriteCallCount++;
            _inner.Write(buffer, offset, count);
            return Task.CompletedTask;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteCallCount++;
            _inner.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }
}
