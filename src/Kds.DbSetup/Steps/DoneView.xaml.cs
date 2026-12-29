namespace Kds.DbSetup.Steps;

using System.Windows;
using System.Windows.Controls;
using Kds.DbSetup.ViewModels;

/// <summary>
/// Done 页（设计 §11.2 / §11.8 / Q10）：复检结果 + [再次检测] + [启动 KdsMaster 服务]（原本 Stopped 不自动启）+ [退出]。
/// </summary>
public partial class DoneView : UserControl
{
    /// <summary>构造。</summary>
    public DoneView() => InitializeComponent();

    private WizardViewModel ViewModel => (WizardViewModel)DataContext;

    private async void OnAgainDetectClick(object sender, RoutedEventArgs e) => await ViewModel.AgainDetectAsync();

    private async void OnStartServiceClick(object sender, RoutedEventArgs e) => await ViewModel.StartMasterServiceAsync();

    private void OnExitClick(object sender, RoutedEventArgs e) =>
        Window.GetWindow(this)?.Close();
}
