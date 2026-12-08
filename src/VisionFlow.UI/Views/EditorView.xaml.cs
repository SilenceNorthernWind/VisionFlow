using System.Windows.Controls;

namespace VisionFlow.UI.Views;

public partial class EditorView : UserControl
{
    public EditorView(PaletteView paletteView, CanvasView canvasView, PropertyView propertyView)
    {
        InitializeComponent();

        PaletteHost.Content = paletteView;
        CanvasHost.Content = canvasView;
        PropertyHost.Content = propertyView;
    }
}
