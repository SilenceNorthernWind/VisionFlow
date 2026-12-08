using VisionFlow.Core.Models;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Hmi;

/// <summary>内置界面模板：基于当前工作流节点自动生成常用监控/调试布局。</summary>
public sealed record HmiTemplateItem(string Name, string Description, Func<WorkflowDocument, HmiDocument> Create);

public static class HmiTemplates
{
    public static IReadOnlyList<HmiTemplateItem> Items { get; } = new List<HmiTemplateItem>
    {
        new("空白界面", "一个空白页，从工具箱自由拖入控件。", CreateBlank),
        new("检测监控", "图像预览 + 结果表格 + 状态灯，适合单工位检测。", CreateInspection),
        new("参数调试", "按节点数值参数生成滑块与输入框，拖动即可调参并重跑。", CreateParameterDebug),
        new("多相机画面", "把最多 4 个图像节点排成 2×2 画面，适合多相机工位。", CreateMultiCamera)
    };

    public static HmiDocument CreateBlank(WorkflowDocument document) => Wrap(document, BuildBlank());

    public static HmiDocument CreateInspection(WorkflowDocument document)
        => Wrap(document, BuildInspection(document));

    public static HmiDocument CreateParameterDebug(WorkflowDocument document)
        => Wrap(document, BuildParameterDebug(document));

    public static HmiDocument CreateMultiCamera(WorkflowDocument document)
        => Wrap(document, BuildMultiCamera(document));

    private static HmiDocument Wrap(WorkflowDocument document, HmiPage page)
    {
        var layout = new HmiDocument
        {
            Version = HmiDocument.CurrentVersion,
            Name = "操作界面",
            WorkflowId = document.WorkflowId,
            WorkflowName = document.WorkflowName
        };
        layout.Pages.Add(page);
        layout.SelectedPageIndex = 0;
        return layout;
    }

    private static HmiPage BuildBlank()
    {
        var page = new HmiPage { Name = "主界面", Width = 1280, Height = 720 };
        page.Controls.Add(NewText("操作界面", 24, 20, 360, 36, 22));
        page.Controls.Add(NewText("从左侧控件工具箱拖入控件，在右侧配置绑定。", 26, 62, 620, 24, 12, "TextMuted"));
        return page;
    }

    private static HmiPage BuildInspection(WorkflowDocument document)
    {
        var page = new HmiPage { Name = "检测监控", Width = 1280, Height = 720 };
        page.Controls.Add(NewText($"{document.WorkflowName} · 检测监控", 24, 18, 560, 34, 20));

        var imageNode = FindImageNode(document);
        var resultNode = FindResultNode(document);
        var statusNode = resultNode ?? imageNode;

        var image = new HmiControlModel
        {
            Kind = HmiControlKind.Image,
            Name = "结果图像",
            X = 24,
            Y = 66,
            Width = 660,
            Height = 470,
            Text = "结果图像"
        };
        if (imageNode is not null)
        {
            image.Binding.Source = HmiBindingSource.Preview;
            image.Binding.NodeId = imageNode.Id;
            image.Binding.NodeName = imageNode.Name;
        }
        else
        {
            image.Binding.NodeName = "（未找到图像节点）";
        }

        page.Controls.Add(image);

        if (resultNode is not null)
        {
            var table = new HmiControlModel
            {
                Kind = HmiControlKind.Table,
                Name = "输出结果",
                X = 704,
                Y = 66,
                Width = 552,
                Height = 360,
                Text = "输出结果"
            };
            table.Binding.Source = HmiBindingSource.OutputPort;
            table.Binding.NodeId = resultNode.Id;
            table.Binding.NodeName = resultNode.Name;
            page.Controls.Add(table);

            var resultText = new HmiControlModel
            {
                Kind = HmiControlKind.Text,
                Name = "结果文本",
                X = 844,
                Y = 452,
                Width = 412,
                Height = 44,
                Text = "结果：—",
                FontSize = 15
            };
            resultText.Binding.Source = HmiBindingSource.OutputPort;
            resultText.Binding.NodeId = resultNode.Id;
            resultText.Binding.NodeName = resultNode.Name;
            resultText.Binding.Key = FirstOutput(resultNode) ?? string.Empty;
            resultText.Binding.Prefix = "结果：";
            page.Controls.Add(resultText);
        }

        if (statusNode is not null)
        {
            var light = new HmiControlModel
            {
                Kind = HmiControlKind.StatusLight,
                Name = "检测状态",
                X = 704,
                Y = 452,
                Width = 120,
                Height = 120,
                Text = "状态"
            };
            light.Binding.Source = HmiBindingSource.Status;
            light.Binding.NodeId = statusNode.Id;
            light.Binding.NodeName = statusNode.Name;
            page.Controls.Add(light);
        }

        var runButton = new HmiControlModel
        {
            Kind = HmiControlKind.Button,
            Name = "运行检测",
            X = 1080,
            Y = 606,
            Width = 176,
            Height = 44,
            Text = "运行检测"
        };
        runButton.Binding.Direction = HmiBindingDirection.Command;
        runButton.Binding.TriggerScope = HmiTriggerScope.Workflow;
        page.Controls.Add(runButton);

        page.Controls.Add(NewText("点击“运行检测”或使用外部触发开始一轮检测。", 24, 556, 660, 24, 12, "TextMuted"));
        return page;
    }

