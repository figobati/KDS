using System.Globalization;
using System.Runtime.InteropServices;
using Kds.App.Core;

namespace Kds.App.Platform;

/// <summary>EnumDisplayMonitors + GetMonitorInfo 枚举显示器并按 §3.4 排序。</summary>
public static class MonitorEnumerator
{
    private const uint MonitorInfoPrimary = 0x00000001;

    /// <summary>枚举当前所有显示器（已按主屏第 1、其余坐标升序排序）。</summary>
    public static IReadOnlyList<MonitorDescriptor> Enumerate()
    {
        var raw = new List<MonitorDescriptor>();
        var fallbackOrdinal = 0;

        NativeMethods.MonitorEnumProc callback = (hMonitor, _, _, _) =>
        {
            var info = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>() };
            if (NativeMethods.GetMonitorInfo(hMonitor, ref info))
            {
                var device = info.SzDevice ?? string.Empty;
                raw.Add(new MonitorDescriptor(
                    device,
                    (info.DwFlags & MonitorInfoPrimary) != 0,
                    info.RcMonitor.Left,
                    info.RcMonitor.Top,
                    info.RcMonitor.Right,
                    info.RcMonitor.Bottom,
                    ParseOrdinal(device, fallbackOrdinal)));
            }

            fallbackOrdinal++;
            return true;
        };

        NativeMethods.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return MonitorOrder.Sort(raw);
    }

    private static int ParseOrdinal(string deviceName, int fallback)
    {
        var index = deviceName.LastIndexOf("DISPLAY", StringComparison.OrdinalIgnoreCase);
        if (index >= 0 &&
            int.TryParse(deviceName[(index + "DISPLAY".Length)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ordinal))
        {
            return ordinal;
        }

        return fallback;
    }
}
