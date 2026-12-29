using System.Windows;
using System.Windows.Threading;
using Kds.App.Core;
using Kds.App.Printing;
using Kds.App.Views;

namespace Kds.App;

/// <summary>Kds.App 入口：单 exe 三模式（screen / admin / setup），见设计 §3.3。</summary>
public partial class App : Application
{
    private ScreenWindow? _screenWindow;
    private SingleInstanceGuard? _screenGuard;
    private SingleInstanceGuard? _adminGuard;
    private CancellationTokenSource? _printExecCts;
    private Task? _printExecTask;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        SessionEnding += OnSessionEnding;

        ShellLog.Cleanup();
        ShellLog.Info($"启动 Kds.App，args=[{string.Join(' ', e.Args)}]");

        var parsed = CliParser.Parse(e.Args);
        if (!parsed.IsValid)
        {
            ShellLog.Error("命令行参数非法：" + parsed.Error);
            Dialogs.ShowError("Kds.App 启动参数非法", parsed.Error ?? "未知错误");
            Shutdown(ExitCodes.InvalidCommandLine);
            return;
        }

        var options = parsed.Options!;
        try
        {
            switch (options.Mode)
            {
                case AppMode.Setup:
                    ShowSetup(options.Profile, options.Server);
                    break;
                case AppMode.Admin:
                    RunAdmin(options);
                    break;
                default:
                    RunScreen(options);
                    break;
            }
        }
        catch (Exception ex)
        {
            HandleFatal(ex);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        StopPrintExecutor();
        DisposeGuards();
        base.OnExit(e);
    }

    private void RunAdmin(CliOptions options)
    {
        // 单实例互斥量必须持有到进程退出（不能提前 Dispose，否则第二实例会拿到互斥量）
        var single = new SingleInstanceGuard("Local\\Kds.App.Admin", "Local\\Kds.App.Admin.Activate");
        _adminGuard = single;
        if (!single.IsPrimary)
        {
            single.SignalActivate();
            DisposeGuards();
            ShellLog.Info("管理端已有实例，已唤起已有窗口并退出");
            Shutdown(ExitCodes.Ok);
            return;
        }

        if (!WebView2Runtime.IsAvailable(out var version, out var reason))
        {
            ReportWebView2Missing(reason);
            return;
        }

        ShellLog.Info($"管理端启动，WebView2 Runtime={version}");
        var server = options.Server ?? ProfileRules.DefaultServerBaseUrl;
        var window = new AdminWindow(server, options.Devtools);
        single.ListenForActivation(() => window.Dispatcher.BeginInvoke(new Action(window.BringToFront)));
        MainWindow = window;
        window.Closed += (_, _) => Shutdown(ExitCodes.Ok);
        window.Show();
    }

    private void RunScreen(CliOptions options)
    {
        var profileName = options.EffectiveProfile ?? ProfileRules.DefaultProfile;

        // 每 profile 一个互斥量（Local\Kds.App.Screen.<name>）；primary 实例持有到进程退出
        var single = new SingleInstanceGuard($"Local\\Kds.App.Screen.{profileName}", $"Local\\Kds.App.Screen.{profileName}.Activate");
        _screenGuard = single;
        if (!single.IsPrimary)
        {
            single.SignalActivate();
            DisposeGuards();
            ShellLog.Info($"作业屏 profile={profileName} 已有实例，已唤起已有窗口并退出");
            Shutdown(ExitCodes.Ok);
            return;
        }

        var store = new ProfileStore();
        ScreenProfile profile;
        while (true)
        {
            var load = store.Load(profileName);
            if (load.Status == ProfileLoadStatus.Loaded)
            {
                profile = load.Profile!;
                break;
            }

            if (load.Status == ProfileLoadStatus.NotFound)
            {
                // §3.4：缺失直接进 setup 向导（窗口化）；先释放互斥量，向导「保存并启动」拉起的新进程才能拿到它
                ShellLog.Info($"profile 缺失：{load.Path}，进入配置向导");
                DisposeGuards();
                ShowSetup(profileName, options.Server);
                return;
            }

            ShellLog.Error($"profile 无效：{load.Path}：{load.Error}");
            var choice = Dialogs.ShowProfileError(load.Path, load.Error ?? "未知原因");
            if (choice == ProfileErrorChoice.Setup)
            {
                DisposeGuards();
                ShowSetup(profileName, options.Server);
                return;
            }

            if (choice == ProfileErrorChoice.Retry)
            {
                continue;
            }

            ShellLog.Warn("用户选择退出（profile 无效）");
            Shutdown(ExitCodes.FatalError);
            return;
        }

        if (!WebView2Runtime.IsAvailable(out var version, out var reason))
        {
            ReportWebView2Missing(reason);
            return;
        }

        ShellLog.Info($"作业屏启动 profile={profileName}，WebView2 Runtime={version}");

        var server = options.Server ?? profile.ServerBaseUrl;
        var terminalId = options.Terminal?.ToString("D") ??
                         (string.IsNullOrWhiteSpace(profile.TerminalId) ? null : Guid.Parse(profile.TerminalId).ToString("D"));

        var deviceKey = string.Empty;
        if (!string.IsNullOrWhiteSpace(profile.DeviceKeyProtected) &&
            !DeviceKeyProtection.TryUnprotect(profile.DeviceKeyProtected, out deviceKey, out var deviceKeyError))
        {
            deviceKey = string.Empty;
            ShellLog.Warn("DeviceKeyProtected 解密失败，按空处理：" + deviceKeyError);
        }

        int? poll = profile.PollMilliseconds.HasValue ? ScreenUrl.ClampPoll(profile.PollMilliseconds.Value) : null;
        var targetUrl = ScreenUrl.BuildScreenUrl(server, terminalId, deviceKey, profile.Operator, poll);
        ShellLog.Info("作业屏目标 URL：" + ScreenUrl.Redact(targetUrl));

        MonitorSelection? cliMonitor = null;
        if (!string.IsNullOrWhiteSpace(options.Monitor) && MonitorSelection.TryParse(options.Monitor, out var parsedMonitor, out _))
        {
            cliMonitor = parsedMonitor;
        }

        var windowed = options.Windowed || !profile.Kiosk;
        var launch = new ScreenLaunchOptions
        {
            ProfileName = profileName,
            ServerBaseUrl = server,
            TargetUrl = targetUrl,
            ProbeUrl = ScreenUrl.BuildScreenProbeUrl(server),
            CliMonitor = cliMonitor,
            ProfileMonitorDeviceName = profile.MonitorDeviceName,
            ProfileMonitorIndex = profile.MonitorIndex,
            Kiosk = !windowed,
            Fullscreen = !windowed && profile.Fullscreen,
            Devtools = options.Devtools,
        };

        var window = new ScreenWindow(launch);
        _screenWindow = window;
        single.ListenForActivation(() => window.Dispatcher.BeginInvoke(new Action(window.BringToFront)));
        MainWindow = window;
        window.Show();

        // 本地打印执行器：terminalId 非空才启动（设计 §4.2 / §4.9）
        StartPrintExecutor(profile, options, window);
    }

