namespace Kds.DbSetup.Steps;

using System.Windows;
using System.Windows.Controls;
using Kds.DbSetup.ViewModels;
using Kds.Infrastructure.Setup;

/// <summary>S4 初始化方式（设计 §11.2）：自动建库 / 使用已有库（SQLite 只有自动建库）+ 执行计划 4 项。</summary>
public partial class InitModeView : UserControl
{
    /// <summary>构造。</summary>
    public InitModeView()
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

        AutoCreateRadio.IsChecked = string.Equals(vm.SelectedInitMode, DbProbeInitModes.AutoCreate, StringComparison.Ordinal);
        UseExistingRadio.IsChecked = string.Equals(vm.SelectedInitMode, DbProbeInitModes.UseExisting, StringComparison.Ordinal);
        UseExistingRadio.IsEnabled = vm.AvailableInitModes.Contains(DbProbeInitModes.UseExisting, StringComparer.Ordinal);
    }

    private void OnAutoCreateClick(object sender, RoutedEventArgs e) =>
        ViewModel.SetInitMode(DbProbeInitModes.AutoCreate);

    private void OnUseExistingClick(object sender, RoutedEventArgs e) =>
        ViewModel.SetInitMode(DbProbeInitModes.UseExisting);

    private void OnBackClick(object sender, RoutedEventArgs e) => ViewModel.GoBack();

    private async void OnExecuteClick(object sender, RoutedEventArgs e) => await ViewModel.GoNextAsync();
}
