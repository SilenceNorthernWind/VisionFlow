using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using OpenCvSharp;
using Prism.Commands;
using Prism.Mvvm;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Models;
using VisionFlow.UI.Imaging;
using VisionFlow.UI.Views;
using System.Windows.Media.Imaging;

namespace VisionFlow.UI.ViewModels;

public sealed class PropertyViewModel : BindableBase
{
    private readonly WorkflowDocument _document;
    private bool _updatingImageSource;

    public PropertyViewModel(WorkflowDocument document, WorkflowEditorViewModel? editor = null)
    {
        _document = document;
        Editor = editor;
        DeleteCommand = new DelegateCommand(DeleteSelected, () => SelectedNode is not null);
        ToggleBreakpointCommand = new DelegateCommand(ToggleBreakpoint, () => SelectedNode is not null);
        ToggleEnabledCommand = new DelegateCommand(ToggleEnabled, () => SelectedNode is not null);
        EditRoiCommand = new DelegateCommand(EditRoi, () => SupportsRoi);
        LearnTemplateCommand = new DelegateCommand(LearnTemplate, () => SupportsTemplate);
        EditCalibrationCommand = new DelegateCommand(EditCalibration, () => SupportsCalibration);
        OpenDepthViewerCommand = new DelegateCommand(OpenDepthViewer, () => Supports3DViewer);

        _document.SelectedNodeChanged += (_, _) =>
        {
            RaisePropertyChanged(nameof(SelectedNode));
            RaisePropertyChanged(nameof(HasSelection));
            RaisePropertyChanged(nameof(SupportsRoi));
            RaisePropertyChanged(nameof(SupportsTemplate));
            RaisePropertyChanged(nameof(SupportsCalibration));
            RaisePropertyChanged(nameof(Supports3DViewer));
            RaisePropertyChanged(nameof(HasImageInput));
            DeleteCommand.RaiseCanExecuteChanged();
            ToggleBreakpointCommand.RaiseCanExecuteChanged();
            ToggleEnabledCommand.RaiseCanExecuteChanged();
            EditRoiCommand.RaiseCanExecuteChanged();
            LearnTemplateCommand.RaiseCanExecuteChanged();
            EditCalibrationCommand.RaiseCanExecuteChanged();
            OpenDepthViewerCommand.RaiseCanExecuteChanged();
            RefreshImageSourceOptions();
        };

        // 连线增删或节点增删会改变可选的上游图像。
        _document.Connections.CollectionChanged += (_, _) => RefreshImageSourceOptions();
        _document.Nodes.CollectionChanged += (_, _) => RefreshImageSourceOptions();

        RefreshImageSourceOptions();
    }

    public WorkflowDocument Document => _document;

    /// <summary>主编辑器为 null 时表示位于子工作流编辑窗口，不提供单节点运行按钮。</summary>
    public WorkflowEditorViewModel? Editor { get; }

    public bool CanRunNodes => Editor is not null;

    public NodeViewModel? SelectedNode => _document.SelectedNode;

    public bool HasSelection => SelectedNode is not null;

    /// <summary>当前节点所属类别是否支持矩形 ROI。</summary>
    public bool SupportsRoi => SelectedNode?.Type.SupportsRoi == true;

    /// <summary>当前节点是否支持从输入图像学习模板。</summary>
    public bool SupportsTemplate => SelectedNode?.Type.SupportsTemplate == true;

    /// <summary>深度图节点：双击或点击按钮可打开 3D 查看器。</summary>
    public bool Supports3DViewer => SelectedNode?.Type.Supports3DViewer == true;

    /// <summary>标定类节点：参数在双击弹出的统一标定窗口中编辑，按节点类型切换面板。</summary>
    public bool SupportsCalibration => SelectedNode?.TypeKey is { } typeKey
        && CalibrationTypeKeys.Any(k => string.Equals(k, typeKey.Trim(), StringComparison.OrdinalIgnoreCase));

    private static readonly string[] CalibrationTypeKeys =
    {
        "vision.multipointcalibration",
        "vision.scale",
        "vision.handeye",
        "vision.calibration"
    };

