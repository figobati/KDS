namespace Kds.Api.Tests;

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 排序方式可配置（设计 docs/Design/sort-modes.md §5.6 U1–U12）：
/// 值域 5 + 6 值归一 / <c>ItemView_SortMode</c> 下发 / <c>PUT /api/Terminal/{terminalId}/SortMode</c>
/// 扩两字段（原子校验 + 幂等按归一侧比 + 一次 ConfigVersion+1 一次推送）/
/// <c>DetailRowDto.TableName</c> 已解析展示名回归（§5.1 前置修复）。
/// </summary>
public sealed class SortModesTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";

    // ── U1 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task U1_get_config_defaults_expose_item_view_sort_mode_and_normalize_legacy_seed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, _) = await ResolveTerminalAsync(host, PrepScreenCode);

        // 库内旧串 TableFirst（DDL 默认值 / 旧种子行）→ 下发仍是 TableOrder
        await SetTerminalSortColumnsAsync(host, aUid, tableView: "TableOrder", itemView: "TableFirst");
        await ReloadSnapshotAsync(host);

        var raw = await host.Client.GetStringAsync($"/api/Terminal/{aUid}/Config");
        Assert.Contains("\"TableView_SortMode\":\"TableOrder\"", raw, StringComparison.Ordinal);
        Assert.Contains("\"ItemView_SortMode\":\"TableOrder\"", raw, StringComparison.Ordinal);

        var typed = KdsApiTestHost.Parse<TerminalConfigResponse>(raw);
        Assert.Equal("TableOrder", typed.TableView_SortMode);
        Assert.Equal("TableOrder", typed.ItemView_SortMode);

        // 库内原值不被读端回写（不回写旧串）
        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
        Assert.Equal("TableFirst", row.ItemView_SortMode);
    }

    // ── U2 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task U2_put_table_view_sort_code_persists_pushes_own_group_with_item_view_field()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        var (bUid, _) = await ResolveTerminalAsync(host, ExpoScreenCode);
        using var screen = host.CreateAnonymousClient();

        await using var clientA = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, aUid);
        await using var clientB = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, bUid);
        await Task.Delay(300);

        var (status, body) = await PutScreenJsonAsync(screen, aUid, """{"TableView_SortMode":"TableCode"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<TerminalConfigResponse>(body);
        Assert.Equal("TableCode", written.TableView_SortMode);
        Assert.Equal("TableOrder", written.ItemView_SortMode);
        Assert.Equal(aConfigVersion + 1, written.ConfigVersion);

        var frame = await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var document = JsonDocument.Parse(frame!);
        var payload = document.RootElement.GetProperty("arguments")[0];
        Assert.Equal("TableCode", payload.GetProperty("TableView_SortMode").GetString());
        Assert.Equal("TableOrder", payload.GetProperty("ItemView_SortMode").GetString());
        Assert.Null(await clientB.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        await using var db = host.CreateDbContext();
        var rowA = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
        Assert.Equal("TableCode", rowA.TableView_SortMode);
        Assert.Equal("Terminal", rowA.UpdatedBy);
    }

    // ── U3 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task U3_put_item_view_sort_dish_name_persists_and_leaves_table_view_untouched()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        using var screen = host.CreateAnonymousClient();

        var (status, body) = await PutScreenJsonAsync(screen, aUid, """{"ItemView_SortMode":"DishName"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<TerminalConfigResponse>(body);
        Assert.Equal("TableOrder", written.TableView_SortMode);
        Assert.Equal("DishName", written.ItemView_SortMode);
        Assert.Equal(aConfigVersion + 1, written.ConfigVersion);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
            Assert.Equal("DishName", row.ItemView_SortMode);
            Assert.Equal("TableOrder", row.TableView_SortMode);
            Assert.Equal(aConfigVersion + 1, row.ConfigVersion);
        }

        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{aUid}/Config");
        Assert.Equal("DishName", config.ItemView_SortMode);
    }

    // ── U4 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task U4_put_item_view_sort_table_first_alias_normalizes_and_persists_table_order()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, _) = await ResolveTerminalAsync(host, PrepScreenCode);
        using var screen = host.CreateAnonymousClient();

        // 先改成 DishName（离开旧串 TableFirst），再把旧别名 TableFirst 写回来
        var (firstStatus, _) = await PutScreenJsonAsync(screen, aUid, """{"ItemView_SortMode":"DishName"}""");
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        var (status, body) = await PutScreenJsonAsync(screen, aUid, """{"ItemView_SortMode":"TableFirst"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<TerminalConfigResponse>(body);
        Assert.Equal("TableOrder", written.ItemView_SortMode);

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
        Assert.Equal("TableOrder", row.ItemView_SortMode);
    }

    // ── U5 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task U5_put_both_fields_is_single_version_bump_and_single_push()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        using var screen = host.CreateAnonymousClient();

        await using var clientA = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, aUid);
        await Task.Delay(300);

        var (status, body) = await PutScreenJsonAsync(
            screen,
            aUid,
            """{"TableView_SortMode":"Area","ItemView_SortMode":"DishName"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<TerminalConfigResponse>(body);
        Assert.Equal("Area", written.TableView_SortMode);
        Assert.Equal("DishName", written.ItemView_SortMode);
        Assert.Equal(aConfigVersion + 1, written.ConfigVersion);

        var frame = await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var document = JsonDocument.Parse(frame!);
        var payload = document.RootElement.GetProperty("arguments")[0];
        Assert.Equal(aConfigVersion + 1, payload.GetProperty("ConfigVersion").GetInt32());
        Assert.Equal("Area", payload.GetProperty("TableView_SortMode").GetString());
        Assert.Equal("DishName", payload.GetProperty("ItemView_SortMode").GetString());

        // 只推一次（两列同改不推两次）
        Assert.Null(await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
        Assert.Equal("Area", row.TableView_SortMode);
        Assert.Equal("DishName", row.ItemView_SortMode);
        Assert.Equal(aConfigVersion + 1, row.ConfigVersion);
    }

    // ── U6 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task U6_invalid_sort_mode_values_are_rejected_atomically()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        using var screen = host.CreateAnonymousClient();

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == aUid);
            row.TableView_SortMode = "TableOrder";
            row.ItemView_SortMode = "TableFirst"; // 旧串：归一为 TableOrder
            await db.SaveChangesAsync();
        }

        await ReloadSnapshotAsync(host);

        string[] payloads =
        [
            """{"TableView_SortMode":"DishName"}""",
            """{"TableView_SortMode":"TableFirst"}""",
            """{"ItemView_SortMode":"Bogus"}""",
            """{"TableView_SortMode":"TableCode","ItemView_SortMode":"Bogus"}""",
            """{"TableView_SortMode":"Bogus","ItemView_SortMode":"DishName"}""",
        ];
        foreach (var payload in payloads)
        {
            var (status, body) = await PutScreenJsonAsync(screen, aUid, payload);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("SortModeInvalid", error.Reason);
        }

        // 失败请求不写库、不递增（尤其两字段同发其中一列非法时两列都不写）
        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
            Assert.Equal("TableOrder", row.TableView_SortMode);
            Assert.Equal("TableFirst", row.ItemView_SortMode);
            Assert.Equal(aConfigVersion, row.ConfigVersion);
        }
    }

    // ── U7 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task U7_blank_and_null_fields_are_treated_as_missing()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        using var screen = host.CreateAnonymousClient();

        string[] requiredPayloads =
        [
            "{}",
            """{"TableView_SortMode":null}""",
            """{"TableView_SortMode":"   "}""",
            """{"ItemView_SortMode":null}""",
            """{"ItemView_SortMode":"   "}""",
            """{"TableView_SortMode":"  ","ItemView_SortMode":"  "}""",
        ];
        foreach (var payload in requiredPayloads)
        {
            var (status, body) = await PutScreenJsonAsync(screen, aUid, payload);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("SortModeRequired", error.Reason);
        }

        // TableView 非空 + ItemView 空白：只改 TableView（ItemView 不动）
        var (okStatus, okBody) = await PutScreenJsonAsync(
            screen,
            aUid,
            """{"TableView_SortMode":"TableCode","ItemView_SortMode":"  "}""");
        Assert.Equal(HttpStatusCode.OK, okStatus);
        var written = KdsApiTestHost.Parse<TerminalConfigResponse>(okBody);
        Assert.Equal("TableCode", written.TableView_SortMode);
        Assert.Equal("TableOrder", written.ItemView_SortMode);
        Assert.Equal(aConfigVersion + 1, written.ConfigVersion);

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
        Assert.Equal("TableCode", row.TableView_SortMode);
        Assert.Equal("TableFirst", row.ItemView_SortMode);
    }

    // ── U8 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task U8_idempotent_compare_uses_normalized_side_no_write_no_bump_no_push()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        using var screen = host.CreateAnonymousClient();

        // 库内旧串 TableFirst + 请求 TableOrder = 不变
        await SetTerminalSortColumnsAsync(host, aUid, tableView: "TableOrder", itemView: "TableFirst");
        await ReloadSnapshotAsync(host);

        await using var clientA = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, aUid);
        await Task.Delay(300);

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var revisionBefore = snapshot.Revision;

        var (status, body) = await PutScreenJsonAsync(
            screen,
            aUid,
            """{"TableView_SortMode":"TableOrder","ItemView_SortMode":"TableOrder"}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<TerminalConfigResponse>(body);
        Assert.Equal("TableOrder", written.TableView_SortMode);
        Assert.Equal("TableOrder", written.ItemView_SortMode);
        Assert.Equal(aConfigVersion, written.ConfigVersion);
        Assert.Equal(revisionBefore, snapshot.Revision);
        Assert.Null(await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        // 库内旧串不回写
        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
        Assert.Equal("TableOrder", row.TableView_SortMode);
        Assert.Equal("TableFirst", row.ItemView_SortMode);
        Assert.Equal(aConfigVersion, row.ConfigVersion);
    }

    // ── U9 ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task U9_case_and_whitespace_are_normalized_to_canonical_values()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, _) = await ResolveTerminalAsync(host, PrepScreenCode);
        using var screen = host.CreateAnonymousClient();

        var (tableStatus, tableBody) = await PutScreenJsonAsync(screen, aUid, """{"TableView_SortMode":"  tablecode "}""");
        Assert.Equal(HttpStatusCode.OK, tableStatus);
        Assert.Equal("TableCode", KdsApiTestHost.Parse<TerminalConfigResponse>(tableBody).TableView_SortMode);

        var (itemStatus, itemBody) = await PutScreenJsonAsync(screen, aUid, """{"ItemView_SortMode":"dishname"}""");
        Assert.Equal(HttpStatusCode.OK, itemStatus);
        Assert.Equal("DishName", KdsApiTestHost.Parse<TerminalConfigResponse>(itemBody).ItemView_SortMode);

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
        Assert.Equal("TableCode", row.TableView_SortMode);
        Assert.Equal("DishName", row.ItemView_SortMode);
    }

    // ── U11 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task U11_detail_row_table_name_is_resolved_display_name_not_localized_json()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var storeId = await LoadStoreIdAsync(host);

        Guid tableAUid;
        await using (var db = host.CreateDbContext())
        {
            tableAUid = (await db.DiningTables.AsNoTracking().SingleAsync(item => item.TableCode == "ka003")).Uid;
        }

        // ① DiningTable.Sync 带本地化 JSON 桌台名 {"zh-CN":"测试桌 p95x"}
        var sync = Envelope(
            Guid.NewGuid(),
            "DiningTable.Sync",
            storeId,
            new JsonObject
            {
                ["Tables"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["TableId"] = tableAUid.ToString("D"),
                        ["TableCode"] = "ka003",
                        ["TableName"] = new JsonObject { ["zh-CN"] = "测试桌 p95x" },
                        ["AreaName"] = "一楼大厅",
                        ["SortOrder"] = 1,
                        ["IsEnabled"] = true,
                    },
                    new JsonObject
                    {
                        ["TableId"] = TableNullNameUid.ToString("D"),
                        ["TableCode"] = "p95null",
                        ["AreaName"] = "一楼大厅",
                        ["SortOrder"] = 2,
                        ["IsEnabled"] = true,
                    },
                },
            });
        var (syncStatus, syncBody) = await PostEventAsync(host, sync.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, syncStatus);
        Assert.Equal("OK", KdsApiTestHost.Parse<PosEventResponse>(syncBody).ErrorCode);

        // ② 堂食（有 JSON 桌台名） / 堂食（桌台名为 null → 回落 TableCode） / 外卖（无桌台 → null）
        var named = await CreateOrderAsync(host, storeId, "T20261231501", dineInTable: (tableAUid, "ka003"));
        var nullName = await CreateOrderAsync(host, storeId, "T20261231502", dineInTable: (TableNullNameUid, "p95null"));
        var takeout = await CreateOrderAsync(host, storeId, "T20261231503", dineInTable: null);

        await ReloadSnapshotAsync(host);

        var prepUid = (await ResolveTerminalAsync(host, PrepScreenCode)).Uid;
        var screen = await host.GetAsync<ActiveItemsResponse>($"/api/Terminal/{prepUid}/ActiveItems");

        var namedRow = screen.Details.Single(row => row.DetailId == named);
        Assert.Equal("测试桌 p95x", namedRow.TableName);
        Assert.DoesNotContain("{", namedRow.TableName!, StringComparison.Ordinal);
        Assert.DoesNotContain("zh-CN", namedRow.TableName!, StringComparison.Ordinal);

        var nullNameRow = screen.Details.Single(row => row.DetailId == nullName);
        Assert.Equal("p95null", nullNameRow.TableName);

        var takeoutRow = screen.Details.Single(row => row.DetailId == takeout);
        Assert.Null(takeoutRow.TableName);

        // 线上 JSON 同样不带本地化原文
        var raw = await host.Client.GetStringAsync($"/api/Terminal/{prepUid}/ActiveItems");
        Assert.Contains("\"TableName\":\"测试桌 p95x\"", raw, StringComparison.Ordinal);
    }

    // ── U12 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task U12_terminal_state_read_side_normalizes_dirty_values_to_table_order()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, _) = await ResolveTerminalAsync(host, PrepScreenCode);

        await SetTerminalSortColumnsAsync(host, aUid, tableView: "xyz", itemView: string.Empty);
        await ReloadSnapshotAsync(host);

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        Assert.True(snapshot.TryGetTerminal(aUid, out var terminal));
        Assert.Equal("TableOrder", terminal.TableViewSortMode);
        Assert.Equal("TableOrder", terminal.ItemViewSortMode);

        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{aUid}/Config");
        Assert.Equal("TableOrder", config.TableView_SortMode);
        Assert.Equal("TableOrder", config.ItemView_SortMode);

        // 大小写脏值 / 旧别名同样归一
        await SetTerminalSortColumnsAsync(host, aUid, tableView: "waitduration", itemView: "tablefirst");
        await ReloadSnapshotAsync(host);
        Assert.True(snapshot.TryGetTerminal(aUid, out var terminal2));
        Assert.Equal("WaitDuration", terminal2.TableViewSortMode);
        Assert.Equal("TableOrder", terminal2.ItemViewSortMode);
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────

    private static readonly Guid TableNullNameUid = Guid.Parse("9b2c1d0e-1111-4a2b-9c3d-000000000501");

    private static async Task<string> LoadStoreIdAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        var store = await db.StoreConfigs.AsNoTracking().OrderBy(config => config.Uid).FirstAsync();
        return store.StoreId;
    }

    private static JsonObject Envelope(Guid eventId, string eventType, string storeId, JsonObject payload) => new()
    {
        ["EventId"] = eventId.ToString("D"),
        ["EventType"] = eventType,
        ["PosSource"] = "SelfPos01",
        ["StoreId"] = storeId,
        ["Timestamp"] = DateTimeOffset.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
        ["ProtocolVersion"] = "1.0",
        ["Payload"] = payload,
    };

    private static async Task<(HttpStatusCode Status, string Body)> PostEventAsync(KdsApiTestHost host, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await host.Client.PostAsync("/api/Pos/Events", content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task<Guid> CreateOrderAsync(
        KdsApiTestHost host,
        string storeId,
        string posOrderNo,
        (Guid Uid, string Code)? dineInTable)
    {
        var tables = new JsonArray();
        if (dineInTable is { } table)
        {
            tables.Add(new JsonObject
            {
                ["TableId"] = table.Uid.ToString("D"),
                ["TableCode"] = table.Code,
            });
        }

        var create = Envelope(
            Guid.NewGuid(),
            "Order.Create",
            storeId,
            new JsonObject
            {
                ["PosOrderNo"] = posOrderNo,
                ["OrderType"] = dineInTable is null ? "Takeaway" : "DineIn",
                ["GuestCount"] = 2,
                ["OrderCreateTime"] = DateTimeOffset.Now.AddHours(-1).ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture),
                ["IsSharedTable"] = false,
                ["Tables"] = tables,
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

        var (status, body) = await PostEventAsync(host, create.ToJsonString());
        Assert.Equal(HttpStatusCode.OK, status);
        var parsed = KdsApiTestHost.Parse<PosEventResponse>(body);
        Assert.Equal("OK", parsed.ErrorCode);
        return parsed.DetailIds.Single();
    }

    private static async Task ReloadSnapshotAsync(KdsApiTestHost host)
    {
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var journal = host.Services.GetRequiredService<RevisionJournal>();
        await using var db = host.CreateDbContext();
        var data = await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now);
        snapshot.Load(data);
        journal.Reset(snapshot.Revision);
    }

    private static async Task SetTerminalSortColumnsAsync(KdsApiTestHost host, Guid terminalId, string tableView, string itemView)
    {
        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == terminalId);
        row.TableView_SortMode = tableView;
        row.ItemView_SortMode = itemView;
        await db.SaveChangesAsync();
    }

    private static async Task<(Guid Uid, int ConfigVersion)> ResolveTerminalAsync(KdsApiTestHost host, string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var terminal = terminals.Items.Single(item => item.TerminalCode == terminalCode);
        return (terminal.Uid, terminal.ConfigVersion);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PutScreenJsonAsync(
        HttpClient client,
        Guid terminalId,
        string rawJson,
        string? deviceKeyHeader = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/Terminal/{terminalId}/SortMode")
        {
            Content = new StringContent(rawJson, Encoding.UTF8, "application/json"),
        };
        if (deviceKeyHeader is not null)
        {
            request.Headers.TryAddWithoutValidation("X-Kds-DeviceKey", deviceKeyHeader);
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
