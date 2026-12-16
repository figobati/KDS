using Kds.App.Core;

namespace Kds.App.Views;

/// <summary>作业屏启动参数（由 App 按 CLI + profile 解析后传入）。</summary>
public sealed record ScreenLaunchOptions
{
    /// <summary>profile 名（独立 WebView2 UserDataFolder / 日志标识）。</summary>
    public required string ProfileName { get; init; }

    /// <summary>Master 基地址（已规范化）。</summary>
    public required string ServerBaseUrl { get; init; }

    /// <summary>要加载的 app.html 完整地址（含 query 参数，日志时须脱敏）。</summary>
    public required string TargetUrl { get; init; }

    /// <summary>探活地址（&lt;ServerBaseUrl&gt;/app.html，不带 query）。</summary>
    public required string ProbeUrl { get; init; }

    /// <summary>--monitor 覆盖（已解析）。</summary>
    public MonitorSelection? CliMonitor { get; init; }

    /// <summary>profile 的 MonitorDeviceName。</summary>
    public string? ProfileMonitorDeviceName { get; init; }

    /// <summary>profile 的 MonitorIndex。</summary>
    public int? ProfileMonitorIndex { get; init; }

    /// <summary>是否 kiosk 行为（无边框、吞关闭、Topmost 等）。</summary>
    public bool Kiosk { get; init; } = true;

    /// <summary>是否全屏铺满 rcMonitor（仅 kiosk）。</summary>
    public bool Fullscreen { get; init; } = true;

    /// <summary>是否开启 DevTools 与浏览器加速键。</summary>
    public bool Devtools { get; init; }
}