    /// <summary>启动本地打印执行器（后台长任务，不碰 Dispatcher / UI 线程）；未绑定终端则不启动。</summary>
    private void StartPrintExecutor(ScreenProfile profile, CliOptions cli, Window window)
    {
        var printOptions = PrintExecutorOptions.FromProfile(profile, cli.Server, cli.Terminal);
        if (printOptions is null)
        {
            ShellLog.Info("未绑定终端（profile.TerminalId 为空），打印执行器不启动");
            return;
        }

        var cts = new CancellationTokenSource();
        _printExecCts = cts;
        var api = PrintApiClient.CreateDefault(printOptions);
        var loop = new PrintExecutorLoop(printOptions, api, new WinSpoolPrinterQueue());
        _printExecTask = Task.Factory.StartNew(
            () => loop.RunAsync(cts.Token),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
        window.Closed += (_, _) => StopPrintExecutor();
    }

    /// <summary>停止打印执行器：取消 CTS，不等待在途单，最多等循环退出 2s（设计 §4.2）。</summary>
    private void StopPrintExecutor()
    {
        var cts = Interlocked.Exchange(ref _printExecCts, null);
        if (cts is null)
        {
            return;
        }

        try
        {
            cts.Cancel();
            var task = _printExecTask;
            _printExecTask = null;
            if (task is not null)
            {
                try
                {
                    task.Wait(TimeSpan.FromSeconds(2));
                }
                catch
                {
                    // 退出路径不抛异常（循环体内异常已自行捕获）
                }
            }
        }
        finally
        {
            cts.Dispose();
        }
    }

    private void ShowSetup(string? profilePrefill, string? serverPrefill)
    {
        var window = new SetupWindow(profilePrefill, serverPrefill);
        MainWindow = window;
        window.Closed += (_, _) => Shutdown(ExitCodes.Ok);
        window.Show();
    }

    private void DisposeGuards()
    {
        var screenGuard = _screenGuard;
        _screenGuard = null;
        screenGuard?.Dispose();
        var adminGuard = _adminGuard;
        _adminGuard = null;
        adminGuard?.Dispose();
    }

    private void ReportWebView2Missing(string? reason)
    {
        ShellLog.Error("WebView2 Runtime 不可用：" + reason);
        WriteStderr("Kds.App: 缺少 WebView2 Runtime：" + reason);
        Dialogs.ShowError("缺少 WebView2 Runtime", WebView2Runtime.BuildInstallGuidance(reason));
        Shutdown(ExitCodes.WebView2Missing);
    }

    private void OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        // 注销/关机必须放行：只置退出放行标志，不取消会话结束
        _screenWindow?.AllowExitForSessionEnding();
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        HandleFatal(e.Exception);
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        ShellLog.Error("未处理的域异常", e.ExceptionObject as Exception);
    }

    private void HandleFatal(Exception exception)
    {
        ShellLog.Error("致命错误", exception);
        try
        {
            Dialogs.ShowError("KDS 客户端发生致命错误", exception.Message + "\n\n" + exception.GetType().Name);
        }
        catch
        {
            // 错误框失败时仍按退出码 1 退出
        }

        Shutdown(ExitCodes.FatalError);
    }

    private static void WriteStderr(string message)
    {
        try
        {
            Console.Error.WriteLine(message);
        }
        catch
        {
            // 无控制台句柄时忽略
        }
    }
}
