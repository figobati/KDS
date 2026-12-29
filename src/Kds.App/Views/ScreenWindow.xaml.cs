using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Kds.App.Core;
using Kds.App.Platform;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Kds.App.Views;

/// <summary>
/// 作业屏 kiosk 窗口（设计 §3.3）：
/// 无边框全屏 Topmost、吞关闭（WM_SYSCOMMAND/SC_CLOSE、WM_CLOSE、Alt+F4）、
/// 等待层探活重试、同源导航守卫、Ctrl+Alt+Shift+Q 解锁退出、显示器丢失覆盖层。
/// </summary>
public partial class ScreenWindow : Window
{
    private const int HotkeyId = 0x4B51;
    private const int HotkeyIdMinimize = 0x4B52;
    private const int HotkeyIdClose = 0x4B53;

    private const uint DebugHotkeyModifiers =
        NativeMethods.ModControl | NativeMethods.ModAlt | NativeMethods.ModShift | NativeMethods.ModNoRepeat;

    /// <summary>作业屏 WebView2 自动播放策略（设计 voice-screen-playback.md §4.13）：免用户手势播报。</summary>
    private const string AutoplayBrowserArguments = "--autoplay-policy=no-user-gesture-required";

    private readonly ScreenLaunchOptions _options;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly ProcessFailureBackoff _backoff = new();
    private readonly string _userDataFolder;

    private CoreWebView2Environment? _environment;
    private WebView2? _webView;
    private HwndSource? _source;
    private DispatcherTimer? _displayTimer;
    private CancellationTokenSource? _probeCts;

    private IntPtr _hwnd;
    private bool _hotkeyRegistered;
    private bool _hotkeyMinimizeRegistered;
    private bool _hotkeyCloseRegistered;
    private bool _exitRequested;
    private bool _pageLoaded;
    private bool _awaitingTargetNavigation;
    private bool _displayMissing;
    private bool _rebuilding;
    private bool _closed;
    private bool _kioskTaskbarPresence;
    private MonitorDescriptor? _targetMonitor;
    private string? _missingDescription;

    public ScreenWindow(ScreenLaunchOptions options)
    {
        InitializeComponent();
        _options = options;
        _userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kds",
            "App",
            "webview2",
            options.ProfileName);

        ApplyWindowStyle();

        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;
        Closed += OnClosed;
        PreviewKeyDown += OnPreviewKeyDown;
        StateChanged += OnWindowStateChanged;

