namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Routing;
using Kds.Api.Services;
using Kds.Api.Snapshot;
using Kds.Core.Domain.Enums;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// STAGE_NO_STATION 有痕降级 · tester 独立验收（设计 <c>docs/Design/stage-no-station-degradation.md</c> §6 B1–B16 / §9 验收清单）。
/// 与 coder 自测互补：这里覆盖 B2 部分划（HTTP 全程）/ B4 ROLE_NO_SCREEN 不得带码（HTTP + 自检）/ B6 只跳当前站 /
/// B11 配置修复行级即时清码 / B12 停用档口降级 / B13 绑档口综合屏不可见 / B15 自检写库失败不抛出 /
/// 启动钩子 1 行 + 同配置再保存不新增 + 改坏档口 Remark=config / 概览第 6 型裸 JSON。
/// </summary>
public sealed class AcceptanceStageNoStationTests
{
    private const string NoStationCode = "STAGE_NO_STATION";
    private const string CompositeScreenCode = "SCR-ALL-01";

    // ═════════════════════════ B2 ★ 部分划不降级、划满才带码（HTTP 全程） ═════════════════════════

    [Fact]
    public async Task B2_PartialBump_NoWarning_ThenFullBump_CarriesStageNoStation()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await SeedUnmatchedDishAsync(host, "d_acc_ns", "验收无档口菜", "acc-ns");
        var terminalId = await ResolveTerminalIdAsync(host, CompositeScreenCode);
        var (storeId, tableId, tableCode) = await ReadStoreAndTableAsync(host, "ka003");

        var (_, detailId) = await CreateOrderAsync(
            host, storeId, tableId, tableCode, "ACC-B2-001", [("d_acc_ns", "验收无档口菜", 2m)]);

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row = screen.Details.Single(item => item.DetailId == detailId);
        Assert.Equal("Prep", row.Stage);
        Assert.Equal(2m, row.RemainingQty);
        Assert.Equal([NoStationCode], row.Warnings);

        // 第一笔（部分划：Qty=2 划 1）：不推进、不降级 → BumpResponse.Warnings=[]、OperationLog.WarningCodes=NULL
        var (pStatus, pBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(row.DetailId, row.Stage, 1m, row.Version, Guid.NewGuid(), "tester", null));
        Assert.Equal(HttpStatusCode.OK, pStatus);
        var partial = KdsApiTestHost.Parse<BumpResponse>(pBody);
        Assert.Equal("OK", partial.ErrorCode);
        Assert.Equal("Prep", partial.ToStage);
        Assert.Equal("Doing", partial.StageStatus);
        Assert.False(partial.IsFullComplete); // 部分划单：本笔未划满（IsFullComplete = 本笔 RemainingQtyAfter==0）
        Assert.False(partial.Advances);
        Assert.Null(partial.NextStage);
        Assert.Empty(partial.Warnings);
        // 裸 JSON：Warnings 是空数组（不是 null / 不是缺字段），且 PascalCase
        var partialRoot = JsonNode.Parse(pBody)!.AsObject();
        Assert.NotNull(partialRoot["Warnings"]);
        Assert.Empty(partialRoot["Warnings"]!.AsArray());
        Assert.False(partialRoot.ContainsKey("warnings"));

