using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using Prism.Commands;
using Prism.Mvvm;
using VisionFlow.Data.Logging;

namespace VisionFlow.UI.ViewModels;

/// <summary>
/// 日志面板：订阅 log4net UI Appender，支持级别/关键字过滤。
/// 日志可能来自任意线程且刷新频率很高，Appender 回调只入队，
/// 由 UI 线程的定时器批量写入集合，避免逐条 Dispatcher 调用把消息队列撑爆。
/// </summary>
public sealed class LogViewModel : BindableBase
{
    private const int MaxEntries = 2000;

    /// <summary>一次批量写入的最大条数，防止单次刷新占用 UI 线程过久。</summary>
    private const int FlushBatch = 2000;

    /// <summary>超过上限时一次多删一些，避免每条日志都触发一次 RemoveAt(0)。</summary>
    private const int TrimChunk = 500;

    /// <summary>等待写入队列的上限，UI 长时间卡顿时丢弃最旧的日志，避免内存无限增长。</summary>
    private const int PendingLimit = 20_000;

    private readonly UiLogAppender _appender;
    private readonly ConcurrentQueue<LogEntry> _pending = new();
    private readonly DispatcherTimer? _timer;

    private string _filterText = string.Empty;
    private string _selectedLevel = "全部";
    private bool _autoScroll = true;

    public LogViewModel(UiLogAppender appender)
    {
        _appender = appender;

        Entries = new ObservableCollection<LogEntry>();
        View = CollectionViewSource.GetDefaultView(Entries);
        View.Filter = FilterEntry;

        Levels = new[] { "全部", "INFO", "WARN", "ERROR", "DEBUG" };
        ClearCommand = new DelegateCommand(() =>
        {
            while (_pending.TryDequeue(out _))
            {
                // 清空待写入队列，避免清空后旧日志又冒出来。
            }

            Entries.Clear();
            RaisePropertyChanged(nameof(EntryCountText));
        });
        RefreshCommand = new DelegateCommand(() =>
        {
            View.Refresh();
            RaisePropertyChanged(nameof(EntryCountText));
        });

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(120)
            };
            _timer.Tick += (_, _) => FlushPending();
            _timer.Start();
        }

        _appender.LogAppended += OnLogAppended;
    }

    public ObservableCollection<LogEntry> Entries { get; }

    public ICollectionView View { get; }

    public string[] Levels { get; }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (!SetProperty(ref _filterText, value ?? string.Empty)) return;
            View.Refresh();
            RaisePropertyChanged(nameof(EntryCountText));
        }
    }

    public string SelectedLevel
    {
        get => _selectedLevel;
        set
        {
            if (!SetProperty(ref _selectedLevel, value ?? "全部")) return;
            View.Refresh();
            RaisePropertyChanged(nameof(EntryCountText));
        }
    }

    public bool AutoScroll
    {
        get => _autoScroll;
        set => SetProperty(ref _autoScroll, value);
    }

    public string EntryCountText
    {
        get
        {
            var filtered = !string.IsNullOrWhiteSpace(_filterText)
                           || !string.Equals(_selectedLevel, "全部", StringComparison.OrdinalIgnoreCase);
            return filtered
                ? $"{View.Cast<object>().Count()} / {Entries.Count} 条"
                : $"{Entries.Count} 条";
        }
    }

    public DelegateCommand ClearCommand { get; }

    public DelegateCommand RefreshCommand { get; }

    private bool FilterEntry(object item)
    {
        if (item is not LogEntry entry) return false;

        if (!string.Equals(SelectedLevel, "全部", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(entry.Level, SelectedLevel, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(FilterText)) return true;

        return entry.Message.Contains(FilterText, StringComparison.OrdinalIgnoreCase)
               || entry.Logger.Contains(FilterText, StringComparison.OrdinalIgnoreCase);
    }

    private void OnLogAppended(object? sender, LogEntry entry)
    {
        _pending.Enqueue(entry);

        while (_pending.Count > PendingLimit && _pending.TryDequeue(out _))
        {
            // 丢弃最旧的日志，优先保证界面响应。
        }

        // 没有 Application（例如单元测试）时退化为直接写入。
        if (_timer is not null) return;

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            FlushPending();
        }
        else if (dispatcher.CheckAccess())
        {
            FlushPending();
        }
        else
        {
            dispatcher.BeginInvoke(new Action(FlushPending), DispatcherPriority.Background);
        }
    }

    private void FlushPending()
    {
        var added = 0;
        while (added < FlushBatch && _pending.TryDequeue(out var entry))
        {
            Entries.Add(entry);
            added++;
        }

        if (added == 0) return;

        if (Entries.Count > MaxEntries)
        {
            var remove = Math.Min(Entries.Count - MaxEntries + TrimChunk, Entries.Count);
            for (var i = 0; i < remove; i++)
            {
                Entries.RemoveAt(0);
            }
        }

        RaisePropertyChanged(nameof(EntryCountText));
    }
}