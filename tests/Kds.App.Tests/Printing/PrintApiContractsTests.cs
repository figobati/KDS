namespace Kds.App.Tests.Printing;

using System.Net;
using System.Net.Http;
using Kds.App.Core;
using Kds.App.Printing;
using Xunit;

/// <summary>执行器配置解析 + API 客户端头/URL 契约（设计 §4.9 / §8.2 T14 / T15）。</summary>
public sealed class PrintApiContractsTests
{
    private const string TerminalId = "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a";
    private const string CliTerminalId = "3cc4e7cb-dc62-5a7b-80ee-d6242bca3f9b";

    // T14：FromProfile —— TerminalId 空/空白 → null；--terminal 覆盖 profile；DeviceKey 解不了 → ""；ServerBaseUrl 归一化
    [Fact]
    public void T14_FromProfile_ReturnsNullWithoutTerminalAndHonorsOverrides()
    {
        Assert.Null(PrintExecutorOptions.FromProfile(new ScreenProfile { Profile = "screen-1" }, null, null));
        Assert.Null(PrintExecutorOptions.FromProfile(new ScreenProfile { Profile = "screen-1", TerminalId = "   " }, null, null));
        Assert.Null(PrintExecutorOptions.FromProfile(new ScreenProfile { Profile = "screen-1", TerminalId = null }, null, null));
        Assert.Null(PrintExecutorOptions.FromProfile(null, "http://localhost:5000", null));

        var profile = new ScreenProfile
        {
            Profile = "screen-1",
            ServerBaseUrl = "http://localhost:5000",
            TerminalId = TerminalId,
        };

        var direct = PrintExecutorOptions.FromProfile(profile, null, null);
        Assert.NotNull(direct);
        Assert.Equal("http://localhost:5000", direct.ServerBaseUrl);
        Assert.Equal(TerminalId, direct.TerminalId);
        Assert.Equal(string.Empty, direct.DeviceKey);
        Assert.Equal(1500, direct.PollIdleMs);

        // --server / --terminal 覆盖 profile，且地址归一化（scheme/host 小写、去默认端口、去尾斜杠）
        var overridden = PrintExecutorOptions.FromProfile(profile, "HTTP://LocalHost:5099/", Guid.Parse(CliTerminalId));
        Assert.NotNull(overridden);
        Assert.Equal("http://localhost:5099", overridden.ServerBaseUrl);
        Assert.Equal(CliTerminalId, overridden.TerminalId);

        // profile 无 TerminalId 但 CLI 指定 → 启动
        var cliOnly = PrintExecutorOptions.FromProfile(new ScreenProfile { Profile = "screen-1" }, null, Guid.Parse(CliTerminalId));
        Assert.NotNull(cliOnly);
        Assert.Equal(CliTerminalId, cliOnly.TerminalId);
        Assert.Equal(ProfileRules.DefaultServerBaseUrl, cliOnly.ServerBaseUrl);

        // DeviceKeyProtected 解不了 → DeviceKey=""（不抛）
        var broken = PrintExecutorOptions.FromProfile(
            new ScreenProfile { Profile = "screen-1", TerminalId = TerminalId, DeviceKeyProtected = "not base64 !!" },
            null,
            null);
        Assert.NotNull(broken);
        Assert.Equal(string.Empty, broken.DeviceKey);

        // DeviceKeyProtected 可解 → 明文
        var good = PrintExecutorOptions.FromProfile(
            new ScreenProfile
            {
                Profile = "screen-1",
                TerminalId = TerminalId,
                DeviceKeyProtected = DeviceKeyProtection.Protect("device-secret"),
            },
            null,
            null);
        Assert.NotNull(good);
        Assert.Equal("device-secret", good.DeviceKey);
    }

    // T15：有 deviceKey 才带 X-Kds-DeviceKey 头，URL 不含 deviceKey=；E2 URL 自拼（忽略 PayloadPath）
    [Fact]
    public async Task T15_DeviceKeyHeaderAndSelfBuiltUrls()
    {
        var terminalId = Guid.Parse(TerminalId);
        var jobId = PrintWire.JobId;
        var handler = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.OK, PrintWire.EmptyClaim())
            .StepJson(HttpStatusCode.OK, PrintWire.Payload())
            .StepJson(HttpStatusCode.OK, PrintWire.ResultOk());

        var client = new PrintApiClient(new HttpClient(handler), "http://localhost:5000/", "secret-key");
        var claim = await client.ClaimAsync(terminalId, 1);
        Assert.True(claim.IsSuccess);
        var payload = await client.GetPayloadAsync(jobId, terminalId);
        Assert.True(payload.IsSuccess);
        var result = await client.SubmitResultAsync(
            jobId,
            new PrintResultRequest { TerminalId = TerminalId, Success = true, ElapsedMs = 12 });
        Assert.True(result.IsSuccess);

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal($"http://localhost:5000/api/Print/Jobs?terminalId={TerminalId}&max=1", handler.Requests[0].Url);
        Assert.Equal(
            $"http://localhost:5000/api/Print/Jobs/{jobId:D}/Payload?terminalId={TerminalId}",
            handler.Requests[1].Url);
        Assert.Equal($"http://localhost:5000/api/Print/Jobs/{jobId:D}/Result", handler.Requests[2].Url);

        Assert.All(handler.Requests, r => Assert.Equal("secret-key", r.Headers["X-Kds-DeviceKey"]));
        Assert.All(handler.Requests, r => Assert.DoesNotContain("deviceKey=", r.Url));

        // 无 deviceKey → 不带该头，URL 同样不含 deviceKey=
        var handler2 = new FakePrintApiHandler().StepJson(HttpStatusCode.OK, PrintWire.EmptyClaim());
        var clientNoKey = new PrintApiClient(new HttpClient(handler2), "http://localhost:5000", string.Empty);
        var claim2 = await clientNoKey.ClaimAsync(terminalId, 1);
        Assert.True(claim2.IsSuccess);
        Assert.False(handler2.Requests[0].Headers.ContainsKey("X-Kds-DeviceKey"));
        Assert.DoesNotContain("deviceKey=", handler2.Requests[0].Url);

        // 错误响应：ErrorCode / Reason 正常回传，不抛
        var handler3 = new FakePrintApiHandler()
            .StepJson(HttpStatusCode.Forbidden, PrintWire.ErrorBody("TERMINAL_NOT_ALLOWED", "EnablePrintDisabled"));
        var client3 = new PrintApiClient(new HttpClient(handler3), "http://localhost:5000", string.Empty);
        var denied = await client3.ClaimAsync(terminalId, 1);
        Assert.False(denied.IsSuccess);
        Assert.Equal(403, denied.HttpStatus);
        Assert.Equal("TERMINAL_NOT_ALLOWED", denied.ErrorCode);
        Assert.Equal("EnablePrintDisabled", denied.Reason);
    }
}
