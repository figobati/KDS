using System.IO;
using System.Net.Http;
using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Kds.App.Core;

namespace Kds.App.Views;

/// <summary>
/// 管理端普通窗口（设计 §3.3）：1440×900 最小 1024×720 居中，
/// 标题 <c>KDS 管理端 — &lt;ServerBaseUrl&gt;</c>，允许关闭/最大化/F5，不做 kiosk 拦截。
/// </summary>
public partial class AdminWindow : Window
{
    private readonly string _serverBaseUrl;
    private readonly bool _devtools;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly string _userDataFolder;
    private readonly string _probeUrl;
    private readonly string _targetUrl;

    private CoreWebView2Environment? _environment;
    private WebView2? _webView;
    private CancellationTokenSource? _probeCts;
    private bool _pageLoaded;
    private bool _awaitingTargetNavigation;
    private bool _closed;

    public AdminWindow(string serverBaseUrl, bool devtools)
    {
        InitializeComponent();
        _serverBaseUrl = ServerUrl.EnsureNormalized(serverBaseUrl);
        _devtools = devtools;
        _probeUrl = ScreenUrl.BuildAdminProbeUrl(_serverBaseUrl);
        _targetUrl = ScreenUrl.BuildAdminUrl(_serverBaseUrl);
        _userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Kds",
            "App",
            "webview2",
            "admin");

        Title = $"KDS 管理端 — {_serverBaseUrl}";
        OverlayService.Text = $"正在连接 {_serverBaseUrl} …";
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    /// <summary>单实例唤起：已有管理端窗口置前。</summary>
    public void BringToFront()
    {
        if (_closed)
        {
            return;
        }

        WindowActivation.BringToFront(this);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_userDataFolder);
            _environment = await CoreWebView2Environment.CreateAsync(null, _userDataFolder, new CoreWebView2EnvironmentOptions());
            var webView = new WebView2();
            _webView = webView;
            await WebViewBootstrap.AttachAsync(WebHost, webView, _environment);
            ConfigureCoreWebView();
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
            ShellLog.Error("管理端 WebView2 初始化失败", ex);
            Dialogs.ShowError("KDS 管理端启动失败", ex.Message);
            ShutdownApp(ExitCodes.FatalError);
            return;
        }

        if (!_closed)
        {
            StartProbeLoop();
        }
    }

    private void ConfigureCoreWebView()
    {
        var core = _webView?.CoreWebView2;
        if (core is null)
        {
            return;
        }

        var settings = core.Settings;
        settings.AreDevToolsEnabled = _devtools;
        settings.AreBrowserAcceleratorKeysEnabled = true;
        settings.IsStatusBarEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;

        core.NavigationCompleted += OnNavigationCompleted;
        core.NewWindowRequested += OnNewWindowRequested;
        core.WebMessageReceived += OnWebMessageReceived;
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
                if (!_closed)
                {
                    WindowState = WindowState.Minimized;
                }

                break;

            case WebMessageCommand.Close:
                // 管理端普通窗口：走正常关闭流程（OnClosed 清理 WebView2 并退出）
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (!_closed)
                    {
                        Close();
                    }
                }));
                break;
        }
    }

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
            while (!token.IsCancellationRequested && !_pageLoaded && !_closed)
            {
                var outcome = await WebProbe.GetAsync(_http, _probeUrl, token);
                if (token.IsCancellationRequested || _closed)
                {
                    return;
                }

                if (outcome.Status == ProbeStatus.Ok)
                {
                    var core = _webView?.CoreWebView2;
                    if (core is null)
                    {
                        return;
                    }

                    ShowOverlayMessage("正在加载管理端…", string.Empty);
                    _awaitingTargetNavigation = true;
                    core.Navigate(_targetUrl);
                    return;
                }

                failures++;
                ShowOverlayMessage("正在连接 KDS 管理端服务…", outcome.Message);
                await Task.Delay(WaitSchedule.DelayAfterFailure(failures), token);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex)
        {
            ShellLog.Error("管理端探活循环异常", ex);
        }
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        if (ServerUrl.IsHttpUrl(e.Uri))
        {
            _webView?.CoreWebView2?.Navigate(e.Uri);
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
            ShellLog.Info("管理端页面加载成功");
            Overlay.Visibility = Visibility.Collapsed;
            return;
        }

        var status = e.WebErrorStatus;
        ShellLog.Warn($"管理端页面导航失败：{status}");
        _pageLoaded = false;
        ShowOverlayMessage("正在连接 KDS 管理端服务…", $"页面加载失败：{status}");
        StartProbeLoop();
    }

    private void ShowOverlayMessage(string title, string error)
    {
        Overlay.Visibility = Visibility.Visible;
        OverlayTitle.Text = title;
        OverlayError.Text = error;
        OverlayError.Visibility = string.IsNullOrEmpty(error) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        CancelProbeLoop();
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
        ShellLog.Info("管理端窗口已关闭");
        ShutdownApp(ExitCodes.Ok);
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