    /// <summary>当前节点是否有 Image 输入，用于显示“图像来源”下拉框。</summary>
    public bool HasImageInput => SelectedNode?.Type.Inputs.Any(p =>
        string.Equals(p.DataType, "Image", StringComparison.OrdinalIgnoreCase)) == true;

    public ObservableCollection<ImageSourceOption> ImageSourceOptions { get; } = new();

    /// <summary>选择上游节点的输入/输出图像作为本节点 Image 输入；auto 表示直接连线。</summary>
    public ImageSourceOption? SelectedImageSource
    {
        get
        {
            var node = SelectedNode;
            if (node is null)
            {
                return null;
            }

            var token = node.Model.GetParameter(ImageSourceSelection.ParameterKey, ImageSourceSelection.AutoToken);
            return ImageSourceOptions.FirstOrDefault(o => string.Equals(o.Token, token, StringComparison.OrdinalIgnoreCase))
                   ?? ImageSourceOptions.FirstOrDefault();
        }
        set
        {
            if (_updatingImageSource || value is null || SelectedNode is not { } node)
            {
                return;
            }

            node.Model.Parameters[ImageSourceSelection.ParameterKey] = value.Token;
            node.NotifyChanged();
            RaisePropertyChanged();
        }
    }

    public DelegateCommand DeleteCommand { get; }

    public DelegateCommand EditRoiCommand { get; }

    public DelegateCommand LearnTemplateCommand { get; }

    public DelegateCommand EditCalibrationCommand { get; }

    public DelegateCommand OpenDepthViewerCommand { get; }

    public DelegateCommand ToggleBreakpointCommand { get; }

    public DelegateCommand ToggleEnabledCommand { get; }

    private void DeleteSelected()
    {
        if (SelectedNode is not null)
        {
            _document.RemoveNode(SelectedNode);
        }
    }

    private void ToggleBreakpoint()
    {
        if (SelectedNode is not null)
        {
            SelectedNode.IsBreakpoint = !SelectedNode.IsBreakpoint;
        }
    }

    private void ToggleEnabled()
    {
        if (SelectedNode is not null)
        {
            SelectedNode.IsEnabled = !SelectedNode.IsEnabled;
        }
    }

    private void EditRoi()
    {
        var node = SelectedNode;
        if (node is null || !node.Type.SupportsRoi)
        {
            return;
        }

        RoiEditorLauncher.Edit(node, Application.Current?.MainWindow, ResolveUpstreamPose(node));
    }

    private void EditCalibration()
    {
        var node = SelectedNode;
        if (node is null || !SupportsCalibration)
        {
            return;
        }

        var window = new MultiPointCalibrationWindow(node);
        window.Owner = Application.Current?.MainWindow;
        window.ShowDialog();
    }

    private void OpenDepthViewer()
    {
        var node = SelectedNode;
        if (node is null || !node.Type.Supports3DViewer)
        {
            return;
        }

        DepthViewerLauncher.Edit(node, Application.Current?.MainWindow);
    }

    /// <summary>沿上游查找“位置修正”节点的运行结果，用于在 ROI 编辑器里显示修正后的虚线预览。</summary>
    private PoseOffset? ResolveUpstreamPose(NodeViewModel node)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { node.Id };
        var queue = new Queue<NodeViewModel>();
        queue.Enqueue(node);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            var upstream = _document.Connections
                .Where(c => string.Equals(c.TargetNodeId, current.Id, StringComparison.OrdinalIgnoreCase))
                .Select(c => c.Source)
                .ToList();

