namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using Kds.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 管理端配置写入端点契约测试：<c>/api/Admin/terminals|stations</c> 的 POST 新建 / PUT 更新 / DELETE 停用（软删）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：每条用例断言服务层写库 → <c>GET</c>（读内存投影）立即可见
/// → 直连库校验落库结果。拒收路径统一 4xx + 闭集 <c>ErrorCode</c>（<c>VALIDATION_FAILED</c>）+ <c>Reason</c>。
/// </remarks>
public sealed class AdminCommandCrudTests
{
    [Fact]
    public async Task Terminal_endpoints_create_update_and_disable_with_db_write_and_projection_refresh()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var station = (await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations")).Items[0];
        var table = (await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables"))
            .Items.First(item => item.AreaName == "一楼大厅");
        var initial = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal(5, initial.Total);

        var createBody = TerminalBody(
            code: "SCR-TEST-01",
            name: "测试屏",
            terminalType: "Station",
            visibleStages: ["Prep", "Cook"],
            stationIds: [station.Uid],
            tableIds: [table.Uid],
            tableAreaIds: ["一楼大厅"]);

        var (createStatus, createRaw) = await host.PostAsync("/api/Admin/terminals", createBody);
        Assert.Equal(HttpStatusCode.OK, createStatus);
        var created = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(createRaw);
        Assert.Equal("OK", created.ErrorCode);
        var uid = created.Item.Uid;
        Assert.Equal("SCR-TEST-01", created.Item.TerminalCode);
        Assert.Equal("测试屏", created.Item.TerminalName);
        Assert.Equal("Station", created.Item.TerminalType);
        Assert.Equal(new[] { "Prep", "Cook" }, created.Item.VisibleStages);
        Assert.Equal(new[] { station.Uid }, created.Item.StationIds);
        Assert.Equal(new[] { table.Uid }, created.Item.TableIds);
        Assert.Equal(new[] { "一楼大厅" }, created.Item.TableAreaIds);
        Assert.True(created.Item.EnableOperate);
        Assert.True(created.Item.IsEnabled);
        Assert.Equal(1, created.Item.ConfigVersion);

        // 投影已刷新：GET 读内存快照，无需重启即可见
        var afterCreate = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal(6, afterCreate.Total);
        Assert.Equal("SCR-TEST-01", afterCreate.Items.Single(x => x.Uid == uid).TerminalCode);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == uid);
            Assert.Equal("SCR-TEST-01", row.TerminalCode);
            Assert.Equal("测试屏", row.TerminalName);
            Assert.Equal("Prep,Cook", row.VisibleStages);
            Assert.Equal($",{station.Uid:D},", row.StationIds);
            Assert.Equal($",{table.Uid:D},", row.TableIds);
            Assert.Equal("一楼大厅", row.TableAreaIds);
            Assert.Equal(1, row.ConfigVersion);
            Assert.False(row.IsDeleted);
        }

        var updateBody = TerminalBody(
            code: "SCR-TEST-02",
            name: "测试屏改",
            terminalType: "Composite",
            visibleStages: ["Expo"],
            stationIds: [],
            tableIds: [table.Uid],
            tableAreaIds: ["露台"],
            enableOperate: false,
            isEnabled: true);

        var (updateStatus, updateRaw) = await PutAsync(host, $"/api/Admin/terminals/{uid}", updateBody);
        Assert.Equal(HttpStatusCode.OK, updateStatus);
        var updated = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(updateRaw);
        Assert.Equal("OK", updated.ErrorCode);
        Assert.Equal("SCR-TEST-02", updated.Item.TerminalCode);
        Assert.Equal("测试屏改", updated.Item.TerminalName);
        Assert.Equal("Composite", updated.Item.TerminalType);
        Assert.Equal(new[] { "Expo" }, updated.Item.VisibleStages);
        Assert.Empty(updated.Item.StationIds);
        Assert.Equal(new[] { "露台" }, updated.Item.TableAreaIds);
        Assert.False(updated.Item.EnableOperate);
        Assert.Equal(2, updated.Item.ConfigVersion);

        var afterUpdate = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var projectedUpdate = afterUpdate.Items.Single(x => x.Uid == uid);
        Assert.Equal("测试屏改", projectedUpdate.TerminalName);
        Assert.Equal(2, projectedUpdate.ConfigVersion);
        Assert.Equal(new[] { "Expo" }, projectedUpdate.VisibleStages);

        using (var deleteResponse = await host.Client.DeleteAsync($"/api/Admin/terminals/{uid}"))
        {
            Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
            var disabled = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(
                await deleteResponse.Content.ReadAsStringAsync());
            Assert.Equal("OK", disabled.ErrorCode);
            Assert.False(disabled.Item.IsEnabled);
            Assert.Equal(3, disabled.Item.ConfigVersion);
        }

