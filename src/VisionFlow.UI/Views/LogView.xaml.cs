using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Views;

public partial class LogView : UserControl
{
    private readonly LogViewModel _viewModel;
    private readonly DispatcherTimer _scrollTimer;
    private ScrollViewer? _scrollViewer;

    public LogView(LogViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        // 日志按批写入，滚动也按批合并：一次刷新只滚一次，
        // 不再为每条日志做 UpdateLayout / ScrollIntoView。
        _scrollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _scrollTimer.Tick += (_, _) =>
        {
            _scrollTimer.Stop();
            ScrollToLatest();
        };

        viewModel.Entries.CollectionChanged += (_, _) => QueueScroll();

        Loaded += (_, _) =>
        {
            _scrollViewer ??= FindScrollViewer(LogList);
            ScrollToLatest();
        };
        Unloaded += (_, _) => _scrollTimer.Stop();
    }

    private void QueueScroll()
    {
        if (!_viewModel.AutoScroll) return;
        if (!_scrollTimer.IsEnabled)
        {
            _scrollTimer.Start();
        }
    }

    private void ScrollToLatest()
    {
        if (!_viewModel.AutoScroll || LogList.Items.Count == 0)
        {
            return;
        }

        _scrollViewer ??= FindScrollViewer(LogList);
        _scrollViewer?.ScrollToEnd();
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer) return viewer;

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            if (FindScrollViewer(VisualTreeHelper.GetChild(root, i)) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}