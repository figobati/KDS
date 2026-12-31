namespace Kds.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Kds.Api.Auth;
using Kds.Api.Contracts;
using Kds.Api.Snapshot;
using Kds.Core.Reference;
using Kds.Infrastructure.Persistence;
using Kds.Infrastructure.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// 本地打印（TerminalDirect）-卡1：终端打印窄写端点 <c>PUT /api/Admin/terminals/{uid}/Print</c>
/// （设计 <c>docs/Design/terminal-direct-printing.md</c> §5.2 / §5.3 / §8.1）：
/// 写 3 列 + <c>ConfigVersion + 1</c>、同值幂等不写库不推送、校验顺序与错误 Reason、
/// 省略可选字段保持原值、权限 / CSRF / 会话门禁、<c>GET /api/Admin/terminals</c> 回显 3 字段、
/// PUT 后 E1 能领到任务、整块保存与终端 <c>GET Config</c> 不带这 3 个字段。
/// </summary>
public sealed class TerminalPrintSwitchTests
{
    private const string PrepScreenCode = "SCR-PREP-01";
    private const string ExpoScreenCode = "SCR-EXPO-01";
    private const string Password = "Passw0rd!2026";

    private static readonly Guid PrepId = SeedIdentifiers.TerminalConfig(PrepScreenCode);
    private static readonly Guid ExpoId = SeedIdentifiers.TerminalConfig(ExpoScreenCode);

    // ── PUT 成功：写 3 列 + ConfigVersion+1 + 返回 DTO 含新值 + 只推该终端组 ──────────────────────────

    [Fact]
    public async Task Put_terminal_print_writes_three_columns_bumps_config_version_and_returns_dto()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var expoVersion = await ConfigVersionAsync(host, ExpoId);
        var prepVersion = await ConfigVersionAsync(host, PrepId);
        var auditBefore = await CountBusinessOperationLogsAsync(host);

