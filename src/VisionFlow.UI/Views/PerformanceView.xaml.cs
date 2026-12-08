using System.Windows.Controls;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

public partial class PerformanceView : UserControl
{
    private readonly PerformanceViewModel _viewModel;

    public PerformanceView(PerformanceViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Loaded += (_, _) => _viewModel.Refresh();
    }
}