        OverlayService.Text = $"正在连接 KDS 服务 {_options.ServerBaseUrl} …";
        ShowOverlayMessage("正在连接 KDS 服务…", string.Empty);
    }

    /// <summary>注销/关机（SessionEnding）放行关闭，不阻止系统会话结束。</summary>
    public void AllowExitForSessionEnding()
    {
        _exitRequested = true;
        ShellLog.Info("系统会话结束（注销/关机），放行作业屏关闭");
    }

    /// <summary>单实例唤起：已有作业屏置前/恢复焦点。</summary>
    public void BringToFront()
    {
        if (_closed)
        {
            return;
        }

        WindowActivation.BringToFront(this);
    }

    private void ApplyWindowStyle()
    {
        if (_options.Kiosk)
        {
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = _options.Fullscreen;
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = 0;
            Top = 0;
            Width = 1280;
            Height = 720;
            Opacity = 0; // 就位（SetWindowPos 到 rcMonitor）后再显示，避免闪一下
        }
        else
        {
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            ShowInTaskbar = true;
            Topmost = false;
            Title = $"KDS 作业屏 - {_options.ProfileName}";
            Width = 1440;
            Height = 900;
            MinWidth = 1024;
            MinHeight = 720;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);

        if (NativeMethods.RegisterHotKey(
                _hwnd,
                HotkeyId,
                DebugHotkeyModifiers,
                NativeMethods.VkQ))
        {
            _hotkeyRegistered = true;
        }
        else
        {
            ShellLog.Warn($"全局热键 Ctrl+Alt+Shift+Q 注册失败（Win32 {Marshal.GetLastWin32Error()}），退化为窗口内快捷键");
        }

        // §3.7 调试模式快捷键：仅 windowed（!_options.Kiosk）注册；与 EnableScreenWindowControls 无关
        if (_options.Kiosk)
        {
            return;
        }

        if (NativeMethods.RegisterHotKey(_hwnd, HotkeyIdMinimize, DebugHotkeyModifiers, NativeMethods.VkM))
        {
            _hotkeyMinimizeRegistered = true;
        }
        else
        {
            ShellLog.Warn($"全局热键 Ctrl+Alt+Shift+M 注册失败（Win32 {Marshal.GetLastWin32Error()}），不阻断启动");
        }

        if (NativeMethods.RegisterHotKey(_hwnd, HotkeyIdClose, DebugHotkeyModifiers, NativeMethods.VkX))
        {
            _hotkeyCloseRegistered = true;
        }
        else
        {
            ShellLog.Warn($"全局热键 Ctrl+Alt+Shift+X 注册失败（Win32 {Marshal.GetLastWin32Error()}），不阻断启动");
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await InitializeWebViewAsync();
        }
        catch (WebView2RuntimeNotFoundException ex)
        {
            ShellLog.Error("WebView2 初始化失败（Runtime 缺失）", ex);
            Dialogs.ShowError("缺少 WebView2 Runtime", WebView2Runtime.BuildInstallGuidance(ex.Message));
            ShutdownApp(ExitCodes.WebView2Missing);
            return;
        }
        catch (Exception ex)
        {
            ShellLog.Error("WebView2 初始化失败", ex);
            Dialogs.ShowError("KDS 作业屏启动失败", ex.Message);
            ShutdownApp(ExitCodes.FatalError);
            return;
        }

        if (_closed || _exitRequested)
        {
            return;
        }

        if (!_options.Kiosk)
        {
            StartProbeLoop();
            return;
        }

        ResolveInitialMonitorAndPlace();
        Opacity = 1;

        if (_displayMissing)
        {
            ShowDisplayMissingOverlay();
            StartDisplayWaitTimer();
            return;
        }

        StartProbeLoop();
    }

    private async Task InitializeWebViewAsync()
    {
        Directory.CreateDirectory(_userDataFolder);
        // 语音播报（设计 voice-screen-playback.md §4.13）：作业屏免用户手势自动播放；管理端 AdminWindow 不加该参数
        _environment = await CoreWebView2Environment.CreateAsync(null, _userDataFolder, new CoreWebView2EnvironmentOptions(AutoplayBrowserArguments));
        var webView = new WebView2();
        _webView = webView;
        await WebViewBootstrap.AttachAsync(WebHost, webView, _environment);
        await ConfigureCoreWebViewAsync();
    }

    private async Task ConfigureCoreWebViewAsync()
    {
        var core = _webView?.CoreWebView2;
        if (core is null)
        {
            return;
        }

        var settings = core.Settings;
        settings.AreDefaultContextMenusEnabled = false;
        settings.AreDevToolsEnabled = _options.Devtools;
        settings.AreBrowserAcceleratorKeysEnabled = _options.Devtools;
        settings.IsZoomControlEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;

        core.NavigationStarting += OnNavigationStarting;
        core.NavigationCompleted += OnNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        core.ProcessFailed += OnProcessFailed;
        core.WebMessageReceived += OnWebMessageReceived;

        // §3.5 壳 → 页面注入：必须在 Navigate 之前完成；失败只告警，页面按「无宿主」处理
        try
        {
            await core.AddScriptToExecuteOnDocumentCreatedAsync(
                "window.__KDS_HOST__ = Object.freeze({ App: 'Kds.App', Windowed: " +
                (_options.Kiosk ? "false" : "true") + " });");
        }
        catch (Exception ex)
        {
            ShellLog.Warn("注入 window.__KDS_HOST__ 失败，页面按无宿主处理：" + ex.Message);
        }
    }

    // ---------- 页面按钮 → 窗口互操作（顶栏最小化 / 关闭） ----------

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        WebMessageCommand command;
        try
        {
            command = WebMessageCommands.Parse(e.TryGetWebMessageAsString());
        }
        catch (ArgumentException)
        {
            // 非字符串消息（对象 / 数组）：不处理
            return;
        }

        switch (command)
        {
            case WebMessageCommand.Minimize:
                MinimizeFromWeb();
                break;

            case WebMessageCommand.Close:
                // 在 WebView2 消息回调之外停控件再退出，避免在回调里释放自身
                Dispatcher.BeginInvoke(new Action(CloseFromWeb));
                break;
        }
    }

    private void MinimizeFromWeb()
    {
        if (_closed || _exitRequested)
        {
            return;
        }

        ShellLog.Info("页面请求最小化窗口");
        if (_options.Kiosk)
        {
            // kiosk 的 ShowInTaskbar=false 让 WPF 给窗口挂了隐藏 owner：直接最小化后任务栏与 Alt+Tab 都找不到它。
            // 最小化前临时加 WS_EX_APPWINDOW，让任务栏/Alt+Tab 能把它找回来（恢复后撤掉）。
            SetKioskTaskbarPresence(true);
        }

        WindowState = WindowState.Minimized;
    }

    /// <summary>
    /// kiosk 最小化 ↔ 恢复：最小化期间临时给窗口加 <c>WS_EX_APPWINDOW</c>（任务栏按钮 / Alt+Tab 可见），
    /// 恢复后撤掉并重新贴齐目标显示器，回到 kiosk 全屏形态。
    /// </summary>
    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (!_options.Kiosk || _closed)
        {
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            SetKioskTaskbarPresence(true);
            return;
        }

        if (_kioskTaskbarPresence)
        {
            SetKioskTaskbarPresence(false);
            if (_targetMonitor is not null)
            {
                PlaceOnMonitor(_targetMonitor, _options.Fullscreen);
            }
        }
    }

    private void SetKioskTaskbarPresence(bool enabled)
    {
        if (_hwnd == IntPtr.Zero || enabled == _kioskTaskbarPresence)
        {
            return;
        }

        var current = NativeMethods.GetWindowLongPtr(_hwnd, NativeMethods.GwlExStyle).ToInt64();
        var updated = enabled
            ? current | NativeMethods.WsExAppWindow
            : current & ~NativeMethods.WsExAppWindow;
        if (updated != current)
        {
            NativeMethods.SetWindowLongPtr(_hwnd, NativeMethods.GwlExStyle, new IntPtr(updated));
            // 通知外壳重新评估任务栏按钮：不改位置/大小/Z 序
            NativeMethods.SetWindowPos(
                _hwnd,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                NativeMethods.SwpNoMove | NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpFrameChanged);
        }

        _kioskTaskbarPresence = enabled;
    }

    /// <summary>页面「关闭」：与解锁退出同路——放行关闭守卫，先停 WebView2 再退出，避免残留进程。</summary>
    private void CloseFromWeb()
    {
        if (_closed || _exitRequested)
        {
            return;
        }

        _exitRequested = true;
        ShellLog.Info("页面请求关闭窗口，退出作业屏");
        try
        {
            var core = _webView?.CoreWebView2;
            core?.Stop();
            WebHost.Content = null;
            _webView?.Dispose();
            _webView = null;
        }
        catch (Exception ex)
        {
            ShellLog.Warn("关闭前停止 WebView2 异常：" + ex.Message);
        }

        ShutdownApp(ExitCodes.Ok);
    }

    // ---------- 显示器定位（物理像素 rcMonitor，PerMonitorV2） ----------

    private void ResolveInitialMonitorAndPlace()
    {
        var monitors = MonitorEnumerator.Enumerate();
        var resolution = MonitorOrder.Resolve(monitors, _options.CliMonitor, _options.ProfileMonitorDeviceName, _options.ProfileMonitorIndex);
        if (resolution.Target is not null)
        {
            _targetMonitor = resolution.Target;
            _displayMissing = false;
            PlaceOnMonitor(resolution.Target, _options.Fullscreen);
            ShellLog.Info($"作业屏定位到 {resolution.Target.DeviceName}（{resolution.Target.Width}x{resolution.Target.Height} @ {resolution.Target.Left},{resolution.Target.Top}）");
            return;
        }

        _displayMissing = true;
        _missingDescription = resolution.Requested ?? "目标显示器";
        var primary = monitors.FirstOrDefault();
        if (primary is not null)
        {
            PlaceOnMonitor(primary, true);
        }

        ShellLog.Warn($"目标显示器未连接：{_missingDescription}");
    }

    private void PlaceOnMonitor(MonitorDescriptor monitor, bool fullscreen)
    {
        if (_hwnd == IntPtr.Zero)
        {
            return;
        }

        int x;
        int y;
        int width;
        int height;
        if (fullscreen)
        {
            x = monitor.Left;
            y = monitor.Top;
            width = monitor.Width;
            height = monitor.Height;
        }
        else
        {
            width = Math.Min(1440, monitor.Width);
            height = Math.Min(900, monitor.Height);
            x = monitor.Left + Math.Max(0, (monitor.Width - width) / 2);
            y = monitor.Top + Math.Max(0, (monitor.Height - height) / 2);
        }

        var insertAfter = _options.Fullscreen ? NativeMethods.HwndTopmost : NativeMethods.HwndNotTopmost;
        NativeMethods.SetWindowPos(_hwnd, insertAfter, x, y, width, height, NativeMethods.SwpShowWindow | NativeMethods.SwpNoActivate);
    }

    private void OnDisplayChanged()
    {
        if (_closed || _exitRequested || !_options.Kiosk)
        {
            return;
        }

        var monitors = MonitorEnumerator.Enumerate();
        var resolution = MonitorOrder.Resolve(monitors, _options.CliMonitor, _options.ProfileMonitorDeviceName, _options.ProfileMonitorIndex);
        if (resolution.Target is not null)
        {
            var recovered = _displayMissing ||
                            _targetMonitor is null ||
                            !string.Equals(_targetMonitor.DeviceName, resolution.Target.DeviceName, StringComparison.OrdinalIgnoreCase);
            _targetMonitor = resolution.Target;
            _displayMissing = false;
            _displayTimer?.Stop();
            PlaceOnMonitor(resolution.Target, _options.Fullscreen);

            if (_pageLoaded)
            {
                // 已加载成功：只重新定位/显示，不刷新页面
                WebHost.Visibility = Visibility.Visible;
                HideOverlay();
                return;
            }

            if (recovered)
            {
                ShellLog.Info($"目标显示器已恢复：{resolution.Target.DeviceName}");
                ShowOverlayMessage("正在连接 KDS 服务…", string.Empty);
                StartProbeLoop();
            }

            return;
        }

        _displayMissing = true;
        _missingDescription = resolution.Requested ?? "目标显示器";
        CancelProbeLoop();
        var primary = monitors.FirstOrDefault();
        if (primary is not null)
        {
            PlaceOnMonitor(primary, true);
        }

        ShowDisplayMissingOverlay();
        StartDisplayWaitTimer();
    }

    private void StartDisplayWaitTimer()
    {
        if (_displayTimer is null)
        {
            _displayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _displayTimer.Tick += (_, _) =>
            {
                if (!_closed && _displayMissing)
                {
                    OnDisplayChanged();
                }
            };
        }

        _displayTimer.Start();
    }

    // ---------- 探活与导航 ----------

    private void StartProbeLoop()
    {
        CancelProbeLoop();
        _probeCts = new CancellationTokenSource();
        _ = RunProbeLoopAsync(_probeCts.Token);
    }

    private void CancelProbeLoop()
    {
        try
        {
            _probeCts?.Cancel();
        }
        catch
        {
            // 忽略取消异常
        }
        finally
        {
            _probeCts?.Dispose();
            _probeCts = null;
        }
    }

    private async Task RunProbeLoopAsync(CancellationToken token)
    {
        var failures = 0;
        try
        {
            while (!token.IsCancellationRequested && !_pageLoaded && !_displayMissing && !_closed)
            {
                var outcome = await WebProbe.GetAsync(_http, _options.ProbeUrl, token);
                if (token.IsCancellationRequested || _closed)
                {
                    return;
                }

                if (outcome.Status == ProbeStatus.Ok)
                {
                    var core = _webView?.CoreWebView2;
                    if (core is null || _displayMissing)
                    {
                        return;
                    }

                    ShowOverlayMessage("正在加载作业屏…", string.Empty);
                    WebHost.Visibility = Visibility.Visible;
                    _awaitingTargetNavigation = true;
                    core.Navigate(_options.TargetUrl);
                    return;
                }

                failures++;
                ShowOverlayMessage("正在连接 KDS 服务…", outcome.Message);
                await Task.Delay(WaitSchedule.DelayAfterFailure(failures), token);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex)
        {
            ShellLog.Error("探活循环异常", ex);
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!ServerUrl.IsAllowedNavigation(_options.ServerBaseUrl, e.Uri))
        {
            ShellLog.Warn("阻止非同源导航：" + ScreenUrl.Redact(e.Uri));
            e.Cancel = true;
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        // 一律 Handled=true：同源则当前窗口导航，外链丢弃
        e.Handled = true;
        if (ServerUrl.IsAllowedNavigation(_options.ServerBaseUrl, e.Uri) && ServerUrl.IsHttpUrl(e.Uri))
        {
            _webView?.CoreWebView2?.Navigate(e.Uri);
        }
        else
        {
            ShellLog.Info("丢弃新窗口请求：" + ScreenUrl.Redact(e.Uri));
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!_awaitingTargetNavigation)
        {
            return;
        }

        _awaitingTargetNavigation = false;
        if (e.IsSuccess)
        {
            _pageLoaded = true;
            ShellLog.Info("页面加载成功");
            WebHost.Visibility = Visibility.Visible;
            HideOverlay();
            return;
        }

        // §3.3：NavigationCompleted.IsSuccess=false → 回等待层显示错误，重新探活
        var status = e.WebErrorStatus;
        ShellLog.Warn($"页面导航失败：{status}");
        _pageLoaded = false;
        ShowOverlayMessage("正在连接 KDS 服务…", $"页面加载失败：{status}");
        StartProbeLoop();
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (_closed || _exitRequested)
        {
            return;
        }

        var delay = _backoff.RegisterFailure(DateTime.UtcNow);
        ShellLog.Warn($"WebView2 进程失败：{e.ProcessFailedKind}，{delay.TotalSeconds:0}s 后重建");
        _ = Dispatcher.BeginInvoke(new Action(async () =>
        {
            try
            {
                await Task.Delay(delay);
                await RebuildWebViewAsync();
            }
            catch (Exception ex)
            {
                ShellLog.Error("ProcessFailed 重建调度失败", ex);
            }
        }));
    }

    private async Task RebuildWebViewAsync()
    {
        if (_rebuilding || _closed || _exitRequested)
        {
            return;
        }

        _rebuilding = true;
        try
        {
            _pageLoaded = false;
            _awaitingTargetNavigation = false;
            CancelProbeLoop();
            ShowOverlayMessage("正在重新连接 KDS 服务…", string.Empty);

            var old = _webView;
            _webView = null;
            if (old is not null)
            {
                try
                {
                    old.CoreWebView2?.Stop();
                }
                catch
                {
                    // 旧控件可能已失效
                }

                try
                {
                    WebHost.Content = null;
                    old.Dispose();
                }
                catch
                {
                    // 忽略释放异常
                }
            }

            _environment ??= await CoreWebView2Environment.CreateAsync(null, _userDataFolder, new CoreWebView2EnvironmentOptions(AutoplayBrowserArguments));
            var fresh = new WebView2();
            _webView = fresh;
            await WebViewBootstrap.AttachAsync(WebHost, fresh, _environment);
            await ConfigureCoreWebViewAsync();

            if (_closed || _exitRequested || _displayMissing)
            {
                return;
            }

            if (fresh.CoreWebView2 is not null)
            {
                _awaitingTargetNavigation = true;
                fresh.CoreWebView2.Navigate(_options.TargetUrl);
            }
        }
        catch (Exception ex)
        {
            ShellLog.Error("重建 WebView2 失败", ex);
            if (!_closed)
            {
                ShowOverlayMessage("正在重新连接 KDS 服务…", "重建 WebView2 失败：" + ex.Message);
                _ = RetryRebuildAsync();
            }
        }
        finally
        {
            _rebuilding = false;
        }
    }

    private async Task RetryRebuildAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            if (!_closed)
            {
                await RebuildWebViewAsync();
            }
        }
        catch (Exception ex)
        {
            ShellLog.Error("重试重建 WebView2 失败", ex);
        }
    }

    // ---------- 解锁退出 / kiosk 拦截 ----------

    /// <summary>§3.7 windowed 调试热键 Ctrl+Alt+Shift+M：最小化（ShowInTaskbar=true，无需 kiosk 的 APPWINDOW hack）。</summary>
    private void MinimizeFromHotkey()
    {
        if (_closed || _exitRequested || _options.Kiosk)
        {
            return;
        }

        ShellLog.Info("调试热键 Ctrl+Alt+Shift+M：最小化作业屏");
        WindowState = WindowState.Minimized;
    }

    /// <summary>§3.7 windowed 调试热键 Ctrl+Alt+Shift+X：走正常关闭路径（OnClosed 释放 WebView2 + ShutdownApp）。</summary>
    private void CloseFromHotkey()
    {
        if (_closed || _exitRequested || _options.Kiosk)
        {
            return;
        }

        ShellLog.Info("调试热键 Ctrl+Alt+Shift+X：关闭作业屏");
        Close();
    }

    private void RequestUnlockExit()
    {
        if (_exitRequested || _closed)
        {
            return;
        }

        var confirmed = Dialogs.Confirm(
            this,
            "退出作业屏",
            $"退出作业屏「{_options.ProfileName}」（{_options.ServerBaseUrl}）？",
            "确认退出",
            "取消");
        if (!confirmed)
        {
            return;
        }

        ShellLog.Info("操作员确认退出作业屏");
        _exitRequested = true;
        Close();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (e.Key == Key.Q &&
            (modifiers & ModifierKeys.Control) != 0 &&
            (modifiers & ModifierKeys.Alt) != 0 &&
            (modifiers & ModifierKeys.Shift) != 0)
        {
            e.Handled = true;
            RequestUnlockExit();
            return;
        }

        if (_options.Kiosk && e.Key == Key.System && e.SystemKey == Key.F4)
        {
            e.Handled = true;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case NativeMethods.WmClose:
                if (_options.Kiosk && !_exitRequested)
                {
                    handled = true;
                }

                break;

            case NativeMethods.WmSysCommand:
                if (_options.Kiosk && !_exitRequested && (wParam.ToInt64() & 0xFFF0) == NativeMethods.ScClose)
                {
                    handled = true;
                }

                break;

            case NativeMethods.WmQueryEndSession:
                // 注销/关机：放行（交给默认过程返回 TRUE），仅置退出放行标志
                _exitRequested = true;
                break;

            case NativeMethods.WmHotKey:
                var hotkeyId = wParam.ToInt64();
                if (hotkeyId == HotkeyId)
                {
                    handled = true;
                    Dispatcher.BeginInvoke(new Action(RequestUnlockExit));
                }
                else if (hotkeyId == HotkeyIdMinimize)
                {
                    handled = true;
                    Dispatcher.BeginInvoke(new Action(MinimizeFromHotkey));
                }
                else if (hotkeyId == HotkeyIdClose)
                {
                    handled = true;
                    Dispatcher.BeginInvoke(new Action(CloseFromHotkey));
                }

                break;

            case NativeMethods.WmDisplayChange:
                Dispatcher.BeginInvoke(new Action(OnDisplayChanged));
                break;
        }

        return IntPtr.Zero;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_options.Kiosk && !_exitRequested)
        {
            e.Cancel = true;
            ShellLog.Info("拦截关闭请求（kiosk）");
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        _exitRequested = true;
        CancelProbeLoop();
        _displayTimer?.Stop();
        if (_hotkeyRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, HotkeyId);
            _hotkeyRegistered = false;
        }

        if (_hotkeyMinimizeRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, HotkeyIdMinimize);
            _hotkeyMinimizeRegistered = false;
        }

        if (_hotkeyCloseRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, HotkeyIdClose);
            _hotkeyCloseRegistered = false;
        }

        if (_hwnd != IntPtr.Zero && _source is not null)
        {
            _source.RemoveHook(WndProc);
        }

        try
        {
            WebHost.Content = null;
            _webView?.Dispose();
        }
        catch
        {
            // 忽略释放异常
        }

        _webView = null;
        _http.Dispose();
        ShellLog.Info("作业屏窗口已关闭");
        ShutdownApp(ExitCodes.Ok);
    }

    private void OnOpenSetupClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath))
            {
                return;
            }

            Process.Start(new ProcessStartInfo(exePath, $"--mode setup --profile {_options.ProfileName}")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? string.Empty,
            });
            ShellLog.Info("从等待层打开配置向导");
        }
        catch (Exception ex)
        {
            ShellLog.Error("打开配置向导失败", ex);
            Dialogs.ShowError("打开配置向导失败", ex.Message);
        }
    }

    // ---------- 覆盖层辅助 ----------

    private void ShowOverlayMessage(string title, string error)
    {
        Overlay.Visibility = Visibility.Visible;
        OverlayTitle.Text = title;
        OverlayError.Text = error;
        OverlayError.Visibility = string.IsNullOrEmpty(error) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowDisplayMissingOverlay()
    {
        WebHost.Visibility = Visibility.Collapsed;
        Overlay.Visibility = Visibility.Visible;
        OverlayTitle.Text = "显示器未连接";
        OverlayError.Text = $"显示器 {_missingDescription} 未连接，等待恢复…";
        OverlayError.Visibility = Visibility.Visible;
    }

    private void HideOverlay()
    {
        Overlay.Visibility = Visibility.Collapsed;
    }

    private static void ShutdownApp(int exitCode)
    {
        try
        {
            Application.Current?.Shutdown(exitCode);
        }
        catch
        {
            // 会话结束期间 Shutdown 可能抛异常，忽略
        }
    }
}
