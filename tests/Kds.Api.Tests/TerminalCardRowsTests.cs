namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 屏级「每卡行数」（<c>TerminalConfig.CardRows</c>：0 = 自动（默认）/ 1~4 = 固定行数）：
/// 数据默认值（种子 / 新建 / 迁移）/ 窄写端点 <c>PUT /api/Admin/terminals/{uid}/CardRows</c> /
/// 整块 <c>POST/PUT /api/Admin/terminals</c> / 作业屏读端点 <c>GET /api/Terminal/{terminalId}/Config</c> /
/// Hub 推送 <c>ConfigChanged</c>（只推本终端组）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子 + 真 SignalR），断言一律看响应 / 库表 / 真实推送帧。
/// </remarks>
public sealed class TerminalCardRowsTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";

    [Fact]
    public async Task Seeded_terminals_default_card_rows_to_zero_and_admin_list_exposes_the_field()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal(5, terminals.Total);
        Assert.All(terminals.Items, item => Assert.Equal(0, item.CardRows));

        // 线上字段名必须是 PascalCase 的 CardRows（不是 camelCase / 缺失）
        using var response = await host.Client.GetAsync("/api/Admin/terminals");
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"CardRows\":0", raw, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        var seeds = await db.TerminalConfigs.AsNoTracking().ToListAsync();
        Assert.Equal(5, seeds.Count);
        Assert.All(seeds, row => Assert.Equal(0, row.CardRows));
    }

    [Fact]
    public async Task New_terminal_defaults_card_rows_to_zero_and_create_accepts_card_rows()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var (status, body) = await host.PostAsync("/api/Admin/terminals", new AdminTerminalRequest
        {
            TerminalCode = "SCR-NEW-01",
            TerminalName = "新屏",
            TerminalType = Kds.Core.Domain.Enums.TerminalType.Station,
            VisibleStages = ["Expo"],
        });

        Assert.Equal(HttpStatusCode.OK, status);
        var created = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.Equal("OK", created.ErrorCode);
        Assert.Equal(0, created.Item.CardRows);
        Assert.Equal(1, created.Item.ConfigVersion);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == created.Item.Uid);
            Assert.Equal(0, row.CardRows);
        }

        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{created.Item.Uid}/Config");
        Assert.Equal(0, config.CardRows);
        Assert.True(config.IsEnabled);

        // 新建时显式带 CardRows = 3 → 落库并下发
        var (status2, body2) = await host.PostAsync("/api/Admin/terminals", new AdminTerminalRequest
        {
            TerminalCode = "SCR-NEW-02",
            TerminalName = "新屏2",
            TerminalType = Kds.Core.Domain.Enums.TerminalType.Station,
            VisibleStages = ["Expo"],
            CardRows = 3,
        });

        Assert.Equal(HttpStatusCode.OK, status2);
        var created2 = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body2);
        Assert.Equal(3, created2.Item.CardRows);
        var config2 = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{created2.Item.Uid}/Config");
        Assert.Equal(3, config2.CardRows);
    }

    [Fact]
    public async Task Migration_adds_the_column_with_zero_default_for_existing_rows()
    {
        var directory = Path.Combine(Path.GetTempPath(), "kds-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var databasePath = Path.Combine(directory, "kds.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, Pooling = false }.ToString();

        try
        {
            await using (var db = CreateContext(connectionString))
            {
                // 升到「加列之前」的迁移版本（存量库基线）
                var migrator = db.GetService<IMigrator>();
                await migrator.MigrateAsync("20261217114000_AddLoginLogEventType");

                var existingUid = Guid.NewGuid();
                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO TerminalConfig (Uid, StoreId, TerminalCode, TerminalName, CreatedAt, UpdatedAt)
                    VALUES ($uid, $storeId, 'SCR-LEGACY-01', '存量屏', '2026-01-01 00:00:00+00:00', '2026-01-01 00:00:00+00:00');
                    """,
                    new SqliteParameter("$uid", existingUid),
                    new SqliteParameter("$storeId", "STORE-LEGACY"));

                // 升级到最新迁移（AddCardRows）
                await migrator.MigrateAsync();

                var columns = await ReadTerminalConfigColumnsAsync(db);
                Assert.Contains("CardRows", columns);
            }

            await using (var db = CreateContext(connectionString))
            {
                var legacy = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.TerminalCode == "SCR-LEGACY-01");
                Assert.Equal(0, legacy.CardRows);
                Assert.Equal(1, legacy.ConfigVersion);
            }

            // 只加 1 列：表数 / 索引数不变（不建索引）
            await using (var db = CreateContext(connectionString))
            {
                var applied = await db.Database.GetAppliedMigrationsAsync();
                Assert.Contains(applied, id => id.EndsWith("AddCardRows", StringComparison.Ordinal));
                Assert.Empty(await db.Database.GetPendingMigrationsAsync());
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task Put_card_rows_changes_only_that_terminal_and_pushes_config_changed_to_its_group_only()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        await using var clientA = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, aUid);
        await using var clientB = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, bUid);
        await Task.Delay(300);

        var (status, body) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/CardRows", """{"CardRows":3}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal(bUid, written.Item.Uid);
        Assert.Equal(3, written.Item.CardRows);
        Assert.Equal(bConfigVersion + 1, written.Item.ConfigVersion);

        // 只有 B 组收到 ConfigChanged；载荷字段名 PascalCase 且值来自刷新后的快照
        var frame = await clientB.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var document = JsonDocument.Parse(frame!);
        Assert.Equal("ConfigChanged", document.RootElement.GetProperty("target").GetString());
        var payload = document.RootElement.GetProperty("arguments")[0];
        Assert.Equal(bUid, payload.GetProperty("TerminalId").GetGuid());
        Assert.Equal(bConfigVersion + 1, payload.GetProperty("ConfigVersion").GetInt32());
        Assert.Equal(3, payload.GetProperty("CardRows").GetInt32());
        Assert.False(payload.GetProperty("EnableScreenWindowControls").GetBoolean());

        // A 组不得收到任何 ConfigChanged（屏级独立：只推变更的那个终端组）
        Assert.Null(await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        // 屏级独立：B = 3，A 仍 0 且 ConfigVersion 未变
        var configA = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{aUid}/Config");
        Assert.Equal(0, configA.CardRows);
        Assert.Equal(aUid, configA.TerminalId);
        Assert.Equal(aConfigVersion, configA.ConfigVersion);

        var configB = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{bUid}/Config");
        Assert.Equal(3, configB.CardRows);
        Assert.Equal(bUid, configB.TerminalId);
        Assert.Equal(bConfigVersion + 1, configB.ConfigVersion);
        Assert.True(configB.IsEnabled);

        // GET /api/Admin/terminals 同步：A=0 / B=3
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal(0, terminals.Items.Single(x => x.Uid == aUid).CardRows);
        Assert.Equal(3, terminals.Items.Single(x => x.Uid == bUid).CardRows);

        // 落库：只有 B 行变化（UpdatedBy=Admin，UpdatedAt 秒级精度）
        await using var db = host.CreateDbContext();
        var rowA = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
        var rowB = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.Equal(0, rowA.CardRows);
        Assert.Equal(aConfigVersion, rowA.ConfigVersion);
        Assert.Equal(3, rowB.CardRows);
        Assert.Equal(bConfigVersion + 1, rowB.ConfigVersion);
        Assert.Equal("Admin", rowB.UpdatedBy);
        Assert.Equal(TimeSpan.Zero, TimeSpan.FromTicks(rowB.UpdatedAt.Ticks % TimeSpan.TicksPerSecond));

        // 可以改回 0（自动）
        var (backStatus, backBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/CardRows", """{"CardRows":0}""");
        Assert.Equal(HttpStatusCode.OK, backStatus);
        var back = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(backBody);
        Assert.Equal(0, back.Item.CardRows);
        Assert.Equal(bConfigVersion + 2, back.Item.ConfigVersion);
        var configBBack = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{bUid}/Config");
        Assert.Equal(0, configBBack.CardRows);
    }

    [Fact]
    public async Task Repeated_put_with_same_card_rows_is_idempotent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        var (firstStatus, firstBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/CardRows", """{"CardRows":2}""");
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        var first = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(firstBody);
        Assert.Equal(bConfigVersion + 1, first.Item.ConfigVersion);

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var revisionAfterFirst = snapshot.Revision;

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, bUid);
        await Task.Delay(300);

        // 同值再 PUT：200 返回当前 DTO；ConfigVersion 不变；不重载投影（snapshot.Revision 不变）；无推送
        var (secondStatus, secondBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/CardRows", """{"CardRows":2}""");
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var second = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(secondBody);
        Assert.Equal("OK", second.ErrorCode);
        Assert.Equal(2, second.Item.CardRows);
        Assert.Equal(bConfigVersion + 1, second.Item.ConfigVersion);
        Assert.Equal(revisionAfterFirst, snapshot.Revision);
        Assert.Null(await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.Equal(bConfigVersion + 1, row.ConfigVersion);
        Assert.Equal(2, row.CardRows);
    }

    [Fact]
    public async Task Put_card_rows_missing_null_or_out_of_range_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        foreach (var payload in new[] { "{}", """{"CardRows":null}""" })
        {
            var (status, body) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/CardRows", payload);

            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("CardRowsRequired", error.Reason);
        }

        // 越界：只允许 0（自动）与 1~4（固定行数）
        foreach (var payload in new[] { """{"CardRows":-1}""", """{"CardRows":5}""", """{"CardRows":99}""" })
        {
            var (status, body) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/CardRows", payload);

            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("CardRowsOutOfRange", error.Reason);
        }

        // 库与快照不变（不得把缺失当 0 / 越界照写）
        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.Equal(0, row.CardRows);
        Assert.Equal(bConfigVersion, row.ConfigVersion);
        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{bUid}/Config");
        Assert.Equal(0, config.CardRows);
    }

    [Fact]
    public async Task Put_card_rows_with_wrong_type_is_rejected_by_json_binding()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        // 非数字类型（布尔 / 非数字文本）→ 框架 JSON 绑定失败（Web 默认允许数字字符串，那是既定口径）
        foreach (var payload in new[] { """{"CardRows":true}""", """{"CardRows":"abc"}""" })
        {
            var (status, body) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/CardRows", payload);

            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        }

        // 不得静默写入
        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.Equal(0, row.CardRows);
        Assert.Equal(bConfigVersion, row.ConfigVersion);
    }

    [Fact]
    public async Task Put_card_rows_unknown_or_soft_deleted_terminal_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, _) = await ResolveTerminalAsync(host, ExpoScreenCode);

        var unknown = Guid.NewGuid();
        var (unknownStatus, unknownBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{unknown}/CardRows", """{"CardRows":2}""");
        Assert.Equal(HttpStatusCode.BadRequest, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("VALIDATION_FAILED", unknownError.ErrorCode);
        Assert.Equal($"TerminalNotFound:{unknown:D}", unknownError.Reason);

        // 软删（IsDeleted=true）同口径
        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == bUid);
            row.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        var (deletedStatus, deletedBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/CardRows", """{"CardRows":2}""");
        Assert.Equal(HttpStatusCode.BadRequest, deletedStatus);
        var deletedError = KdsApiTestHost.Parse<ApiError>(deletedBody);
        Assert.Equal("VALIDATION_FAILED", deletedError.ErrorCode);
        Assert.Equal($"TerminalNotFound:{bUid:D}", deletedError.Reason);
    }

    [Fact]
    public async Task Full_terminal_put_writes_card_rows_when_given_and_keeps_it_when_omitted()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, bUid);
        await Task.Delay(300);

        // 整块 PUT 带 CardRows → 写入并按既有整块 PUT 口径 ConfigVersion +1 + 推 ConfigChanged
        var (editStatus, editBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{bUid}",
            $$"""
            {
              "TerminalCode": "{{ExpoScreenCode}}",
              "TerminalName": "传菜屏1-改名",
              "TerminalType": "Station",
              "Role": "Expo",
              "VisibleStages": ["Expo"],
              "EnableOperate": true,
              "IsEnabled": true,
              "CardRows": 4
            }
            """);

        Assert.Equal(HttpStatusCode.OK, editStatus);
        var edited = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(editBody);
        Assert.Equal("OK", edited.ErrorCode);
        Assert.Equal(4, edited.Item.CardRows);
        Assert.Equal(bConfigVersion + 1, edited.Item.ConfigVersion);

        var frame = await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var document = JsonDocument.Parse(frame!);
        var payload = document.RootElement.GetProperty("arguments")[0];
        Assert.Equal(bUid, payload.GetProperty("TerminalId").GetGuid());
        Assert.Equal(bConfigVersion + 1, payload.GetProperty("ConfigVersion").GetInt32());
        Assert.Equal(4, payload.GetProperty("CardRows").GetInt32());

        // 整块 PUT 省略 CardRows → 保持原值 4（不重置为 0）
        var (keepStatus, keepBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{bUid}",
            $$"""
            {
              "TerminalCode": "{{ExpoScreenCode}}",
              "TerminalName": "传菜屏1-再改名",
              "TerminalType": "Station",
              "Role": "Expo",
              "VisibleStages": ["Expo"],
              "EnableOperate": true,
              "IsEnabled": true
            }
            """);

        Assert.Equal(HttpStatusCode.OK, keepStatus);
        var kept = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(keepBody);
        Assert.Equal(4, kept.Item.CardRows);
        Assert.Equal(bConfigVersion + 2, kept.Item.ConfigVersion);

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.Equal(4, row.CardRows);

        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{bUid}/Config");
        Assert.Equal(4, config.CardRows);

        // 整块 PUT 越界 → 400 CardRowsOutOfRange，不落库
        var (badStatus, badBody) = await PutJsonAsync(
            host,
            $"/api/Admin/terminals/{bUid}",
            $$"""
            {
              "TerminalCode": "{{ExpoScreenCode}}",
              "TerminalName": "传菜屏1-越界",
              "TerminalType": "Station",
              "Role": "Expo",
              "VisibleStages": ["Expo"],
              "EnableOperate": true,
              "IsEnabled": true,
              "CardRows": 5
            }
            """);
        Assert.Equal(HttpStatusCode.BadRequest, badStatus);
        var badError = KdsApiTestHost.Parse<ApiError>(badBody);
        Assert.Equal("VALIDATION_FAILED", badError.ErrorCode);
        Assert.Equal("CardRowsOutOfRange", badError.Reason);

        await using var db2 = host.CreateDbContext();
        var row2 = await db2.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.Equal(4, row2.CardRows);
    }

    [Fact]
    public async Task Get_config_returns_card_rows_with_pascal_case_field()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);

        using var response = await host.Client.GetAsync($"/api/Terminal/{aUid}/Config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"CardRows\":0", raw, StringComparison.Ordinal);

        var typed = KdsApiTestHost.Parse<TerminalConfigResponse>(raw);
        Assert.Equal("OK", typed.ErrorCode);
        Assert.Equal(aUid, typed.TerminalId);
        Assert.Equal(aConfigVersion, typed.ConfigVersion);
        Assert.Equal(0, typed.CardRows);
    }

    private static async Task<(Guid Uid, int ConfigVersion)> ResolveTerminalAsync(KdsApiTestHost host, string terminalCode)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var terminal = terminals.Items.Single(item => item.TerminalCode == terminalCode);
        return (terminal.Uid, terminal.ConfigVersion);
    }

    private static async Task<(HttpStatusCode Status, string Body)> PutJsonAsync(
        KdsApiTestHost host,
        string path,
        string rawJson)
    {
        using var content = new StringContent(rawJson, Encoding.UTF8, "application/json");
        using var response = await host.Client.PutAsync(path, content);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body);
    }

    private static KdsDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<KdsDbContext>()
            .UseSqlite(connectionString)
            .Options;
        return new KdsDbContext(options);
    }

    private static async Task<List<string>> ReadTerminalConfigColumnsAsync(KdsDbContext db)
    {
        var columns = new List<string>();
        var connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(TerminalConfig);";
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }
}
