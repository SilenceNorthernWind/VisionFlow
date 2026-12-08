using System.Windows.Controls;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

public partial class RunHistoryView : UserControl
{
    public RunHistoryView(RunHistoryViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
