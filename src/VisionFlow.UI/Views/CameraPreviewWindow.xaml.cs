using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using OpenCvSharp;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Algorithms.Nodes;
using VisionFlow.Core.Models;
using VisionFlow.UI.Imaging;
using VisionFlow.UI.ViewModels;
using Window = System.Windows.Window;

namespace VisionFlow.UI.Views;

/// <summary>
/// 相机实时预览 + YOLO 检测窗口。视频帧在后台线程采集，
/// 推理按“推理间隔”节流，避免低配机器把 UI 卡死。
/// </summary>
public partial class CameraPreviewWindow : Window
{
    private readonly NodeViewModel _node;
    private readonly SemaphoreSlim _inferenceGate = new(1, 1);
    private readonly object _frameLock = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private CameraSession? _session;
    private Mat? _lastFrame;
    private bool _closing;

    public CameraPreviewWindow(NodeViewModel node)
    {
        InitializeComponent();
        _node = node;

        CameraIndexBox.Text = Read(node, "CameraIndex", "0");
        WidthBox.Text = Read(node, "CaptureWidth", "0");
        HeightBox.Text = Read(node, "CaptureHeight", "0");
        ModelPathBox.Text = Read(node, "ModelPath", string.Empty);
        EnableYoloCheck.IsChecked = string.Equals(Read(node, "EnableYolo", "false"), "true", StringComparison.OrdinalIgnoreCase);
        ConfidenceBox.Text = Read(node, "Confidence", "0.25");
        IouBox.Text = Read(node, "NmsThreshold", "0.45");
        ClassNamesBox.Text = Read(node, "ClassNames", string.Empty);
    }

    private void OnStartClick(object sender, RoutedEventArgs e)
    {
        if (_cts is not null)
        {
            return;
        }

        PersistControls();
        var settings = new CaptureSettings(
            ParseInt(CameraIndexBox.Text, 0),
            ParseInt(WidthBox.Text, 0),
            ParseInt(HeightBox.Text, 0),
            Math.Clamp(ParseInt(InferenceIntervalBox.Text, 120), 0, 5000),
            EnableYoloCheck.IsChecked == true,
            ModelPathBox.Text.Trim(),
            ConfidenceBox.Text.Trim(),
            IouBox.Text.Trim(),
            ClassNamesBox.Text.Trim());

        _cts = new CancellationTokenSource();
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        NoSignalText.Visibility = Visibility.Visible;
        NoSignalText.Text = "正在连接相机…";
        StatusText.Text = "正在连接相机…";

        var token = _cts.Token;
        _loopTask = Task.Run(() => CaptureLoopAsync(settings, token), token);
    }

    private void OnStopClick(object sender, RoutedEventArgs e) => StopCapture();

