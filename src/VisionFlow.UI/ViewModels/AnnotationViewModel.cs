using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using OpenCvSharp;
using Prism.Commands;
using Prism.Mvvm;
using VisionFlow.Algorithms.Annotation;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.UI.Controls;
using VisionFlow.UI.Imaging;
using VisionFlow.UI.Localization;
using VisionFlow.UI.Services;

namespace VisionFlow.UI.ViewModels;

public sealed class AnnotationClassOption
{
    public AnnotationClassOption(int id, string name)
    {
        Id = id;
        Name = name;
        ColorBrush = AnnotationPalette.BrushFor(id);
    }

    public int Id { get; }

    public string Name { get; }

    public string Display => $"{Id} · {Name}";

    public System.Windows.Media.Brush ColorBrush { get; }
}

/// <summary>
/// 自动标注平台：导入图像 → YOLO/RF-DETR 粗检 → SAM 框提示精修 → 画布笔刷人工精修 → 数据集导出。
/// 独立于工作流，所有目标类别在精修过程中保持不变，只允许显式修改。
/// </summary>
public sealed class AnnotationViewModel : BindableBase
{
    private static readonly string[] ImageExtensions =
    {
        ".jpg", ".jpeg", ".png", ".bmp", ".tif", ".tiff", ".webp"
    };

    private AnnotationProject _project;
    private AnnotationImage? _selectedImage;
    private AnnotationObject? _selectedObject;
    private BitmapSource? _currentImageSource;
    private string _statusText;
    private string _classNamesText = string.Empty;
    private string _lastExportText = string.Empty;
    private string? _projectPath;
    private bool _isBusy;
    private bool _annotateSelectedOnly;
    private bool _preserveManual = true;
    private bool _updatingClassNames;
    private double _brushSize = 24;
    private AnnotationTool _tool = AnnotationTool.Select;
    private double _progress;
    private CancellationTokenSource? _cancellation;
    private string _imageSearchText = string.Empty;
    private AnnotationClassOption? _activeClass;
    private string _classRenameText = string.Empty;
    private string _samStatusText = "SAM：正在检测运行库与本地模型…";
    private bool _isSamReady;
    private bool _isSamProvisioning;
    private double _samDownloadProgress;

    public AnnotationViewModel()
    {
        _project = CreateProject();
        _statusText = Loc.T("annotation.status.ready");
        ImagesView = CollectionViewSource.GetDefaultView(Images);
        ImagesView.Filter = FilterImage;

        NewProjectCommand = new DelegateCommand(NewProject, () => !IsBusy);
        OpenProjectCommand = new DelegateCommand(OpenProject, () => !IsBusy);
        SaveProjectCommand = new DelegateCommand(SaveProject, () => !IsBusy);
        ImportImagesCommand = new DelegateCommand(ImportImages, () => !IsBusy);
        ImportFolderCommand = new DelegateCommand(ImportFolder, () => !IsBusy);
        AutoAnnotateCommand = new DelegateCommand(async () => await AutoAnnotateAsync(), () => !IsBusy);
        CancelCommand = new DelegateCommand(Cancel, () => IsBusy);
        ExportCommand = new DelegateCommand(async () => await ExportAsync(false), () => !IsBusy);
        ExportCvatCommand = new DelegateCommand(async () => await ExportAsync(true), () => !IsBusy);
        ReassignSplitCommand = new DelegateCommand(ReassignSplit, () => !IsBusy);
        AddObjectCommand = new DelegateCommand(AddObject, () => !IsBusy && SelectedImage is not null);
        DeleteObjectCommand = new DelegateCommand(DeleteObject, () => !IsBusy && SelectedObject is not null);
        ClearObjectsCommand = new DelegateCommand(ClearObjects, () => !IsBusy && SelectedImage is not null);
        DeleteImageCommand = new DelegateCommand(DeleteImage, () => !IsBusy && SelectedImage is not null);
        PreviousImageCommand = new DelegateCommand(() => StepImage(-1));
        NextImageCommand = new DelegateCommand(() => StepImage(1));
        RefreshSamCommand = new DelegateCommand(async () => await RefreshSamStatusAsync(true), () => !IsBusy);

        BrowseModelCommand = new DelegateCommand(BrowseModel);
        BrowseClassNamesCommand = new DelegateCommand(BrowseClassNames);
        RenameClassCommand = new DelegateCommand(RenameClass, () => !IsBusy && ActiveClass is not null);

        LocalizationService.Instance.LanguageChanged += (_, _) => OnLanguageChanged();
        RefreshClassOptions();
        _ = RefreshSamStatusAsync(false);
    }

    public AnnotationProject Project
    {
        get => _project;
        private set
        {
            if (!SetProperty(ref _project, value)) return;
            _projectPath = null;
            RebindImagesView();
            RaisePropertyChanged(nameof(Images));
            RaisePropertyChanged(nameof(ProjectName));
            RaisePropertyChanged(nameof(ProjectPathText));
            RaiseAllSettings();
            RaiseStats();
        }
    }

    public ObservableCollection<AnnotationImage> Images => Project.Images;

    public ICollectionView ImagesView { get; private set; }

    public string ImageSearchText
    {
        get => _imageSearchText;
        set
        {
            if (!SetProperty(ref _imageSearchText, value)) return;
            ImagesView.Refresh();
        }
    }

    public AnnotationClassOption? ActiveClass
    {
        get => _activeClass;
        set
        {
            if (!SetProperty(ref _activeClass, value)) return;
            ClassRenameText = value?.Name ?? string.Empty;
            RaisePropertyChanged(nameof(ActiveClassId));
            RenameClassCommand.RaiseCanExecuteChanged();
        }
    }

    public string ClassRenameText
    {
        get => _classRenameText;
        set => SetProperty(ref _classRenameText, value);
    }

    public int ActiveClassId => ActiveClass?.Id ?? (ClassOptions.Count > 0 ? ClassOptions[0].Id : 0);