        await using var clientB = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await using var clientA = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, PrepId);
        await Task.Delay(300);

        var (status, body) = await PutJsonAsync(
            host,
            PrintPath(ExpoId),
            """{"EnablePrint":true,"EnableReprint":true,"PrintPriority":10}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.Equal("OK", written.ErrorCode);
        Assert.Equal(ExpoId, written.Item.Uid);
        Assert.True(written.Item.EnablePrint);
        Assert.True(written.Item.EnableReprint);
        Assert.Equal(10, written.Item.PrintPriority);
        Assert.Equal(expoVersion + 1, written.Item.ConfigVersion);

        // 只推 B 组（本终端）；不推其它屏
        var frame = await clientB.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(20));
        Assert.NotNull(frame);
        using var doc = JsonDocument.Parse(frame!);
        var payload = doc.RootElement.GetProperty("arguments")[0];
        Assert.Equal(ExpoId, payload.GetProperty("TerminalId").GetGuid());
        Assert.Equal(expoVersion + 1, payload.GetProperty("ConfigVersion").GetInt32());
        Assert.Null(await clientA.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        // 库：3 列 + ConfigVersion +1 + UpdatedBy=Admin + 时间秒级；另一屏不动
        await using (var db = host.CreateDbContext())
        {
            var rowB = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
            Assert.True(rowB.EnablePrint);
            Assert.True(rowB.EnableReprint);
            Assert.Equal(10, rowB.PrintPriority);
            Assert.Equal(expoVersion + 1, rowB.ConfigVersion);
            Assert.Equal("Admin", rowB.UpdatedBy);
            Assert.Equal(TimeSpan.Zero, TimeSpan.FromTicks(rowB.UpdatedAt.Ticks % TimeSpan.TicksPerSecond));

            var rowA = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == PrepId);
            Assert.False(rowA.EnablePrint);
            Assert.False(rowA.EnableReprint);
            Assert.Equal(0, rowA.PrintPriority);
            Assert.Equal(prepVersion, rowA.ConfigVersion);
        }

        // 不写 OperationLog（窄写不审计）
        Assert.Equal(auditBefore, await CountBusinessOperationLogsAsync(host));

        // 管理端列表同构回显
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var itemB = terminals.Items.Single(x => x.Uid == ExpoId);
        Assert.True(itemB.EnablePrint);
        Assert.True(itemB.EnableReprint);
        Assert.Equal(10, itemB.PrintPriority);
        Assert.Equal(expoVersion + 1, itemB.ConfigVersion);
    }

    // ── 同值幂等：不写库、不递增 ConfigVersion、不重载投影、不推送 ───────────────────────────────────

    [Fact]
    public async Task Put_terminal_print_same_values_is_idempotent_and_does_not_write_or_push()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var expoVersion = await ConfigVersionAsync(host, ExpoId);

        var (firstStatus, firstBody) = await PutJsonAsync(
            host,
            PrintPath(ExpoId),
            """{"EnablePrint":true,"EnableReprint":true,"PrintPriority":7}""");
        Assert.Equal(HttpStatusCode.OK, firstStatus);
        var first = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(firstBody);
        Assert.Equal(expoVersion + 1, first.Item.ConfigVersion);

        var snapshot = host.Services.GetRequiredService<MasterSnapshot>();
        var revisionAfterFirst = snapshot.Revision;
        DateTimeOffset updatedAtAfterFirst;
        await using (var db = host.CreateDbContext())
        {
            updatedAtAfterFirst = (await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId)).UpdatedAt;
        }

        await using var client = await SignalRWebSocketClient.ConnectAsync(host.Client.BaseAddress!, ExpoId);
        await Task.Delay(300);

        var (secondStatus, secondBody) = await PutJsonAsync(
            host,
            PrintPath(ExpoId),
            """{"EnablePrint":true,"EnableReprint":true,"PrintPriority":7}""");

        Assert.Equal(HttpStatusCode.OK, secondStatus);
        var second = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(secondBody);
        Assert.Equal("OK", second.ErrorCode);
        Assert.True(second.Item.EnablePrint);
        Assert.True(second.Item.EnableReprint);
        Assert.Equal(7, second.Item.PrintPriority);
        Assert.Equal(expoVersion + 1, second.Item.ConfigVersion);

        // 不重载投影、不推送
        Assert.Equal(revisionAfterFirst, snapshot.Revision);
        Assert.Null(await client.WaitForInvocationAsync("ConfigChanged", TimeSpan.FromSeconds(2)));

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
            Assert.Equal(expoVersion + 1, row.ConfigVersion);
            Assert.Equal(updatedAtAfterFirst, row.UpdatedAt);
        }
    }

    // ── 校验：缺 EnablePrint / 越界 / 终端不存在或软删 ─────────────────────────────────────────────

    [Fact]
    public async Task Put_terminal_print_missing_enable_print_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var expoVersion = await ConfigVersionAsync(host, ExpoId);

        foreach (var payload in new[] { "{}", """{"EnablePrint":null}""", """{"EnableReprint":true,"PrintPriority":5}""" })
        {
            var (status, body) = await PutJsonAsync(host, PrintPath(ExpoId), payload);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            var error = KdsApiTestHost.Parse<ApiError>(body);
            Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
            Assert.Equal("EnablePrintRequired", error.Reason);
        }

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
        Assert.False(row.EnablePrint);
        Assert.False(row.EnableReprint);
        Assert.Equal(0, row.PrintPriority);
        Assert.Equal(expoVersion, row.ConfigVersion);
    }

    [Theory]
    [InlineData(101)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public async Task Put_terminal_print_priority_out_of_range_is_validation_failed(int priority)
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var expoVersion = await ConfigVersionAsync(host, ExpoId);

        var (status, body) = await PutJsonAsync(
            host,
            PrintPath(ExpoId),
            $$"""{"EnablePrint":true,"PrintPriority":{{priority}}}""");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("PrintPriorityOutOfRange", error.Reason);

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
        Assert.False(row.EnablePrint);
        Assert.Equal(expoVersion, row.ConfigVersion);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task Put_terminal_print_accepts_priority_bounds(int priority)
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var (status, body) = await PutJsonAsync(
            host,
            PrintPath(ExpoId),
            $$"""{"EnablePrint":true,"PrintPriority":{{priority}}}""");

        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.Equal(priority, written.Item.PrintPriority);
    }

    [Fact]
    public async Task Put_terminal_print_unknown_or_soft_deleted_terminal_is_validation_failed()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var unknown = Guid.NewGuid();

        var (unknownStatus, unknownBody) = await PutJsonAsync(
            host,
            PrintPath(unknown),
            """{"EnablePrint":true}""");
        Assert.Equal(HttpStatusCode.BadRequest, unknownStatus);
        var unknownError = KdsApiTestHost.Parse<ApiError>(unknownBody);
        Assert.Equal("VALIDATION_FAILED", unknownError.ErrorCode);
        Assert.Equal($"TerminalNotFound:{unknown:D}", unknownError.Reason);

        await using (var db = host.CreateDbContext())
        {
            var row = await db.TerminalConfigs.SingleAsync(x => x.Uid == ExpoId);
            row.IsDeleted = true;
            await db.SaveChangesAsync();
        }

        var (deletedStatus, deletedBody) = await PutJsonAsync(
            host,
            PrintPath(ExpoId),
            """{"EnablePrint":true}""");
        Assert.Equal(HttpStatusCode.BadRequest, deletedStatus);
        var deletedError = KdsApiTestHost.Parse<ApiError>(deletedBody);
        Assert.Equal("VALIDATION_FAILED", deletedError.ErrorCode);
        Assert.Equal($"TerminalNotFound:{ExpoId:D}", deletedError.Reason);
    }

    [Fact]
    public async Task Put_terminal_print_validation_order_enable_print_then_priority_then_not_found()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var unknown = Guid.NewGuid();

        // ① EnablePrint 空先于 ② PrintPriority 越界：两者都错时报 EnablePrintRequired
        var (status, body) = await PutJsonAsync(host, PrintPath(unknown), """{"PrintPriority":101}""");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        var error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("EnablePrintRequired", error.Reason);

        // ② PrintPriority 越界先于 ③ 终端不存在
        (status, body) = await PutJsonAsync(host, PrintPath(unknown), """{"EnablePrint":true,"PrintPriority":101}""");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal("PrintPriorityOutOfRange", error.Reason);

        // ③ 校验都过才查终端存在性
        (status, body) = await PutJsonAsync(host, PrintPath(unknown), """{"EnablePrint":true,"PrintPriority":50}""");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        error = KdsApiTestHost.Parse<ApiError>(body);
        Assert.Equal("VALIDATION_FAILED", error.ErrorCode);
        Assert.Equal($"TerminalNotFound:{unknown:D}", error.Reason);
    }

    // ── 省略可选字段 = 保持原值 ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Put_terminal_print_omitted_optional_fields_keep_existing_values()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var expoVersion = await ConfigVersionAsync(host, ExpoId);

        // 先写满三列
        var (firstStatus, _) = await PutJsonAsync(
            host,
            PrintPath(ExpoId),
            """{"EnablePrint":true,"EnableReprint":true,"PrintPriority":15}""");
        Assert.Equal(HttpStatusCode.OK, firstStatus);

        // 只改 EnablePrint：另外两列保持原值
        var (status, body) = await PutJsonAsync(host, PrintPath(ExpoId), """{"EnablePrint":false}""");
        Assert.Equal(HttpStatusCode.OK, status);
        var written = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(body);
        Assert.False(written.Item.EnablePrint);
        Assert.True(written.Item.EnableReprint);
        Assert.Equal(15, written.Item.PrintPriority);
        Assert.Equal(expoVersion + 2, written.Item.ConfigVersion);

        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
        Assert.False(row.EnablePrint);
        Assert.True(row.EnableReprint);
        Assert.Equal(15, row.PrintPriority);
        Assert.Equal(expoVersion + 2, row.ConfigVersion);
    }

    // ── 权限：无 CONFIG_EDIT → 403；无 CSRF → 403 MissingCsrfHeader；未登录 → 401 ──────────────────

    [Fact]
    public async Task Put_terminal_print_requires_config_edit_csrf_and_session()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        await host.SeedAccountAsync("viewer1", Password, accountType: "Admin", role: "Viewer");
        await host.SeedAccountAsync("owner1", Password, accountType: "Admin", role: "Owner");

        // ① 未登录（带 CSRF）→ 401 AUTH_REQUIRED
        using (var anonymous = host.CreateAnonymousClient())
        {
            anonymous.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
            using var content = new StringContent("""{"EnablePrint":true}""", Encoding.UTF8, "application/json");
            using var response = await anonymous.PutAsync(PrintPath(ExpoId), content);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("AUTH_REQUIRED", error.ErrorCode);
        }

        // ② Viewer 会话 + CSRF → 403 FORBIDDEN MissingPermission:CONFIG_EDIT
        using (var viewer = await LoginAsync(host, "viewer1", Password))
        {
            using var content = new StringContent("""{"EnablePrint":true}""", Encoding.UTF8, "application/json");
            using var response = await viewer.PutAsync(PrintPath(ExpoId), content);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingPermission:CONFIG_EDIT", error.Reason);
        }

        // ③ Owner 会话但无 X-Kds-Request: 1 → 403 FORBIDDEN MissingCsrfHeader
        var ownerToken = await LoginTokenAsync(host, "owner1", Password);
        using (var ownerNoCsrf = host.CreateClientWithSession(ownerToken!, includeCsrfHeader: false))
        {
            using var content = new StringContent("""{"EnablePrint":true}""", Encoding.UTF8, "application/json");
            using var response = await ownerNoCsrf.PutAsync(PrintPath(ExpoId), content);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            var error = KdsApiTestHost.Parse<ApiError>(await response.Content.ReadAsStringAsync());
            Assert.Equal("FORBIDDEN", error.ErrorCode);
            Assert.Equal("MissingCsrfHeader", error.Reason);
        }

        // 三种拒绝都不落库
        await using var db = host.CreateDbContext();
        var row = await db.TerminalConfigs.AsNoTracking().SingleAsync(x => x.Uid == ExpoId);
        Assert.False(row.EnablePrint);
        Assert.Equal(1, row.ConfigVersion);
    }

    // ── GET /api/Admin/terminals 回显 3 字段（默认 false/false/0；改后回显） ────────────────────────

    [Fact]
    public async Task Get_terminals_exposes_print_fields_default_and_after_update()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        var initial = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var initialItem = initial.Items.Single(x => x.Uid == ExpoId);
        Assert.False(initialItem.EnablePrint);
        Assert.False(initialItem.EnableReprint);
        Assert.Equal(0, initialItem.PrintPriority);

        var (status, _) = await PutJsonAsync(
            host,
            PrintPath(ExpoId),
            """{"EnablePrint":true,"EnableReprint":false,"PrintPriority":42}""");
        Assert.Equal(HttpStatusCode.OK, status);

        var after = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        var item = after.Items.Single(x => x.Uid == ExpoId);
        Assert.True(item.EnablePrint);
        Assert.False(item.EnableReprint);
        Assert.Equal(42, item.PrintPriority);
    }

    // ── 窄写联动 E1：EnablePrint=true 后 E1 能领到本终端任务 ─────────────────────────────────────

    [Fact]
    public async Task Put_terminal_print_then_E1_claims_pending_job()
    {
        await using var host = await KdsApiTestHost.StartAsync();
        var terminal = await PrintTestKit.SeedTerminalAsync(host, enablePrint: false);
        var printer = await PrintTestKit.CreateUsbPrinterAsync(host, "本地打印机", terminal.Uid);
        var job = await PrintTestKit.SeedJobAsync(host, printer.Uid, executorTerminalId: terminal.Uid);

        // 开打印前：E1 403 EnablePrintDisabled
        var (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={terminal.Uid}", PrintTestKit.DeviceKey);
        PrintTestKit.AssertError(status, body, HttpStatusCode.Forbidden, "TERMINAL_NOT_ALLOWED", "EnablePrintDisabled");

        // 窄写打开 EnablePrint
        var (putStatus, putBody) = await PutJsonAsync(host, PrintPath(terminal.Uid), """{"EnablePrint":true}""");
        Assert.Equal(HttpStatusCode.OK, putStatus);
        Assert.True(KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(putBody).Item.EnablePrint);

        // E1 立刻能领到本终端通道的那 1 条
        (status, body) = await PrintTestKit.SendDeviceAsync(
            host, HttpMethod.Get, $"/api/Print/Jobs?terminalId={terminal.Uid}&max=1", PrintTestKit.DeviceKey);
        Assert.Equal(HttpStatusCode.OK, status);
        var claimed = KdsApiTestHost.Parse<PrintClaimResponse>(body);
        Assert.Equal("OK", claimed.ErrorCode);
        var claimedJob = Assert.Single(claimed.Jobs);
        Assert.Equal(job.Uid, claimedJob.JobId);
        Assert.Equal(printer.Uid, claimedJob.PrinterId);
    }

    // ── 契约面：整块终端保存不触碰打印三列；终端 GET Config 不带这 3 个字段 ─────────────────────────

    [Fact]
    public async Task Whole_block_terminal_save_and_terminal_config_do_not_carry_print_fields()
    {
        await using var host = await KdsApiTestHost.StartAsync();

        // 先窄写把三列写成非默认值
        var (putStatus, _) = await PutJsonAsync(
            host,
            PrintPath(ExpoId),
            """{"EnablePrint":true,"EnableReprint":true,"PrintPriority":23}""");
        Assert.Equal(HttpStatusCode.OK, putStatus);
        var versionAfterPrint = await ConfigVersionAsync(host, ExpoId);

        // 终端 GET Config 响应体不含这 3 个字段（出站契约零新增）
        using (var response = await host.Client.GetAsync($"/api/Terminal/{ExpoId}/Config"))
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.TryGetProperty("EnablePrint", out _));
            Assert.False(doc.RootElement.TryGetProperty("EnableReprint", out _));
            Assert.False(doc.RootElement.TryGetProperty("PrintPriority", out _));
        }

        // 整块 PUT（AdminTerminalRequest 不含这 3 个字段）→ 三列保持原值（D11）
        var (wholeStatus, wholeBody) = await PrintTestKit.PutAsync(
            host,
            $"/api/Admin/terminals/{ExpoId}",
            new AdminTerminalRequest
            {
                TerminalCode = ExpoScreenCode,
                TerminalName = "出餐屏",
                TerminalType = Kds.Core.Domain.Enums.TerminalType.Station,
                Role = Kds.Core.Domain.Enums.Stage.Expo,
                VisibleStages = new[] { "Expo" },
                EnableOperate = true,
                IsEnabled = true,
            });
        Assert.Equal(HttpStatusCode.OK, wholeStatus);
        var whole = KdsApiTestHost.Parse<AdminWriteResponse<AdminTerminalDto>>(wholeBody);
        Assert.True(whole.Item.EnablePrint);
        Assert.True(whole.Item.EnableReprint);
        Assert.Equal(23, whole.Item.PrintPriority);
        Assert.Equal(versionAfterPrint + 1, whole.Item.ConfigVersion);
    }

    // ── 夹具 ──────────────────────────────────────────────────────────────────────────────────────

    private static string PrintPath(Guid uid) => $"/api/Admin/terminals/{uid:D}/Print";

    private static async Task<int> ConfigVersionAsync(KdsApiTestHost host, Guid terminalId)
    {
        var terminals = await host.GetAsync<AdminListResponse<AdminTerminalDto>>("/api/Admin/terminals");
        return terminals.Items.Single(x => x.Uid == terminalId).ConfigVersion;
    }

    private static async Task<int> CountBusinessOperationLogsAsync(KdsApiTestHost host)
    {
        await using var db = host.CreateDbContext();
        return await db.OperationLogs.AsNoTracking().CountAsync(x => x.Action != "I18nSelfCheck" && x.Action != "RoutingSelfCheck");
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

    private static async Task<HttpClient> LoginAsync(KdsApiTestHost host, string userName, string password)
    {
        var client = host.CreateAnonymousClient();
        client.DefaultRequestHeaders.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using var response = await client.PostAsJsonAsync("/api/Auth/Login", new AuthLoginRequest(userName, password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return client;
    }

    private static async Task<string?> LoginTokenAsync(KdsApiTestHost host, string userName, string password)
    {
        using var client = host.CreateAnonymousClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/Auth/Login")
        {
            Content = JsonContent.Create(new AuthLoginRequest(userName, password)),
        };
        request.Headers.Add(AuthConstants.CsrfHeaderName, AuthConstants.CsrfHeaderValue);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var setCookie = response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault() : null;
        Assert.NotNull(setCookie);
        var first = setCookie!.Split(';')[0].Trim();
        var index = first.IndexOf('=');
        return first[(index + 1)..];
    }
}