    private async Task CaptureLoopAsync(CaptureSettings settings, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            using var session = CameraSession.Open(settings.Index, settings.Width, settings.Height, 0, "自动", 2);
            if (session is null)
            {
                Report($"无法打开相机 {settings.Index}，2 秒后重试。请检查设备占用与相机权限。");
                try
                {
                    await Task.Delay(2000, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            _session = session;
            Report($"相机 {settings.Index} 已连接：{session.Width}×{session.Height}");

            using var frame = new Mat();
            var nextInference = DateTimeOffset.MinValue;

            while (!token.IsCancellationRequested)
            {
                bool hasFrame;
                try
                {
                    hasFrame = session.Read(frame);
                }
                catch (Exception ex) when (ex is ObjectDisposedException or OpenCVException)
                {
                    break;
                }

                if (!hasFrame)
                {
                    break;
                }

                var display = MatPreview.ToBitmapSource(frame);
                if (display is not null)
                {
                    await Dispatcher.InvokeAsync(() =>
                    {
                        PreviewImage.Source = display;
                        NoSignalText.Visibility = Visibility.Collapsed;
                    });
                }

                lock (_frameLock)
                {
                    _lastFrame?.Dispose();
                    _lastFrame = frame.Clone();
                }

                if (settings.EnableYolo
                    && !string.IsNullOrWhiteSpace(settings.ModelPath)
                    && File.Exists(settings.ModelPath)
                    && DateTimeOffset.Now >= nextInference
                    && _inferenceGate.Wait(0))
                {
                    nextInference = DateTimeOffset.Now.AddMilliseconds(settings.InferenceIntervalMs);
                    var clone = frame.Clone();
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await RunInferenceAsync(clone, settings, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // 窗口关闭时忽略。
                        }
                        catch (Exception ex)
                        {
                            Report($"推理失败：{ex.Message}");
                        }
                        finally
                        {
                            clone.Dispose();
                            _inferenceGate.Release();
                        }
                    });
                }

                try
                {
                    await Task.Delay(15, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            _session = null;
        }
    }

    private async Task RunInferenceAsync(Mat frame, CaptureSettings settings, CancellationToken token)
    {
        var parameters = BuildYoloParameters(settings);
        var node = new YoloDetectNode();
        var context = new NodeExecutionContext
        {
            RunId = "camera-preview",
            Node = new NodeDefinition { Name = "相机预览", TypeKey = "ai.yolo" },
            Inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["Image"] = frame },
            Parameters = new NodeParameters(parameters),
            CancellationToken = token
        };

        var watch = Stopwatch.StartNew();
        var result = await node.ExecuteAsync(context).ConfigureAwait(false);
        watch.Stop();

        if (!result.Success)
        {
            Report($"推理失败：{result.Error}");
            return;
        }

        var preview = MatPreview.ToBitmapSource(result.Outputs.GetValueOrDefault("Image"));
        var count = result.Outputs.GetValueOrDefault("Count");
        var classes = result.Outputs.GetValueOrDefault("Classes")?.ToString();
        var task = result.Outputs.GetValueOrDefault("TaskType")?.ToString();
        var latency = watch.ElapsedMilliseconds;

        if (preview is not null)
        {
            await Dispatcher.InvokeAsync(() =>
            {
                PreviewImage.Source = preview;
                NoSignalText.Visibility = Visibility.Collapsed;
            });
        }

        var summary = $"{task} · {count ?? 0} 目标 · {latency} ms | {classes}".Trim();
        await Dispatcher.InvokeAsync(() => OverlayText.Text = summary);
        Report($"实时检测中：{count ?? 0} 个目标，推理 {latency} ms");
    }

    private Dictionary<string, string> BuildYoloParameters(CaptureSettings settings)
        => new(StringComparer.OrdinalIgnoreCase)
        {
            ["ModelPath"] = settings.ModelPath,
            ["InputSize"] = Read(_node, "InputSize", "640"),
            ["Confidence"] = settings.Confidence,
            ["NmsThreshold"] = settings.Iou,
            ["PixelConfidence"] = Read(_node, "PixelConfidence", "0.5"),
            ["MaskAlpha"] = Read(_node, "MaskAlpha", "0.45"),
            ["Task"] = Read(_node, "Task", "自动"),
            ["ClassNames"] = settings.ClassNames,
            ["ClassNamesPath"] = Read(_node, "ClassNamesPath", string.Empty),
            ["MaxDetections"] = Read(_node, "MaxDetections", "100"),
            ["DrawLabels"] = "true"
        };

    private void PersistControls()
    {
        Write(_node, "CameraIndex", CameraIndexBox.Text);
        Write(_node, "CaptureWidth", WidthBox.Text);
        Write(_node, "CaptureHeight", HeightBox.Text);
        Write(_node, "ModelPath", ModelPathBox.Text);
        Write(_node, "EnableYolo", EnableYoloCheck.IsChecked == true ? "true" : "false");
        Write(_node, "Confidence", ConfidenceBox.Text);
        Write(_node, "NmsThreshold", IouBox.Text);
        Write(_node, "ClassNames", ClassNamesBox.Text);
    }

    private void OnProbeClick(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "正在检测相机…";
        _ = Task.Run(() =>
        {
            var devices = CameraSession.Probe(6);
            Report(devices.Count == 0
                ? "未检测到可用相机。"
                : $"检测到相机序号：{string.Join("、", devices)}");
        });
    }

    private void OnBrowseModelClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 YOLO ONNX 模型",
            Filter = "ONNX 模型 (*.onnx)|*.onnx|所有文件 (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            ModelPathBox.Text = dialog.FileName;
            PersistControls();
        }
    }

    private void OnSaveFrameClick(object sender, RoutedEventArgs e)
    {
        Mat? clone = null;
        lock (_frameLock)
        {
            if (_lastFrame is not null)
            {
                clone = _lastFrame.Clone();
            }
        }

        if (clone is null)
        {
            StatusText.Text = "还没有可用画面。";
            return;
        }

        using (clone)
        {
            var dialog = new SaveFileDialog
            {
                Title = "保存当前帧",
                Filter = "PNG 图像 (*.png)|*.png|JPEG 图像 (*.jpg)|*.jpg",
                FileName = $"camera_{DateTime.Now:yyyyMMdd_HHmmss}.png"
            };

            if (dialog.ShowDialog(this) == true)
            {
                Cv2.ImWrite(dialog.FileName, clone);
                StatusText.Text = $"已保存：{dialog.FileName}";
            }
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_closing)
        {
            return;
        }

        _closing = true;
        StopCapture();
    }

    private void StopCapture()
    {
        var cts = _cts;
        _cts = null;
        cts?.Cancel();
        _session?.Dispose();
        _session = null;
        lock (_frameLock)
        {
            _lastFrame?.Dispose();
            _lastFrame = null;
        }

        StartButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        OverlayText.Text = "—";
        StatusText.Text = "已停止";
        cts?.Dispose();
    }

    private void Report(string message)
    {
        if (_closing)
        {
            return;
        }

        try
        {
            Dispatcher.BeginInvoke(() => StatusText.Text = message);
        }
        catch (InvalidOperationException)
        {
            // 窗口已关闭。
        }
    }

    private static string Read(NodeViewModel node, string key, string fallback)
        => node.Parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase))?.Value
           ?? fallback;

    private static void Write(NodeViewModel node, string key, string value)
    {
        var parameter = node.Parameters.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
        if (parameter is not null)
        {
            parameter.Value = value;
        }
    }

    private static int ParseInt(string? text, int fallback)
        => int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private sealed record CaptureSettings(
        int Index,
        int Width,
        int Height,
        int InferenceIntervalMs,
        bool EnableYolo,
        string ModelPath,
        string Confidence,
        string Iou,
        string ClassNames);
}