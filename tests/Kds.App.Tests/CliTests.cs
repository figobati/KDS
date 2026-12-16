using Kds.App.Core;
using Xunit;

namespace Kds.App.Tests;

/// <summary>命令行契约（设计 §3.3）：三模式、缺省值、非法参数。</summary>
public sealed class CliTests
{
    [Fact]
    public void Cli_ParsesModesAndDefaults()
    {
        // 空参数：screen + screen-1，其它缺省
        var defaults = CliParser.Parse(Array.Empty<string>());
        Assert.True(defaults.IsValid);
        Assert.Equal(AppMode.Screen, defaults.Options!.Mode);
        Assert.Equal("screen-1", defaults.Options.EffectiveProfile);
        Assert.Null(defaults.Options.Server);
        Assert.Null(defaults.Options.Monitor);
        Assert.Null(defaults.Options.Terminal);
        Assert.False(defaults.Options.Windowed);
        Assert.False(defaults.Options.Devtools);

        // screen 全参数
        var terminalGuid = Guid.Parse("2cc4e7cb-dc62-5a7b-80ee-d6242bca3f9a");
        var screen = CliParser.Parse(new[]
        {
            "--mode", "screen", "--profile", "screen-2", "--monitor", "2",
            "--server", "HTTP://LocalHost:5080/", "--terminal", terminalGuid.ToString("D"),
            "--windowed", "--devtools",
        });
        Assert.True(screen.IsValid, screen.Error);
        Assert.Equal(AppMode.Screen, screen.Options!.Mode);
        Assert.Equal("screen-2", screen.Options.EffectiveProfile);
        Assert.Equal("2", screen.Options.Monitor);
        Assert.Equal("http://localhost:5080", screen.Options.Server);
        Assert.Equal(terminalGuid, screen.Options.Terminal);
        Assert.True(screen.Options.Windowed);
        Assert.True(screen.Options.Devtools);

        // 设备名形式的 --monitor
        var deviceMonitor = CliParser.Parse(new[] { "--monitor", @"\\.\DISPLAY2" });
        Assert.True(deviceMonitor.IsValid, deviceMonitor.Error);
        Assert.Equal(@"\\.\DISPLAY2", deviceMonitor.Options!.Monitor);

        // admin：缺省不取 screen-1；--server 规范化
        var admin = CliParser.Parse(new[] { "--mode", "admin", "--server", "http://localhost:5000/" });
        Assert.True(admin.IsValid, admin.Error);
        Assert.Equal(AppMode.Admin, admin.Options!.Mode);
        Assert.Null(admin.Options.EffectiveProfile);
        Assert.Equal("http://localhost:5000", admin.Options.Server);

        // setup：可带 --profile 预填
        var setup = CliParser.Parse(new[] { "--mode=setup", "--profile", "screen-3" });
        Assert.True(setup.IsValid, setup.Error);
        Assert.Equal(AppMode.Setup, setup.Options!.Mode);
        Assert.Equal("screen-3", setup.Options.EffectiveProfile);

        // --key=value 形式
        var inline = CliParser.Parse(new[] { "--mode=admin", "--server=https://kds.example.com:8443" });
        Assert.True(inline.IsValid, inline.Error);
        Assert.Equal(AppMode.Admin, inline.Options!.Mode);
        Assert.Equal("https://kds.example.com:8443", inline.Options.Server);
    }

    [Fact]
    public void Cli_RejectsInvalidArguments()
    {
        Assert.False(CliParser.Parse(new[] { "--mode", "kiosk" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--mode" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--profile", "Screen-1" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--profile", "-abc" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--profile", "a234567890123456789012345678901234" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--monitor", "0" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--monitor", "first" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--monitor", @"\\.\DISPLAYX" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--server", "localhost:5000" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--server", "http://localhost:5000/app" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--terminal", "not-a-guid" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--bogus" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "positional" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--windowed=1" }).IsValid);

        // 仅 screen 支持的参数在 admin/setup 下拒绝
        Assert.False(CliParser.Parse(new[] { "--mode", "admin", "--windowed" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--mode", "admin", "--monitor", "1" }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--mode", "setup", "--terminal", Guid.NewGuid().ToString("D") }).IsValid);

        // profile 名长度上限 32
        Assert.True(CliParser.Parse(new[] { "--profile", new string('a', 32) }).IsValid);
        Assert.False(CliParser.Parse(new[] { "--profile", new string('a', 33) }).IsValid);
    }
}
