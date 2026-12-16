namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using Kds.Api.Contracts;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 管理端配置写入端点契约测试（桌台 + 菜品）：<c>/api/Admin/tables|dishes</c> 的 POST 新建 / PUT 更新 / DELETE 停用（软删）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：写库 → <c>GET /api/Admin/tables|dishes</c>（读内存投影）立即可见
/// → 直连库校验落库。菜品档口按 D1 写各档口 <c>IncludeItemIds</c> 白名单；拒收统一 4xx + 闭集 <c>ErrorCode</c>。
/// </remarks>
public sealed class AdminTableDishCrudTests
{
    [Fact]
    public async Task Table_endpoints_create_update_and_disable_with_db_write_and_projection_refresh()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var initial = await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables");
        Assert.Equal(12, initial.Total);

        var createBody = TableBody(
            code: "T-TEST-01",
            name: "测试桌",
            areaName: "露台",
            seatCount: 6,
            sortOrder: 99);

        var (createStatus, createRaw) = await host.PostAsync("/api/Admin/tables", createBody);
        Assert.Equal(HttpStatusCode.OK, createStatus);
        var created = KdsApiTestHost.Parse<AdminWriteResponse<AdminTableDto>>(createRaw);
        Assert.Equal("OK", created.ErrorCode);
        var uid = created.Item.Uid;
        Assert.Equal("T-TEST-01", created.Item.TableCode);
        Assert.Equal("测试桌", created.Item.TableName);
        Assert.Equal("露台", created.Item.AreaName);
        Assert.Equal(99, created.Item.SortOrder);
        Assert.True(created.Item.IsEnabled);

