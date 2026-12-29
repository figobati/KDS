namespace Kds.DbSetup.Steps;

using System.Windows;
using System.Windows.Controls;
using Kds.DbSetup.ViewModels;

/// <summary>S5 执行页（设计 §11.2 / §11.4）：6 步进度（等待/执行中/✓/跳过/✗）+ 取消（当前步骤结束后生效）。</summary>
public partial class ExecuteView : UserControl
{
    /// <summary>构造。</summary>
    public ExecuteView() => InitializeComponent();

    private WizardViewModel ViewModel => (WizardViewModel)DataContext;

    private void OnCancelClick(object sender, RoutedEventArgs e) => ViewModel.RequestCancel();
}
