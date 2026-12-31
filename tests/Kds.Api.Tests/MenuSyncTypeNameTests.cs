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
/// <c>Menu.Sync.Payload.Types[]</c>（品类名）契约 + <c>PosEventService.ProcessMenuSyncAsync</c> upsert 测试
/// （依据 <c>docs/Design/menu-sync-type-name.md</c> §5 / §6 C1–C8 / §7 边界用例）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite + 真种子）：断言 <c>DishType.TypeName</c> 落库 raw、
/// <c>Uid</c> 稳定（档口 <c>IncludeTypeIds</c> 不失效）、未提供 / 空白不覆盖原名、孤儿 TypeCode 不建行、
/// 严格 schema 400 矩阵，以及 <c>GET /api/Admin/dishes</c> 的 <c>DishTypeName</c> 即时刷新。
/// </remarks>
public sealed class MenuSyncTypeNameTests
{
    private static string Timestamp => DateTimeOffset.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);

    private static readonly DateTimeOffset Past = new(2020, 1, 2, 3, 4, 5, TimeSpan.FromHours(8));

    [Fact]
    public async Task C1_C2_no_types_falls_back_to_first_item_name_and_keeps_existing_type_untouched()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid hotTypeId;
        await using (var db = host.CreateDbContext())
        {
            var hot = await db.DishTypes.SingleAsync(type => type.TypeCode == "HT");
            hot.UpdatedAt = Past;
            hot.UpdatedBy = "OrigBy";
            await db.SaveChangesAsync();
            hotTypeId = hot.Uid;
        }

        var eventId = Guid.NewGuid();
        var menuSync = BuildEnvelope(
            eventId,
            storeId,
            new JsonObject
            {
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = Localized("宫保鸡丁"),
                        ["TypeCode"] = "HT",
                    },
                    new JsonObject
                    {
                        ["ItemCode"] = "newtype-item-1",
                        ["ItemName"] = Localized("新品酸菜鱼"),
                        ["TypeCode"] = "NEWTYPE",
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
        Assert.Equal(2, response.DetailIds.Count);

        await using (var db = host.CreateDbContext())
        {
            var created = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "NEWTYPE");
            Assert.Equal("{\"zh-CN\":\"新品酸菜鱼\"}", created.TypeName);
            Assert.Equal("PosEvent:Menu.Sync", created.CreatedBy);
            Assert.Equal("PosEvent:Menu.Sync", created.UpdatedBy);
            Assert.Null(created.DefaultStagePath);

            // 已存在品类：无 Types → 保留原名，UpdatedAt / UpdatedBy 一个不动
            var hot = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "HT");
            Assert.Equal(hotTypeId, hot.Uid);
            Assert.Equal("{\"en-US\":\"Hot dishes\",\"zh-CN\":\"热菜\"}", hot.TypeName);
            Assert.Equal(Past, hot.UpdatedAt);
            Assert.Equal("OrigBy", hot.UpdatedBy);
        }

        // C7：同 EventId 重投 → 原样返回首次结果，不重复建行
        var (replayStatus, replayBody) = await PostEventAsync(host, json);
        Assert.Equal(HttpStatusCode.OK, replayStatus);
        Assert.Equal(body, replayBody);
        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(1, await db.DishTypes.AsNoTracking().CountAsync(type => type.TypeCode == "NEWTYPE"));
        }
    }

    [Fact]
    public async Task C3_types_empty_array_behaves_like_absent_and_writes_nothing()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        int typeCountBefore;
        await using (var db = host.CreateDbContext())
        {
            var hot = await db.DishTypes.SingleAsync(type => type.TypeCode == "HT");
            hot.UpdatedAt = Past;
            hot.UpdatedBy = "OrigBy";
            await db.SaveChangesAsync();
            typeCountBefore = await db.DishTypes.CountAsync();
        }

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray(),
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = Localized("宫保鸡丁"),
                        ["TypeCode"] = "HT",
                    },
                    new JsonObject
                    {
                        ["ItemCode"] = "newtype-item-1",
                        ["ItemName"] = Localized("新品酸菜鱼"),
                        ["TypeCode"] = "NEWTYPE",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var hot = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "HT");
            Assert.Equal("{\"en-US\":\"Hot dishes\",\"zh-CN\":\"热菜\"}", hot.TypeName);
            Assert.Equal(Past, hot.UpdatedAt);
            Assert.Equal("OrigBy", hot.UpdatedBy);

            var created = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "NEWTYPE");
            Assert.Equal("{\"zh-CN\":\"新品酸菜鱼\"}", created.TypeName);
            Assert.Equal(typeCountBefore + 1, await db.DishTypes.CountAsync());
        }
    }

    [Fact]
    public async Task T2_T12_new_type_takes_given_localized_name_raw_and_projection_resolves_it()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TypeCode"] = "03",
                        ["TypeName"] = new JsonObject { ["zh-CN"] = "招牌热菜", ["en-US"] = "Signature Hot" },
                    },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "p_03_001",
                        ["ItemName"] = Localized("兵团42度"),
                        ["TypeCode"] = "03",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        Guid typeId;
        await using (var db = host.CreateDbContext())
        {
            var created = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "03");
            // 紧凑 JSON、不转义中文、保留入报文的键序
            Assert.Equal("{\"zh-CN\":\"招牌热菜\",\"en-US\":\"Signature Hot\"}", created.TypeName);
            Assert.Equal("PosEvent:Menu.Sync", created.CreatedBy);
            Assert.Equal("PosEvent:Menu.Sync", created.UpdatedBy);
            Assert.Equal(0, created.SortOrder);
            Assert.Null(created.DefaultStagePath);
            Assert.False(created.IsDeleted);
            typeId = created.Uid;

            var dish = await db.DishItems.AsNoTracking().SingleAsync(item => item.ItemCode == "p_03_001");
            Assert.Equal(typeId, dish.DishTypeId);
        }

        // 内存投影即时刷新：GET /api/Admin/dishes 的 DishTypeName 按主语言（zh-CN）解析
        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var dto = dishes.Items.Single(item => item.ItemCode == "p_03_001");
        Assert.Equal("招牌热菜", dto.DishTypeName);
    }

    [Fact]
    public async Task T3_rename_keeps_uid_station_include_ids_and_refreshes_projection()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        // 先按老 POS 行为造出 03（错名 = 首条品项名「兵团42度」）
        var first = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "p_03_001",
                        ["ItemName"] = Localized("兵团42度"),
                        ["TypeCode"] = "03",
                    },
                },
            });
        var (firstStatus, _) = await PostEventAsync(host, first.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        Guid typeId;
        DateTimeOffset createdAt;
        await using (var db = host.CreateDbContext())
        {
            var wrong = await db.DishTypes.SingleAsync(type => type.TypeCode == "03");
            Assert.Equal("{\"zh-CN\":\"兵团42度\"}", wrong.TypeName);
            wrong.UpdatedAt = Past;
            typeId = wrong.Uid;
            createdAt = wrong.CreatedAt;

            // 某档口 IncludeTypeIds 引用该品类 Uid
            var station = await db.Stations.SingleAsync(item => item.StationCode == "ST-HTP01");
            station.IncludeTypeIds = $",{typeId:D},";
            await db.SaveChangesAsync();
        }

        var sync = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TypeCode"] = "03",
                        ["TypeName"] = Localized("招牌热菜"),
                    },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "p_03_001",
                        ["ItemName"] = Localized("兵团42度"),
                        ["TypeCode"] = "03",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, sync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var renamed = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "03");
            Assert.Equal(typeId, renamed.Uid); // 改名不改 Uid
            Assert.Equal("{\"zh-CN\":\"招牌热菜\"}", renamed.TypeName);
            Assert.Equal("PosEvent:Menu.Sync", renamed.UpdatedBy);
            Assert.True(renamed.UpdatedAt > Past);
            Assert.Equal(createdAt, renamed.CreatedAt);
            Assert.Equal("PosEvent:Menu.Sync", renamed.CreatedBy);
            Assert.Null(renamed.DefaultStagePath);

            var station = await db.Stations.AsNoTracking().SingleAsync(item => item.StationCode == "ST-HTP01");
            Assert.Contains($",{typeId:D},", station.IncludeTypeIds!, StringComparison.OrdinalIgnoreCase);
        }

        var dishes = await host.GetAsync<AdminListResponse<AdminDishDto>>("/api/Admin/dishes");
        var dto = dishes.Items.Single(item => item.ItemCode == "p_03_001");
        Assert.Equal(typeId, dto.DishTypeId);
        Assert.Equal("招牌热菜", dto.DishTypeName);
    }

    [Fact]
    public async Task T4_duplicate_type_code_later_valid_name_wins_and_blank_does_not_override()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject { ["TypeCode"] = "03", ["TypeName"] = Localized("A") },
                    new JsonObject { ["TypeCode"] = "03", ["TypeName"] = Localized("B") },
                    new JsonObject { ["TypeCode"] = "03", ["TypeName"] = new JsonObject { ["zh-CN"] = "  " } },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "p_03_001",
                        ["ItemName"] = Localized("兵团42度"),
                        ["TypeCode"] = "03",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var created = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "03");
            Assert.Equal("{\"zh-CN\":\"B\"}", created.TypeName);
        }
    }

    [Fact]
    public async Task T4_blank_type_name_is_not_provided_new_type_falls_back_existing_type_keeps_original()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        await using (var db = host.CreateDbContext())
        {
            var soup = await db.DishTypes.SingleAsync(type => type.TypeCode == "TP");
            soup.UpdatedAt = Past;
            soup.UpdatedBy = "OrigBy";
            await db.SaveChangesAsync();
        }

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    // 新建 03：全空白 = 未提供 → 回落首条品项名
                    new JsonObject { ["TypeCode"] = "03", ["TypeName"] = new JsonObject { ["zh-CN"] = "" } },
                    // 已存在 TP：全空白 = 未提供 → 保留原名（不得改成 itemName「例汤」）
                    new JsonObject { ["TypeCode"] = "TP", ["TypeName"] = new JsonObject { ["zh-CN"] = "  ", ["en-US"] = " " } },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "p_03_001",
                        ["ItemName"] = Localized("兵团42度"),
                        ["TypeCode"] = "03",
                    },
                    new JsonObject
                    {
                        ["ItemCode"] = "d_soup",
                        ["ItemName"] = Localized("例汤"),
                        ["TypeCode"] = "TP",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var created = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "03");
            Assert.Equal("{\"zh-CN\":\"兵团42度\"}", created.TypeName);

            var soup = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "TP");
            Assert.Equal("{\"en-US\":\"Soups\",\"zh-CN\":\"汤品\"}", soup.TypeName);
            Assert.Equal(Past, soup.UpdatedAt);
            Assert.Equal("OrigBy", soup.UpdatedBy);
        }
    }

    [Fact]
    public async Task T5_orphan_type_code_is_ignored_and_existing_type_renames_without_item_reference()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        int typeCountBefore;
        Guid soupTypeId;
        await using (var db = host.CreateDbContext())
        {
            typeCountBefore = await db.DishTypes.CountAsync();
            soupTypeId = (await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "TP")).Uid;
        }

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    // 本店无 07 且本次 Items 未引用 → 忽略（不建行）
                    new JsonObject { ["TypeCode"] = "07", ["TypeName"] = Localized("其他") },
                    // TP 已存在、本次 Items 未引用 → 改名照样生效
                    new JsonObject { ["TypeCode"] = "TP", ["TypeName"] = Localized("汤类") },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = Localized("宫保鸡丁"),
                        ["TypeCode"] = "HT",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            Assert.Equal(typeCountBefore, await db.DishTypes.CountAsync());
            Assert.False(await db.DishTypes.AsNoTracking().AnyAsync(type => type.TypeCode == "07"));

            var soup = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "TP");
            Assert.Equal(soupTypeId, soup.Uid);
            Assert.Equal("{\"zh-CN\":\"汤类\"}", soup.TypeName);
            Assert.Equal("PosEvent:Menu.Sync", soup.UpdatedBy);
        }
    }

    [Fact]
    public async Task T7_strict_schema_rejects_malformed_types_entries()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        var longName = new string('长', 501);
        var invalidPayloads = new (string Name, JsonObject Payload)[]
        {
            ("Items[].TypeName", new JsonObject
            {
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "p1",
                        ["ItemName"] = Localized("菜"),
                        ["TypeCode"] = "03",
                        ["TypeName"] = Localized("热菜"),
                    },
                },
            }),
            ("Types[].SortOrder", new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TypeCode"] = "03",
                        ["TypeName"] = Localized("热菜"),
                        ["SortOrder"] = 1,
                    },
                },
                ["Items"] = new JsonArray { Item("p1", "菜", "03") },
            }),
            ("Types[] missing TypeName", new JsonObject
            {
                ["Types"] = new JsonArray { new JsonObject { ["TypeCode"] = "03" } },
                ["Items"] = new JsonArray { Item("p1", "菜", "03") },
            }),
            ("Types[] missing TypeCode", new JsonObject
            {
                ["Types"] = new JsonArray { new JsonObject { ["TypeName"] = Localized("热菜") } },
                ["Items"] = new JsonArray { Item("p1", "菜", "03") },
            }),
            ("Types[] TypeName plain string", new JsonObject
            {
                ["Types"] = new JsonArray { new JsonObject { ["TypeCode"] = "03", ["TypeName"] = "汤品" } },
                ["Items"] = new JsonArray { Item("p1", "菜", "03") },
            }),
            ("Types[] TypeName unsupported language", new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TypeCode"] = "03",
                        ["TypeName"] = new JsonObject { ["ja-JP"] = "汁" },
                    },
                },
                ["Items"] = new JsonArray { Item("p1", "菜", "03") },
            }),
            ("Types[] TypeName value over 500 chars", new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TypeCode"] = "03",
                        ["TypeName"] = new JsonObject { ["zh-CN"] = longName },
                    },
                },
                ["Items"] = new JsonArray { Item("p1", "菜", "03") },
            }),
            ("Types[] empty TypeCode", new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TypeCode"] = "",
                        ["TypeName"] = Localized("热菜"),
                    },
                },
                ["Items"] = new JsonArray { Item("p1", "菜", "03") },
            }),
        };

        foreach (var (name, payload) in invalidPayloads)
        {
            var envelope = BuildEnvelope(Guid.NewGuid(), storeId, payload);
            var (status, body) = await PostEventAsync(host, envelope.ToJsonString());
            Assert.True(status == HttpStatusCode.BadRequest, $"{name} 应为 400，实为 {(int)status}");
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.True(error.ErrorCode == "VALIDATION_FAILED", $"{name} 应为 VALIDATION_FAILED，实为 {error.ErrorCode}");
        }
    }

    [Fact]
    public async Task T8_incremental_sync_with_full_types_renames_existing_types()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid soupTypeId;
        Guid snackTypeId;
        await using (var db = host.CreateDbContext())
        {
            soupTypeId = (await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "TP")).Uid;
            snackTypeId = (await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "XS")).Uid;
        }

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Incremental",
                ["Types"] = new JsonArray
                {
                    new JsonObject { ["TypeCode"] = "HT", ["TypeName"] = Localized("热菜类") },
                    new JsonObject { ["TypeCode"] = "TP", ["TypeName"] = Localized("汤品类") },
                    new JsonObject { ["TypeCode"] = "XS", ["TypeName"] = Localized("点心事") },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = Localized("宫保鸡丁"),
                        ["TypeCode"] = "HT",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var hot = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "HT");
            Assert.Equal("{\"zh-CN\":\"热菜类\"}", hot.TypeName);

            var soup = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "TP");
            Assert.Equal(soupTypeId, soup.Uid);
            Assert.Equal("{\"zh-CN\":\"汤品类\"}", soup.TypeName);

            var snack = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "XS");
            Assert.Equal(snackTypeId, snack.Uid);
            Assert.Equal("{\"zh-CN\":\"点心事\"}", snack.TypeName);

            // Incremental 不软删清单外品项
            var all = await db.DishItems.AsNoTracking().ToListAsync();
            Assert.Equal(12, all.Count);
            Assert.All(all, item => Assert.False(item.IsDeleted));
        }
    }

    [Fact]
    public async Task T9_full_sync_does_not_soft_delete_dish_types()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["SyncMode"] = "Full",
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = Localized("宫保鸡丁"),
                        ["TypeCode"] = "HT",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            // 品类不参与 Full 软删：5 个品类行仍在、未置删、名字不变
            var types = await db.DishTypes.AsNoTracking().ToListAsync();
            Assert.Equal(5, types.Count);
            Assert.All(types, type => Assert.False(type.IsDeleted));
            var soup = types.Single(type => type.TypeCode == "TP");
            Assert.Equal("{\"en-US\":\"Soups\",\"zh-CN\":\"汤品\"}", soup.TypeName);

            // Full 收尾软删逻辑不变：清单外品项仍被软删
            var deleted = await db.DishItems.AsNoTracking().CountAsync(item => item.IsDeleted);
            Assert.Equal(11, deleted);
        }
    }

    [Fact]
    public async Task T10_types_never_touch_other_stores_dish_types()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid otherTypeId;
        await using (var db = host.CreateDbContext())
        {
            var other = new DishType
            {
                Uid = Guid.NewGuid(),
                StoreId = "OTHER",
                TypeCode = "03",
                TypeName = "{\"zh-CN\":\"别家\"}",
                SortOrder = 0,
                CreatedAt = Past,
                CreatedBy = "SeedData",
                UpdatedAt = Past,
                UpdatedBy = "SeedData",
            };
            db.DishTypes.Add(other);
            await db.SaveChangesAsync();
            otherTypeId = other.Uid;
        }

        // 本店 123 无 03，本次 Items 未引用 03 → 不建 123 的 03，也不碰 OTHER
        var first = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject { ["TypeCode"] = "03", ["TypeName"] = Localized("招牌热菜") },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "d_kungpao",
                        ["ItemName"] = Localized("宫保鸡丁"),
                        ["TypeCode"] = "HT",
                    },
                },
            });
        var (firstStatus, _) = await PostEventAsync(host, first.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        await using (var db = host.CreateDbContext())
        {
            Assert.False(await db.DishTypes.AsNoTracking().AnyAsync(type => type.StoreId == storeId && type.TypeCode == "03"));
            var other = await db.DishTypes.AsNoTracking().SingleAsync(type => type.Uid == otherTypeId);
            Assert.Equal("{\"zh-CN\":\"别家\"}", other.TypeName);
            Assert.Equal(Past, other.UpdatedAt);
        }

        // 本店 Items 引用 03 → 为本店新建 03（Uid ≠ OTHER 那行），OTHER 仍一字不动
        var second = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject { ["TypeCode"] = "03", ["TypeName"] = Localized("招牌热菜") },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "p_03_001",
                        ["ItemName"] = Localized("兵团42度"),
                        ["TypeCode"] = "03",
                    },
                },
            });
        var (secondStatus, _) = await PostEventAsync(host, second.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, secondStatus);

        await using (var db = host.CreateDbContext())
        {
            var mine = await db.DishTypes.AsNoTracking().SingleAsync(type => type.StoreId == storeId && type.TypeCode == "03");
            Assert.NotEqual(otherTypeId, mine.Uid);
            Assert.Equal("{\"zh-CN\":\"招牌热菜\"}", mine.TypeName);

            var other = await db.DishTypes.AsNoTracking().SingleAsync(type => type.Uid == otherTypeId);
            Assert.Equal("{\"zh-CN\":\"别家\"}", other.TypeName);
            Assert.Equal(Past, other.UpdatedAt);
        }
    }

    [Fact]
    public async Task T11_same_raw_name_writes_nothing_and_new_name_replaces_whole_localized_object()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        // 先建 03 双语名
        var create = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TypeCode"] = "03",
                        ["TypeName"] = new JsonObject { ["zh-CN"] = "汤类", ["en-US"] = "Soups" },
                    },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "p_03_001",
                        ["ItemName"] = Localized("兵团42度"),
                        ["TypeCode"] = "03",
                    },
                },
            });
        var (createStatus, _) = await PostEventAsync(host, create.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, createStatus);

        Guid typeId;
        await using (var db = host.CreateDbContext())
        {
            var type = await db.DishTypes.SingleAsync(item => item.TypeCode == "03");
            Assert.Equal("{\"zh-CN\":\"汤类\",\"en-US\":\"Soups\"}", type.TypeName);
            typeId = type.Uid;
            type.UpdatedAt = Past;
            type.UpdatedBy = "OrigBy";
            await db.SaveChangesAsync();
        }

        // 同名同 raw 再来一次 → 幂等零写（UpdatedAt / UpdatedBy 不动）
        var same = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TypeCode"] = "03",
                        ["TypeName"] = new JsonObject { ["zh-CN"] = "汤类", ["en-US"] = "Soups" },
                    },
                },
                ["Items"] = new JsonArray { Item("p_03_001", "兵团42度", "03") },
            });
        var (sameStatus, _) = await PostEventAsync(host, same.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, sameStatus);

        await using (var db = host.CreateDbContext())
        {
            var type = await db.DishTypes.AsNoTracking().SingleAsync(item => item.TypeCode == "03");
            Assert.Equal("{\"zh-CN\":\"汤类\",\"en-US\":\"Soups\"}", type.TypeName);
            Assert.Equal(Past, type.UpdatedAt);
            Assert.Equal("OrigBy", type.UpdatedBy);
        }

        // 新报文只带 zh-CN → 整对象替换，en-US 丢弃（不按键合并）
        var replace = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject { ["TypeCode"] = "03", ["TypeName"] = Localized("汤类") },
                },
                ["Items"] = new JsonArray { Item("p_03_001", "兵团42度", "03") },
            });
        var (replaceStatus, _) = await PostEventAsync(host, replace.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, replaceStatus);

        await using (var db = host.CreateDbContext())
        {
            var type = await db.DishTypes.AsNoTracking().SingleAsync(item => item.TypeCode == "03");
            Assert.Equal(typeId, type.Uid);
            Assert.Equal("{\"zh-CN\":\"汤类\"}", type.TypeName);
            Assert.Equal("PosEvent:Menu.Sync", type.UpdatedBy);
            Assert.True(type.UpdatedAt > Past);
        }
    }

    [Fact]
    public async Task B15_type_code_match_is_ordinal_case_sensitive_and_whitespace_preserved()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        var menuSync = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    // HT 已存在，名字带首尾空白：落库原样（不 trim），有效性只按 Trim 后非空判断
                    new JsonObject { ["TypeCode"] = "HT", ["TypeName"] = Localized(" 热菜 ") },
                },
                ["Items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["ItemCode"] = "p_ht_lower",
                        ["ItemName"] = Localized("小写菜"),
                        ["TypeCode"] = "ht",
                    },
                },
            });

        var (status, body) = await PostEventAsync(host, menuSync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(body).ErrorCode);

        await using (var db = host.CreateDbContext())
        {
            var hot = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "HT");
            Assert.Equal("{\"zh-CN\":\" 热菜 \"}", hot.TypeName);

            // "ht" 与 "HT" 是不同品类（Ordinal）→ 另建一行，名字回落 itemName
            var lower = await db.DishTypes.AsNoTracking().SingleAsync(type => type.TypeCode == "ht");
            Assert.Equal("{\"zh-CN\":\"小写菜\"}", lower.TypeName);
            Assert.NotEqual(hot.Uid, lower.Uid);
        }
    }

    [Fact]
    public async Task B20_later_sync_without_types_does_not_roll_back_renamed_type()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        var rename = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Types"] = new JsonArray
                {
                    new JsonObject { ["TypeCode"] = "03", ["TypeName"] = Localized("招牌热菜") },
                },
                ["Items"] = new JsonArray { Item("p_03_001", "兵团42度", "03") },
            });
        var (renameStatus, _) = await PostEventAsync(host, rename.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, renameStatus);

        // 老 POS 无 Types 再来一次 → 名字不回滚
        var legacy = BuildEnvelope(
            Guid.NewGuid(),
            storeId,
            new JsonObject
            {
                ["Items"] = new JsonArray { Item("p_03_001", "兵团42度", "03") },
            });
        var (legacyStatus, _) = await PostEventAsync(host, legacy.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, legacyStatus);

        await using (var db = host.CreateDbContext())
        {
            var type = await db.DishTypes.AsNoTracking().SingleAsync(item => item.TypeCode == "03");
            Assert.Equal("{\"zh-CN\":\"招牌热菜\"}", type.TypeName);
        }
    }

    private static JsonObject Localized(string zh) => new() { ["zh-CN"] = zh };

    private static JsonObject Item(string itemCode, string zhName, string typeCode) => new()
    {
        ["ItemCode"] = itemCode,
        ["ItemName"] = Localized(zhName),
        ["TypeCode"] = typeCode,
    };

    private static JsonObject BuildEnvelope(Guid eventId, string storeId, JsonObject payload)
        => new()
        {
            ["EventId"] = eventId.ToString("D"),
            ["EventType"] = "Menu.Sync",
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
