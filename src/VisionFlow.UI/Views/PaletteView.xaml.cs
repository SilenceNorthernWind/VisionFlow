using System.Windows.Controls;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

public partial class PaletteView : UserControl
{
    public PaletteView(PaletteViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
