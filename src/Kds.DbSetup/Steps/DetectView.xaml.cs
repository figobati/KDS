namespace Kds.DbSetup.Steps;

using System.Windows;
using System.Windows.Controls;
using Kds.DbSetup.ViewModels;

/// <summary>
/// S3 检测结果（12 项，C-02 样式：图标 + 标题 + 实测值 + 可操作提示）：
/// Error 阻断下一步；有 Warn 需勾选「我已知晓」；#11/#12 的 Warn 给一键动作（仅本工具提供，运行中管理端只读）。
/// </summary>
public partial class DetectView : UserControl
{
    /// <summary>构造。</summary>
    public DetectView() => InitializeComponent();

    private WizardViewModel ViewModel => (WizardViewModel)DataContext;

    private async void OnEnableRcsiClick(object sender, RoutedEventArgs e) => await ViewModel.EnableRcsiActionAsync();

    private async void OnSetSimpleClick(object sender, RoutedEventArgs e) => await ViewModel.SetSimpleActionAsync();

    private async void OnRetryClick(object sender, RoutedEventArgs e) => await ViewModel.RetryDetectAsync();

    private void OnBackClick(object sender, RoutedEventArgs e) => ViewModel.GoBack();

    private async void OnNextClick(object sender, RoutedEventArgs e) => await ViewModel.GoNextAsync();
}
