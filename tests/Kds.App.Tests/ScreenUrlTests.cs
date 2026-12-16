using Kds.App.Core;
using Xunit;

namespace Kds.App.Tests;

/// <summary>壳 ↔ 页面 URL 契约（设计 §3.5）：参数顺序、转义、不打 deviceKey 明文、不传 api。</summary>
public sealed class ScreenUrlTests
{
    [Fact]
    public void ScreenUrl_BuildsEncodedQueryWithoutDeviceKeyLeak()
    {
        const string terminal = "2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a";
        const string deviceKey = "a&b=c+d/e";
        const string operatorName = "张三 & 操作员";

        var url = ScreenUrl.BuildScreenUrl("http://localhost:5000", terminal, deviceKey, operatorName, 3000);

        // 路径 + 参数顺序固定：terminal、deviceKey、operator、poll
        Assert.StartsWith("http://localhost:5000/app.html?", url);
        var terminalIdx = url.IndexOf("terminal=", StringComparison.Ordinal);
        var deviceKeyIdx = url.IndexOf("deviceKey=", StringComparison.Ordinal);
        var operatorIdx = url.IndexOf("operator=", StringComparison.Ordinal);
        var pollIdx = url.IndexOf("poll=", StringComparison.Ordinal);
        Assert.True(terminalIdx > 0 && terminalIdx < deviceKeyIdx && deviceKeyIdx < operatorIdx && operatorIdx < pollIdx, url);

        // 全部 Uri.EscapeDataString 转义
        Assert.Contains("terminal=" + Uri.EscapeDataString(terminal), url);
        Assert.Contains("deviceKey=" + Uri.EscapeDataString(deviceKey), url);
        Assert.Contains("operator=" + Uri.EscapeDataString(operatorName), url);
        Assert.EndsWith("&poll=3000", url);
        Assert.DoesNotContain("a&b=c+d/e", url);

        // 不传 api
        Assert.DoesNotContain("api=", url, StringComparison.OrdinalIgnoreCase);

        // 空参数不拼接
        var bare = ScreenUrl.BuildScreenUrl("http://localhost:5000/", null, "", "  ", null);
        Assert.Equal("http://localhost:5000/app.html", bare);

        // poll 夹取 1500..60000
        Assert.Equal(1500, ScreenUrl.ClampPoll(100));
        Assert.Equal(60000, ScreenUrl.ClampPoll(999999));
        Assert.Equal(2500, ScreenUrl.ClampPoll(2500));
        Assert.Contains("&poll=1500", ScreenUrl.BuildScreenUrl("http://localhost:5000", "t", null, null, 100));
        Assert.Contains("&poll=60000", ScreenUrl.BuildScreenUrl("http://localhost:5000", "t", null, null, 999999));
        Assert.DoesNotContain("poll=", ScreenUrl.BuildScreenUrl("http://localhost:5000", "t", null, null, null));

        // admin：不带参数
        Assert.Equal("http://localhost:5000/admin.html", ScreenUrl.BuildAdminUrl("http://localhost:5000/"));
        Assert.Equal("http://localhost:5000/app.html", ScreenUrl.BuildScreenProbeUrl("http://localhost:5000"));

        // 脱敏：deviceKey 值打码 ***，其它参数保留
        var redacted = ScreenUrl.Redact(url);
        Assert.Contains("deviceKey=***", redacted);
        Assert.DoesNotContain(Uri.EscapeDataString(deviceKey), redacted);
        Assert.DoesNotContain("a%26b", redacted);
        Assert.Contains("terminal=" + Uri.EscapeDataString(terminal), redacted);
        Assert.Contains("operator=" + Uri.EscapeDataString(operatorName), redacted);
        Assert.Contains("poll=3000", redacted);

        var redactedMiddle = ScreenUrl.Redact("http://localhost:5000/app.html?deviceKey=secret&poll=3000");
        Assert.Equal("http://localhost:5000/app.html?deviceKey=***&poll=3000", redactedMiddle);
        Assert.Equal("http://localhost:5000/app.html", ScreenUrl.Redact("http://localhost:5000/app.html"));
        Assert.Equal(string.Empty, ScreenUrl.Redact(null));

        // 探活重试节奏：1s × 10 后 3s
        Assert.Equal(TimeSpan.FromSeconds(1), WaitSchedule.DelayAfterFailure(1));
        Assert.Equal(TimeSpan.FromSeconds(1), WaitSchedule.DelayAfterFailure(10));
        Assert.Equal(TimeSpan.FromSeconds(3), WaitSchedule.DelayAfterFailure(11));
        Assert.Equal(TimeSpan.FromSeconds(3), WaitSchedule.DelayAfterFailure(100));

        // ProcessFailed 退避：60s 内 >3 次 → 5s，否则 1s
        var backoff = new ProcessFailureBackoff();
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromSeconds(1), backoff.RegisterFailure(t0));
        Assert.Equal(TimeSpan.FromSeconds(1), backoff.RegisterFailure(t0.AddSeconds(1)));
        Assert.Equal(TimeSpan.FromSeconds(1), backoff.RegisterFailure(t0.AddSeconds(2)));
        Assert.Equal(TimeSpan.FromSeconds(5), backoff.RegisterFailure(t0.AddSeconds(3)));
        Assert.Equal(TimeSpan.FromSeconds(1), backoff.RegisterFailure(t0.AddSeconds(120)));
    }
}