    private static HmiPage BuildParameterDebug(WorkflowDocument document)
    {
        var page = new HmiPage { Name = "参数调试", Width = 1280, Height = 720 };
        page.Controls.Add(NewText($"{document.WorkflowName} · 参数调试", 24, 18, 560, 34, 20));

        var target = FindParameterNode(document);
        var y = 86d;

        if (target is not null)
        {
            page.Controls.Add(NewText($"节点：{target.Name}", 24, 60, 700, 22, 12, "TextMuted"));

            foreach (var parameter in target.Type.Parameters
                         .Where(p => !p.Hidden && p.Kind is ParameterKind.Number or ParameterKind.Integer)
                         .Take(6))
            {
                var label = NewText(parameter.DisplayName, 24, y + 10, 190, 24, 12);
                page.Controls.Add(label);

                var min = parameter.Min ?? 0;
                var max = parameter.Max is { } upper && upper > min ? upper : min + 100;

                // 参数声明的范围过大时（-1000000..1000000），滑块不可用，改为围绕当前值的小范围。
                if (max - min > 5000)
                {
                    var current = HmiDataConverter.ParameterNumber(target, parameter.Key, 0);
                    min = Math.Min(0, current);
                    max = Math.Max(min + 100, current * 2);
                }

                var slider = new HmiControlModel
                {
                    Kind = HmiControlKind.Slider,
                    Name = parameter.DisplayName,
                    X = 218,
                    Y = y,
                    Width = 396,
                    Height = 46,
                    MinValue = min,
                    MaxValue = max,
                    Step = parameter.Step is { } step && step > 0 ? step : 1,
                    Digits = parameter.Kind == ParameterKind.Integer ? 0 : 2,
                    Text = parameter.DisplayName
                };
                slider.Binding.Direction = HmiBindingDirection.Input;
                slider.Binding.Source = HmiBindingSource.Parameter;
                slider.Binding.NodeId = target.Id;
                slider.Binding.NodeName = target.Name;
                slider.Binding.Key = parameter.Key;
                page.Controls.Add(slider);

                var input = new HmiControlModel
                {
                    Kind = HmiControlKind.NumberInput,
                    Name = parameter.DisplayName + "值",
                    X = 630,
                    Y = y + 8,
                    Width = 120,
                    Height = 30,
                    Digits = parameter.Kind == ParameterKind.Integer ? 0 : 2
                };
                input.Binding.Direction = HmiBindingDirection.Input;
                input.Binding.Source = HmiBindingSource.Parameter;
                input.Binding.NodeId = target.Id;
                input.Binding.NodeName = target.Name;
                input.Binding.Key = parameter.Key;
                page.Controls.Add(input);

                y += 62;
            }

            var table = new HmiControlModel
            {
                Kind = HmiControlKind.Table,
                Name = "运行输出",
                X = 812,
                Y = 86,
                Width = 444,
                Height = 360,
                Text = "运行输出"
            };
            table.Binding.Source = HmiBindingSource.OutputPort;
            table.Binding.NodeId = target.Id;
            table.Binding.NodeName = target.Name;
            page.Controls.Add(table);
        }
        else
        {
            page.Controls.Add(NewText("当前流程没有可调参数的节点。", 24, 80, 520, 24, 13, "TextMuted"));
        }

        var run = new HmiControlModel
        {
            Kind = HmiControlKind.Button,
            Name = "重新运行",
            X = 24,
            Y = Math.Min(y + 14, 640),
            Width = 176,
            Height = 42,
            Text = "重新运行流程"
        };
        run.Binding.Direction = HmiBindingDirection.Command;
        run.Binding.TriggerScope = HmiTriggerScope.Workflow;
        page.Controls.Add(run);

        return page;
    }

