namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

/// <summary>
/// 入站基础资料同步契约测试：<c>Menu.Sync</c> / <c>DiningTable.Sync</c> / <c>Station.Sync</c> / <c>Staff.Sync</c>
/// （<c>POST /api/Pos/Events</c>，PRD 08 §10.3）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：每条用例断言 upsert 落库、<c>EventLog</c> / <c>OperationLog</c> 幂等记录，
/// 以及同步后的内存投影（<c>/api/Admin/dishes|tables|stations</c> 立即看到新资料）。
/// </remarks>
public sealed class PosMasterDataSyncTests
{
    // 夹具时间取当前时刻前 1h：Order.Create 的 OrderCreateTime 必须落在接收时刻 96h 内（补推甄别 E2）。
    private static string Timestamp => DateTimeOffset.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    [Fact]
    public async Task Menu_sync_upserts_items_creates_type_and_workflow_refreshes_projection_and_is_idempotent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid existingDishId;
        Guid existingTypeId;
        await using (var db = host.CreateDbContext())
        {
            var existing = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_kungpao");
            existingDishId = existing.Uid;
            existingTypeId = existing.DishTypeId!.Value;
        }

        var newDishId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var menuSync = BuildEnvelope(
            eventId,
            "Menu.Sync",
            storeId,
            new JsonObject
            {
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = new JsonObject { ["zh-CN"] = "宫保鸡丁(改)", ["en-US"] = "Kung Pao v2" },
                        ["TypeCode"] = "HT",
                        ["SaleMode"] = "ByPiece",
                        ["QtyStep"] = 0.5m,
                        ["Unit"] = "克",
                        ["TotalTimeoutSeconds"] = 600,
                        ["StagePath"] = "Prep,Cook",
                        ["StageStandardSeconds"] = "{\"Prep\":60,\"Cook\":120}",
                        ["IsEnabled"] = true,
                        ["SortOrder"] = 7,
                    },
                    new JsonObject
                    {
                        ["ItemCode"] = "d_new",
                        ["ItemName"] = new JsonObject { ["zh-CN"] = "新品酸菜鱼" },
                        ["DishItemId"] = newDishId.ToString("D"),
                        ["TypeCode"] = "NEWTYPE",
                        ["SaleMode"] = "ByWeight",
                        ["QtyStep"] = 0.1m,
                        ["Unit"] = "千克",
                        ["TotalTimeoutSeconds"] = 300,
                        ["StagePath"] = "Prep,Cook,Expo",
                        ["IsEnabled"] = true,
                        ["SortOrder"] = 99,
                    },
                },
            });

        var json = menuSync.ToJsonString();
        var (status, body) = await PostEventAsync(host, json);

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(eventId, response.EventId);
        Assert.Equal("Menu.Sync", response.EventType);
        Assert.Equal(Guid.Empty, response.OrderId);
        Assert.Equal(2, response.DetailCount);
        Assert.Equal([existingDishId, newDishId], response.DetailIds);

        await using (var db = host.CreateDbContext())
        {
            var updated = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_kungpao");
            Assert.Equal(existingDishId, updated.Uid);
            Assert.Equal(existingTypeId, updated.DishTypeId);
            Assert.Contains("宫保鸡丁(改)", updated.ItemName, StringComparison.Ordinal);
            Assert.Equal(0.5m, updated.QtyStep);
            Assert.Equal("克", updated.Unit);
            Assert.Equal(600, updated.TotalTimeoutSeconds);
            Assert.Equal("{\"Prep\":60,\"Cook\":120}", updated.StageStandardSeconds);
            Assert.Equal(7, updated.SortOrder);
            Assert.Equal("PosEvent:Menu.Sync", updated.UpdatedBy);
            Assert.False(updated.IsDeleted);

            var workflow = await db.Workflows
                .AsNoTracking()
                .SingleAsync(item => item.Scope == "Item" && item.ScopeId == existingDishId);
            Assert.Equal("Prep,Cook", workflow.StagePath);
            Assert.True(workflow.IsEnabled);

            var created = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "d_new");
            Assert.Equal(newDishId, created.Uid);
            Assert.Contains("新品酸菜鱼", created.ItemName, StringComparison.Ordinal);
            Assert.Equal(0.1m, created.QtyStep);
            Assert.Equal("千克", created.Unit);
            Assert.Equal(300, created.TotalTimeoutSeconds);
            Assert.Equal("PosEvent:Menu.Sync", created.CreatedBy);

            var newType = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "NEWTYPE");
            Assert.Equal(newType.Uid, created.DishTypeId);
            Assert.Equal(1, await db.DishTypes.AsNoTracking().CountAsync(type => type.Uid == newType.Uid));

            var newWorkflow = await db.Workflows
                .AsNoTracking()
                .SingleAsync(item => item.Scope == "Item" && item.ScopeId == newDishId);
            Assert.Equal("Prep,Cook,Expo", newWorkflow.StagePath);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Menu.Sync", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);
            Assert.Null(eventLog.ErrorCode);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("MenuSync", operation.Action);
            Assert.Equal("Success", operation.Result);
            Assert.Null(operation.OrderId);
        }

        // 内存投影刷新：管理端品项列表（0 查库）立即看到新资料
        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var updatedDto = dishes.Items.Single(item => item.ItemCode == "d_kungpao");
        Assert.Equal("宫保鸡丁(改)", updatedDto.Name);
        Assert.Equal(600, updatedDto.TotalTimeoutSeconds);
        Assert.Equal("克", updatedDto.Unit);
        var createdDto = dishes.Items.Single(item => item.ItemCode == "d_new");
        Assert.Equal(newDishId, createdDto.Uid);
        Assert.Equal("新品酸菜鱼", createdDto.Name);
        Assert.Equal("ByWeight", createdDto.SaleMode);
        Assert.Equal(0.1m, createdDto.QtyStep);

        // 同 EventId 重投：原样返回首次结果，不重复建行
        var (replayStatus, replayBody) = await PostEventAsync(host, json);
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(body, replayBody);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.DishItems.AsNoTracking().CountAsync(item => item.ItemCode == "d_new"));
            Assert.Equal(1, await db.DishTypes.AsNoTracking().CountAsync(type => type.TypeCode == "NEWTYPE"));
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(1, await db.OperationLogs.AsNoTracking().CountAsync(log => log.ClientEventId == eventId));
        }
    }

    [Fact]
    public async Task DiningTable_sync_updates_existing_claims_by_code_creates_missing_refreshes_relations_and_projection()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid tableUid;
        Guid orderId;
        await using (var db = host.CreateDbContext())
        {
            var table = await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003");
            tableUid = table.Uid;
        }

        // 先建一张单，制造 OrderTableRel（用于验证快照字段被刷新）
        var createEvent = BuildEnvelope(
            Guid.NewGuid(),
            "Order.Create",
            storeId,
            new JsonObject
            {
                ["PosOrderNo"] = "T20261216011",
                ["OrderType"] = "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = Timestamp,
                ["Tables"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TableId"] = tableUid.ToString("D"),
                        ["TableCode"] = "ka003",
                    },
                },
                ["Lines"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["LineNo"] = 1,
                        ["ItemCode"] = "d_kungpao",
                        ["DishName"] = "宫保鸡丁",
                        ["Qty"] = 1,
                        ["IsGift"] = false,
                        ["GiftQty"] = 0,
                    },
                },
            });
        var (createStatus, _) = await PostEventAsync(host, createEvent.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, createStatus);

        await using (var db = host.CreateDbContext())
        {
            orderId = (await db.OrderHeaders.AsNoTracking().SingleAsync(order => order.PosOrderNo == "T20261216011")).OrderId;
        }

        var newTableId = Guid.NewGuid();
        var eventId = Guid.NewGuid();
        var tableSync = BuildEnvelope(
            eventId,
            "DiningTable.Sync",
            storeId,
            new JsonObject
            {
                ["Tables"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TableId"] = tableUid.ToString("D"),
                        ["ExternalTableId"] = "EXT-003",
                        ["TableCode"] = "ka003R",
                        ["TableName"] = new JsonObject { ["zh-CN"] = "A 区 3 号桌(改)" },
                        ["AreaName"] = "大厅A",
                        ["SeatCount"] = 8,
                        ["SortOrder"] = 9,
                        ["IsEnabled"] = true,
                    },
                    new JsonObject
                    {
                        ["TableId"] = newTableId.ToString("D"),
                        ["ExternalTableId"] = "EXT-901",
                        ["TableCode"] = "ka099",
                        ["TableName"] = new JsonObject { ["zh-CN"] = "露台 9 号桌" },
                        ["AreaName"] = "露台",
                        ["SeatCount"] = 4,
                        ["SortOrder"] = 99,
                        ["IsEnabled"] = false,
                    },
                },
            });

        var json = tableSync.ToJsonString();
        var (status, body) = await PostEventAsync(host, json);

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("DiningTable.Sync", response.EventType);
        Assert.Equal(2, response.DetailCount);
        Assert.Equal([tableUid, newTableId], response.DetailIds);

        await using (var db = host.CreateDbContext())
        {
            var updated = await db.DiningTables.AsNoTracking().SingleAsync(item => item.Uid == tableUid);
            Assert.Equal("ka003R", updated.TableCode);
            Assert.Equal("EXT-003", updated.ExternalTableId);
            Assert.Equal("大厅A", updated.AreaName);
            Assert.Equal(8, updated.SeatCount);
            Assert.Equal(9, updated.SortOrder);
            Assert.True(updated.IsEnabled);
            Assert.Equal("PosEvent:DiningTable.Sync", updated.UpdatedBy);

            var created = await db.DiningTables.AsNoTracking().SingleAsync(item => item.Uid == newTableId);
            Assert.Equal("ka099", created.TableCode);
            Assert.Equal("EXT-901", created.ExternalTableId);
            Assert.Equal("露台", created.AreaName);
            Assert.Equal(4, created.SeatCount);
            Assert.Equal(99, created.SortOrder);
            Assert.False(created.IsEnabled);
            Assert.False(created.IsAutoCreated);

            var relation = await db.OrderTableRels.AsNoTracking().SingleAsync(rel => rel.OrderId == orderId && rel.TableId == tableUid);
            Assert.Equal("ka003R", relation.TableCodeSnapshot);
            Assert.Equal(9, relation.SortOrderSnapshot);
            Assert.Equal("大厅A", relation.AreaNameSnapshot);
            Assert.Equal("PosEvent:DiningTable.Sync", relation.UpdatedBy);

            // 改桌号不触发明细重投影（关联 UID 未变，Version 不变、TableNo 快照不动）
            var detail = await db.OrderDetails.AsNoTracking().SingleAsync(item => item.OrderId == orderId);
            Assert.Equal(1, detail.Version);
            Assert.Equal("ka003", detail.TableNo);
        }

        var tables = await host.GetAsync<AdminListResponse<AdminTableDto>>("/api/Admin/tables");
        var updatedDto = tables.Items.Single(item => item.Uid == tableUid);
        Assert.Equal("ka003R", updatedDto.TableCode);
        Assert.Equal("A 区 3 号桌(改)", updatedDto.TableName);
        Assert.Equal("大厅A", updatedDto.AreaName);
        Assert.Equal(9, updatedDto.SortOrder);
        var createdDto = tables.Items.Single(item => item.Uid == newTableId);
        Assert.Equal("ka099", createdDto.TableCode);
        Assert.False(createdDto.IsEnabled);

        var (replayStatus, replayBody) = await PostEventAsync(host, json);
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(body, replayBody);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.DiningTables.AsNoTracking().CountAsync(item => item.TableCode == "ka099"));
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
        }
    }

    [Fact]
    public async Task Station_sync_upserts_by_code_refreshes_projection_and_is_idempotent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid existingStationId;
        Guid htTypeId;
        await using (var db = host.CreateDbContext())
        {
            existingStationId = (await db.Stations.AsNoTracking().SingleAsync(item => item.StationCode == "ST-HTC01")).Uid;
            htTypeId = (await db.DishTypes.AsNoTracking().SingleAsync(item => item.TypeCode == "HT")).Uid;
        }

        var eventId = Guid.NewGuid();
        var stationSync = BuildEnvelope(
            eventId,
            "Station.Sync",
            storeId,
            new JsonObject
            {
                ["Stations"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["StationCode"] = "ST-HTC01",
                        ["Name"] = new JsonObject { ["zh-CN"] = "热菜制作1(改)", ["en-US"] = "Hot Line 1 v2" },
                        ["Role"] = "Cook",
                        ["SortOrder"] = 5,
                        ["IncludeTypeIds"] = "," + htTypeId.ToString("D") + ",",
                        ["ExcludeItemIds"] = "",
                        ["IncludeItemIds"] = "",
                        ["IsEnabled"] = true,
                    },
                    new JsonObject
                    {
                        ["StationCode"] = "ST-NEW01",
                        ["Name"] = new JsonObject { ["zh-CN"] = "甜品档" },
                        ["Role"] = "Expo",
                        ["SortOrder"] = 99,
                        ["IsEnabled"] = true,
                    },
                },
            });

        var json = stationSync.ToJsonString();
        var (status, body) = await PostEventAsync(host, json);

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Station.Sync", response.EventType);
        Assert.Equal(2, response.DetailCount);
        Assert.Equal(existingStationId, response.DetailIds[0]);
        var newStationId = response.DetailIds[1];
        Assert.NotEqual(Guid.Empty, newStationId);

        await using (var db = host.CreateDbContext())
        {
            var updated = await db.Stations.AsNoTracking().SingleAsync(item => item.Uid == existingStationId);
            Assert.Contains("热菜制作1(改)", updated.Name, StringComparison.Ordinal);
            Assert.Equal(5, updated.SortOrder);
            Assert.Equal("," + htTypeId.ToString("D") + ",", updated.IncludeTypeIds);
            Assert.Equal(string.Empty, updated.ExcludeItemIds);
            Assert.Equal(string.Empty, updated.IncludeItemIds);
            Assert.Equal("PosEvent:Station.Sync", updated.UpdatedBy);

            var created = await db.Stations.AsNoTracking().SingleAsync(item => item.Uid == newStationId);
            Assert.Equal("ST-NEW01", created.StationCode);
            Assert.Contains("甜品档", created.Name, StringComparison.Ordinal);
            Assert.Equal(99, created.SortOrder);
            Assert.True(created.IsEnabled);
            Assert.True(created.EnableVoice);
            Assert.Equal("PosEvent:Station.Sync", created.CreatedBy);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Station.Sync", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("StationSync", operation.Action);
            Assert.Equal("Success", operation.Result);
        }

        // 投影刷新：档口列表立即看到新资料，反选规则已投影为 HashSet
        var stations = await host.GetAsync<AdminListResponse<AdminStationDto>>("/api/Admin/stations");
        var updatedDto = stations.Items.Single(item => item.Uid == existingStationId);
        Assert.Equal("热菜制作1(改)", updatedDto.Name);
        Assert.Equal(5, updatedDto.SortOrder);
        Assert.Contains(htTypeId, updatedDto.IncludeTypeIds);
        var createdDto = stations.Items.Single(item => item.Uid == newStationId);
        Assert.Equal("ST-NEW01", createdDto.StationCode);
        Assert.Equal("甜品档", createdDto.Name);

        var (replayStatus, replayBody) = await PostEventAsync(host, json);
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(body, replayBody);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.Stations.AsNoTracking().CountAsync(item => item.StationCode == "ST-NEW01"));
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
        }
    }

    [Fact]
    public async Task Staff_sync_maps_roles_skips_unmapped_revokes_session_on_inactive_and_is_idempotent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        // 配置 POS 角色映射：厨师 → Operator，收银员 → Viewer（未映射角色不同步）
        await using (var db = host.CreateDbContext())
        {
            var config = await db.StoreConfigs.OrderBy(item => item.Uid).FirstAsync();
            config.PosRoleMapJson = "{\"厨师\":\"Operator\",\"收银员\":\"Viewer\"}";
            await db.SaveChangesAsync();
        }

        var eventId = Guid.NewGuid();
        var staffSync = BuildEnvelope(
            eventId,
            "Staff.Sync",
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Incremental",
                ["Staff"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ExternalId"] = "E1024",
                        ["StaffNo"] = "A05",
                        ["Name"] = "张师傅",
                        ["PosRole"] = "厨师",
                        ["Position"] = "炒锅",
                        ["IsActive"] = true,
                    },
                    new JsonObject
                    {
                        ["ExternalId"] = "E1025",
                        ["StaffNo"] = "A06",
                        ["Name"] = "李四",
                        ["PosRole"] = "收银员",
                        ["Position"] = "收银",
                        ["IsActive"] = false,
                    },
                    new JsonObject
                    {
                        ["ExternalId"] = "E1026",
                        ["StaffNo"] = "A07",
                        ["Name"] = "未映射角色",
                        ["PosRole"] = "神秘角色",
                        ["IsActive"] = true,
                    },
                },
            });

        var json = staffSync.ToJsonString();
        var (status, body) = await PostEventAsync(host, json);

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal("Staff.Sync", response.EventType);
        Assert.Equal(2, response.DetailCount);

        Guid cookAccountId;
        Guid cashierAccountId;
        await using (var db = host.CreateDbContext())
        {
            // 未映射角色 → 不导入
            Assert.False(await db.UserAccounts.AsNoTracking().AnyAsync(account => account.ExternalId == "E1026"));

            var cook = await db.UserAccounts.AsNoTracking().SingleAsync(account => account.ExternalId == "E1024");
            cookAccountId = cook.Uid;
            Assert.Equal("A05", cook.UserName);
            Assert.Equal("张师傅", cook.DisplayName);
            Assert.Equal("Operator", cook.AccountType);
            Assert.Null(cook.Role);
            Assert.Equal("Pos", cook.Source);
            Assert.Equal("炒锅", cook.Position);
            Assert.True(cook.IsEnabled);
            Assert.True(cook.MustChangePassword);
            Assert.True(cook.IsRosterVisible);
            Assert.Null(cook.PasswordHash);
            Assert.NotNull(cook.SyncedAt);
            Assert.Equal("PosEvent:Staff.Sync", cook.CreatedBy);

            var cashier = await db.UserAccounts.AsNoTracking().SingleAsync(account => account.ExternalId == "E1025");
            cashierAccountId = cashier.Uid;
            Assert.Equal("A06", cashier.UserName);
            Assert.Equal("Admin", cashier.AccountType);
            Assert.Equal("Viewer", cashier.Role);
            Assert.False(cashier.IsEnabled);

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Staff.Sync", eventLog.EventType);
            Assert.Equal("Processed", eventLog.ProcessStatus);

            var operation = await db.OperationLogs.AsNoTracking().SingleAsync(log => log.ClientEventId == eventId);
            Assert.Equal("StaffSync", operation.Action);
            Assert.Equal("Success", operation.Result);

            // 预先挂一个有效会话 + KDS 独占字段（密码 / IsRosterVisible / 手工提权标记）
            db.UserSessions.Add(new UserSession
            {
                Uid = Guid.NewGuid(),
                StoreId = storeId,
                UserId = cookAccountId,
                TokenHash = "hash-" + Guid.NewGuid().ToString("N"),
                SessionType = "Screen",
                LastSeenAt = DateTimeOffset.Now,
                CreatedAt = DateTimeOffset.Now,
            });
            var cookTracked = await db.UserAccounts.SingleAsync(account => account.Uid == cookAccountId);
            cookTracked.PasswordHash = "kds-owned-hash";
            cookTracked.PasswordSalt = "kds-owned-salt";
            cookTracked.PasswordIterations = 120000;
            cookTracked.RoleOverriddenByAdmin = true;
            cookTracked.Role = "Manager";
            await db.SaveChangesAsync();
        }

        // 第二次同步：改名 + 离职 + 角色变更（但已手工提权 → 不被覆盖）
        var secondEventId = Guid.NewGuid();
        var secondSync = BuildEnvelope(
            secondEventId,
            "Staff.Sync",
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Incremental",
                ["Staff"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ExternalId"] = "E1024",
                        ["StaffNo"] = "A05",
                        ["Name"] = "张师傅(离职)",
                        ["PosRole"] = "收银员",
                        ["Position"] = "打荷",
                        ["IsActive"] = false,
                    },
                },
            });
        var (secondStatus, secondBody) = await PostEventAsync(host, secondSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var secondResponse = KdsApiTestHost.Parse<PosEventResponse>(secondBody);
        Assert.Equal("OK", secondResponse.ErrorCode);
        Assert.Equal(1, secondResponse.DetailCount);
        Assert.Equal(cookAccountId, Assert.Single(secondResponse.DetailIds));

        await using (var db = host.CreateDbContext())
        {
            var cook = await db.UserAccounts.AsNoTracking().SingleAsync(account => account.Uid == cookAccountId);
            Assert.Equal("张师傅(离职)", cook.DisplayName);
            Assert.Equal("打荷", cook.Position);
            Assert.False(cook.IsEnabled);
            Assert.Equal("kds-owned-hash", cook.PasswordHash);
            Assert.Equal("kds-owned-salt", cook.PasswordSalt);
            Assert.Equal(120000, cook.PasswordIterations);
            Assert.Equal("Manager", cook.Role);
            Assert.True(cook.RoleOverriddenByAdmin);
            Assert.True(cook.IsRosterVisible);
            Assert.Equal(1, await db.UserAccounts.AsNoTracking().CountAsync(account => account.ExternalId == "E1024"));

            var sessions = await db.UserSessions.AsNoTracking().Where(session => session.UserId == cookAccountId).ToListAsync();
            var session = Assert.Single(sessions);
            Assert.NotNull(session.RevokedAt);
            Assert.Equal("StaffSync:Inactive", session.RevokedReason);

            // 第二张单（收银员）未被本次增量影响
            var cashier = await db.UserAccounts.AsNoTracking().SingleAsync(account => account.Uid == cashierAccountId);
            Assert.False(cashier.IsEnabled);
        }

        // 重投首条事件：原样返回首次结果，且不会把已离职账号重新启用
        var (replayStatus, replayBody) = await PostEventAsync(host, json);
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(body, replayBody);

        await using (var db = host.CreateDbContext())
        {
            var cook = await db.UserAccounts.AsNoTracking().SingleAsync(account => account.Uid == cookAccountId);
            Assert.False(cook.IsEnabled);
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == eventId));
            Assert.Equal(1, await db.EventLogs.AsNoTracking().CountAsync(log => log.EventId == secondEventId));
        }
    }

    [Fact]
    public async Task Menu_sync_full_mode_soft_deletes_missing_items_and_revives_listed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid revivedDishId;
        await using (var db = host.CreateDbContext())
        {
            var revived = await db.DishItems.SingleAsync(item => item.ItemCode == "d_rice");
            revived.IsDeleted = true;
            revived.IsEnabled = false;
            await db.SaveChangesAsync();
            revivedDishId = revived.Uid;
        }

        var before = DateTimeOffset.Now.AddSeconds(-2);
        var eventId = Guid.NewGuid();
        var menuSync = BuildEnvelope(
            eventId,
            "Menu.Sync",
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Full",
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = new JsonObject { ["zh-CN"] = "宫保鸡丁" },
                    },
                    new JsonObject
                    {
                        ["ItemCode"] = "d_rice",
                        ["ItemName"] = new JsonObject { ["zh-CN"] = "米饭" },
                        ["IsEnabled"] = true,
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(2, response.DetailCount);

        await using (var db = host.CreateDbContext())
        {
            var all = await db.DishItems.AsNoTracking().Where(item => item.StoreId == storeId).ToListAsync();
            // 只软删不硬删：本店品项行数不变
            Assert.Equal(12, all.Count);

            // 清单内项：保留 / 复活（IsDeleted=false）
            var kept = all.Single(item => item.ItemCode == "d_kungpao");
            Assert.False(kept.IsDeleted);
            Assert.Equal("PosEvent:Menu.Sync", kept.UpdatedBy);
            var revived = all.Single(item => item.Uid == revivedDishId);
            Assert.False(revived.IsDeleted);
            Assert.True(revived.IsEnabled);

            // 清单外项：IsDeleted=true + UpdatedAt/UpdatedBy 由本次同步写入
            var deleted = all.Where(item => item.ItemCode is not ("d_kungpao" or "d_rice")).ToList();
            Assert.Equal(10, deleted.Count);
            Assert.All(deleted, item =>
            {
                Assert.True(item.IsDeleted);
                Assert.Equal("PosEvent:Menu.Sync", item.UpdatedBy);
                Assert.True(item.UpdatedAt >= before);
            });

            var eventLog = await db.EventLogs.AsNoTracking().SingleAsync(log => log.EventId == eventId);
            Assert.Equal("Processed", eventLog.ProcessStatus);
        }
    }

    [Fact]
    public async Task Menu_sync_incremental_or_default_mode_does_not_delete_missing_items()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        // 显式 Incremental：清单只含 d_kungpao，其余品项不得被删
        var incremental = BuildEnvelope(
            Guid.NewGuid(),
            "Menu.Sync",
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Incremental",
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = new JsonObject { ["zh-CN"] = "宫保鸡丁(增量)" },
                    },
                },
            });
        var (incrementalStatus, _) = await PostEventAsync(host, incremental.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, incrementalStatus);

        // 缺省 SyncMode（默认 Incremental）：清单只含 d_waterfish，其余品项仍不得被删
        var defaultMode = BuildEnvelope(
            Guid.NewGuid(),
            "Menu.Sync",
            storeId,
            new JsonObject
            {
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_waterfish",
                        ["ItemName"] = new JsonObject { ["zh-CN"] = "水煮鱼(缺省模式)" },
                    },
                },
            });
        var (defaultStatus, _) = await PostEventAsync(host, defaultMode.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, defaultStatus);

        await using (var db = host.CreateDbContext())
        {
            var all = await db.DishItems.AsNoTracking().Where(item => item.StoreId == storeId).ToListAsync();
            Assert.Equal(12, all.Count);
            Assert.All(all, item => Assert.False(item.IsDeleted));

            // 未被本次清单触及的品项保持原样
            var untouched = all.Single(item => item.ItemCode == "d_cauliflower");
            Assert.Equal("SeedData", untouched.UpdatedBy);
        }
    }

    [Fact]
    public async Task DiningTable_sync_full_mode_soft_deletes_missing_tables_and_revives_listed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid revivedTableId;
        Guid keptTableId;
        await using (var db = host.CreateDbContext())
        {
            var revived = await db.DiningTables.SingleAsync(item => item.TableCode == "ka001");
            revived.IsDeleted = true;
            keptTableId = (await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003")).Uid;
            await db.SaveChangesAsync();
            revivedTableId = revived.Uid;
        }

        var before = DateTimeOffset.Now.AddSeconds(-2);
        var tableSync = BuildEnvelope(
            Guid.NewGuid(),
            "DiningTable.Sync",
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Full",
                ["Tables"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TableId"] = revivedTableId.ToString("D"),
                        ["TableCode"] = "ka001",
                        ["TableName"] = new JsonObject { ["zh-CN"] = "A 区 1 号桌" },
                    },
                    new JsonObject
                    {
                        ["TableId"] = keptTableId.ToString("D"),
                        ["TableCode"] = "ka003",
                        ["TableName"] = new JsonObject { ["zh-CN"] = "A 区 3 号桌(改)" },
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, tableSync.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(2, response.DetailCount);

        await using (var db = host.CreateDbContext())
        {
            var all = await db.DiningTables.AsNoTracking().Where(item => item.StoreId == storeId).ToListAsync();
            // 只软删不硬删：12 张种子桌台行数不变
            Assert.Equal(12, all.Count);

            var revived = all.Single(item => item.Uid == revivedTableId);
            Assert.False(revived.IsDeleted);
            var kept = all.Single(item => item.Uid == keptTableId);
            Assert.False(kept.IsDeleted);
            Assert.Contains("A 区 3 号桌(改)", kept.TableName, StringComparison.Ordinal);

            var deleted = all.Where(item => item.Uid != revivedTableId && item.Uid != keptTableId
                && item.TableCode != "ka002").ToList();
            Assert.Equal(9, deleted.Count);
            Assert.All(deleted, item =>
            {
                Assert.True(item.IsDeleted);
                Assert.Equal("PosEvent:DiningTable.Sync", item.UpdatedBy);
                Assert.True(item.UpdatedAt >= before);
            });

            // ka002 有演示订单的 Active OrderTableRel 引用：收尾跳过、不置删、行保持原样
            var skipped = all.Single(item => item.TableCode == "ka002");
            Assert.False(skipped.IsDeleted);
            Assert.Equal("SeedData", skipped.UpdatedBy);
        }
    }

    [Fact]
    public async Task DiningTable_sync_full_mode_skips_tables_with_active_order_rel_only()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid activeTableId;
        Guid closedRelTableId;
        Guid deletedRelTableId;
        Guid plainTableId;
        await using (var db = host.CreateDbContext())
        {
            // 演示订单（DemoOrderSeeder）在种子桌台上已有 Active 关联，取其中一张作为「有进行中订单引用」样本
            var activeRel = await db.OrderTableRels.AsNoTracking()
                .FirstAsync(rel => !rel.IsDeleted && rel.Status == "Active");
            activeTableId = activeRel.TableId;

            var now = DateTimeOffset.Now;
            var closedTable = await db.DiningTables.AsNoTracking().SingleAsync(t => t.TableCode == "ka004");
            closedRelTableId = closedTable.Uid;
            db.OrderTableRels.Add(new OrderTableRel
            {
                Uid = Guid.NewGuid(),
                OrderId = activeRel.OrderId,
                TableId = closedTable.Uid,
                TableCodeSnapshot = closedTable.TableCode,
                Status = "Closed",
                CreatedAt = now,
                CreatedBy = "Test",
                UpdatedAt = now,
                UpdatedBy = "Test",
            });

            // 已软删的 Active 关联 ≠ 进行中订单引用：仍应被置删
            var deletedRelTable = await db.DiningTables.AsNoTracking().SingleAsync(t => t.TableCode == "ka005");
            deletedRelTableId = deletedRelTable.Uid;
            db.OrderTableRels.Add(new OrderTableRel
            {
                Uid = Guid.NewGuid(),
                OrderId = activeRel.OrderId,
                TableId = deletedRelTable.Uid,
                TableCodeSnapshot = deletedRelTable.TableCode,
                Status = "Active",
                IsDeleted = true,
                CreatedAt = now,
                CreatedBy = "Test",
                UpdatedAt = now,
                UpdatedBy = "Test",
            });

            plainTableId = (await db.DiningTables.AsNoTracking().SingleAsync(t => t.TableCode == "ka006")).Uid;
            await db.SaveChangesAsync();
        }

        var before = DateTimeOffset.Now.AddSeconds(-2);
        var tableSync = BuildEnvelope(
            Guid.NewGuid(),
            "DiningTable.Sync",
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Full",
                ["Tables"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TableId"] = Guid.NewGuid().ToString("D"),
                        ["TableCode"] = "ka003",
                        ["TableName"] = new JsonObject { ["zh-CN"] = "A 区 3 号桌(收尾)" },
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, tableSync.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(1, response.DetailCount);

        await using (var db = host.CreateDbContext())
        {
            var all = await db.DiningTables.AsNoTracking().Where(item => item.StoreId == storeId).ToListAsync();
            // 只软删不硬删：12 张种子桌台行数不变
            Assert.Equal(12, all.Count);

            // 有 Active OrderTableRel 引用的桌台：收尾跳过、不置删、行保持原样
            var active = all.Single(item => item.Uid == activeTableId);
            Assert.False(active.IsDeleted);
            Assert.NotEqual("PosEvent:DiningTable.Sync", active.UpdatedBy);

            // 清单内桌台：保留
            var listed = all.Single(item => item.TableCode == "ka003");
            Assert.False(listed.IsDeleted);
            Assert.Equal("PosEvent:DiningTable.Sync", listed.UpdatedBy);

            // 非 Active 关联（Closed）/ 已软删关联 / 无关联：均被置删
            foreach (var tableId in new[] { closedRelTableId, deletedRelTableId, plainTableId })
            {
                var deleted = all.Single(item => item.Uid == tableId);
                Assert.True(deleted.IsDeleted);
                Assert.Equal("PosEvent:DiningTable.Sync", deleted.UpdatedBy);
                Assert.True(deleted.UpdatedAt >= before);
            }

            // 12 张 = 清单内 1 + Active 引用跳过 2（ka001/ka002）+ 置删 9
            Assert.Equal(2, all.Count(item => !item.IsDeleted && item.Uid != all.Single(t => t.TableCode == "ka003").Uid));
            Assert.Equal(9, all.Count(item => item.IsDeleted));
        }
    }

    [Fact]
    public async Task DiningTable_sync_incremental_mode_does_not_delete_missing_tables()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        var tableSync = BuildEnvelope(
            Guid.NewGuid(),
            "DiningTable.Sync",
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Incremental",
                ["Tables"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TableId"] = Guid.NewGuid().ToString("D"),
                        ["TableCode"] = "ka003",
                        ["TableName"] = new JsonObject { ["zh-CN"] = "A 区 3 号桌(增量)" },
                    },
                },
            });

        var (status, _) = await PostEventAsync(host, tableSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);

        await using (var db = host.CreateDbContext())
        {
            var all = await db.DiningTables.AsNoTracking().Where(item => item.StoreId == storeId).ToListAsync();
            Assert.Equal(12, all.Count);
            Assert.All(all, item => Assert.False(item.IsDeleted));
            var untouched = all.Single(item => item.TableCode == "ka001");
            Assert.Equal("SeedData", untouched.UpdatedBy);
            // ka001 有演示订单的 Active 引用：Incremental 路径不受收尾跳过规则影响（不置删、不写 UpdatedBy）
            Assert.False(untouched.IsDeleted);
        }
    }

    [Fact]
    public async Task Station_sync_full_mode_soft_deletes_missing_stations_and_revives_listed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid revivedStationId;
        await using (var db = host.CreateDbContext())
        {
            var revived = await db.Stations.SingleAsync(item => item.StationCode == "ST-BAR01");
            revived.IsDeleted = true;
            await db.SaveChangesAsync();
            revivedStationId = revived.Uid;
        }

        var before = DateTimeOffset.Now.AddSeconds(-2);
        var stationSync = BuildEnvelope(
            Guid.NewGuid(),
            "Station.Sync",
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Full",
                ["Stations"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["StationCode"] = "ST-HTC01",
                        ["Name"] = new JsonObject { ["zh-CN"] = "热菜制作1" },
                        ["Role"] = "Cook",
                    },
                    new JsonObject
                    {
                        ["StationCode"] = "ST-BAR01",
                        ["Name"] = new JsonObject { ["zh-CN"] = "吧台" },
                        ["Role"] = "Cook",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, stationSync.ToJsonString());

        Assert.Equal(HttpStatusCode.OK, status);
        var response = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", response.ErrorCode);
        Assert.Equal(2, response.DetailCount);

        await using (var db = host.CreateDbContext())
        {
            var all = await db.Stations.AsNoTracking().Where(item => item.StoreId == storeId).ToListAsync();
            // 只软删不硬删：7 个种子档口行数不变
            Assert.Equal(7, all.Count);

            var kept = all.Single(item => item.StationCode == "ST-HTC01");
            Assert.False(kept.IsDeleted);
            var revived = all.Single(item => item.Uid == revivedStationId);
            Assert.False(revived.IsDeleted);

            var deleted = all.Where(item => item.StationCode is not ("ST-HTC01" or "ST-BAR01")).ToList();
            Assert.Equal(5, deleted.Count);
            Assert.All(deleted, item =>
            {
                Assert.True(item.IsDeleted);
                Assert.Equal("PosEvent:Station.Sync", item.UpdatedBy);
                Assert.True(item.UpdatedAt >= before);
            });
        }
    }

    [Fact]
    public async Task Station_sync_default_mode_does_not_delete_missing_stations()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        // 缺省 SyncMode 等同 Incremental
        var stationSync = BuildEnvelope(
            Guid.NewGuid(),
            "Station.Sync",
            storeId,
            new JsonObject
            {
                ["Stations"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["StationCode"] = "ST-HTC01",
                        ["Name"] = new JsonObject { ["zh-CN"] = "热菜制作1(缺省模式)" },
                        ["Role"] = "Cook",
                    },
                },
            });

        var (status, _) = await PostEventAsync(host, stationSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);

        await using (var db = host.CreateDbContext())
        {
            var all = await db.Stations.AsNoTracking().Where(item => item.StoreId == storeId).ToListAsync();
            Assert.Equal(7, all.Count);
            Assert.All(all, item => Assert.False(item.IsDeleted));
            var untouched = all.Single(item => item.StationCode == "ST-HTC02");
            Assert.Equal("SeedData", untouched.UpdatedBy);
        }
    }

    [Fact]
    public async Task Menu_sync_with_invalid_sync_mode_is_rejected_by_schema()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            "Menu.Sync",
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Delta",
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = new JsonObject { ["zh-CN"] = "宫保鸡丁" },
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
    }

    [Fact]
    public async Task Menu_sync_with_unknown_field_is_rejected_by_strict_schema()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            "Menu.Sync",
            storeId,
            new JsonObject
            {
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_x",
                        ["ItemName"] = new JsonObject { ["zh-CN"] = "多余字段菜" },
                        ["Unexpected"] = true,
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
    }

    private static JsonObject BuildEnvelope(Guid eventId, string eventType, string storeId, JsonObject payload)
        => new()
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = eventType,
            ["PosSource"] = "SelfPos01",
            ["StoreId"] = storeId,
            ["Timestamp"] = Timestamp,
            ["ProtocolVersion"] = "1.0",
            ["Payload"] = payload,
        };

    private static async Task<string> LoadStoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return (await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync()).StoreId;
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
