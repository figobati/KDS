namespace Kds.DbSetup;

using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Kds.DbSetup.Steps;
using Kds.DbSetup.ViewModels;

/// <summary>
/// 五步向导主窗口（800×600 单列 + 步骤条，设计 §11.1 / §11.2）：按 <see cref="WizardViewModel.State"/> 切换页面。
/// </summary>
public partial class MainWindow : Window
{
    private readonly WizardViewModel _viewModel;
    private readonly SelectProviderView _selectProviderView = new();
    private readonly ConnectionParamsView _connectionParamsView = new();
    private readonly DetectView _detectView = new();
    private readonly InitModeView _initModeView = new();
    private readonly ExecuteView _executeView = new();
    private readonly DoneView _doneView = new();
    private readonly FailedView _failedView = new();

    /// <summary>构造并绑定 ViewModel（页面实例复用，数据上下文统一）。</summary>
    /// <param name="viewModel">向导 ViewModel。</param>
    public MainWindow(WizardViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(viewModel);
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        foreach (var view in AllViews())
        {
            view.DataContext = _viewModel;
        }

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Closed += (_, _) => _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ShowState(_viewModel.State);
    }

    private IEnumerable<UserControl> AllViews()
    {
        yield return _selectProviderView;
        yield return _connectionParamsView;
        yield return _detectView;
        yield return _initModeView;
        yield return _executeView;
        yield return _doneView;
        yield return _failedView;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WizardViewModel.State))
        {
            ShowState(_viewModel.State);
        }
        else if (e.PropertyName == nameof(WizardViewModel.StepNumber))
        {
            UpdateStepBar();
        }
    }

    private void ShowState(string state)
    {
        StepHost.Content = state switch
        {
            WizardStates.SelectProvider => _selectProviderView,
            WizardStates.ConnectionParams => _connectionParamsView,
            WizardStates.Detect => _detectView,
            WizardStates.InitMode => _initModeView,
            WizardStates.Execute => _executeView,
            WizardStates.Done => _doneView,
            WizardStates.Failed or WizardStates.Cancelled => _failedView,
            _ => _selectProviderView,
        };
        UpdateStepBar();
    }

    private void UpdateStepBar()
    {
        var current = _viewModel.StepNumber;
        var labels = new[] { Step1Label, Step2Label, Step3Label, Step4Label, Step5Label };
        for (var index = 0; index < labels.Length; index++)
        {
            var active = index + 1 == current;
            labels[index].FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
            labels[index].Foreground = active
                ? System.Windows.Media.Brushes.Black
                : System.Windows.Media.Brushes.Gray;
        }
    }
}
