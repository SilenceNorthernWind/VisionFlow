using System.Windows.Controls;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

public partial class MonitorView : UserControl
{
    public MonitorView(MonitorViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
