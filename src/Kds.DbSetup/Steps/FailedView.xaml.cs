namespace Kds.DbSetup.Steps;

using System.Windows;
using System.Windows.Controls;
using Kds.DbSetup.ViewModels;

/// <summary>Failed / Cancelled 页（设计 §11.2）：失败步骤 + 可读原因 + [重试] / [返回第 2 步] / [退出]；不删库。</summary>
public partial class FailedView : UserControl
{
    /// <summary>构造。</summary>
    public FailedView() => InitializeComponent();

    private WizardViewModel ViewModel => (WizardViewModel)DataContext;

    private async void OnRetryClick(object sender, RoutedEventArgs e) => await ViewModel.GoNextAsync();

    private void OnBackClick(object sender, RoutedEventArgs e) => ViewModel.GoBack();

    private void OnExitClick(object sender, RoutedEventArgs e) =>
        Window.GetWindow(this)?.Close();
}
