namespace Kds.DbSetup.Steps;

using System.Windows;
using System.Windows.Controls;
using Kds.DbSetup.ViewModels;
using Kds.Infrastructure.Setup;

/// <summary>S1 选择数据库类型（设计 §11.2：选中即进 S2；换类型清空 S2/S3/S4）。</summary>
public partial class SelectProviderView : UserControl
{
    /// <summary>构造。</summary>
    public SelectProviderView() => InitializeComponent();

    private WizardViewModel ViewModel => (WizardViewModel)DataContext;

    private void OnSqliteClick(object sender, RoutedEventArgs e) =>
        ViewModel.SelectProvider(KdsApiProviderNames.Sqlite);

    private void OnSqlServerClick(object sender, RoutedEventArgs e) =>
        ViewModel.SelectProvider(KdsApiProviderNames.SqlServer);
}
