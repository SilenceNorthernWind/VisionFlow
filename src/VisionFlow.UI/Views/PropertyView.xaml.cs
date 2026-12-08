using System.Windows.Controls;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

public partial class PropertyView : UserControl
{
    public PropertyView(PropertyViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