            foreach (var source in upstream)
            {
                if (!visited.Add(source.Id))
                {
                    continue;
                }

                var pose = ReadPose(source);
                if (pose is not null && !pose.IsIdentity)
                {
                    return pose;
                }

                queue.Enqueue(source);
            }
        }

        return null;
    }

    private static PoseOffset? ReadPose(NodeViewModel node)
    {
        double? Read(string key)
        {
            var metric = node.Metrics.FirstOrDefault(m => string.Equals(m.Name, key, StringComparison.OrdinalIgnoreCase));
            return metric?.Value;
        }

        var dx = Read("DX") ?? Read("DeltaX");
        var dy = Read("DY") ?? Read("DeltaY");
        if (dx is null || dy is null)
        {
            return null;
        }

        return new PoseOffset
        {
            DeltaX = dx.Value,
            DeltaY = dy.Value,
            AngleDegrees = Read("Angle") ?? 0,
            Scale = Math.Abs(Read("Scale") ?? 1) < 1e-6 ? 1 : Read("Scale")!.Value
        };
    }

    private void LearnTemplate()
    {
        var node = SelectedNode;
        if (node is null || !node.Type.SupportsTemplate)
        {
            return;
        }

        ContourTemplateEditorLauncher.Edit(node, Application.Current?.MainWindow);
    }

    private void RefreshImageSourceOptions()
    {
        _updatingImageSource = true;
        try
        {
            ImageSourceOptions.Clear();

            var node = SelectedNode;
            if (node is null || !HasImageInput)
            {
                return;
            }

            ImageSourceOptions.Add(new ImageSourceOption("自动（使用直接连线）", ImageSourceSelection.AutoToken));

            foreach (var upstream in CollectUpstreamNodes(node))
            {
                foreach (var port in upstream.Type.Outputs.Where(p =>
                             string.Equals(p.DataType, "Image", StringComparison.OrdinalIgnoreCase)))
                {
                    ImageSourceOptions.Add(new ImageSourceOption(
                        $"{upstream.Name} · 输出 {port.DisplayName}",
                        $"{upstream.Id}|{port.Name}"));
                }

                if (upstream.Type.Inputs.Any(p => string.Equals(p.DataType, "Image", StringComparison.OrdinalIgnoreCase)))
                {
                    ImageSourceOptions.Add(new ImageSourceOption(
                        $"{upstream.Name} · 输入图像",
                        $"{upstream.Id}|{ImageSourceSelection.InputImagePort}"));
                }
            }

            var token = node.Model.GetParameter(ImageSourceSelection.ParameterKey, ImageSourceSelection.AutoToken);
            if (!ImageSourceOptions.Any(o => string.Equals(o.Token, token, StringComparison.OrdinalIgnoreCase)))
            {
                node.Model.Parameters[ImageSourceSelection.ParameterKey] = ImageSourceSelection.AutoToken;
            }
        }
        finally
        {
            _updatingImageSource = false;
            RaisePropertyChanged(nameof(SelectedImageSource));
        }
    }

    /// <summary>沿连线反向遍历所有上游节点（去重，按距离由近到远）。</summary>
    private List<NodeViewModel> CollectUpstreamNodes(NodeViewModel node)
    {
        var result = new List<NodeViewModel>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { node.Id };
        var queue = new Queue<NodeViewModel>();
        queue.Enqueue(node);

        while (queue.Count > 0 && result.Count < 200)
        {
            var current = queue.Dequeue();
            foreach (var connection in _document.Connections.Where(c => ReferenceEquals(c.Target, current)))
            {
                var source = connection.Source;
                if (!visited.Add(source.Id))
                {
                    continue;
                }

                result.Add(source);
                queue.Enqueue(source);
            }
        }

        return result;
    }

    private static Mat? ToMat(object? value)
    {
        switch (value)
        {
            case OpenCvImagePayload payload:
                return payload.Mat.Clone();
            case Mat mat:
                return mat.Clone();
            case BitmapSource bitmap:
                try
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(bitmap));
                    using var stream = new MemoryStream();
                    encoder.Save(stream);
                    return Cv2.ImDecode(stream.ToArray(), ImreadModes.Color);
                }
                catch
                {
                    return null;
                }
            default:
                return null;
        }
    }

    private static string ReadParameterText(NodeViewModel node, string key)
        => node.Parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase))?.Value ?? string.Empty;

    private static double ParseNumber(string? text, double fallback)
        => double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static void WriteParameter(NodeViewModel node, string key, string value)
    {
        var parameter = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (parameter is not null)
        {
            parameter.Value = value;
        }
    }
}
