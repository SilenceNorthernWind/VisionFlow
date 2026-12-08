using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Input;
using VisionFlow.UI.Hmi;

namespace VisionFlow.UI.Views;

/// <summary>绑定管理窗口：集中查看、定位与清理界面控件的绑定。</summary>
public partial class HmiBindingManagerWindow : Window
{
    private readonly HmiDocument _document;
    private readonly Action<HmiPage, HmiControlModel> _onLocate;
    private readonly ObservableCollection<HmiBindingRow> _rows = new();

    public HmiBindingManagerWindow(HmiDocument document, Action<HmiPage, HmiControlModel> onLocate)
    {
        InitializeComponent();

        _document = document ?? throw new ArgumentNullException(nameof(document));
        _onLocate = onLocate ?? throw new ArgumentNullException(nameof(onLocate));

        RowsGrid.ItemsSource = _rows;
        Reload();
    }

    private void Reload()
    {
        _rows.Clear();
        foreach (var page in _document.Pages)
        {
            foreach (var control in page.Controls)
            {
                _rows.Add(new HmiBindingRow(page, control));
            }
        }

        var bound = _rows.Count(r => !r.IsIncomplete);
        var incomplete = _rows.Count(r => r.IsIncomplete);
        StatusText.Text = $"共 {_rows.Count} 个控件，已绑定 {bound} 个，未完成 {incomplete} 个。";
    }

    private HmiBindingRow? Selected => RowsGrid.SelectedItem as HmiBindingRow;

    private void OnRefreshClick(object sender, RoutedEventArgs e) => Reload();

    private void OnLocateClick(object sender, RoutedEventArgs e) => Locate();

    private void OnGridDoubleClick(object sender, MouseButtonEventArgs e) => Locate();

    private void Locate()
    {
        if (Selected is not { } row) return;

        _onLocate(row.Page, row.Control);
        Close();
    }

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row) return;

        row.Control.Binding.Clear();
        Reload();
        StatusText.Text = $"已清除“{row.Control.Name}”的绑定。";
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}

/// <summary>绑定管理器中的一行。</summary>
public sealed class HmiBindingRow
{
    public HmiBindingRow(HmiPage page, HmiControlModel control)
    {
        Page = page;
        Control = control;
    }

    public HmiPage Page { get; }

    public HmiControlModel Control { get; }

    public string PageName => Page.Name;

    public string ControlName => Control.Name;

    public string KindText => HmiControlCatalog.TitleOf(Control.Kind);

    public string DirectionText => HmiChoices.Title(HmiChoices.Directions, Control.Binding.Direction.ToString());

    public string TargetText => string.IsNullOrWhiteSpace(Control.Binding.NodeName) ? "—" : Control.Binding.NodeName;

    public string KeyText => string.IsNullOrWhiteSpace(Control.Binding.Key) ? "—" : Control.Binding.Key;

    public bool IsIncomplete => HmiBindingCatalog.IsIncomplete(Control.Binding, Control.Kind);

    public string StatusText => IsIncomplete ? "未完成" : "已绑定";

    public string DetailText
    {
        get
        {
            if (Control.Binding.Direction == HmiBindingDirection.Command)
            {
                return Control.Binding.TriggerScope == HmiTriggerScope.Workflow
                    ? "点击运行整个流程"
                    : "点击运行到绑定节点";
            }

            var source = HmiChoices.Title(HmiChoices.Sources, Control.Binding.Source.ToString());
            var converter = HmiChoices.Title(HmiChoices.Converters, Control.Binding.Converter.ToString());
            var autoRun = Control.Binding.Direction == HmiBindingDirection.Input && Control.Binding.AutoRun
                ? " · 写回后自动运行"
                : string.Empty;
            return $"{source} · {converter}{autoRun}";
        }
    }
}