namespace Kds.DbSetup.Steps;

using System.Windows;
using System.Windows.Controls;
using Kds.DbSetup.ViewModels;
using Kds.Infrastructure.Setup;

/// <summary>
/// S2 连接参数（设计 §11.2）：SQL Server（服务器 / 认证方式 / 用户名 / 密码 / 记住密码 / 数据库名 / 高级）或 SQLite（库路径）。
/// 「下一步」与「测试连接」等价：本地校验通过 → 进 S3 并自动跑 12 项检测。
/// </summary>
public partial class ConnectionParamsView : UserControl
{
    /// <summary>构造。</summary>
    public ConnectionParamsView()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshFromViewModel();
    }

    private WizardViewModel ViewModel => (WizardViewModel)DataContext;

    private void RefreshFromViewModel()
    {
        var vm = ViewModel;
        if (vm is null)
        {
            return;
        }

        WindowsAuthRadio.IsChecked = !string.Equals(vm.AuthMode, DbAuthModes.SqlLogin, StringComparison.OrdinalIgnoreCase);
        SqlLoginRadio.IsChecked = !WindowsAuthRadio.IsChecked;
        if (!string.Equals(PasswordBox.Password, vm.Password ?? string.Empty, StringComparison.Ordinal))
        {
            PasswordBox.Password = vm.Password ?? string.Empty;
        }
    }

    private void OnWindowsAuthClick(object sender, RoutedEventArgs e) =>
        ViewModel.AuthMode = DbAuthModes.Windows;

    private void OnSqlLoginClick(object sender, RoutedEventArgs e) =>
        ViewModel.AuthMode = DbAuthModes.SqlLogin;

    private void OnPasswordChanged(object sender, RoutedEventArgs e) =>
        ViewModel.Password = PasswordBox.Password;

    private void OnBackClick(object sender, RoutedEventArgs e) => ViewModel.GoBack();

    private async void OnTestClick(object sender, RoutedEventArgs e) =>
        await ViewModel.TestConnectionAsync();

    private async void OnNextClick(object sender, RoutedEventArgs e) =>
        await ViewModel.GoNextAsync();
}