    public string ProjectName
    {
        get => Project.Name;
        set
        {
            if (Project.Name == value) return;
            Project.Name = value;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(ProjectPathText));
        }
    }

    public string ProjectPathText => string.IsNullOrWhiteSpace(_projectPath)
        ? Loc.T("annotation.project.unsaved")
        : _projectPath!;

    public AnnotationImage? SelectedImage
    {
        get => _selectedImage;
        set
        {
            if (!SetProperty(ref _selectedImage, value)) return;
            SelectedObject = null;
            LoadImage(value);
            RaisePropertyChanged(nameof(ImageInfoText));
            RaisePropertyChanged(nameof(HasSelectedImage));
            RaiseCommandStates();
        }
    }

    public AnnotationObject? SelectedObject
    {
        get => _selectedObject;
        set
        {
            if (!SetProperty(ref _selectedObject, value)) return;
            RaisePropertyChanged(nameof(SelectedObjectClassId));
            RaisePropertyChanged(nameof(HasSelectedObject));
            RaiseCommandStates();
        }
    }

    public BitmapSource? CurrentImageSource
    {
        get => _currentImageSource;
        private set => SetProperty(ref _currentImageSource, value);
    }

    public int ImageWidth => SelectedImage?.Width ?? 0;

    public int ImageHeight => SelectedImage?.Height ?? 0;

    public bool HasSelectedImage => SelectedImage is not null;

    public bool HasSelectedObject => SelectedObject is not null;

    public string ImageInfoText
    {
        get
        {
            if (SelectedImage is null) return Loc.T("annotation.image.empty");
            return Loc.T("annotation.image.info", SelectedImage.DisplayName, SelectedImage.Width, SelectedImage.Height,
                SelectedImage.Objects.Count, SelectedImage.SplitText);
        }
    }

    public string ObjectCountText => Loc.T("annotation.stats.objects", Project.ObjectCount, Project.AnnotatedImageCount);
    public string ImageCountText => Loc.T("annotation.stats.images", Images.Count);
    public string SplitSummaryText
    {
        get
        {
            var train = Images.Count(image => image.Split == AnnotationSplit.Train);
            var valid = Images.Count(image => image.Split == AnnotationSplit.Valid);
            var test = Images.Count(image => image.Split == AnnotationSplit.Test);
            return Loc.T("annotation.split.summary", train, valid, test);
        }
    }

    public string LastExportText
    {
        get => _lastExportText;
        private set => SetProperty(ref _lastExportText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            RaiseCommandStates();
        }
    }

    public double Progress
    {
        get => _progress;
        private set => SetProperty(ref _progress, value);
    }

    public AnnotationTool Tool
    {
        get => _tool;
        set
        {
            if (!SetProperty(ref _tool, value)) return;
            RaisePropertyChanged(nameof(SelectedToolIndex));
            RaisePropertyChanged(nameof(IsSelectTool));
            RaisePropertyChanged(nameof(IsBrushTool));
            RaisePropertyChanged(nameof(IsEraserTool));
        }
    }

    public int SelectedToolIndex
    {
        get => (int)Tool;
        set => Tool = (AnnotationTool)Math.Clamp(value, 0, 2);
    }

    public bool IsSelectTool
    {
        get => Tool == AnnotationTool.Select;
        set
        {
            if (value) Tool = AnnotationTool.Select;
        }
    }

    public bool IsBrushTool
    {
        get => Tool == AnnotationTool.Brush;
        set
        {
            if (value) Tool = AnnotationTool.Brush;
        }
    }

    public bool IsEraserTool
    {
        get => Tool == AnnotationTool.Eraser;
        set
        {
            if (value) Tool = AnnotationTool.Eraser;
        }
    }

    public IReadOnlyList<string> ToolOptions => new[]
    {
        Loc.T("annotation.tool.select"),
        Loc.T("annotation.tool.brush"),
        Loc.T("annotation.tool.eraser")
    };

    public double BrushSize
    {
        get => _brushSize;
        set => SetProperty(ref _brushSize, Math.Clamp(value, 1, 300));
    }

    public bool AnnotateSelectedOnly
    {
        get => _annotateSelectedOnly;
        set => SetProperty(ref _annotateSelectedOnly, value);
    }

    public bool PreserveManual
    {
        get => _preserveManual;
        set => SetProperty(ref _preserveManual, value);
    }

    // ---- 推理设置 ----
    public string ModelPath
    {
        get => Project.Settings.ModelPath;
        set => SetSetting(() => Project.Settings.ModelPath, v => Project.Settings.ModelPath = v, value, nameof(ModelPath));
    }

    public string SamAssemblyPath
    {
        get => Project.Settings.SamAssemblyPath;
        set => SetSetting(() => Project.Settings.SamAssemblyPath, v => Project.Settings.SamAssemblyPath = v, value,
            nameof(SamAssemblyPath));
    }

    public string SamModelPath
    {
        get => Project.Settings.SamModelPath;
        set => SetSetting(() => Project.Settings.SamModelPath, v => Project.Settings.SamModelPath = v, value,
            nameof(SamModelPath));
    }

    public string ClassNamesPath
    {
        get => Project.Settings.ClassNamesPath;
        set => SetSetting(() => Project.Settings.ClassNamesPath, v => Project.Settings.ClassNamesPath = v, value,
            nameof(ClassNamesPath));
    }

    public string ClassNamesText
    {
        get => _classNamesText;
        set
        {
            if (!SetProperty(ref _classNamesText, value) || _updatingClassNames) return;
            ApplyClassNames(ParseClassNames(value), updateText: false);
        }
    }

    public double Confidence
    {
        get => Project.Settings.Confidence;
        set => SetSetting(() => Project.Settings.Confidence,
            v => Project.Settings.Confidence = Math.Clamp(v, 0.01, 0.99), value, nameof(Confidence));
    }

    public double NmsThreshold
    {
        get => Project.Settings.NmsThreshold;
        set => SetSetting(() => Project.Settings.NmsThreshold,
            v => Project.Settings.NmsThreshold = Math.Clamp(v, 0.01, 0.99), value, nameof(NmsThreshold));
    }

    public double PixelConfidence
    {
        get => Project.Settings.PixelConfidence;
        set => SetSetting(() => Project.Settings.PixelConfidence,
            v => Project.Settings.PixelConfidence = Math.Clamp(v, 0.05, 0.95), value, nameof(PixelConfidence));
    }

    public int InputSize
    {
        get => Project.Settings.InputSize;
        set => SetSetting(() => Project.Settings.InputSize,
            v => Project.Settings.InputSize = Math.Clamp(v, 32, 4096), value, nameof(InputSize));
    }

    public int MaxDetections
    {
        get => Project.Settings.MaxDetections;
        set => SetSetting(() => Project.Settings.MaxDetections,
            v => Project.Settings.MaxDetections = Math.Clamp(v, 1, 1000), value, nameof(MaxDetections));
    }

    public int SelectedLayoutIndex
    {
        get => (int)Project.Settings.Layout;
        set
        {
            var layout = (AnnotationModelLayout)Math.Clamp(value, 0, 3);
            if (Project.Settings.Layout == layout) return;
            Project.Settings.Layout = layout;
            RaisePropertyChanged();
        }
    }

    public int SelectedTaskIndex
    {
        get => (int)Project.Settings.Task;
        set
        {
            var task = (AnnotationModelTask)Math.Clamp(value, 0, 2);
            if (Project.Settings.Task == task) return;
            Project.Settings.Task = task;
            RaisePropertyChanged();
        }
    }

    public IReadOnlyList<string> LayoutOptions => new[]
    {
        Loc.T("annotation.layout.auto"), Loc.T("annotation.layout.v5"),
        Loc.T("annotation.layout.v8"), Loc.T("annotation.layout.detr")
    };

    public IReadOnlyList<string> TaskOptions => new[]
    {
        Loc.T("annotation.task.auto"), Loc.T("annotation.task.detect"), Loc.T("annotation.task.segment")
    };

    public bool UseSam
    {
        get => Project.Settings.UseSam;
        set
        {
            if (Project.Settings.UseSam == value) return;
            Project.Settings.UseSam = value;
            RaisePropertyChanged();
        }
    }

    public int SamDeviceIndex
    {
        get => (int)Project.Settings.SamDevice;
        set
        {
            var device = (AnnotationDevice)Math.Clamp(value, 0, 1);
            if (Project.Settings.SamDevice == device) return;
            Project.Settings.SamDevice = device;
            RaisePropertyChanged();
            RaisePropertyChanged(nameof(SamDeviceText));
            UpdateSamStatusText();
        }
    }

    public IReadOnlyList<string> DeviceOptions => new[] { "CPU", "CUDA" };

    public string SamDeviceText => Project.Settings.SamDevice == AnnotationDevice.Cuda ? "CUDA" : "CPU";

    public string SamStatusText
    {
        get => _samStatusText;
        private set => SetProperty(ref _samStatusText, value);
    }

    public bool IsSamReady
    {
        get => _isSamReady;
        private set => SetProperty(ref _isSamReady, value);
    }

    public bool IsSamProvisioning
    {
        get => _isSamProvisioning;
        private set => SetProperty(ref _isSamProvisioning, value);
    }

    public double SamDownloadProgress
    {
        get => _samDownloadProgress;
        private set => SetProperty(ref _samDownloadProgress, value);
    }

    public int SamIterations
    {
        get => Project.Settings.SamIterations;
        set => SetSetting(() => Project.Settings.SamIterations,
            v => Project.Settings.SamIterations = Math.Clamp(v, 1, 12), value, nameof(SamIterations));
    }

    // ---- 导出设置 ----
    public int SelectedFormatIndex
    {
        get => (int)Project.Settings.ExportFormat;
        set
        {
            var format = (AnnotationFormat)Math.Clamp(value, 0, 1);
            if (Project.Settings.ExportFormat == format) return;
            Project.Settings.ExportFormat = format;
            RaisePropertyChanged();
        }
    }

    public IReadOnlyList<string> FormatOptions => new[] { "YOLO-seg", "COCO" };

    public double TrainRatio
    {
        get => Project.Settings.TrainRatio;
        set => SetSetting(() => Project.Settings.TrainRatio,
            v => Project.Settings.TrainRatio = Math.Max(0, v), value, nameof(TrainRatio));
    }

    public double ValidRatio
    {
        get => Project.Settings.ValidRatio;
        set => SetSetting(() => Project.Settings.ValidRatio,
            v => Project.Settings.ValidRatio = Math.Max(0, v), value, nameof(ValidRatio));
    }

    public double TestRatio
    {
        get => Project.Settings.TestRatio;
        set => SetSetting(() => Project.Settings.TestRatio,
            v => Project.Settings.TestRatio = Math.Max(0, v), value, nameof(TestRatio));
    }

    public int SplitSeed
    {
        get => Project.Settings.SplitSeed;
        set => SetSetting(() => Project.Settings.SplitSeed, v => Project.Settings.SplitSeed = v, value, nameof(SplitSeed));
    }

    // ---- 类别 ----
    public ObservableCollection<AnnotationClassOption> ClassOptions { get; } = new();

    public int SelectedObjectClassId
    {
        get => SelectedObject?.ClassId ?? 0;
        set
        {
            if (SelectedObject is null) return;
            var id = Math.Max(0, value);
            SelectedObject.ClassId = id;
            SelectedObject.ClassName = ClassNameFor(id);
            RaisePropertyChanged();
            RefreshClassOptions();
        }
    }

    public IReadOnlyList<string> SplitOptions => new[]
    {
        Loc.T("annotation.split.train"), Loc.T("annotation.split.valid"), Loc.T("annotation.split.test")
    };

    // ---- 命令 ----
    public DelegateCommand NewProjectCommand { get; }
    public DelegateCommand OpenProjectCommand { get; }
    public DelegateCommand SaveProjectCommand { get; }
    public DelegateCommand ImportImagesCommand { get; }
    public DelegateCommand ImportFolderCommand { get; }
    public DelegateCommand AutoAnnotateCommand { get; }
    public DelegateCommand CancelCommand { get; }
    public DelegateCommand ExportCommand { get; }
    public DelegateCommand ExportCvatCommand { get; }
    public DelegateCommand ReassignSplitCommand { get; }
    public DelegateCommand AddObjectCommand { get; }
    public DelegateCommand DeleteObjectCommand { get; }
    public DelegateCommand ClearObjectsCommand { get; }
    public DelegateCommand DeleteImageCommand { get; }
    public DelegateCommand PreviousImageCommand { get; }
    public DelegateCommand NextImageCommand { get; }
    public DelegateCommand BrowseModelCommand { get; }
    public DelegateCommand BrowseClassNamesCommand { get; }
    public DelegateCommand RefreshSamCommand { get; }
    public DelegateCommand RenameClassCommand { get; }

    public void HandleCreateObject(AnnotationPoint point)
    {
        if (SelectedImage is null || IsBusy) return;

        var size = Math.Max(16, Math.Min(SelectedImage.Width, SelectedImage.Height) / 8.0);
        var left = Math.Clamp(point.X - size / 2, 0, Math.Max(0, SelectedImage.Width - size));
        var top = Math.Clamp(point.Y - size / 2, 0, Math.Max(0, SelectedImage.Height - size));
        var rect = new OpenCvSharp.Rect((int)Math.Round(left), (int)Math.Round(top),
            Math.Max(1, (int)Math.Round(size)), Math.Max(1, (int)Math.Round(size)));

        var id = ActiveClassId;
        var obj = new AnnotationObject
        {
            ClassId = id,
            ClassName = ClassNameFor(id),
            Source = AnnotationObjectSource.Manual,
            Polygon = MaskGeometry.RectanglePolygon(rect)
        };

        SelectedImage.Objects.Add(obj);
        SelectedObject = obj;
        SelectedImage.NotifyContentChanged();
        SetStatus(Loc.T("annotation.status.added"));
        RaiseStats();
    }

    public void HandleGeometryChanged()
    {
        if (SelectedImage is null) return;
        SelectedImage.NotifyContentChanged();
        RaiseStats();
        TryAutoSave();
    }

    private void RebindImagesView()
    {
        ImagesView = CollectionViewSource.GetDefaultView(Images);
        ImagesView.Filter = FilterImage;
        RaisePropertyChanged(nameof(ImagesView));
    }

    private bool FilterImage(object item)
    {
        if (item is not AnnotationImage image) return false;
        if (string.IsNullOrWhiteSpace(ImageSearchText)) return true;
        return image.DisplayName.Contains(ImageSearchText.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>自动检测 SamSharp 运行库与本地权重；缺失时按需下载默认 MobileSAM。</summary>
    public async Task RefreshSamStatusAsync(bool allowDownload)
    {
        try
        {
            var assembly = SamRuntime.FindAssembly(Project.Settings.SamAssemblyPath);
            if (!string.IsNullOrWhiteSpace(assembly)) Project.Settings.SamAssemblyPath = assembly;

            var model = SamRuntime.FindModel(Project.Settings.SamModelPath);
            if (!string.IsNullOrWhiteSpace(model)) Project.Settings.SamModelPath = model;

            var nativeRuntime = SamRuntime.HasNativeRuntime();

            if (string.IsNullOrWhiteSpace(model) && allowDownload && !IsSamProvisioning)
            {
                IsSamProvisioning = true;
                SamDownloadProgress = 0;
                SamStatusText = "SAM：正在下载默认 MobileSAM 模型（约 40 MB）…";
                var progress = new Progress<double>(value => SamDownloadProgress = value);
                var provision = await SamRuntime.EnsureModelAsync(progress).ConfigureAwait(true);
                IsSamProvisioning = false;
                if (provision.Success)
                {
                    model = provision.ModelPath;
                    Project.Settings.SamModelPath = model ?? string.Empty;
                }
            }

            IsSamReady = nativeRuntime && !string.IsNullOrWhiteSpace(assembly) && !string.IsNullOrWhiteSpace(model);
            UpdateSamStatusText();
        }
        catch (Exception ex)
        {
            IsSamProvisioning = false;
            IsSamReady = false;
            SamStatusText = $"SAM：检测失败（{ex.Message}），自动标注将使用 OpenCV GrabCut。";
        }
    }

    private void UpdateSamStatusText()
    {
        if (IsSamReady)
        {
            var modelName = Path.GetFileName(Project.Settings.SamModelPath);
            var deviceText = SamDeviceText;
            if (Project.Settings.SamDevice == AnnotationDevice.Cuda && !SamRuntime.HasCudaRuntime())
            {
                deviceText = SamRuntime.HasNvidiaGpu()
                    ? "CPU（检测到 NVIDIA 显卡，但当前构建为 CPU 版 libtorch，CUDA 不可用）"
                    : "CPU（当前构建为 CPU 版 libtorch，CUDA 不可用）";
            }

            SamStatusText = $"SAM 就绪：SamSharp · {modelName}（{deviceText}）";
            return;
        }

        if (IsSamProvisioning)
        {
            SamStatusText = $"SAM：正在准备默认模型… {SamDownloadProgress * 100:0}%";
            return;
        }

        var assembly = SamRuntime.FindAssembly(Project.Settings.SamAssemblyPath);
        if (string.IsNullOrWhiteSpace(assembly))
        {
            SamStatusText = "SAM 回退：未检测到 SamSharp 运行库，使用 OpenCV GrabCut。";
            return;
        }

        if (!SamRuntime.HasNativeRuntime())
        {
            var cudaNote = Project.Settings.SamDevice == AnnotationDevice.Cuda && SamRuntime.HasNvidiaGpu()
                ? "检测到 NVIDIA 显卡，但当前构建的 libtorch 为 CPU 版，CUDA 无法启用；"
                : string.Empty;
            SamStatusText = "SAM 回退：缺少 libtorch 原生库（LibTorchSharp.dll / torch_cpu.dll），使用 OpenCV GrabCut。"
                            + cudaNote
                            + "请以 win-x64 还原 libtorch（默认 CUDA 版）后重新生成。";
            return;
        }

        SamStatusText = "SAM 回退：未找到本地 SAM 权重，使用 OpenCV GrabCut。";
    }

    private void RefreshClassOptions()
    {
        var maxObjectClass = Project.Images
            .SelectMany(image => image.Objects)
            .Select(obj => obj.ClassId)
            .DefaultIfEmpty(-1)
            .Max();
        var count = Math.Max(Math.Max(Project.ClassNames.Count, maxObjectClass + 1), 1);

        ClassOptions.Clear();
        for (var i = 0; i < count; i++)
        {
            var name = i < Project.ClassNames.Count ? Project.ClassNames[i] : string.Empty;
            if (string.IsNullOrWhiteSpace(name)) name = $"class_{i}";
            ClassOptions.Add(new AnnotationClassOption(i, name));
        }

        var activeId = _activeClass?.Id ?? 0;
        ActiveClass = ClassOptions.FirstOrDefault(option => option.Id == activeId) ?? ClassOptions.FirstOrDefault();
        RaisePropertyChanged(nameof(SelectedObjectClassId));
    }

    private string ClassNameFor(int id)
    {
        if (id >= 0 && id < Project.ClassNames.Count && !string.IsNullOrWhiteSpace(Project.ClassNames[id]))
        {
            return Project.ClassNames[id];
        }

        return $"class_{id}";
    }

    private void ApplyClassNames(List<string> names, bool updateText)
    {
        Project.ClassNames = names;

        if (updateText)
        {
            _updatingClassNames = true;
            ClassNamesText = string.Join(Environment.NewLine, names);
            _updatingClassNames = false;
        }

        foreach (var obj in Project.Images.SelectMany(image => image.Objects))
        {
            obj.ClassName = ClassNameFor(obj.ClassId);
        }

        RefreshClassOptions();
    }

    /// <summary>把当前选中类别改成输入框中的名称，并同步所有已标注目标。</summary>
    private void RenameClass()
    {
        var option = ActiveClass;
        if (option is null) return;

        var name = (ClassRenameText ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            ClassRenameText = option.Name;
            SetStatus(Loc.T("annotation.status.rename.empty"));
            return;
        }

        if (string.Equals(name, option.Name, StringComparison.Ordinal)) return;

        var names = new List<string>(Project.ClassNames);
        while (names.Count <= option.Id) names.Add($"class_{names.Count}");
        names[option.Id] = name;

        ApplyClassNames(names, updateText: true);
        ActiveClass = ClassOptions.FirstOrDefault(item => item.Id == option.Id) ?? ClassOptions.FirstOrDefault();
        ClassRenameText = name;
        SetStatus(Loc.T("annotation.status.renamed", name));
        TryAutoSave();
    }

    private static List<string> ParseClassNames(string text)
        => text
            .Split(new[] { '\r', '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();

    private void LoadImage(AnnotationImage? image)
    {
        CurrentImageSource = null;
        RaisePropertyChanged(nameof(ImageWidth));
        RaisePropertyChanged(nameof(ImageHeight));

        if (image is null) return;

        try
        {
            var mat = Cv2.ImRead(image.Path, ImreadModes.Color);
            try
            {
                if (mat.Empty())
                {
                    SetStatus(Loc.T("annotation.status.imagefail", image.DisplayName));
                    return;
                }

                image.Width = mat.Width;
                image.Height = mat.Height;
                CurrentImageSource = MatPreview.ToBitmapSource(mat);
                RaisePropertyChanged(nameof(ImageWidth));
                RaisePropertyChanged(nameof(ImageHeight));
            }
            finally
            {
                // 预览 BitmapSource 已 Freeze 且独立持有点阵，Mat 用完立即释放，避免大图常驻堆外内存。
                mat.Dispose();
            }
        }
        catch (Exception ex)
        {
            SetStatus(Loc.T("annotation.status.error", ex.Message));
        }
    }

    private void NewProject()
    {
        if (!ConfirmDiscard()) return;

        CurrentImageSource = null;
        SelectedObject = null;
        SelectedImage = null;
        Project = CreateProject();
        _classNamesText = string.Empty;
        RaisePropertyChanged(nameof(ClassNamesText));
        LastExportText = string.Empty;
        RefreshClassOptions();
        RaiseStats();
        SetStatus(Loc.T("annotation.status.ready"));
    }

    private void OpenProject()
    {
        if (!ConfirmDiscard()) return;

        var dialog = new OpenFileDialog
        {
            Title = Loc.T("annotation.project.open"),
            Filter = "VisionFlow 标注项目|*.vfann.json;*.json|所有文件|*.*"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            var project = AnnotationProjectStore.Load(dialog.FileName);
            CurrentImageSource = null;
            SelectedObject = null;
            SelectedImage = null;
            Project = project;
            _projectPath = dialog.FileName;
            ApplyClassNames(project.ClassNames, updateText: true);
            RaisePropertyChanged(nameof(ProjectPathText));
            RaiseStats();
            if (Images.Count > 0) SelectedImage = Images[0];
            SetStatus(Loc.T("annotation.status.loaded", dialog.FileName));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.T("annotation.status.error", ex.Message));
        }
    }

    private void SaveProject()
    {
        try
        {
            var path = _projectPath;
            if (string.IsNullOrWhiteSpace(path))
            {
                var dialog = new SaveFileDialog
                {
                    Title = Loc.T("annotation.project.save"),
                    Filter = "VisionFlow 标注项目|*.vfann.json|所有文件|*.*",
                    FileName = SanitizeFileName(Project.Name) + ".vfann.json"
                };

                if (dialog.ShowDialog() != true) return;
                path = dialog.FileName;
            }

            AnnotationProjectStore.Save(Project, path!);
            _projectPath = path;
            RaisePropertyChanged(nameof(ProjectPathText));
            SetStatus(Loc.T("annotation.status.saved", path!));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.T("annotation.status.error", ex.Message));
        }
    }

    private void ImportImages()
    {
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("annotation.import.images"),
            Multiselect = true,
            Filter = "图像文件|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff;*.webp|所有文件|*.*"
        };

        if (dialog.ShowDialog() != true) return;
        ImportPaths(dialog.FileNames);
    }

    private void ImportFolder()
    {
        var dialog = new OpenFolderDialog { Title = Loc.T("annotation.import.folder") };
        if (dialog.ShowDialog() != true) return;

        try
        {
            var files = Directory.EnumerateFiles(dialog.FolderName, "*.*", SearchOption.TopDirectoryOnly)
                .Where(file => ImageExtensions.Contains(System.IO.Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
                .OrderBy(file => file, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            ImportPaths(files);
        }
        catch (Exception ex)
        {
            SetStatus(Loc.T("annotation.status.error", ex.Message));
        }
    }

    private void ImportPaths(IEnumerable<string> files)
    {
        var existing = new HashSet<string>(Images.Select(image => image.Path), StringComparer.OrdinalIgnoreCase);
        var added = 0;
        var failed = 0;

        foreach (var file in files)
        {
            if (!existing.Add(file)) continue;

            try
            {
                using var mat = Cv2.ImRead(file, ImreadModes.Color);
                if (mat.Empty())
                {
                    failed++;
                    continue;
                }

                Images.Add(new AnnotationImage
                {
                    Path = file,
                    FileName = System.IO.Path.GetFileName(file),
                    Width = mat.Width,
                    Height = mat.Height
                });
                added++;
            }
            catch
            {
                failed++;
            }
        }

        if (Images.Count > 0)
        {
            SplitPlanner.Assign(Images, Project.Settings);
            foreach (var image in Images) image.NotifyContentChanged();
        }

        RaiseStats();
        if (SelectedImage is null && Images.Count > 0) SelectedImage = Images[0];
        SetStatus(failed > 0
            ? Loc.T("annotation.status.imported.partial", added, failed)
            : Loc.T("annotation.status.imported", added));
    }

    private async Task AutoAnnotateAsync()
    {
        if (string.IsNullOrWhiteSpace(Project.Settings.ModelPath) || !File.Exists(Project.Settings.ModelPath))
        {
            SetStatus(Loc.T("annotation.status.needmodel"));
            return;
        }

        var targets = AnnotateSelectedOnly && SelectedImage is not null
            ? new List<AnnotationImage> { SelectedImage }
            : Images.ToList();

        if (targets.Count == 0)
        {
            SetStatus(Loc.T("annotation.status.noimage"));
            return;
        }

        if (Project.ClassNames.Count == 0)
        {
            var names = Project.Settings.ResolveClassNames();
            if (names.Count > 0) ApplyClassNames(names, updateText: true);
        }

        IsBusy = true;
        Progress = 0;
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;

        try
        {
            var samSetup = await Task.Run(() =>
            {
                var instance = SamRefinerFactory.Create(Project.Settings, out var message);
                return (Instance: instance, Message: message);
            }, token);
            using var refiner = samSetup.Instance;
            var samStatus = samSetup.Message;
            IsSamReady = refiner.IsRealSam;
            SamStatusText = samStatus;
            var useRefiner = Project.Settings.UseSam ? refiner : null;
            var processed = 0;
            var objectTotal = 0;
            var topScore = 0f;

            // 批量标注期间持有一次 ONNX 会话，避免弱引用缓存被回收后逐图重建会话。
            var detector = await Task.Run(() => OnnxSessionCache.Acquire(Project.Settings.ModelPath), token);

            // 没有标签文件/文本时，直接使用 Ultralytics 模型内置的 names，避免界面显示 class_0。
            if (Project.ClassNames.Count == 0 && detector.ClassNames.Count > 0)
            {
                ApplyClassNames(detector.ClassNames.ToList(), updateText: true);
            }

            SetStatus(Loc.T("annotation.status.auto.start", targets.Count, samStatus));

            for (var i = 0; i < targets.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var image = targets[i];
                SetStatus(Loc.T("annotation.status.auto.progress", i + 1, targets.Count, image.DisplayName));

                var detected = await Task.Run(() => DetectImage(image, useRefiner, detector, token), token);
                topScore = Math.Max(topScore, detected.TopScore);

                if (!PreserveManual)
                {
                    image.Objects.Clear();
                }
                else
                {
                    for (var index = image.Objects.Count - 1; index >= 0; index--)
                    {
                        if (image.Objects[index].Source != AnnotationObjectSource.Manual)
                        {
                            image.Objects.RemoveAt(index);
                        }
                    }
                }

                foreach (var obj in detected.Objects)
                {
                    obj.ClassName = ClassNameFor(obj.ClassId);
                    image.Objects.Add(obj);
                }

                image.NotifyContentChanged();
                processed++;
                objectTotal += detected.Objects.Count;
                Progress = (double)processed / targets.Count;
            }

            RefreshClassOptions();
            RaiseStats();
            if (objectTotal == 0)
            {
                var classList = Project.ClassNames.Count > 0
                    ? string.Join(" / ", Project.ClassNames)
                    : detector.ClassNames.Count > 0
                        ? string.Join(" / ", detector.ClassNames)
                        : "模型未提供类别名";
                SetStatus(Loc.T("annotation.status.auto.none", topScore, Project.Settings.Confidence, classList));
            }
            else
            {
                SetStatus(Loc.T("annotation.status.auto.done", processed, objectTotal, samStatus));
            }
            if (SelectedImage is not null) RaisePropertyChanged(nameof(ImageInfoText));
            TryAutoSave();
        }
        catch (OperationCanceledException)
        {
            SetStatus(Loc.T("annotation.status.cancelled"));
        }
        catch (Exception ex)
        {
            SetStatus(Loc.T("annotation.status.error", ex.Message));
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
            _cancellation.Dispose();
            _cancellation = null;
        }
    }

    private ImageDetectionResult DetectImage(
        AnnotationImage image,
        ISamRefiner? refiner,
        OnnxModelHandle? detector,
        CancellationToken token)
    {
        var results = new List<AnnotationObject>();

        using var mat = Cv2.ImRead(image.Path, ImreadModes.Color);
        if (mat.Empty()) return new ImageDetectionResult(results, 0f);

        var prediction = YoloPredictor.PredictDetailed(mat, Project.Settings, detector, token);
        var prepared = false;
        foreach (var detection in prediction.Detections)
        {
            token.ThrowIfCancellationRequested();
            using (detection)
            {
                var polygon = detection.Polygon;
                var source = AnnotationObjectSource.Auto;

                if (refiner is not null && detection.Box.Width > 2 && detection.Box.Height > 2)
                {
                    // SAM 编码整图较贵，同一张图只做一次 SetImage，后续只跑掩码解码。
                    if (!prepared)
                    {
                        refiner.Prepare(mat);
                        prepared = true;
                    }

                    using var mask = refiner.Refine(mat, detection.Box);
                    if (mask is not null && !mask.Empty())
                    {
                        var refined = MaskGeometry.MaskToPolygon(mask, 512, 0.0015);
                        if (refined.Count >= 3)
                        {
                            polygon = refined;
                            source = AnnotationObjectSource.Sam;
                        }
                    }
                }

                if (polygon.Count < 3) continue;

                results.Add(new AnnotationObject
                {
                    ClassId = detection.ClassId,
                    Score = detection.Score,
                    Source = source,
                    Polygon = polygon
                });
            }
        }

        return new ImageDetectionResult(results, prediction.TopScore);
    }

    private sealed record ImageDetectionResult(List<AnnotationObject> Objects, float TopScore);

    private async Task ExportAsync(bool cvat)
    {
        if (Images.Count == 0)
        {
            SetStatus(Loc.T("annotation.status.noimage"));
            return;
        }

        try
        {
            IsBusy = true;
            Progress = 0;
            SetStatus(Loc.T("annotation.status.exporting"));

            var snapshot = Project.Clone();
            AnnotationExportResult result;
            string output;

            if (cvat)
            {
                var dialog = new SaveFileDialog
                {
                    Title = Loc.T("annotation.export.cvat"),
                    Filter = "CVAT XML|*.xml|所有文件|*.*",
                    FileName = SanitizeFileName(Project.Name) + "-cvat.xml"
                };

                if (dialog.ShowDialog() != true) return;
                output = dialog.FileName;
                result = await Task.Run(() => AnnotationDatasetExporter.ExportCvat(snapshot, output));
            }
            else
            {
                var dialog = new OpenFolderDialog
                {
                    Title = Loc.T("annotation.export.folder"),
                    InitialDirectory = Directory.Exists(Project.Settings.LastExportDirectory)
                        ? Project.Settings.LastExportDirectory
                        : string.Empty
                };

                if (dialog.ShowDialog() != true) return;
                output = dialog.FolderName;

                if (Project.Settings.ExportFormat == AnnotationFormat.Coco)
                {
                    result = await Task.Run(() => AnnotationDatasetExporter.ExportCoco(snapshot, output));
                }
                else
                {
                    result = await Task.Run(() => AnnotationDatasetExporter.ExportYoloSeg(snapshot, output));
                }

                Project.Settings.LastExportDirectory = output;
            }

            // 用同一组参数刷新原项目的切分显示。
            SplitPlanner.Assign(Images, Project.Settings);
            foreach (var image in Images) image.NotifyContentChanged();
            RaiseStats();

            LastExportText = $"{result.Describe()} → {result.OutputPath}";
            SetStatus(Loc.T("annotation.status.export.done", result.Describe(), result.OutputPath));
            if (result.Warnings.Count > 0)
            {
                SetStatus(Loc.T("annotation.status.export.warn", result.Describe(), result.Warnings[0]));
            }

            TryAutoSave();
        }
        catch (Exception ex)
        {
            SetStatus(Loc.T("annotation.status.error", ex.Message));
        }
        finally
        {
            IsBusy = false;
            Progress = 0;
        }
    }

    private void ReassignSplit()
    {
        SplitPlanner.Assign(Images, Project.Settings);
        foreach (var image in Images) image.NotifyContentChanged();
        RaiseStats();
        SetStatus(Loc.T("annotation.status.split", SplitSummaryText));
    }

    private void AddObject()
    {
        if (SelectedImage is null) return;

        var width = Math.Max(16, SelectedImage.Width / 4);
        var height = Math.Max(16, SelectedImage.Height / 4);
        var rect = new OpenCvSharp.Rect(
            Math.Max(0, (SelectedImage.Width - width) / 2),
            Math.Max(0, (SelectedImage.Height - height) / 2),
            width, height);

        var id = ActiveClassId;
        var obj = new AnnotationObject
        {
            ClassId = id,
            ClassName = ClassNameFor(id),
            Source = AnnotationObjectSource.Manual,
            Polygon = MaskGeometry.RectanglePolygon(rect)
        };

        SelectedImage.Objects.Add(obj);
        SelectedObject = obj;
        SelectedImage.NotifyContentChanged();
        RaiseStats();
        SetStatus(Loc.T("annotation.status.added"));
    }

    private void DeleteObject()
    {
        if (SelectedImage is null || SelectedObject is null) return;

        SelectedImage.Objects.Remove(SelectedObject);
        SelectedObject = null;
        SelectedImage.NotifyContentChanged();
        RaiseStats();
        SetStatus(Loc.T("annotation.status.deleted"));
    }

    private void ClearObjects()
    {
        if (SelectedImage is null || SelectedImage.Objects.Count == 0) return;

        var confirm = MessageBox.Show(
            Loc.T("annotation.objects.clear.confirm", SelectedImage.DisplayName),
            Loc.T("annotation.title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        SelectedImage.Objects.Clear();
        SelectedObject = null;
        SelectedImage.NotifyContentChanged();
        RaiseStats();
        SetStatus(Loc.T("annotation.status.cleared"));
    }

    private void DeleteImage()
    {
        if (SelectedImage is null) return;

        var confirm = MessageBox.Show(
            Loc.T("annotation.image.delete.confirm", SelectedImage.DisplayName),
            Loc.T("annotation.title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;

        var index = Images.IndexOf(SelectedImage);
        Images.Remove(SelectedImage);
        SelectedObject = null;
        SelectedImage = Images.Count == 0 ? null : Images[Math.Clamp(index, 0, Images.Count - 1)];
        RaiseStats();
        SetStatus(Loc.T("annotation.status.imagedeleted"));
    }

    private void StepImage(int delta)
    {
        if (Images.Count == 0) return;

        var index = SelectedImage is null ? 0 : Images.IndexOf(SelectedImage);
        index = (index + delta + Images.Count) % Images.Count;
        SelectedImage = Images[index];
    }

    private void BrowseModel()
        => BrowseFile(value =>
        {
            ModelPath = value;
        }, "ONNX 模型|*.onnx|所有文件|*.*");

    private void BrowseClassNames()
        => BrowseFile(value =>
        {
            ClassNamesPath = value;
            var names = Project.Settings.ResolveClassNames();
            if (names.Count > 0) ApplyClassNames(names, updateText: true);
        }, "类别名称|*.txt;*.names|所有文件|*.*");

    private static void BrowseFile(Action<string> assign, string filter)
    {
        var dialog = new OpenFileDialog { Filter = filter, CheckFileExists = true };
        if (dialog.ShowDialog() == true) assign(dialog.FileName);
    }

    private void Cancel()
    {
        try
        {
            _cancellation?.Cancel();
        }
        catch
        {
            // ignored
        }
    }

    private bool ConfirmDiscard()
    {
        if (Project.ObjectCount == 0 && Images.Count == 0) return true;

        var confirm = MessageBox.Show(
            Loc.T("annotation.project.discard"),
            Loc.T("annotation.title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        return confirm == MessageBoxResult.Yes;
    }

    private void TryAutoSave()
    {
        if (string.IsNullOrWhiteSpace(_projectPath)) return;

        try
        {
            AnnotationProjectStore.Save(Project, _projectPath!);
        }
        catch
        {
            // 自动保存失败不打断主流程。
        }
    }

    private void SetStatus(string text) => StatusText = text;

    private void RaiseStats()
    {
        RaisePropertyChanged(nameof(ObjectCountText));
        RaisePropertyChanged(nameof(ImageCountText));
        RaisePropertyChanged(nameof(SplitSummaryText));
        RaisePropertyChanged(nameof(ImageInfoText));
        RaisePropertyChanged(nameof(HasSelectedImage));
        RaisePropertyChanged(nameof(HasSelectedObject));
    }

    private void RaiseAllSettings()
    {
        RaisePropertyChanged(nameof(ModelPath));
        RaisePropertyChanged(nameof(SamAssemblyPath));
        RaisePropertyChanged(nameof(SamModelPath));
        RaisePropertyChanged(nameof(ClassNamesPath));
        RaisePropertyChanged(nameof(Confidence));
        RaisePropertyChanged(nameof(NmsThreshold));
        RaisePropertyChanged(nameof(PixelConfidence));
        RaisePropertyChanged(nameof(InputSize));
        RaisePropertyChanged(nameof(MaxDetections));
        RaisePropertyChanged(nameof(SelectedLayoutIndex));
        RaisePropertyChanged(nameof(SelectedTaskIndex));
        RaisePropertyChanged(nameof(UseSam));
        RaisePropertyChanged(nameof(SamDeviceIndex));
        RaisePropertyChanged(nameof(SamDeviceText));
        RaisePropertyChanged(nameof(SamIterations));
        RaisePropertyChanged(nameof(SelectedFormatIndex));
        RaisePropertyChanged(nameof(TrainRatio));
        RaisePropertyChanged(nameof(ValidRatio));
        RaisePropertyChanged(nameof(TestRatio));
        RaisePropertyChanged(nameof(SplitSeed));
    }

    private void RaiseCommandStates()
    {
        NewProjectCommand.RaiseCanExecuteChanged();
        OpenProjectCommand.RaiseCanExecuteChanged();
        SaveProjectCommand.RaiseCanExecuteChanged();
        ImportImagesCommand.RaiseCanExecuteChanged();
        ImportFolderCommand.RaiseCanExecuteChanged();
        AutoAnnotateCommand.RaiseCanExecuteChanged();
        CancelCommand.RaiseCanExecuteChanged();
        ExportCommand.RaiseCanExecuteChanged();
        ExportCvatCommand.RaiseCanExecuteChanged();
        ReassignSplitCommand.RaiseCanExecuteChanged();
        AddObjectCommand.RaiseCanExecuteChanged();
        DeleteObjectCommand.RaiseCanExecuteChanged();
        ClearObjectsCommand.RaiseCanExecuteChanged();
        DeleteImageCommand.RaiseCanExecuteChanged();
        RefreshSamCommand.RaiseCanExecuteChanged();
    }

    private void OnLanguageChanged()
    {
        RaisePropertyChanged(nameof(ToolOptions));
        RaisePropertyChanged(nameof(LayoutOptions));
        RaisePropertyChanged(nameof(TaskOptions));
        RaisePropertyChanged(nameof(DeviceOptions));
        RaisePropertyChanged(nameof(FormatOptions));
        RaisePropertyChanged(nameof(SplitOptions));
        RaisePropertyChanged(nameof(ProjectPathText));
        RaisePropertyChanged(nameof(ImageInfoText));
        RaisePropertyChanged(nameof(ObjectCountText));
        RaisePropertyChanged(nameof(ImageCountText));
        RaisePropertyChanged(nameof(SplitSummaryText));
    }

    /// <summary>设置更新统一入口，保证属性变更通知只发一次。</summary>
    private void SetSetting<T>(Func<T> getter, Action<T> setter, T value, string propertyName)
    {
        if (EqualityComparer<T>.Default.Equals(getter(), value)) return;
        setter(value);
        RaisePropertyChanged(propertyName);
    }

    private static AnnotationProject CreateProject()
    {
        var project = new AnnotationProject
        {
            Name = Loc.T("annotation.defaultname")
        };
        project.Settings = new AnnotationInferenceOptions();
        return project;
    }

    private static string SanitizeFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "annotation-project";
        var invalid = System.IO.Path.GetInvalidFileNameChars();
        var chars = name.Trim().Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim();
        return string.IsNullOrWhiteSpace(result) ? "annotation-project" : result;
    }
}