        await using (var db = host.CreateDbContext())
        {
            var op = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == partial.OperationUid);
            Assert.Equal("StageComplete", op.Action);
            Assert.Equal("Success", op.Result);
            Assert.Null(op.WarningCodes);
        }

        // 第一笔后：活动行仍在 Prep，行级角标从建单起就带码
        var afterPartial = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var stillRow = afterPartial.Details.Single(item => item.DetailId == detailId);
        Assert.Equal("Prep", stillRow.Stage);
        Assert.Equal(1m, stillRow.RemainingQty);
        Assert.Equal([NoStationCode], stillRow.Warnings);

        // 第二笔（划满剩余 1 份）：才带 STAGE_NO_STATION
        var (fStatus, fBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(stillRow.DetailId, stillRow.Stage, 1m, stillRow.Version, Guid.NewGuid(), "tester", null));
        Assert.Equal(HttpStatusCode.OK, fStatus);
        var full = KdsApiTestHost.Parse<BumpResponse>(fBody);
        Assert.Equal("OK", full.ErrorCode);
        Assert.Equal("Done", full.ToStage);
        Assert.Equal("Completed", full.StageStatus);
        Assert.False(full.Advances);
        Assert.Equal([NoStationCode], full.Warnings);

        await using (var db = host.CreateDbContext())
        {
            var op = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == full.OperationUid);
            Assert.Equal("StageComplete", op.Action);
            Assert.Equal("Success", op.Result);
            Assert.Equal(NoStationCode, op.WarningCodes);
            Assert.Null(op.Remark);

            var persisted = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detailId);
            Assert.Equal(WorkflowStage.Done, persisted.WorkflowStage);
            Assert.Equal(StageStatus.Completed, persisted.StageStatus);
            Assert.Equal("Cook,Expo", persisted.SkippedStages);
        }
    }

    // ═════════════════════════ B12 停用档口 → 降级；B11 修复 → 行级立即清码 ═════════════════════════

    [Fact]
    public async Task B12_DisabledStation_TriggersDegradation_ThenB11_FixClearsRowWarningImmediately()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (typeId, _, _) = await SeedTypeDishAndStationAsync(host, "acc-b12", "ST-ACC12", "档口验收12");
        var stationId = await StationUidAsync(host, "ST-ACC12");
        var terminalId = await ResolveTerminalIdAsync(host, CompositeScreenCode);
        var (storeId, tableId, tableCode) = await ReadStoreAndTableAsync(host, "ka004");

        var (_, detailId) = await CreateOrderAsync(
            host, storeId, tableId, tableCode, "ACC-B12-001", [("d_acc_b12", "验收停用档口菜", 1m)]);

        // 档口启用中 → 命中非空 → 行级 Warnings=[]（无角标）
        var activeBefore = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var rowBefore = activeBefore.Details.Single(item => item.DetailId == detailId);
        Assert.Empty(rowBefore.Warnings);

        // 停用唯一命中的档口（真管理端写端点 → ReloadProjection → ConfigRevision++）
        var disable = await PutStationAsync(host, stationId, "ST-ACC12", "档口验收12", typeId, enabled: false);
        Assert.Equal("OK", disable["ErrorCode"]!.GetValue<string>());

        var activeAfterDisable = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var rowDisabled = activeAfterDisable.Details.Single(item => item.DetailId == detailId);
        Assert.Equal([NoStationCode], rowDisabled.Warnings);

        // 划满：带 STAGE_NO_STATION 且留痕
        var (bStatus, bBody) = await host.PostAsync(
            $"/api/Terminal/{terminalId}/Bump",
            new BumpRequest(rowDisabled.DetailId, rowDisabled.Stage, rowDisabled.RemainingQty, rowDisabled.Version, Guid.NewGuid(), "tester", null));
        Assert.Equal(HttpStatusCode.OK, bStatus);
        var bump = KdsApiTestHost.Parse<BumpResponse>(bBody);
        Assert.Equal("OK", bump.ErrorCode);
        Assert.Equal("Done", bump.ToStage);
        Assert.Equal([NoStationCode], bump.Warnings);

        // 自检（活动行视角）：只剩另一张桌的新行 —— 先把停用后的自检 STAGE_NO_STATION 记下来（此刻已无可活动行则 0）
        // 再造一条新订单（另一张桌）→ 停用态下这条行级必带码
        var (storeId2, tableId2, tableCode2) = await ReadStoreAndTableAsync(host, "ka005");
        var (_, detailId2) = await CreateOrderAsync(
            host, storeId2, tableId2, tableCode2, "ACC-B12-002", [("d_acc_b12", "验收停用档口菜", 1m)]);
        var active2 = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var row2 = active2.Details.Single(item => item.DetailId == detailId2);
        Assert.Equal([NoStationCode], row2.Warnings);

        var selfCheckDisabled = await host.GetAsync<RoutingSelfCheckEnvelope>("/api/Admin/Routing/SelfCheck");
        var nsCodeBefore = selfCheckDisabled.Item.Summary.ByCode.SingleOrDefault(c => c.Code == NoStationCode);
        Assert.NotNull(nsCodeBefore);
        Assert.True(nsCodeBefore!.Count >= 1, "停用档口后自检应报 STAGE_NO_STATION");

        // B11：管理端把档口重新启用 → 投影重载 → 活动行行级 Warnings 立刻变 []
        var enable = await PutStationAsync(host, stationId, "ST-ACC12", "档口验收12", typeId, enabled: true);
        Assert.Equal("OK", enable["ErrorCode"]!.GetValue<string>());

        var activeAfterEnable = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{terminalId}/ActiveItems");
        var rowFixed = activeAfterEnable.Details.Single(item => item.DetailId == detailId2);
        Assert.Empty(rowFixed.Warnings);

        var selfCheckFixed = await host.GetAsync<RoutingSelfCheckEnvelope>("/api/Admin/Routing/SelfCheck");
        var nsAfter = selfCheckFixed.Item.Summary.ByCode.SingleOrDefault(c => c.Code == NoStationCode);
        Assert.True(nsAfter is null || nsAfter.Count < nsCodeBefore.Count, "修复档口后自检 STAGE_NO_STATION 条数应下降");

        // 已 Done 的历史行 WarningCodes 是历史事实（不随修复/重算回滚）
        await using (var db = host.CreateDbContext())
        {
            var historical = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == bump.OperationUid);
            Assert.Equal(NoStationCode, historical.WarningCodes);
        }
    }

    // ═════════════════════════ B4 ★★ ROLE_NO_SCREEN 不得带码；B6 ★★ 只跳当前站 ═════════════════════════

    [Fact]
    public async Task B4_and_B6_MatchedStationWithoutScreenForNextStage_NoWarning_ButSelfCheckReportsRoleNoScreen()
    {
        await using var host = await RoutingTestSupport.StartConfiguredAsync();
        var storeId = host.Options.StoreId;

        var type4 = Guid.NewGuid();
        var dish4 = Guid.NewGuid();
        var station4 = Guid.NewGuid();
        var type6 = Guid.NewGuid();
        var dish6 = Guid.NewGuid();
        var station6 = Guid.NewGuid();
        var prepScreen = Guid.NewGuid();
        var cookScreen = Guid.NewGuid();
        var compositeScreen = Guid.NewGuid();
        var tableId = Guid.NewGuid();

        await using (var db = host.CreateDbContext())
        {
            // B4：matched={S4}，S4 只承接 Prep，Path=[Prep,Cook,Expo]
            db.DishTypes.Add(RoutingTestSupport.NewType(storeId, type4, "T4", "Prep,Cook,Expo"));
            db.DishItems.Add(RoutingTestSupport.NewDish(storeId, dish4, "D4", type4, name: "B4菜"));
            db.Stations.Add(RoutingTestSupport.NewStation(
                storeId, station4, "S4", includeTypeIds: RoutingTestSupport.Csv(type4), name: "B4档口"));

            // B6：matched={S6}，S6 只承接 Cook；行进 Prep（建单恒 Prep）
            db.DishTypes.Add(RoutingTestSupport.NewType(storeId, type6, "T6", "Prep,Cook,Expo", sortOrder: 1));
            db.DishItems.Add(RoutingTestSupport.NewDish(storeId, dish6, "D6", type6, name: "B6菜"));
            db.Stations.Add(RoutingTestSupport.NewStation(
                storeId, station6, "S6", includeTypeIds: RoutingTestSupport.Csv(type6), sortOrder: 1, name: "B6档口"));

            db.TerminalConfigs.Add(RoutingTestSupport.NewScreen(
                storeId, prepScreen, "SC-PREP", TerminalType.Station, Stage.Prep, "Prep", stationIds: [station4]));
            db.TerminalConfigs.Add(RoutingTestSupport.NewScreen(
                storeId, cookScreen, "SC-COOK", TerminalType.Station, Stage.Cook, "Cook", stationIds: [station6]));
            db.TerminalConfigs.Add(RoutingTestSupport.NewScreen(
                storeId, compositeScreen, "SC-ALL", TerminalType.Composite, null, "Prep,Cook,Expo"));
            db.DiningTables.Add(RoutingTestSupport.NewTable(storeId, tableId, "TB1", "大厅", tableName: "验收1号桌"));
            await db.SaveChangesAsync();
        }

        await RoutingTestSupport.ReloadSnapshotAsync(host);

        // 自检：有命中档口的品项缺屏 → ROLE_NO_SCREEN（合法），绝不报 STAGE_NO_STATION（matched 非空）
        var selfCheck = await host.GetAsync<RoutingSelfCheckEnvelope>("/api/Admin/Routing/SelfCheck");
        var codes = selfCheck.Item.Summary.ByCode.Select(code => code.Code).ToList();
        Assert.Contains("ROLE_NO_SCREEN", codes);
        Assert.DoesNotContain(NoStationCode, codes);

        var (_, detailIds46) = await CreateOrderMultiAsync(
            host, storeId, tableId, "TB1", "ACC-B46-001", [("D4", "B4菜", 1m), ("D6", "B6菜", 1m)]);
        var detail4 = detailIds46[0];
        var detail6 = detailIds46[1];

        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{compositeScreen}/ActiveItems");
        var row4 = screen.Details.Single(item => item.DetailId == detail4);
        var row6 = screen.Details.Single(item => item.DetailId == detail6);
        Assert.Equal("Prep", row4.Stage);
        Assert.Equal("Prep", row6.Stage);
        Assert.Empty(row4.Warnings);
        Assert.Empty(row6.Warnings);

        // B4：Prep 划满 → Done + SkippedStages=Cook,Expo，但 Warnings=[] / WarningCodes=NULL（合法跳过，不是降级）
        var (s4, b4) = await host.PostAsync(
            $"/api/Terminal/{compositeScreen}/Bump",
            new BumpRequest(row4.DetailId, row4.Stage, row4.RemainingQty, row4.Version, Guid.NewGuid(), "tester", null));
        Assert.Equal(HttpStatusCode.OK, s4);
        var bump4 = KdsApiTestHost.Parse<BumpResponse>(b4);
        Assert.Equal("OK", bump4.ErrorCode);
        Assert.Equal("Done", bump4.ToStage);
        Assert.Equal("Completed", bump4.StageStatus);
        Assert.False(bump4.Advances);
        Assert.Null(bump4.NextStage);
        Assert.Empty(bump4.Warnings);
        var bump4Root = JsonNode.Parse(b4)!.AsObject();
        Assert.NotNull(bump4Root["Warnings"]);
        Assert.Empty(bump4Root["Warnings"]!.AsArray());

        await using (var db = host.CreateDbContext())
        {
            var persisted4 = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detail4);
            Assert.Equal(WorkflowStage.Done, persisted4.WorkflowStage);
            Assert.Equal("Cook,Expo", persisted4.SkippedStages);

            var op4 = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == bump4.OperationUid);
            Assert.Equal("StageComplete", op4.Action);
            Assert.Equal("Success", op4.Result);
            Assert.Null(op4.WarningCodes);
        }

        // B6：matched={S6} 非空 → Prep 划满跳到 Cook（有屏承接），Warnings=[]、不进降级
        var (s6, b6) = await host.PostAsync(
            $"/api/Terminal/{compositeScreen}/Bump",
            new BumpRequest(row6.DetailId, row6.Stage, row6.RemainingQty, row6.Version, Guid.NewGuid(), "tester", null));
        Assert.Equal(HttpStatusCode.OK, s6);
        var bump6 = KdsApiTestHost.Parse<BumpResponse>(b6);
        Assert.Equal("OK", bump6.ErrorCode);
        Assert.Equal("Cook", bump6.ToStage);
        Assert.Equal("Waiting", bump6.StageStatus);
        Assert.True(bump6.Advances);
        Assert.Equal("Cook", bump6.NextStage);
        Assert.Empty(bump6.Warnings);

        await using (var db = host.CreateDbContext())
        {
            var persisted6 = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.DetailId == detail6);
            Assert.Equal(WorkflowStage.Cook, persisted6.WorkflowStage);
            Assert.True(string.IsNullOrEmpty(persisted6.SkippedStages));

            var op6 = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.Uid == bump6.OperationUid);
            Assert.Equal("StageComplete", op6.Action);
            Assert.Null(op6.WarningCodes);
        }
    }

    // ═════════════════════════ B13 绑了档口的综合屏看不到无档口行 ═════════════════════════

    [Fact]
    public async Task B13_CompositeScreenWithStationScope_HidesNoStationRow_UnboundCompositeShowsIt()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await SeedUnmatchedDishAsync(host, "d_acc_b13", "验收B13无档口菜", "acc-b13");
        var unboundCompositeId = await ResolveTerminalIdAsync(host, CompositeScreenCode);

        var scopedScreenId = Guid.NewGuid();
        var storeId = host.Options.StoreId;
        var seedStationId = await StationUidAsync(host, "ST-HTP01");
        await using (var db = host.CreateDbContext())
        {
            db.TerminalConfigs.Add(RoutingTestSupport.NewScreen(
                storeId,
                scopedScreenId,
                "SCR-ALL-SCOPED",
                TerminalType.Composite,
                null,
                "Prep,Cook,Expo",
                stationIds: [seedStationId]));
            await db.SaveChangesAsync();
        }

        await RoutingTestSupport.ReloadSnapshotAsync(host);

        var (tStoreId, tableId, tableCode) = await ReadStoreAndTableAsync(host, "ka003");
        var (_, detailId) = await CreateOrderAsync(
            host, tStoreId, tableId, tableCode, "ACC-B13-001", [("d_acc_b13", "验收B13无档口菜", 1m)]);

        // 未绑档口的综合屏：可见 + 带码
        var unbound = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{unboundCompositeId}/ActiveItems");
        var visible = unbound.Details.Single(item => item.DetailId == detailId);
        Assert.Equal([NoStationCode], visible.Warnings);

        // 自己绑了档口（HasStationScope=true）的综合屏：命中交集为空 → 不可见
        var scoped = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{scopedScreenId}/ActiveItems");
        Assert.DoesNotContain(scoped.Details, item => item.DetailId == detailId);
    }

    // ═════════════════════════ 验收 4：启动钩子 1 行 + Admin Logs 可筛 ═════════════════════════

    [Fact]
    public async Task StartupHook_WritesExactlyOneRoutingSelfCheckRow_ShapeAndAdminLogsFilter()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var rows = await LoadRoutingLogsAsync(host);
        var row = Assert.Single(rows);
        var envelope = await host.GetAsync<RoutingSelfCheckEnvelope>("/api/Admin/Routing/SelfCheck");
        var summary = envelope.Item.Summary;

        Assert.Equal("RoutingSelfCheck", row.Action);
        Assert.Equal("System", row.OperatorName);
        Assert.Null(row.TerminalId);
        Assert.Null(row.OrderId);
        Assert.Null(row.DetailId);
        Assert.False(row.IsUndoable);
        Assert.Equal("startup", row.Remark);
        Assert.Null(row.WarningCodes);
        Assert.Equal(summary.Errors > 0 ? "Rejected" : "Success", row.Result);
        Assert.Equal($"E:{summary.Errors};W:{summary.Warnings};I:{summary.Infos}", row.AfterState);
        Assert.True(row.AfterState!.Length <= 200);
        Assert.NotNull(row.BusinessDate);
        Assert.Equal(row.OccurredAt, row.CreatedAt);
        Assert.Equal(0, row.OccurredAt.UtcTicks % TimeSpan.TicksPerSecond);

        // 裸 JSON：GET /api/Admin/Logs?kind=Operation&action=RoutingSelfCheck 可筛出这行
        using var doc = await RoutingTestSupport.GetJsonAsync(
            host.Client, "/api/Admin/Logs?kind=Operation&action=RoutingSelfCheck");
        var root = doc.RootElement;
        Assert.Equal("OK", root.GetProperty("ErrorCode").GetString());
        Assert.Equal(1, root.GetProperty("Total").GetInt32());
        var item = Assert.Single(root.GetProperty("Items").EnumerateArray().ToList());
        Assert.Equal("RoutingSelfCheck", item.GetProperty("Action").GetString());
        Assert.Equal("System", item.GetProperty("OperatorName").GetString());
        Assert.Equal("startup", item.GetProperty("Remark").GetString());
        Assert.Equal(row.AfterState, item.GetProperty("AfterState").GetString());
        Assert.True(item.TryGetProperty("WarningCodes", out var warningCodes));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, warningCodes.ValueKind);
        Assert.False(item.TryGetProperty("warningCodes", out _));
    }

    // ═════════════════════════ 验收 4 + 5：同配置再保存不新增 / 改坏档口写 config 行 / 概览第 6 型 ═════════════════════════

    [Fact]
    public async Task SameConfigSave_NoNewRow_BreakStation_AddsConfigRow_AndOverviewLastAlertMatchesSelfCheck()
    {
        await using var host = await KdsApiTestHost.StartAsync(runRoutingSelfCheckWatch: true);

        var startup = Assert.Single(await LoadRoutingLogsAsync(host));
        Assert.Equal("startup", startup.Remark);
        var startupErrors = ParseErrors(startup.AfterState!);

        var startupOverview = await host.GetAsync<OverviewDto>("/api/Admin/Overview");
        var startupEnvelope = await host.GetAsync<RoutingSelfCheckEnvelope>("/api/Admin/Routing/SelfCheck");
        Assert.Equal(startupEnvelope.Item.Summary.Errors, startupOverview.Alerts[^1].Count);

        // 同配置再保存（真管理端写端点，值不变）→ 投影重载但 (E,W,I) 相同 → 不新增行（B16）
        var stationId = await StationUidAsync(host, "ST-HTP01");
        var typeList = await StationIncludeTypesAsync(host, stationId);
        var same = await PutStationAsync(host, stationId, "ST-HTP01", "热菜切配1", enabled: true, includeTypeIds: typeList);
        Assert.Equal("OK", same["ErrorCode"]!.GetValue<string>());
        await Task.Delay(2600);
        Assert.Single(await LoadRoutingLogsAsync(host));

        // 改坏档口（停用热菜切配）→ 新增 Remark="config" 行且 E 变化
        var broken = await PutStationAsync(host, stationId, "ST-HTP01", "热菜切配1", enabled: false, includeTypeIds: typeList);
        Assert.Equal("OK", broken["ErrorCode"]!.GetValue<string>());

        var configRow = await WaitForRoutingLogAsync(host, log => log.Remark == "config", TimeSpan.FromSeconds(25));
        Assert.NotNull(configRow);
        var all = await LoadRoutingLogsAsync(host);
        Assert.Equal(2, all.Count);
        Assert.Single(all, log => log.Remark == "config");

        var configErrors = ParseErrors(configRow!.AfterState!);
        Assert.NotEqual(startupErrors, configErrors);
        Assert.True(configErrors > 0);
        Assert.Equal("Rejected", configRow.Result);

        var afterEnvelope = await host.GetAsync<RoutingSelfCheckEnvelope>("/api/Admin/Routing/SelfCheck");
        var afterSummary = afterEnvelope.Item.Summary;
        Assert.Equal($"E:{afterSummary.Errors};W:{afterSummary.Warnings};I:{afterSummary.Infos}", configRow.AfterState);
        Assert.Contains(afterSummary.ByCode, code => code.Code == "STATION_NO_SCREEN" || code.Code == "ROLE_NO_SCREEN");

        // 验收 5：GET /api/Admin/Overview 裸 JSON —— Alerts 6 项，末项 {"Type":"RoutingSelfCheckErrors","Count":N} 且 N == 自检 Summary.Errors
        using var overviewDoc = await RoutingTestSupport.GetJsonAsync(host.Client, "/api/Admin/Overview");
        var alerts = overviewDoc.RootElement.GetProperty("Alerts");
        var alertList = alerts.EnumerateArray().ToList();
        Assert.Equal(6, alertList.Count);
        Assert.Equal(
            ["CrossDayOpen", "SoldOutPending", "PrintBacklog", "ArchiveFailed", "OutboxDeadLetter", "RoutingSelfCheckErrors"],
            alertList.Select(alert => alert.GetProperty("Type").GetString()!).ToArray());
        var last = alertList[^1];
        Assert.Equal("RoutingSelfCheckErrors", last.GetProperty("Type").GetString());
        Assert.Equal(afterSummary.Errors, last.GetProperty("Count").GetInt32());
        Assert.Equal(2, last.EnumerateObject().Count());
        Assert.False(last.TryGetProperty("type", out _));
    }

    // ═════════════════════════ 验收 5：无路由快照时 0 且不在概览请求里触发重建 ═════════════════════════

    [Fact]
    public async Task Overview_WithoutRoutingSnapshot_ReportsZero_AndDoesNotTriggerRebuild()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await using var db = host.CreateDbContext();
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var scopeFactory = host.Services.GetRequiredService<IServiceScopeFactory>();

        var coldCache = new RoutingCache(scopeFactory, snapshot, TimeProvider.System);
        Assert.Null(coldCache.Current);
        Assert.Equal(0, coldCache.BuildCount);

        var service = new AdminOverviewService(db, snapshot, coldCache);
        var outcome = await service.GetOverviewAsync("today", null, DateTimeOffset.Now);

        Assert.True(outcome.IsSuccess, outcome.Error?.ErrorCode);
        var last = outcome.Value!.Alerts[^1];
        Assert.Equal("RoutingSelfCheckErrors", last.Type);
        Assert.Equal(0, last.Count);
        Assert.Null(coldCache.Current);
        Assert.Equal(0, coldCache.BuildCount);
    }

    // ═════════════════════════ B15：自检写库失败只告警、不抛出、不推进去重状态 ═════════════════════════

    [Fact]
    public async Task B15_Runner_OperationLogWriteFailure_DoesNotThrow_AndDoesNotAdvanceDedupe()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        await using (var db = host.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE OperationLog");
        }

        var runner = new RoutingSelfCheckRunner(
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            TimeProvider.System,
            NullLogger<RoutingSelfCheckRunner>.Instance);

        var response = await runner.RunAsync(RoutingSelfCheckRunner.RemarkStartup);

        Assert.NotNull(response);
        Assert.Null(runner.LastRecordedAfterState);
    }

    // ═════════════════════════ 夹具 ═════════════════════════

    /// <summary>种一个「dish 存在但命中 0 档口」的品项（新品类不在任何档口 IncludeTypeIds 里）。</summary>
    private static async Task SeedUnmatchedDishAsync(KdsApiTestHost host, string itemCode, string dishName, string typeCode)
    {
        var storeId = host.Options.StoreId;
        await using (var db = host.CreateDbContext())
        {
            var typeId = Guid.NewGuid();
            db.DishTypes.Add(RoutingTestSupport.NewType(storeId, typeId, typeCode, "Prep,Cook,Expo", typeName: dishName + "类型"));
            db.DishItems.Add(RoutingTestSupport.NewDish(storeId, Guid.NewGuid(), itemCode, typeId, name: dishName));
            await db.SaveChangesAsync();
        }

        await RoutingTestSupport.ReloadSnapshotAsync(host);
    }

    /// <summary>种「品类 + 品项 + 唯一命中该品类的档口（默认启用）」，初始 matched 非空。</summary>
    private static async Task<(Guid TypeId, Guid DishId, Guid StationId)> SeedTypeDishAndStationAsync(
        KdsApiTestHost host, string typeCode, string stationCode, string stationName)
    {
        var storeId = host.Options.StoreId;
        var typeId = Guid.NewGuid();
        var dishId = Guid.NewGuid();
        var stationId = Guid.NewGuid();
        await using (var db = host.CreateDbContext())
        {
            db.DishTypes.Add(RoutingTestSupport.NewType(storeId, typeId, typeCode, "Prep,Cook,Expo", typeName: "验收类型" + typeCode));
            db.DishItems.Add(RoutingTestSupport.NewDish(storeId, dishId, "d_acc_b12", typeId, name: "验收停用档口菜"));
            db.Stations.Add(RoutingTestSupport.NewStation(
                storeId, stationId, stationCode, includeTypeIds: RoutingTestSupport.Csv(typeId), sortOrder: 99, name: stationName));
            await db.SaveChangesAsync();
        }

        await RoutingTestSupport.ReloadSnapshotAsync(host);
        return (typeId, dishId, stationId);
    }

    private static async Task<Guid> StationUidAsync(KdsApiTestHost host, string stationCode)
    {
        await using var db = host.CreateDbContext();
        return await db.Stations.AsNoTracking().Where(s => s.StationCode == stationCode).Select(s => s.Uid).SingleAsync();
    }

    private static async Task<Guid[]> StationIncludeTypesAsync(KdsApiTestHost host, Guid stationId)
    {
        await using var db = host.CreateDbContext();
        var raw = await db.Stations.AsNoTracking().Where(s => s.Uid == stationId).Select(s => s.IncludeTypeIds).SingleAsync();
        return ParseGuidCsv(raw);
    }

    private static Guid[] ParseGuidCsv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => Guid.Parse(part.Trim()))
            .ToArray();
    }

    private static async Task<JsonObject> PutStationAsync(
        KdsApiTestHost host,
        Guid stationId,
        string stationCode,
        string name,
        Guid? singleIncludeType = null,
        bool enabled = true,
        Guid[]? includeTypeIds = null)
    {
        var types = includeTypeIds ?? (singleIncludeType is null ? [] : new[] { singleIncludeType.Value });
        var body = new
        {
            StationCode = stationCode,
            Name = name,
            SortOrder = 99,
            IsEnabled = enabled,
            IncludeTypeIds = types,
            ExcludeItemIds = Array.Empty<Guid>(),
            IncludeItemIds = Array.Empty<Guid>(),
        };
        using var response = await host.Client.PutAsJsonAsync($"/api/Admin/stations/{stationId}", body);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"PUT station 失败：{response.StatusCode} {raw}");
        return JsonNode.Parse(raw)!.AsObject();
    }

    private static async Task<(string StoreId, Guid TableId, string TableCode)> ReadStoreAndTableAsync(KdsApiTestHost host, string tableCode)
    {
        await using var db = host.CreateDbContext();
        var storeId = await db.StoreConfigs.AsNoTracking().OrderBy(c => c.Uid).Select(c => c.StoreId).FirstAsync();
        var tableId = await db.DiningTables.AsNoTracking().Where(t => t.TableCode == tableCode).Select(t => t.Uid).SingleAsync();
        return (storeId, tableId, tableCode);
    }

    private static async Task<(Guid OrderId, Guid DetailId)> CreateOrderAsync(
        KdsApiTestHost host, string storeId, Guid tableId, string tableCode, string posOrderNo, (string ItemCode, string DishName, decimal Qty)[] lines)
    {
        var (orderId, detailIds) = await CreateOrderMultiAsync(host, storeId, tableId, tableCode, posOrderNo, lines);
        return (orderId, detailIds[0]);
    }

    private static async Task<(Guid OrderId, Guid[] DetailIds)> CreateOrderMultiAsync(
        KdsApiTestHost host, string storeId, Guid tableId, string tableCode, string posOrderNo, (string ItemCode, string DishName, decimal Qty)[] lines)
    {
        var lineNodes = new JsonArray();
        for (var index = 0; index < lines.Length; index++)
        {
            lineNodes.Add(new JsonObject
            {
                ["LineNo"] = index + 1,
                ["ItemCode"] = lines[index].ItemCode,
                ["DishName"] = lines[index].DishName,
                ["Qty"] = lines[index].Qty,
                ["IsGift"] = false,
                ["GiftQty"] = 0,
            });
        }

        var body = new JsonObject
        {
            ["EventId"] = Guid.NewGuid().ToString("D"),
            ["EventType"] = "Order.Create",
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = storeId,
            ["Timestamp"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = DateTimeOffset.Now.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                ["IsSharedTable"] = false,
                ["Tables"] = new JsonArray(
                    new JsonObject
                    {
                        ["TableId"] = tableId.ToString("D"),
                        ["TableCode"] = tableCode,
                        ["SortOrder"] = 2,
                        ["AreaName"] = "一楼大厅",
                    }),
                ["Lines"] = lineNodes,
            },
        };

        using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Order.Create 失败：{response.StatusCode} {raw}");
        var created = KdsApiTestHost.Parse<PosEventResponse>(raw);
        Assert.Equal("OK", created.ErrorCode);
        Assert.Equal(lines.Length, created.DetailIds.Count);
        return (created.OrderId, created.DetailIds.ToArray());
    }

    private static async Task<Guid> ResolveTerminalIdAsync(KdsApiTestHost host, string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.Single(item => item.TerminalCode == terminalCode).Uid;
    }

    private static async Task<List<OperationLog>> LoadRoutingLogsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        // SQLite EF Core 不支持 ORDER BY DateTimeOffset → 取回后内存排序
        var rows = await db.OperationLogs
            .AsNoTracking()
            .Where(log => log.Action == "RoutingSelfCheck")
            .ToListAsync();
        return rows.OrderBy(log => log.CreatedAt).ThenBy(log => log.Uid).ToList();
    }

    private static async Task<OperationLog?> WaitForRoutingLogAsync(
        KdsApiTestHost host, Func<OperationLog, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var match = (await LoadRoutingLogsAsync(host)).FirstOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(150);
        }

        return null;
    }

    private static int ParseErrors(string afterState)
    {
        var first = afterState.Split(';')[0];
        Assert.StartsWith("E:", first);
        return int.Parse(first[2..], CultureInfo.InvariantCulture);
    }
}