    private static HmiPage BuildMultiCamera(WorkflowDocument document)
    {
        var page = new HmiPage { Name = "多相机", Width = 1280, Height = 720 };
        page.Controls.Add(NewText($"{document.WorkflowName} · 多相机画面", 24, 18, 620, 34, 20));

        var nodes = document.Nodes
            .Where(n => n.Type.Outputs.Any(p => !p.Hidden && IsImageType(p.DataType)))
            .Take(4)
            .ToList();

        var cells = new (double X, double Y)[]
        {
            (24, 74), (652, 74), (24, 400), (652, 400)
        };

        for (var i = 0; i < 4; i++)
        {
            var cell = cells[i];
            var node = i < nodes.Count ? nodes[i] : null;

            page.Controls.Add(NewText(node is null ? $"相机 {i + 1}（未绑定）" : node.Name,
                cell.X, cell.Y, 560, 24, 12, node is null ? "TextMuted" : null));

            var image = new HmiControlModel
            {
                Kind = HmiControlKind.Image,
                Name = node?.Name ?? $"相机 {i + 1}",
                X = cell.X,
                Y = cell.Y + 28,
                Width = 604,
                Height = 286,
                Text = $"相机 {i + 1}"
            };

            if (node is not null)
            {
                image.Binding.Source = HmiBindingSource.Preview;
                image.Binding.NodeId = node.Id;
                image.Binding.NodeName = node.Name;
            }

            page.Controls.Add(image);
        }

        var run = new HmiControlModel
        {
            Kind = HmiControlKind.Button,
            Name = "采集并检测",
            X = 1080,
            Y = 662,
            Width = 176,
            Height = 42,
            Text = "采集并检测"
        };
        run.Binding.Direction = HmiBindingDirection.Command;
        run.Binding.TriggerScope = HmiTriggerScope.Workflow;
        page.Controls.Add(run);

        return page;
    }

    private static HmiControlModel NewText(
        string text,
        double x,
        double y,
        double width,
        double height,
        double fontSize = 14,
        string? foreground = null)
        => new()
        {
            Kind = HmiControlKind.Text,
            Name = text.Length > 12 ? text[..12] : text,
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Text = text,
            FontSize = fontSize,
            Foreground = foreground switch
            {
                "TextMuted" => "#9BABB6",
                _ => string.Empty
            }
        };

    private static NodeViewModel? FindImageNode(WorkflowDocument document)
        => document.Nodes.FirstOrDefault(n => n.Type.Outputs.Any(p => !p.Hidden && IsImageType(p.DataType)));

    private static NodeViewModel? FindResultNode(WorkflowDocument document)
        => document.Nodes.LastOrDefault(n => n.Type.Outputs.Any(p => !p.Hidden))
           ?? document.Nodes.FirstOrDefault();

    private static NodeViewModel? FindParameterNode(WorkflowDocument document)
        => document.Nodes.FirstOrDefault(n => n.Type.Parameters.Any(p =>
               !p.Hidden && p.Kind is ParameterKind.Number or ParameterKind.Integer))
           ?? document.Nodes.FirstOrDefault();

    private static string? FirstOutput(NodeViewModel node)
        => node.Type.Outputs.FirstOrDefault(p => !p.Hidden)?.Name;

    private static bool IsImageType(string dataType)
        => dataType is "Image" or "VisionResult" or "Depth" or "VisionResultData";
}