        // 投影已刷新：GET 读内存快照，无需重启即可见
        var afterCreate = await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables");
        Assert.Equal(13, afterCreate.Total);
        Assert.Equal("测试桌", afterCreate.Items.Single(x => x.Uid == uid).TableName);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.DiningTables.AsNoTracking().SingleAsync(x => x.Uid == uid);
            Assert.Equal("T-TEST-01", row.TableCode);
            Assert.Null(row.ExternalTableId);
            Assert.False(row.IsAutoCreated);
            Assert.Equal("露台", row.AreaName);
            Assert.Equal(6, row.SeatCount);
            Assert.Equal(99, row.SortOrder);
            Assert.True(row.IsEnabled);
            Assert.False(row.IsDeleted);
            Assert.Contains("测试桌", row.TableName, StringComparison.Ordinal);
        }

        var updateBody = TableBody(
            code: "T-TEST-02",
            name: "测试桌改",
            areaName: "一楼大厅",
            seatCount: 4,
            sortOrder: 3,
            isEnabled: true);

        var (updateStatus, updateRaw) = await PutAsync(host, $"/api/Admin/tables/{uid}", updateBody);
        Assert.Equal(HttpStatusCode.OK, updateStatus);
        var updated = KdsApiTestHost.Parse<AdminWriteResponse<AdminTableDto>>(updateRaw);
        Assert.Equal("OK", updated.ErrorCode);
        Assert.Equal("T-TEST-02", updated.Item.TableCode);
        Assert.Equal("测试桌改", updated.Item.TableName);
        Assert.Equal("一楼大厅", updated.Item.AreaName);
        Assert.Equal(3, updated.Item.SortOrder);

        var afterUpdate = await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables");
        var projectedUpdate = afterUpdate.Items.Single(x => x.Uid == uid);
        Assert.Equal("T-TEST-02", projectedUpdate.TableCode);
        Assert.Equal("测试桌改", projectedUpdate.TableName);
        Assert.Equal("一楼大厅", projectedUpdate.AreaName);

        using (var deleteResponse = await host.Client.DeleteAsync($"/api/Admin/tables/{uid}"))
        {
            Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
            var disabled = KdsApiTestHost.Parse<AdminWriteResponse<AdminTableDto>>(
                await deleteResponse.Content.ReadAsStringAsync());
            Assert.Equal("OK", disabled.ErrorCode);
            Assert.False(disabled.Item.IsEnabled);
        }

        // DELETE = 停用（软删）：列表仍在、IsEnabled=false、库行未物理删除
        var afterDelete = await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables");
        Assert.Equal(13, afterDelete.Total);
        Assert.False(afterDelete.Items.Single(x => x.Uid == uid).IsEnabled);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.DiningTables.AsNoTracking().SingleAsync(x => x.Uid == uid);
            Assert.False(row.IsEnabled);
            Assert.False(row.IsDeleted);
            Assert.Equal("测试桌改", LocalizedName(row.TableName));
            Assert.Equal("一楼大厅", row.AreaName);
        }
    }

    [Fact]
    public async Task Table_write_rejects_duplicate_code_missing_fields_and_unknown_targets()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var initialTotal = (await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables")).Total;

        // 编码重复（种子 ka001）→ 409 DUPLICATE_TABLE_CODE（PRD 08 §10.8.5 口径）
        var duplicate = await host.PostAsync("/api/Admin/tables", TableBody(code: "ka001", name: "重号桌"));
        Assert.Equal(HttpStatusCode.Conflict, duplicate.Status);
        var duplicateError = KdsApiTestHost.Parse<ApiError>(duplicate.Body);
        Assert.Equal("DUPLICATE_TABLE_CODE", duplicateError.ErrorCode);
        Assert.Equal("DuplicateTableCode:ka001", duplicateError.Reason);

        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/tables", TableBody(code: " ")),
            "TableCodeRequired");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/tables", TableBody(code: "T-T-01", name: "")),
            "TableNameRequired");
        // 区域名禁含英文逗号（PRD 04 §3.11.5 用例 18）
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/tables", TableBody(code: "T-T-02", areaName: "一楼,靠窗")),
            "AreaNameContainsComma");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/tables", TableBody(code: "T-T-03", seatCount: 0)),
            "InvalidSeatCount:0");

        var (createStatus, createRaw) = await host.PostAsync("/api/Admin/tables", TableBody(code: "T-T-EDIT", name: "可编辑桌"));
        Assert.Equal(HttpStatusCode.OK, createStatus);
        var editUid = KdsApiTestHost.Parse<AdminWriteResponse<AdminTableDto>>(createRaw).Item.Uid;
        var putConflict = await PutAsync(host, $"/api/Admin/tables/{editUid}", TableBody(code: "ka001", name: "撞码桌"));
        Assert.Equal(HttpStatusCode.Conflict, putConflict.Status);
        Assert.Equal("DUPLICATE_TABLE_CODE", KdsApiTestHost.Parse<ApiError>(putConflict.Body).ErrorCode);

        var unknownUid = Guid.NewGuid();
        await AssertRejectedAsync(
            await PutAsync(host, $"/api/Admin/tables/{unknownUid}", TableBody(code: "T-T-UNKNOWN")),
            $"TableNotFound:{unknownUid:D}");
        using (var deleteUnknown = await host.Client.DeleteAsync($"/api/Admin/tables/{unknownUid}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, deleteUnknown.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await deleteUnknown.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal($"TableNotFound:{unknownUid:D}", error.Reason);
        }

        var final = await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables");
        Assert.Equal(initialTotal + 1, final.Total);
        Assert.Equal("T-T-EDIT", final.Items.Single(x => x.Uid == editUid).TableCode);
        await using (var db = host.CreateDbContext())
        {
            Assert.False(await db.DiningTables.AnyAsync(x => x.TableCode == "T-T-01" || x.TableCode == "T-T-02" || x.TableCode == "T-T-03"));
        }
    }

    [Fact]
    public async Task Dish_endpoints_create_update_and_disable_with_db_write_and_projection_refresh()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.Equal(12, dishes.Total);
        var typeId = dishes.Items.First(item => item.DishTypeId is not null).DishTypeId!.Value;
        var stations = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        var stationA = stations.Items.First(x => x.StationCode == "ST-HTC01");
        var stationB = stations.Items.First(x => x.StationCode == "ST-HTC02");

        var createBody = DishBody(
            code: "d-test-01",
            name: "测试菜",
            names: new Dictionary<string, string> { ["zh-CN"] = "测试菜", ["en-US"] = "Test Dish" },
            dishTypeId: typeId,
            saleMode: "ByWeight",
            qtyStep: 0.5m,
            unit: "斤",
            totalTimeoutSeconds: 600,
            sortOrder: 77,
            stationIds: [stationA.Uid]);

        var (createStatus, createRaw) = await host.PostAsync("/api/Admin/dishes", createBody);
        Assert.Equal(HttpStatusCode.OK, createStatus);
        var created = KdsApiTestHost.Parse<AdminWriteResponse<AdminDishDto>>(createRaw);
        Assert.Equal("OK", created.ErrorCode);
        var uid = created.Item.Uid;
        Assert.Equal("d-test-01", created.Item.ItemCode);
        Assert.Equal("测试菜", created.Item.Name);
        Assert.Equal(typeId, created.Item.DishTypeId);
        Assert.Equal("ByWeight", created.Item.SaleMode);
        Assert.Equal(0.5m, created.Item.QtyStep);
        Assert.Equal("斤", created.Item.Unit);
        Assert.Equal(600, created.Item.TotalTimeoutSeconds);
        Assert.True(created.Item.IsEnabled);
        Assert.False(created.Item.IsSoldOut);

        // 投影已刷新：GET 读内存快照，无需重启即可见
        var afterCreate = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.Equal(13, afterCreate.Total);
        Assert.Equal("测试菜", afterCreate.Items.Single(x => x.Uid == uid).Name);

        // 菜品档口：目标档口 IncludeItemIds 白名单含本菜品，其余档口不含
        var stationsAfterCreate = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        Assert.Contains(uid, stationsAfterCreate.Items.Single(x => x.Uid == stationA.Uid).IncludeItemIds);
        Assert.DoesNotContain(uid, stationsAfterCreate.Items.Single(x => x.Uid == stationB.Uid).IncludeItemIds);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == uid);
            Assert.Equal("d-test-01", row.ItemCode);
            Assert.Contains("测试菜", row.ItemName, StringComparison.Ordinal);
            Assert.Contains("Test Dish", row.ItemName, StringComparison.Ordinal);
            Assert.Equal(typeId, row.DishTypeId);
            Assert.Equal(Kds.Core.Domain.Enums.SaleMode.ByWeight, row.SaleMode);
            Assert.Equal(0.5m, row.QtyStep);
            Assert.Equal("斤", row.Unit);
            Assert.Equal(600, row.TotalTimeoutSeconds);
            Assert.Equal(77, row.SortOrder);
            Assert.True(row.IsEnabled);
            Assert.False(row.IsDeleted);
        }

        var updateBody = DishBody(
            code: "d-test-02",
            name: "测试菜改",
            names: new Dictionary<string, string> { ["zh-CN"] = "测试菜改", ["en-US"] = "Test Dish Updated" },
            dishTypeId: typeId,
            saleMode: "ByPiece",
            qtyStep: 1m,
            unit: "份",
            totalTimeoutSeconds: null,
            sortOrder: 5,
            stationIds: [stationB.Uid]);

        var (updateStatus, updateRaw) = await PutAsync(host, $"/api/Admin/dishes/{uid}", updateBody);
        Assert.Equal(HttpStatusCode.OK, updateStatus);
        var updated = KdsApiTestHost.Parse<AdminWriteResponse<AdminDishDto>>(updateRaw);
        Assert.Equal("OK", updated.ErrorCode);
        Assert.Equal("d-test-02", updated.Item.ItemCode);
        Assert.Equal("测试菜改", updated.Item.Name);
        Assert.Equal("ByPiece", updated.Item.SaleMode);
        Assert.Equal(1m, updated.Item.QtyStep);
        Assert.Equal("份", updated.Item.Unit);
        Assert.Null(updated.Item.TotalTimeoutSeconds);

        var afterUpdate = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var projectedUpdate = afterUpdate.Items.Single(x => x.Uid == uid);
        Assert.Equal("d-test-02", projectedUpdate.ItemCode);
        Assert.Equal("测试菜改", projectedUpdate.Name);
        Assert.Null(projectedUpdate.TotalTimeoutSeconds);

        // 档口绑定随 PUT 重算：旧档口移除、新档口加入
        var stationsAfterUpdate = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        Assert.DoesNotContain(uid, stationsAfterUpdate.Items.Single(x => x.Uid == stationA.Uid).IncludeItemIds);
        Assert.Contains(uid, stationsAfterUpdate.Items.Single(x => x.Uid == stationB.Uid).IncludeItemIds);

        using (var deleteResponse = await host.Client.DeleteAsync($"/api/Admin/dishes/{uid}"))
        {
            Assert.Equal(HttpStatusCode.OK, deleteResponse.StatusCode);
            var disabled = KdsApiTestHost.Parse<AdminWriteResponse<AdminDishDto>>(
                await deleteResponse.Content.ReadAsStringAsync());
            Assert.Equal("OK", disabled.ErrorCode);
            Assert.False(disabled.Item.IsEnabled);
        }

        // DELETE = 停用（软删）：列表仍在、IsEnabled=false、库行未物理删除
        var afterDelete = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.Equal(13, afterDelete.Total);
        Assert.False(afterDelete.Items.Single(x => x.Uid == uid).IsEnabled);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.DishItems.AsNoTracking().SingleAsync(x => x.Uid == uid);
            Assert.False(row.IsEnabled);
            Assert.False(row.IsDeleted);
            Assert.Equal("d-test-02", row.ItemCode);
            Assert.Contains("Test Dish Updated", row.ItemName, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Dish_write_rejects_duplicate_code_missing_fields_and_missing_references()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var initialTotal = (await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes")).Total;
        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var typeId = dishes.Items.First(item => item.DishTypeId is not null).DishTypeId!.Value;

        // 编码重复（种子 d_kungpao）
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/dishes", DishBody(code: "d_kungpao")),
            "DuplicateDishItemCode:d_kungpao");

        // 必填字段 / 数值校验
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/dishes", DishBody(code: " ")),
            "DishItemCodeRequired");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/dishes", DishBody(code: "d-t-01", name: " ")),
            "DishItemNameRequired");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/dishes", DishBody(code: "d-t-02", qtyStep: 0m)),
            "InvalidQtyStep:0");
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/dishes", DishBody(code: "d-t-03", totalTimeoutSeconds: 0)),
            "InvalidTotalTimeoutSeconds:0");

        // 引用不存在：品类 / 档口
        var missingTypeId = Guid.NewGuid();
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/dishes", DishBody(code: "d-t-ref1", dishTypeId: missingTypeId)),
            $"DishTypeNotFound:{missingTypeId:D}");
        var missingStationId = Guid.NewGuid();
        await AssertRejectedAsync(
            await host.PostAsync("/api/Admin/dishes", DishBody(code: "d-t-ref2", stationIds: [missingStationId])),
            $"StationNotFound:{missingStationId:D}");

        // 枚举字段非法（JSON 绑定失败也走错误信封）
        using (var badContent = new StringContent(
                   "{\"ItemCode\":\"d-t-05\",\"Name\":\"x\",\"SaleMode\":\"Nope\"}",
                   Encoding.UTF8,
                   "application/json"))
        using (var badResponse = await host.Client.PostAsync("/api/Admin/dishes", badContent))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badResponse.StatusCode);
            var badError = KdsApiTestHost.Parse<ApiError>(await badResponse.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", badError.ErrorCode);
        }

        // PUT 改成别人已占用的编码 / PUT、DELETE 目标不存在
        var (createStatus, createRaw) = await host.PostAsync("/api/Admin/dishes", DishBody(code: "d-t-edit", name: "可编辑菜"));
        Assert.Equal(HttpStatusCode.OK, createStatus);
        var editUid = KdsApiTestHost.Parse<AdminWriteResponse<AdminDishDto>>(createRaw).Item.Uid;
        await AssertRejectedAsync(
            await PutAsync(host, $"/api/Admin/dishes/{editUid}", DishBody(code: "d_kungpao", dishTypeId: typeId)),
            "DuplicateDishItemCode:d_kungpao");
        var unknownUid = Guid.NewGuid();
        await AssertRejectedAsync(
            await PutAsync(host, $"/api/Admin/dishes/{unknownUid}", DishBody(code: "d-t-unknown")),
            $"DishNotFound:{unknownUid:D}");
        using (var deleteUnknown = await host.Client.DeleteAsync($"/api/Admin/dishes/{unknownUid}"))
        {
            Assert.Equal(HttpStatusCode.BadRequest, deleteUnknown.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await deleteUnknown.Content.ReadAsStringAsync());
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal($"DishNotFound:{unknownUid:D}", error.Reason);
        }

        // 拒收不落库：只多了 d-t-edit 一条，且它的编码没被改
        var final = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        Assert.Equal(initialTotal + 1, final.Total);
        Assert.Equal("d-t-edit", final.Items.Single(x => x.Uid == editUid).ItemCode);
        await using (var db = host.CreateDbContext())
        {
            Assert.False(await db.DishItems.AnyAsync(x => x.ItemCode.StartsWith("d-t-ref")));
            Assert.False(await db.DishItems.AnyAsync(x => x.ItemCode == "d-t-01" || x.ItemCode == "d-t-02" || x.ItemCode == "d-t-03"));
        }
    }

    [Fact]
    public async Task Admin_table_and_dish_queries_read_projection_so_endpoint_writes_reload_the_snapshot()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // ── 桌台：直改库 → GET 仍读旧投影 → 走 PUT 重载后立即可见
        var table = (await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables"))
            .Items.Single(x => x.TableCode == "ka001");
        await using (var db = host.CreateDbContext())
        {
            var row = await db.DiningTables.SingleAsync(x => x.Uid == table.Uid);
            row.AreaName = "直改的区域";
            await db.SaveChangesAsync();
        }

        var staleTable = (await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables"))
            .Items.Single(x => x.Uid == table.Uid);
        Assert.NotEqual("直改的区域", staleTable.AreaName);

        var tablePut = await PutAsync(host, $"/api/Admin/tables/{table.Uid}", TableBody(
            code: staleTable.TableCode,
            name: staleTable.TableName,
            areaName: "经端点改的区域",
            seatCount: null,
            sortOrder: staleTable.SortOrder,
            isEnabled: staleTable.IsEnabled));
        Assert.Equal(HttpStatusCode.OK, tablePut.Status);
        Assert.Equal("OK", KdsApiTestHost.Parse<AdminWriteResponse<AdminTableDto>>(tablePut.Body).ErrorCode);

        var refreshedTable = (await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables"))
            .Items.Single(x => x.Uid == table.Uid);
        Assert.Equal("经端点改的区域", refreshedTable.AreaName);

        // ── 菜品：直改库 → GET 仍读旧投影 → 走 PUT 重载后立即可见
        var dish = (await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes"))
            .Items.Single(x => x.ItemCode == "d_kungpao");
        await using (var db = host.CreateDbContext())
        {
            var row = await db.DishItems.SingleAsync(x => x.Uid == dish.Uid);
            row.ItemName = "直改的菜名";
            await db.SaveChangesAsync();
        }

        var staleDish = (await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes"))
            .Items.Single(x => x.Uid == dish.Uid);
        Assert.NotEqual("直改的菜名", staleDish.Name);

        var dishPut = await PutAsync(host, $"/api/Admin/dishes/{dish.Uid}", DishBody(
            code: staleDish.ItemCode,
            name: "经端点改的菜名",
            dishTypeId: staleDish.DishTypeId,
            saleMode: staleDish.SaleMode,
            qtyStep: staleDish.QtyStep,
            unit: staleDish.Unit,
            totalTimeoutSeconds: staleDish.TotalTimeoutSeconds,
            isEnabled: staleDish.IsEnabled));
        Assert.Equal(HttpStatusCode.OK, dishPut.Status);
        Assert.Equal("OK", KdsApiTestHost.Parse<AdminWriteResponse<AdminDishDto>>(dishPut.Body).ErrorCode);

        var refreshedDish = (await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes"))
            .Items.Single(x => x.Uid == dish.Uid);
        Assert.Equal("经端点改的菜名", refreshedDish.Name);
    }

    private static Dictionary<string, object?> TableBody(
        string code = "T-T-01",
        string? name = "测试桌",
        string? areaName = null,
        int? seatCount = null,
        int sortOrder = 0,
        bool isEnabled = true)
        => new()
        {
            ["TableCode"] = code,
            ["TableName"] = name,
            ["AreaName"] = areaName,
            ["SeatCount"] = seatCount,
            ["SortOrder"] = sortOrder,
            ["IsEnabled"] = isEnabled,
        };

    private static Dictionary<string, object?> DishBody(
        string code = "d-t-01",
        string? name = "测试菜",
        Dictionary<string, string>? names = null,
        Guid? dishTypeId = null,
        string saleMode = "ByPiece",
        decimal qtyStep = 1m,
        string? unit = "份",
        int? totalTimeoutSeconds = null,
        int sortOrder = 0,
        bool isEnabled = true,
        Guid[]? stationIds = null)
        => new()
        {
            ["ItemCode"] = code,
            ["Name"] = name,
            ["Names"] = names,
            ["DishTypeId"] = dishTypeId,
            ["SaleMode"] = saleMode,
            ["QtyStep"] = qtyStep,
            ["Unit"] = unit,
            ["TotalTimeoutSeconds"] = totalTimeoutSeconds,
            ["SortOrder"] = sortOrder,
            ["IsEnabled"] = isEnabled,
            ["StationIds"] = stationIds ?? [],
        };

    private static string LocalizedName(string? localizedJson)
    {
        Assert.False(string.IsNullOrWhiteSpace(localizedJson));
        using var doc = System.Text.Json.JsonDocument.Parse(localizedJson!);
        return doc.RootElement.GetProperty("zh-CN").GetString()!;
    }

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
