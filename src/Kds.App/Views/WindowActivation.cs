using System.Windows;
using System.Windows.Interop;
using Kds.App.Platform;

namespace Kds.App.Views;

/// <summary>窗口置前辅助（单实例唤起已有窗口时调用）。</summary>
internal static class WindowActivation
{
    public static void BringToFront(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        if (!window.IsVisible)
        {
            window.Show();
            return;
        }

        if (window.Topmost)
        {
            // 顶层窗口切换一次 Topmost 强制提到最前
            window.Topmost = false;
            window.Topmost = true;
        }

        window.Activate();
        var handle = new WindowInteropHelper(window).Handle;
        if (handle != IntPtr.Zero)
        {
            NativeMethods.ShowWindow(handle, NativeMethods.SwRestore);
            NativeMethods.SetForegroundWindow(handle);
        }
    }
}