        // DELETE = 停用（软删）：列表仍在、IsEnabled=false、库行未物理删除
        var afterDelete = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal(6, afterDelete.Total);
        Assert.False(afterDelete.Items.Single(x => x.Uid == uid).IsEnabled);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == uid);
            Assert.False(row.IsEnabled);
            Assert.False(row.IsDeleted);
            Assert.Equal(3, row.ConfigVersion);
            Assert.Equal("测试屏改", row.TerminalName);
        }
    }

    [Fact]
    public async Task Admin_query_reads_projection_so_service_write_reloads_the_snapshot()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        Guid uid;
        await using (var db = host.CreateDbContext())
        {
            uid = (await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.TerminalCode == "SCR-COOK-01")).Uid;
        }

        // 绕过服务直接改库：GET 读内存投影，看不到直改 → 证明查询确实走投影
        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == uid);
            row.TerminalName = "直改库的名字";
            await db.SaveChangesAsync();
        }

        var stale = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var before = stale.Items.Single(x => x.Uid == uid);
        Assert.NotEqual("直改库的名字", before.TerminalName);

        // 走 PUT 端点：落库后整体重载投影 → GET 立即看到新值
        var body = TerminalBody(
            code: before.TerminalCode,
            name: "经端点改的名字",
            terminalType: before.TerminalType,
            role: before.Role,
            visibleStages: [.. before.VisibleStages],
            stationIds: [.. before.StationIds],
            tableIds: [.. before.TableIds],
            tableAreaIds: [.. before.TableAreaIds],
            enableOperate: before.EnableOperate,
            isEnabled: before.IsEnabled);
        var (status, raw) = await PutAsync(host, $"/api/Admin/terminals/{uid}", body);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(raw).ErrorCode);

        var refreshed = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal("经端点改的名字", refreshed.Items.Single(x => x.Uid == uid).TerminalName);
    }

    [Fact]
    public async Task Terminal_write_rejects_duplicate_code_missing_fields_and_missing_references()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var initialTotal = (await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals")).Total;

        // 编码重复（种子 SCR-COOK-01）
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/terminals", TerminalBody(code: "SCR-COOK-01")),
            "DuplicateTerminalCode:SCR-COOK-01");

        // 必填字段 / 非法枚举
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/terminals", TerminalBody(code: " ")),
            "TerminalCodeRequired");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/terminals", TerminalBody(code: "SCR-T-01", name: "")),
            "TerminalNameRequired");
        var missingType = TerminalBody(code: "SCR-T-02");
        missingType.Remove("TerminalType");
        await AssertRejectedAsync(await host.PostAsync("/api/Admin/terminals", missingType), "TerminalTypeRequired");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/terminals", TerminalBody(code: "SCR-T-03", role: 99)),
            "InvalidRole:99");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/terminals", TerminalBody(code: "SCR-T-04", visibleStages: ["Fry"])),
            "InvalidStage:Fry");

        // 引用不存在：档口 / 桌台 / 桌台区域
        var missingStationId = Guid.NewGuid();
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/terminals", TerminalBody(code: "SCR-T-REF1", stationIds: [missingStationId])),
            $"StationNotFound:{missingStationId:D}");
        var missingTableId = Guid.NewGuid();
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/terminals", TerminalBody(code: "SCR-T-REF2", tableIds: [missingTableId])),
            $"TableNotFound:{missingTableId:D}");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/terminals", TerminalBody(code: "SCR-T-REF3", tableAreaIds: ["不存在的区域"])),
            "TableAreaNotFound:不存在的区域");

        // 类型字段非法（JSON 绑定失败也走错误信封）
        using (var badContent = new StringContent(
                   "{\"TerminalCode\":\"SCR-T-05\",\"TerminalName\":\"x\",\"TerminalType\":\"Nope\"}",
                   Encoding.UTF8,
                   "application/json"))
        using (var badResponse = await host.Client.PostAsync("/api/Admin/terminals", badContent))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badResponse.StatusCode);
            var badError = KdsApiTestHost.Parse<ApiError>(await badResponse.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", badError.ErrorCode);
        }

        // PUT 改成别人已占用的编码 / PUT、DELETE 目标不存在
        var (createStatus, createRaw) = await host.PostAsync("/api/Admin/terminals", TerminalBody(code: "SCR-T-EDIT", name: "可编辑屏"));
        Assert.Equal(HttpStatusCode.OK, createStatus);
        var editUid = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(createRaw).Item.Uid;
        await AssertRejectedAsync(
            await PutAsync(host, $"/api/Admin/terminals/{editUid}", TerminalBody(code: "SCR-COOK-01")),
            "DuplicateTerminalCode:SCR-COOK-01");
        var unknownUid = Guid.NewGuid();
        await AssertRejectedAsync(
            await PutAsync(host, $"/api/Admin/terminals/{unknownUid}", TerminalBody(code: "SCR-T-UNKNOWN")),
            $"TerminalNotFound:{unknownUid:D}");
        using (var deleteUnknown = await host.Client.DeleteAsync($"/api/Admin/terminals/{unknownUid}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, deleteUnknown.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await deleteUnknown.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal($"TerminalNotFound:{unknownUid:D}", error.Reason);
        }

        // 拒收不落库：只多了 SCR-T-EDIT 一条，且它的编码没被改
        var final = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal(initialTotal + 1, final.Total);
        Assert.Equal("SCR-T-EDIT", final.Items.Single(x => x.Uid == editUid).TerminalCode);
        await using (var db = host.CreateDbContext())
        {
            Assert.False(await db.TerminalConfigs.AnyAsync(x => x.TerminalCode.StartsWith("SCR-T-REF")));
            Assert.False(await db.TerminalConfigs.AnyAsync(x => x.TerminalCode == "SCR-T-01" || x.TerminalCode == "SCR-T-03"));
        }
    }

    [Fact]
    public async Task Station_endpoints_create_update_and_disable_with_db_write_and_projection_refresh()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var typeId = dishes.Items.First(item => item.DishTypeId is not null).DishTypeId!.Value;
        var itemA = dishes.Items[0].Uid;
        var itemB = dishes.Items[1].Uid;
        var initial = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        Assert.Equal(7, initial.Total);

        var createBody = StationBody(
            code: "ST-TEST-01",
            name: "测试档口",
            sortOrder: 42,
            includeTypeIds: [typeId],
            excludeItemIds: [itemA],
            includeItemIds: [itemB]);

        var (createStatus, createRaw) = await host.PostAsync("/api/Admin/stations", createBody);
        Assert.Equal(HttpStatusCode.OK, createStatus);
        var created = KdsApiTestHost.Parse<AdminWriteResponse<AdminStationDto>>(createRaw);
        Assert.Equal("OK", created.ErrorCode);
        var uid = created.Item.Uid;
        Assert.Equal("ST-TEST-01", created.Item.StationCode);
        Assert.Equal("测试档口", created.Item.Name);
        Assert.Equal(42, created.Item.SortOrder);
        Assert.True(created.Item.IsEnabled);
        Assert.Equal(new[] { typeId }, created.Item.IncludeTypeIds);
        Assert.Equal(new[] { itemA }, created.Item.ExcludeItemIds);
        Assert.Equal(new[] { itemB }, created.Item.IncludeItemIds);

        // 投影已刷新：GET 读内存快照立即可见
        var afterCreate = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        Assert.Equal(8, afterCreate.Total);
        Assert.Equal("ST-TEST-01", afterCreate.Items.Single(x => x.Uid == uid).StationCode);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.Stations.AsNoTracking().SingleAsync(x => x.Uid == uid);
            Assert.Equal("ST-TEST-01", row.StationCode);
            Assert.Equal("测试档口", row.Name);
            Assert.Equal(42, row.SortOrder);
            Assert.Equal($",{typeId:D},", row.IncludeTypeIds);
            Assert.Equal($",{itemA:D},", row.ExcludeItemIds);
            Assert.Equal($",{itemB:D},", row.IncludeItemIds);
            Assert.True(row.IsEnabled);
            Assert.False(row.IsDeleted);
        }

        var updateBody = StationBody(
            code: "ST-TEST-02",
            name: "测试档口改",
            sortOrder: 7,
            includeTypeIds: [typeId],
            excludeItemIds: [],
            includeItemIds: [itemA, itemB]);

        var (updateStatus, updateRaw) = await PutAsync(host, $"/api/Admin/stations/{uid}", updateBody);
        Assert.Equal(HttpStatusCode.OK, updateStatus);
        var updated = KdsApiTestHost.Parse<AdminWriteResponse<AdminStationDto>>(updateRaw);
        Assert.Equal("OK", updated.ErrorCode);
        Assert.Equal("ST-TEST-02", updated.Item.StationCode);
        Assert.Equal("测试档口改", updated.Item.Name);
        Assert.Equal(7, updated.Item.SortOrder);
        Assert.Empty(updated.Item.ExcludeItemIds);
        Assert.Equal(new[] { itemA, itemB }.OrderBy(id => id), updated.Item.IncludeItemIds);

        var afterUpdate = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        var projectedUpdate = afterUpdate.Items.Single(x => x.Uid == uid);
        Assert.Equal("测试档口改", projectedUpdate.Name);
        Assert.Equal(7, projectedUpdate.SortOrder);
        Assert.Empty(projectedUpdate.ExcludeItemIds);

        using (var deleteResponse = await host.Client.DeleteAsync($"/api/Admin/stations/{uid}"))
        {
            Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
            var disabled = KdsApiTestHost.Parse<AdminWriteResponse<AdminStationDto>>(
                await deleteResponse.Content.ReadAsStringAsync());
            Assert.Equal("OK", disabled.ErrorCode);
            Assert.False(disabled.Item.IsEnabled);
        }

        // DELETE = 停用（软删）：列表仍在、IsEnabled=false、库行未物理删除
        var afterDelete = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        Assert.Equal(8, afterDelete.Total);
        Assert.False(afterDelete.Items.Single(x => x.Uid == uid).IsEnabled);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.Stations.AsNoTracking().SingleAsync(x => x.Uid == uid);
            Assert.False(row.IsEnabled);
            Assert.False(row.IsDeleted);
            Assert.Equal("测试档口改", row.Name);
        }
    }

    [Fact]
    public async Task Station_write_rejects_duplicate_code_missing_fields_and_unknown_targets()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var initialTotal = (await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations")).Total;

        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/stations", StationBody(code: "ST-HTC01")),
            "DuplicateStationCode:ST-HTC01");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/stations", StationBody(code: "")),
            "StationCodeRequired");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/stations", StationBody(code: "ST-T-01", name: " ")),
            "StationNameRequired");

        var (createStatus, createRaw) = await host.PostAsync("/api/Admin/stations", StationBody(code: "ST-T-EDIT", name: "可编辑档口"));
        Assert.Equal(HttpStatusCode.OK, createStatus);
        var editUid = KdsApiTestHost.Parse<AdminWriteResponse<AdminStationDto>>(createRaw).Item.Uid;
        await AssertRejectedAsync(
            await PutAsync(host, $"/api/Admin/stations/{editUid}", StationBody(code: "ST-HTC01")),
            "DuplicateStationCode:ST-HTC01");

        var unknownUid = Guid.NewGuid();
        await AssertRejectedAsync(
            await PutAsync(host, $"/api/Admin/stations/{unknownUid}", StationBody(code: "ST-T-UNKNOWN")),
            $"StationNotFound:{unknownUid:D}");
        using (var deleteUnknown = await host.Client.DeleteAsync($"/api/Admin/stations/{unknownUid}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, deleteUnknown.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await deleteUnknown.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal($"StationNotFound:{unknownUid:D}", error.Reason);
        }

        var final = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        Assert.Equal(initialTotal + 1, final.Total);
        Assert.Equal("ST-T-EDIT", final.Items.Single(x => x.Uid == editUid).StationCode);
    }

    private static Dictionary<string, object?> TerminalBody(
        string code = "SCR-T-01",
        string name = "测试屏",
        string terminalType = "Station",
        object? role = null,
        string[]? visibleStages = null,
        Guid[]? stationIds = null,
        Guid[]? tableIds = null,
        string[]? tableAreaIds = null,
        bool enableOperate = true,
        bool isEnabled = true)
        => new()
        {
            ["TerminalCode"] = code,
            ["TerminalName"] = name,
            ["TerminalType"] = terminalType,
            ["Role"] = role,
            ["VisibleStages"] = visibleStages ?? [],
            ["StationIds"] = stationIds ?? [],
            ["TableIds"] = tableIds ?? [],
            ["TableAreaIds"] = tableAreaIds ?? [],
            ["EnableOperate"] = enableOperate,
            ["IsEnabled"] = isEnabled,
        };

    private static Dictionary<string, object?> StationBody(
        string code = "ST-T-01",
        string name = "测试档口",
        int sortOrder = 5,
        bool isEnabled = true,
        Guid[]? includeTypeIds = null,
        Guid[]? excludeItemIds = null,
        Guid[]? includeItemIds = null)
        => new()
        {
            ["StationCode"] = code,
            ["Name"] = name,
            ["SortOrder"] = sortOrder,
            ["IsEnabled"] = isEnabled,
            ["IncludeTypeIds"] = includeTypeIds ?? [],
            ["ExcludeItemIds"] = excludeItemIds ?? [],
            ["IncludeItemIds"] = includeItemIds ?? [],
        };

    private static async Task<(HttpStatusCode Status, string Body)> PutAsync<TBody>(KdsApiTestHost host, string path, TBody body)
    {
        using var content = JsonContent.Create(body, options: ApiJson.Options);
        using var response = await host.Client.PutAsync(path, content).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        return (response.StatusCode, raw);
    }

    private static async Task AssertRejectedAsync((HttpStatusCode Status, string Body) response, string expectedReason)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.Status);
        var error = KdsApiTestHost.Parse<ApiError>(response.Body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal(expectedReason, error.Reason);
        Assert.False(string.IsNullOrWhiteSpace(error.ErrorMessage));
    }
}
