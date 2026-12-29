namespace Kds.DbSetup;

using System.IO;
using System.Windows;
using System.Windows.Threading;
using Kds.DbSetup.Core;
using Kds.DbSetup.Services;
using Kds.DbSetup.ViewModels;
using Kds.Infrastructure.Setup;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>进程退出码（0 正常；1 致命错误；2 已有实例）。</summary>
public static class ExitCodes
{
    /// <summary>正常退出。</summary>
    public const int Ok = 0;

    /// <summary>未处理异常（致命错误）。</summary>
    public const int FatalError = 1;

    /// <summary>已有实例在运行（单实例互斥，设计 §11.8 / B111）。</summary>
    public const int DuplicateInstance = 2;
}

/// <summary>
/// Kds.DbSetup 入口（设计 §11.1 / §11.8）：单实例（<c>Global\Kds.DbSetup</c>）→ 组装共享层服务 → 五步向导窗口。
/// </summary>
public partial class App : Application
{
    private SingleInstanceGuard? _guard;

    /// <inheritdoc />
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        _guard = new SingleInstanceGuard();
        if (!_guard.IsPrimary)
        {
            MessageBox.Show(
                _guard.DuplicateMessage ?? SingleInstanceGuard.DuplicateMessageText,
                "KDS 数据库设置",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(ExitCodes.DuplicateInstance);
            return;
        }

        var dataRoot = ResolveDataRoot(e.Args) ?? WizardPaths.DefaultDataRoot;
        var environment = new WizardEnvironment
        {
            DataRoot = dataRoot,
            ConnectionFilePath = WizardPaths.ResolveConnectionFilePath(dataRoot),
        };

        // 检测 / 建库 / 连接文件三份代码只在 Kds.Infrastructure.Setup（共享层唯一实现，UI 不重写）
        var probeService = new DbProbeService(TimeProvider.System, NullLogger<DbProbeService>.Instance);
        var bootstrapService = new DbBootstrapService(
            TimeProvider.System, NullLogger<DbBootstrapService>.Instance, probeService);

        var viewModel = new WizardViewModel(new WizardDependencies
        {
            Probe = new DbProbeRunner(probeService),
            Bootstrap = new DbBootstrapRunner(bootstrapService),
            ServiceControl = new SetupServiceControl(),
            ConnectionFileWriter = new ConnectionFileWriter(),
            Prompt = new MessageBoxPrompt(),
            Environment = environment,
            UiContext = SynchronizationContext.Current ?? new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher),
        });

        var window = new MainWindow(viewModel);
        MainWindow = window;
        window.Show();
    }

    /// <inheritdoc />
    protected override void OnExit(ExitEventArgs e)
    {
        _guard?.Dispose();
        _guard = null;
        base.OnExit(e);
    }

    private static string? ResolveDataRoot(string[] args)
    {
        for (var index = 0; index < args.Length - 1; index++)
        {
            if (string.Equals(args[index], "--data-root", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(args[index + 1]))
            {
                return Path.GetFullPath(args[index + 1]);
            }
        }

        return null;
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        MessageBox.Show(
            "Kds.DbSetup 发生未处理错误：" + e.Exception.Message,
            "KDS 数据库设置",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        Shutdown(ExitCodes.FatalError);
    }
}
