using System.Windows;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

public partial class ShellWindow : Window
{
    public ShellWindow(ShellViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
