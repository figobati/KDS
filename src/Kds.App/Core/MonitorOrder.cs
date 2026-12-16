using System.Globalization;
using System.Text.RegularExpressions;

namespace Kds.App.Core;

/// <summary>显示器描述（rcMonitor 物理像素 + szDevice）。</summary>
/// <param name="DeviceName">形如 <c>\\.\DISPLAY1</c>。</param>
/// <param name="IsPrimary">是否为系统主屏（MONITORINFOF_PRIMARY）。</param>
/// <param name="Left">rcMonitor.left。</param>
/// <param name="Top">rcMonitor.top。</param>
/// <param name="Right">rcMonitor.right。</param>
/// <param name="Bottom">rcMonitor.bottom。</param>
/// <param name="Ordinal">szDevice 序号（\\.\DISPLAYn 的 n）；无数字时取枚举序号。</param>
public sealed record MonitorDescriptor(string DeviceName, bool IsPrimary, int Left, int Top, int Right, int Bottom, int Ordinal)
{
    /// <summary>显示器宽（物理像素）。</summary>
    public int Width => Right - Left;

    /// <summary>显示器高（物理像素）。</summary>
    public int Height => Bottom - Top;
}

/// <summary>--monitor 解析结果。</summary>
public enum MonitorSelectionKind
{
    /// <summary>未指定。</summary>
    None,

    /// <summary>设备名（\\.\DISPLAYn）。</summary>
    DeviceName,

    /// <summary>排序后 1 基序号。</summary>
    Index,
}

/// <summary>选屏目标（设计 §3.4）：设备名或 1 基序号。</summary>
public sealed record MonitorSelection(MonitorSelectionKind Kind, string? DeviceName, int Index)
{
    private static readonly Regex DevicePattern = new(@"^\\\\\.\\DISPLAY\d+\z", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>是否形如 <c>\\.\DISPLAYn</c>（不区分大小写）。</summary>
    public static bool IsDeviceName(string? value) => !string.IsNullOrEmpty(value) && DevicePattern.IsMatch(value.Trim());

    /// <summary>解析 --monitor 取值：null/空白 → None；否则必须为 1 基正整数或 \\.\DISPLAYn。</summary>
    public static bool TryParse(string? raw, out MonitorSelection selection, out string? error)
    {
        selection = new MonitorSelection(MonitorSelectionKind.None, null, 0);
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var text = raw.Trim();

        if (text.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            if (!IsDeviceName(text))
            {
                error = $"--monitor 设备名非法：{raw}（需形如 \\\\.\\DISPLAY1）";
                return false;
            }

            selection = new MonitorSelection(MonitorSelectionKind.DeviceName, text, 0);
            return true;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) && index >= 1)
        {
            selection = new MonitorSelection(MonitorSelectionKind.Index, null, index);
            return true;
        }

        error = $"--monitor 取值非法：{raw}（需 1 基正整数或 \\\\.\\DISPLAYn）";
        return false;
    }
}

/// <summary>选屏解析结果；显式目标不存在时 <see cref="Target"/> 为 null 且 <see cref="IsMissing"/> 为 true（不降级主屏）。</summary>
public sealed record MonitorResolution(MonitorDescriptor? Target, bool IsMissing, string? Requested);

/// <summary>显示器排序、选屏优先级与向导展示文案（设计 §3.4，纯逻辑）。</summary>
public static class MonitorOrder
{
    /// <summary>排序：主屏第 1，其余按 (rcMonitor.left, rcMonitor.top, szDevice ordinal) 升序。</summary>
    public static IReadOnlyList<MonitorDescriptor> Sort(IEnumerable<MonitorDescriptor> monitors)
    {
        return monitors
            .OrderByDescending(m => m.IsPrimary)
            .ThenBy(m => m.Left)
            .ThenBy(m => m.Top)
            .ThenBy(m => m.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 运行时解析优先级：--monitor → profile MonitorDeviceName → profile MonitorIndex → 主屏。
    /// 显式指定但不存在 → IsMissing=true（不静默降级到主屏）。
    /// </summary>
    public static MonitorResolution Resolve(
        IEnumerable<MonitorDescriptor> monitors,
        MonitorSelection? cliOverride,
        string? profileDeviceName,
        int? profileMonitorIndex)
    {
        var sorted = Sort(monitors);

        if (cliOverride is { Kind: MonitorSelectionKind.DeviceName })
        {
            return ResolveByDevice(sorted, cliOverride.DeviceName!);
        }

        if (cliOverride is { Kind: MonitorSelectionKind.Index })
        {
            return ResolveByIndex(sorted, cliOverride.Index);
        }

        if (!string.IsNullOrWhiteSpace(profileDeviceName))
        {
            return ResolveByDevice(sorted, profileDeviceName.Trim());
        }

        if (profileMonitorIndex.HasValue)
        {
            return ResolveByIndex(sorted, profileMonitorIndex.Value);
        }

        var primary = sorted.FirstOrDefault(m => m.IsPrimary) ?? sorted.FirstOrDefault();
        if (primary is null)
        {
            return new MonitorResolution(null, true, "主屏");
        }

        return new MonitorResolution(primary, false, null);
    }

    /// <summary>向导下拉/日志用展示文案：<c>1 · 主屏 · \\.\DISPLAY1 · 1920×1080</c>。</summary>
    public static string FormatLabel(int position, MonitorDescriptor monitor)
    {
        var dims = $"{monitor.Width}×{monitor.Height}";
        return monitor.IsPrimary
            ? $"{position} · 主屏 · {monitor.DeviceName} · {dims}"
            : $"{position} · {monitor.DeviceName} · {dims}";
    }

    private static MonitorResolution ResolveByDevice(IReadOnlyList<MonitorDescriptor> sorted, string deviceName)
    {
        var match = sorted.FirstOrDefault(m => string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
        return match is not null
            ? new MonitorResolution(match, false, null)
            : new MonitorResolution(null, true, deviceName);
    }

    private static MonitorResolution ResolveByIndex(IReadOnlyList<MonitorDescriptor> sorted, int index)
    {
        if (index >= 1 && index <= sorted.Count)
        {
            return new MonitorResolution(sorted[index - 1], false, null);
        }

        return new MonitorResolution(null, true, $"第 {index} 号显示器");
    }
}
