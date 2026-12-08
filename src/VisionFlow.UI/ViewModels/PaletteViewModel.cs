using System.Collections.ObjectModel;
using Prism.Commands;
using Prism.Mvvm;
using VisionFlow.Core.Abstractions;
using VisionFlow.Core.Models;
using VisionFlow.UI.Localization;
using VisionFlow.UI.Services;

namespace VisionFlow.UI.ViewModels;

public sealed class PaletteCategoryViewModel
{
    public PaletteCategoryViewModel(string name, IEnumerable<NodeTypeDescriptor> items)
    {
        Name = name;
        Items = new ObservableCollection<NodeTypeDescriptor>(items);
    }

    public string Name { get; }

    public ObservableCollection<NodeTypeDescriptor> Items { get; }
}

public sealed class PaletteViewModel : BindableBase
{
    private readonly IAlgorithmRegistry _registry;
    private readonly WorkflowDocument _document;
    private readonly List<NodeTypeDescriptor> _allTypes;
    private string _filterText = string.Empty;

    public PaletteViewModel(IAlgorithmRegistry registry, WorkflowDocument document)
    {
        _registry = registry;
        _document = document;
        _allTypes = registry.Types.ToList();

        Categories = new ObservableCollection<PaletteCategoryViewModel>();
        AddNodeCommand = new DelegateCommand<NodeTypeDescriptor>(AddNode);
        Rebuild();

        LocalizationService.Instance.LanguageChanged += (_, _) => RaisePropertyChanged(nameof(TypeCountText));
    }

    public ObservableCollection<PaletteCategoryViewModel> Categories { get; }

    public DelegateCommand<NodeTypeDescriptor> AddNodeCommand { get; }

    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value ?? string.Empty))
            {
                Rebuild();
            }
        }
    }

    public int TypeCount => _allTypes.Count;

    public string TypeCountText => Loc.T("palette.count", TypeCount);

    public void Refresh()
    {
        _allTypes.Clear();
        _allTypes.AddRange(_registry.Types);
        RaisePropertyChanged(nameof(TypeCount));
        RaisePropertyChanged(nameof(TypeCountText));
        Rebuild();
    }

    private void AddNode(NodeTypeDescriptor? descriptor)
    {
        if (descriptor is null) return;

        var index = _document.Nodes.Count;
        var x = 80 + (index % 4) * 280;
        var y = 90 + (index / 4) * 190;
        _document.AddNode(descriptor, x, y);
    }

    private void Rebuild()
    {
        Categories.Clear();

        var filtered = (string.IsNullOrWhiteSpace(FilterText)
            ? _allTypes
            : _allTypes.Where(t =>
                t.DisplayName.Contains(FilterText, StringComparison.OrdinalIgnoreCase)
                || t.Category.Contains(FilterText, StringComparison.OrdinalIgnoreCase)
                || t.TypeKey.Contains(FilterText, StringComparison.OrdinalIgnoreCase)
                || t.Description.Contains(FilterText, StringComparison.OrdinalIgnoreCase)))
            .Where(t => !t.Hidden || !string.IsNullOrWhiteSpace(FilterText));

        foreach (var group in filtered.GroupBy(t => t.Category).OrderBy(g => g.Key))
        {
            Categories.Add(new PaletteCategoryViewModel(group.Key, group.OrderBy(t => t.DisplayName)));
        }
    }
}
