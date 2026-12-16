using Kds.App.Core;
using Xunit;

namespace Kds.App.Tests;

/// <summary>ServerBaseUrl 规范化与拒绝口径（设计 §3.5 / E24）以及同源导航守卫。</summary>
public sealed class ServerUrlTests
{
    [Fact]
    public void ServerUrl_NormalizationAndRejection()
    {
        // 允许：末尾单个斜杠去掉；scheme/host 小写
        Assert.True(ServerUrl.TryNormalize("http://localhost:5000/", out var normalized, out _));
        Assert.Equal("http://localhost:5000", normalized);

        Assert.True(ServerUrl.TryNormalize("HTTP://LocalHost:5000", out normalized, out _));
        Assert.Equal("http://localhost:5000", normalized);

        Assert.True(ServerUrl.TryNormalize("https://kds.example.com:8443", out normalized, out _));
        Assert.Equal("https://kds.example.com:8443", normalized);

        // 拒绝：无协议 / 非 http(s) / 带路径 / 带 query / 带 fragment / 带凭据 / 空
        Assert.False(ServerUrl.TryNormalize("localhost:5000", out _, out _));
        Assert.False(ServerUrl.TryNormalize("ftp://localhost:5000", out _, out _));
        Assert.False(ServerUrl.TryNormalize("http://localhost:5000/app.html", out _, out _));
        Assert.False(ServerUrl.TryNormalize("http://localhost:5000//", out _, out _));
        Assert.False(ServerUrl.TryNormalize("http://localhost:5000/?a=1", out _, out _));
        Assert.False(ServerUrl.TryNormalize("http://localhost:5000/#x", out _, out _));
        Assert.False(ServerUrl.TryNormalize("http://user:pass@localhost:5000", out _, out _));
        Assert.False(ServerUrl.TryNormalize("http://", out _, out _));
        Assert.False(ServerUrl.TryNormalize("", out _, out _));
        Assert.False(ServerUrl.TryNormalize(null, out _, out _));
        Assert.False(ServerUrl.TryNormalize("http://local host:5000", out _, out _));

        // 同源守卫：同 scheme+host+port 放行；换端口/换 scheme/外域/非 http 拒绝；about:blank 放行
        Assert.True(ServerUrl.IsAllowedNavigation("http://localhost:5000", "http://localhost:5000/app.html?terminal=x"));
        Assert.True(ServerUrl.IsAllowedNavigation("http://localhost:5000", "about:blank"));
        Assert.False(ServerUrl.IsAllowedNavigation("http://localhost:5000", "http://localhost:5001/app.html"));
        Assert.False(ServerUrl.IsAllowedNavigation("http://localhost:5000", "https://localhost:5000/app.html"));
        Assert.False(ServerUrl.IsAllowedNavigation("http://localhost:5000", "http://evil.example.com/app.html"));
        Assert.False(ServerUrl.IsAllowedNavigation("http://localhost:5000", "javascript:alert(1)"));
        Assert.False(ServerUrl.IsAllowedNavigation("http://localhost:5000", ""));
        Assert.False(ServerUrl.IsAllowedNavigation("http://localhost:5000", null));
    }
}
