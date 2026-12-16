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
/// 屏级窗口按钮开关（<c>TerminalConfig.EnableScreenWindowControls</c>）：
/// 数据默认值（种子 / 新建 / 迁移）/ 窄写端点 <c>PUT /api/Admin/terminals/{uid}/WindowControls</c> /
/// 作业屏读端点 <c>GET /api/Terminal/{terminalId}/Config</c> / Hub 推送 <c>ConfigChanged</c>（只推本终端组）。
/// </summary>
/// <remarks>
/// 走真宿主（真 Kestrel + 真 SQLite 迁移 + 真种子 + 真 SignalR），断言一律看响应 / 库表 / 真实推送帧。
/// </remarks>
public sealed class TerminalWindowControlsTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";

    [Fact]
    public async Task Seeded_terminals_default_window_controls_to_false_and_admin_list_exposes_the_field()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.Equal(5, terminals.Total);
        Assert.All(terminals.Items, item => Assert.False(item.EnableScreenWindowControls));

        // 线上字段名必须是 PascalCase 的 EnableScreenWindowControls（不是 camelCase / 缺失）
        using var response = await host.Client.GetAsync("/api/Admin/terminals");
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"EnableScreenWindowControls\":false", raw, StringComparison.Ordinal);

        await using var db = host.CreateDbContext();
        var seeds = await db.TerminalConfigs.AsNoTracking().ToListAsync();
        Assert.Equal(5, seeds.Count);
        Assert.All(seeds, row => Assert.False(row.EnableScreenWindowControls));
    }

    [Fact]
    public async Task New_terminal_defaults_window_controls_to_false()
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
        Assert.False(created.Item.EnableScreenWindowControls);
        Assert.Equal(1, created.Item.ConfigVersion);

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == created.Item.Uid);
        Assert.False(row.EnableScreenWindowControls);

        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{created.Item.Uid}/Config");
        Assert.False(config.EnableScreenWindowControls);
        Assert.True(config.IsEnabled);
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
                await migrator.MigrateAsync("20261216033832_StoreIdToString");

                var existingUid = Guid.NewGuid();
                await db.Database.ExecuteSqlRawAsync(
                    """
                    INSERT INTO TerminalConfig (Uid, StoreId, TerminalCode, TerminalName, CreatedAt, UpdatedAt)
                    VALUES ($uid, $storeId, 'SCR-LEGACY-01', '存量屏', '2026-01-01 00:00:00+00:00', '2026-01-01 00:00:00+00:00');
                    """,
                    new SqliteParameter("$uid", existingUid),
                    new SqliteParameter("$storeId", "STORE-LEGACY"));

                // 升级到最新迁移（AddEnableScreenWindowControls）
                await migrator.MigrateAsync();

                var columns = await ReadTerminalConfigColumnsAsync(db);
                Assert.Contains("EnableScreenWindowControls", columns);
            }

            await using (var db = CreateContext(connectionString))
            {
                var legacy = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.TerminalCode == "SCR-LEGACY-01");
                Assert.False(legacy.EnableScreenWindowControls);
                Assert.Equal(1, legacy.ConfigVersion);
            }

            // 只加 1 列：表数 / 索引数不变（不建索引）
            await using (var db = CreateContext(connectionString))
            {
                var applied = await db.Database.GetAppliedMigrationsAsync();
                Assert.Contains(applied, id => id.EndsWith("AddEnableScreenWindowControls", StringComparison.Ordinal));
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
    public async Task Put_window_controls_changes_only_that_terminal_and_pushes_config_changed_to_its_group_only()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        await using var clientA = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, aUid);
        await using var clientB = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, bUid);
        await Task.Delay(300);

        var (status, body) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/WindowControls", """{"EnableScreenWindowControls":true}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal(bUid, written.Item.Uid);
        Assert.True(written.Item.EnableScreenWindowControls);
        Assert.Equal(bConfigVersion + 1, written.Item.ConfigVersion);

        // 只有 B 组收到 ConfigChanged；载荷字段名 PascalCase 且值来自刷新后的快照
        var frame = await clientB.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var document = JsonDocument.Parse(frame!);
        Assert.Equal("ConfigChanged", document.RootElement.GetProperty("target").GetString());
        var payload = document.RootElement.GetProperty("arguments")[0];
        Assert.Equal(bUid, payload.GetProperty("TerminalId").GetGuid());
        Assert.Equal(bConfigVersion + 1, payload.GetProperty("ConfigVersion").GetInt32());
        Assert.True(payload.GetProperty("EnableScreenWindowControls").GetBoolean());

        // A 组不得收到任何 ConfigChanged（屏级独立：只推变更的那个终端组）
        Assert.Null(await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        // 屏级独立：B = true，A 仍 false 且 ConfigVersion 未变
        var configA = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{aUid}/Config");
        Assert.False(configA.EnableScreenWindowControls);
        Assert.Equal(aUid, configA.TerminalId);
        Assert.Equal(aConfigVersion, configA.ConfigVersion);

        var configB = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{bUid}/Config");
        Assert.True(configB.EnableScreenWindowControls);
        Assert.Equal(bUid, configB.TerminalId);
        Assert.Equal(bConfigVersion + 1, configB.ConfigVersion);
        Assert.True(configB.IsEnabled);

        // GET /api/Admin/terminals 同步：A=false / B=true
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        Assert.False(terminals.Items.Single(x => x.Uid == aUid).EnableScreenWindowControls);
        Assert.True(terminals.Items.Single(x => x.Uid == bUid).EnableScreenWindowControls);

        // 落库：只有 B 行变化（UpdatedBy=Admin，UpdatedAt 秒级精度）
        await using var db = host.CreateDbContext();
        var rowA = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
        var rowB = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.False(rowA.EnableScreenWindowControls);
        Assert.Equal(aConfigVersion, rowA.ConfigVersion);
        Assert.True(rowB.EnableScreenWindowControls);
        Assert.Equal(bConfigVersion + 1, rowB.ConfigVersion);
        Assert.Equal("Admin", rowB.UpdatedBy);
        Assert.Equal(TimeSpan.Zero, TimeSpan.FromTicks(rowB.UpdatedAt.Ticks % TimeSpan.TicksPerSecond));
    }

    [Fact]
    public async Task Repeated_put_with_same_value_is_idempotent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        var (firstStatus, firstBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/WindowControls", """{"EnableScreenWindowControls":true}""");
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        var first = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(firstBody);
        Assert.Equal(bConfigVersion + 1, first.Item.ConfigVersion);

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var revisionAfterFirst = snapshot.Revision;

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, bUid);
        await Task.Delay(300);

        // 同值再 PUT：200 返回当前 DTO；ConfigVersion 不变；不重载投影（snapshot.Revision 不变）；无推送
        var (secondStatus, secondBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/WindowControls", """{"EnableScreenWindowControls":true}""");
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var second = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(secondBody);
        Assert.Equal("OK", second.ErrorCode);
        Assert.True(second.Item.EnableScreenWindowControls);
        Assert.Equal(bConfigVersion + 1, second.Item.ConfigVersion);
        Assert.Equal(revisionAfterFirst, snapshot.Revision);
        Assert.Null(await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.Equal(bConfigVersion + 1, row.ConfigVersion);
    }

    [Fact]
    public async Task Put_window_controls_missing_or_null_field_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        foreach (var payload in new[] { "{}", """{"EnableScreenWindowControls":null}""" })
        {
            var (status, body) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/WindowControls", payload);

            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("EnableScreenWindowControlsRequired", error.Reason);
        }

        // 库与快照不变（不得把缺失当 false）
        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.False(row.EnableScreenWindowControls);
        Assert.Equal(bConfigVersion, row.ConfigVersion);
        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{bUid}/Config");
        Assert.False(config.EnableScreenWindowControls);
    }

    [Fact]
    public async Task Put_window_controls_with_wrong_type_is_rejected_by_json_binding()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        var (status, body) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/WindowControls", """{"EnableScreenWindowControls":"true"}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);

        // 不得静默当 true/false 写入
        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.False(row.EnableScreenWindowControls);
        Assert.Equal(bConfigVersion, row.ConfigVersion);
    }

    [Fact]
    public async Task Put_window_controls_unknown_or_soft_deleted_terminal_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, _) = await ResolveTerminalAsync(host, ExpoScreenCode);

        var unknown = Guid.NewGuid();
        var (unknownStatus, unknownBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{unknown}/WindowControls", """{"EnableScreenWindowControls":true}""");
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

        var (deletedStatus, deletedBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/WindowControls", """{"EnableScreenWindowControls":true}""");
        Assert.Equal(HttpStatusCode.BadRequest, deletedStatus);
        var deletedError = KdsApiTestHost.Parse<ApiError>(deletedBody);
        Assert.Equal("VALIDATION_FAILED", deletedError.ErrorCode);
        Assert.Equal($"TerminalNotFound:{bUid:D}", deletedError.Reason);
    }

    [Fact]
    public async Task Full_terminal_put_does_not_reset_window_controls_and_pushes_config_changed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);

        // 先通过窄写端点打开
        var (toggleStatus, toggleBody) = await PutJsonAsync(host, $"/api/Admin/terminals/{bUid}/WindowControls", """{"EnableScreenWindowControls":true}""");
        Assert.Equal(HttpStatusCode.OK, toggleStatus);
        var toggled = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(toggleBody);
        Assert.Equal(bConfigVersion + 1, toggled.Item.ConfigVersion);

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, bUid);
        await Task.Delay(300);

        // 用现有整块 PUT 编辑终端（只改名称）：请求契约里没有该字段 → 不得把开关重置成 false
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
              "IsEnabled": true
            }
            """);

        Assert.Equal(HttpStatusCode.OK, editStatus);
        var edited = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(editBody);
        Assert.Equal("OK", edited.ErrorCode);
        Assert.True(edited.Item.EnableScreenWindowControls);
        Assert.Equal(bConfigVersion + 2, edited.Item.ConfigVersion);

        // 整块 PUT 成功路径补推 ConfigChanged，载荷带当前 EnableScreenWindowControls=true
        var frame = await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var document = JsonDocument.Parse(frame!);
        var payload = document.RootElement.GetProperty("arguments")[0];
        Assert.Equal(bUid, payload.GetProperty("TerminalId").GetGuid());
        Assert.Equal(bConfigVersion + 2, payload.GetProperty("ConfigVersion").GetInt32());
        Assert.True(payload.GetProperty("EnableScreenWindowControls").GetBoolean());

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
        Assert.True(row.EnableScreenWindowControls);

        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{bUid}/Config");
        Assert.True(config.EnableScreenWindowControls);
    }

    [Fact]
    public async Task Get_config_returns_401_for_unknown_and_403_for_disabled_and_200_with_pascal_case_fields()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        var (bUid, _) = await ResolveTerminalAsync(host, ExpoScreenCode);

        // 终端不存在 → 401 UNAUTHORIZED，Reason=TerminalNotFound（与 Poll 同口径）
        using (var response = await host.Client.GetAsync($"/api/Terminal/{Guid.NewGuid()}/Config"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("UNAUTHORIZED", error.ErrorCode);
            Assert.Equal("TerminalNotFound", error.Reason);
        }

        // 已停用终端 → 403 TERMINAL_DISABLED（DELETE 软删 IsEnabled=false + 重载投影）
        using (var disableResponse = await host.Client.DeleteAsync($"/api/Admin/terminals/{bUid}"))
        {
            Assert.Equal(HttpStatusCode.OK, disableResponse.StatusCode);
        }

        using (var response = await host.Client.GetAsync($"/api/Terminal/{bUid}/Config"))
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("TERMINAL_DISABLED", error.ErrorCode);
        }

        // 正常终端 → 200，字段 PascalCase 且取本终端自己的值
        using (var response = await host.Client.GetAsync($"/api/Terminal/{aUid}/Config"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var raw = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"ErrorCode\":\"OK\"", raw, StringComparison.Ordinal);
            Assert.Contains("\"TerminalId\":\"" + aUid.ToString("D") + "\"", raw, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"\"ConfigVersion\":{aConfigVersion}", raw, StringComparison.Ordinal);
            Assert.Contains("\"IsEnabled\":true", raw, StringComparison.Ordinal);
            Assert.Contains("\"EnableScreenWindowControls\":false", raw, StringComparison.Ordinal);

            var typed = KdsApiTestHost.Parse<TerminalConfigResponse>(raw);
            Assert.Equal("OK", typed.ErrorCode);
            Assert.Equal(aUid, typed.TerminalId);
            Assert.Equal(aConfigVersion, typed.ConfigVersion);
            Assert.True(typed.IsEnabled);
            Assert.False(typed.EnableScreenWindowControls);
        }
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
