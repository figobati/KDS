namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kds.Api.Contracts;
using Kds.Api.Realtime;
using Kds.Api.Snapshot;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 屏级「桌台模式排序」（<c>TerminalConfig.TableView_SortMode</c>：<c>TableOrder</c>（默认，按桌台排序号）/
/// <c>WaitDuration</c>（按等待时长倒序），PRD 04 §3.1.1）：
/// 读端点 <c>GET /api/Terminal/{terminalId}/Config</c> 下发 / 屏端窄写端点 <c>PUT /api/Terminal/{terminalId}/SortMode</c>
/// （鉴权链与 CardRows 同口径：<c>X-Kds-DeviceKey</c>，未配置放行）/ 只推本终端组 <c>ConfigChanged</c> / 同值幂等。
/// </summary>
public sealed class TerminalSortModeTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";

    [Fact]
    public async Task Get_config_exposes_table_view_sort_mode_default_TableOrder()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);

        using var response = await host.Client.GetAsync($"/api/Terminal/{aUid}/Config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Contains("\"TableView_SortMode\":\"TableOrder\"", raw, StringComparison.Ordinal);

        var typed = KdsApiTestHost.Parse<TerminalConfigResponse>(raw);
        Assert.Equal("TableOrder", typed.TableView_SortMode);
        Assert.Equal(aConfigVersion, typed.ConfigVersion);

        await using var db = host.CreateDbContext();
        var seeds = await db.TerminalConfigs.AsNoTracking().ToListAsync();
        Assert.All(seeds, row => Assert.Equal("TableOrder", row.TableView_SortMode));
    }

    [Fact]
    public async Task Screen_put_sort_mode_persists_pushes_to_own_group_only_and_is_idempotent()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        var (bUid, bConfigVersion) = await ResolveTerminalAsync(host, ExpoScreenCode);
        using var screen = host.CreateAnonymousClient();

        await using var clientA = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, aUid);
        await using var clientB = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, bUid);
        await Task.Delay(300);

        var (status, body) = await PutScreenJsonAsync(screen, aUid, """{"TableView_SortMode":"WaitDuration"}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<TerminalConfigResponse>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal(aUid, written.TerminalId);
        Assert.Equal("WaitDuration", written.TableView_SortMode);
        Assert.Equal(aConfigVersion + 1, written.ConfigVersion);

        // 只有本终端组收到 ConfigChanged，载荷带新排序模式（PascalCase）
        var frame = await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var document = JsonDocument.Parse(frame!);
        Assert.Equal("ConfigChanged", document.RootElement.GetProperty("target").GetString());
        var payload = document.RootElement.GetProperty("arguments")[0];
        Assert.Equal(aUid, payload.GetProperty("TerminalId").GetGuid());
        Assert.Equal(aConfigVersion + 1, payload.GetProperty("ConfigVersion").GetInt32());
        Assert.Equal("WaitDuration", payload.GetProperty("TableView_SortMode").GetString());
        Assert.Null(await clientB.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        // 落库：UpdatedBy=Terminal；另一屏不受影响
        await using (var db = host.CreateDbContext())
        {
            var rowA = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == aUid);
            var rowB = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == bUid);
            Assert.Equal("WaitDuration", rowA.TableView_SortMode);
            Assert.Equal(aConfigVersion + 1, rowA.ConfigVersion);
            Assert.Equal("Terminal", rowA.UpdatedBy);
            Assert.Equal("TableOrder", rowB.TableView_SortMode);
            Assert.Equal(bConfigVersion, rowB.ConfigVersion);
        }

        // 读端点回读同一值（刷新后保持）
        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{aUid}/Config");
        Assert.Equal("WaitDuration", config.TableView_SortMode);

        // 同值再 PUT：200；ConfigVersion 不变；不重载投影；不推送
        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var revisionAfterFirst = snapshot.Revision;
        var (secondStatus, secondBody) = await PutScreenJsonAsync(screen, aUid, """{"TableView_SortMode":"WaitDuration"}""");
        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var second = KdsApiTestHost.Parse<TerminalConfigResponse>(secondBody);
        Assert.Equal("WaitDuration", second.TableView_SortMode);
        Assert.Equal(aConfigVersion + 1, second.ConfigVersion);
        Assert.Equal(revisionAfterFirst, snapshot.Revision);
        Assert.Null(await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        // 可切回 TableOrder（大小写不敏感、去空白归一）
        var (backStatus, backBody) = await PutScreenJsonAsync(screen, aUid, """{"TableView_SortMode":"  tableorder "}""");
        Assert.Equal(HttpStatusCode.OK, backStatus);
        var back = KdsApiTestHost.Parse<TerminalConfigResponse>(backBody);
        Assert.Equal("TableOrder", back.TableView_SortMode);
        Assert.Equal(aConfigVersion + 2, back.ConfigVersion);
    }

    [Fact]
    public async Task Screen_put_sort_mode_validates_body_device_key_and_terminal_state()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        using var screen = host.CreateAnonymousClient();

        // 字段缺失 / null / 空白 → SortModeRequired
        foreach (var payload in new[] { "{}", """{"TableView_SortMode":null}""", """{"TableView_SortMode":"   "}""" })
        {
            var (status, body) = await PutScreenJsonAsync(screen, aUid, payload);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("SortModeRequired", error.Reason);
        }

        // 非法取值 → SortModeInvalid
        foreach (var payload in new[] { """{"TableView_SortMode":"ByTableNo"}""", """{"TableView_SortMode":"0"}""" })
        {
            var (status, body) = await PutScreenJsonAsync(screen, aUid, payload);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("SortModeInvalid", error.Reason);
        }

        // 以上失败都不落库
        var unchanged = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{aUid}/Config");
        Assert.Equal("TableOrder", unchanged.TableView_SortMode);
        Assert.Equal(aConfigVersion, unchanged.ConfigVersion);

        // 配置了 DeviceKey：缺失 / 错值 → 401 DeviceKeyMismatch；正确头 → 200
        await SetDeviceKeyAndReloadAsync(host, aUid, "k3y");
        var (noKeyStatus, noKeyBody) = await PutScreenJsonAsync(screen, aUid, """{"TableView_SortMode":"WaitDuration"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, noKeyStatus);
        Assert.Equal("DeviceKeyMismatch", KdsApiTestHost.Parse<ApiError>(noKeyBody).Reason);

        var (okStatus, okBody) = await PutScreenJsonAsync(screen, aUid, """{"TableView_SortMode":"WaitDuration"}""", "k3y");
        Assert.Equal(HttpStatusCode.OK, okStatus);
        Assert.Equal("WaitDuration", KdsApiTestHost.Parse<TerminalConfigResponse>(okBody).TableView_SortMode);

        // 未知终端 → 401 TerminalNotFound
        var unknown = Guid.NewGuid();
        var (unknownStatus, unknownBody) = await PutScreenJsonAsync(screen, unknown, """{"TableView_SortMode":"WaitDuration"}""");
        Assert.Equal(HttpStatusCode.Unauthorized, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("UNAUTHORIZED", unknownError.ErrorCode);
        Assert.Equal("TerminalNotFound", unknownError.Reason);

        // 停用终端 → 403 TERMINAL_DISABLED（即使 deviceKey 正确）
        using (var disable = await host.Client.DeleteAsync($"/api/Admin/terminals/{aUid}"))
        {
            Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        }

        var (disabledStatus, disabledBody) = await PutScreenJsonAsync(screen, aUid, """{"TableView_SortMode":"TableOrder"}""", "k3y");
        Assert.Equal(HttpStatusCode.Forbidden, disabledStatus);
        Assert.Equal("TERMINAL_DISABLED", KdsApiTestHost.Parse<ApiError>(disabledBody).ErrorCode);
    }

    [Fact]
    public async Task Full_terminal_put_keeps_screen_written_sort_mode()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var (aUid, aConfigVersion) = await ResolveTerminalAsync(host, PrepScreenCode);
        using var screen = host.CreateAnonymousClient();

        var (screenStatus, _) = await PutScreenJsonAsync(
            screen,
            aUid,
            """{"TableView_SortMode":"WaitDuration","ItemView_SortMode":"DishName"}""");
        Assert.Equal(HttpStatusCode.OK, screenStatus);

        using var content = new StringContent(
            $$"""
            {
              "TerminalCode": "{{PrepScreenCode}}",
              "TerminalName": "切配屏1-改名",
              "TerminalType": "Station",
              "Role": "Prep",
              "VisibleStages": ["Prep"],
              "EnableOperate": true,
              "IsEnabled": true
            }
            """,
            Encoding.UTF8,
            "application/json");
        using var response = await host.Client.PutAsync($"/api/Admin/terminals/{aUid}", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var config = await host.GetAsync<TerminalConfigResponse>($"/api/Terminal/{aUid}/Config");
        Assert.Equal("WaitDuration", config.TableView_SortMode);
        Assert.Equal("DishName", config.ItemView_SortMode);
        Assert.Equal(aConfigVersion + 2, config.ConfigVersion);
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
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, body);
    }

    private static async Task SetDeviceKeyAndReloadAsync(KdsApiTestHost host, Guid terminalId, string? deviceKey)
    {
        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == terminalId);
            row.DeviceKey = deviceKey;
            await db.SaveChangesAsync();
        }

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var journal = host.Services.GetRequiredService<RevisionJournal>();
        await using (var db = host.CreateDbContext())
        {
            var data = await SnapshotLoader.LoadAsync(db, DateTimeOffset.Now);
            snapshot.Load(data);
            journal.Reset(snapshot.Revision);
        }
    }
}
