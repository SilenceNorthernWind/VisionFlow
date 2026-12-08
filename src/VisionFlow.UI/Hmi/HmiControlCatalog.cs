using System.Collections.Generic;
using System.Linq;

namespace VisionFlow.UI.Hmi;

/// <summary>工具箱里的一种控件：显示名、图标、默认尺寸与默认属性。</summary>
public sealed record HmiControlCatalogItem(
    HmiControlKind Kind,
    string Title,
    string Icon,
    string Description,
    double DefaultWidth,
    double DefaultHeight)
{
    public HmiControlModel Create(double x, double y)
    {
        var model = new HmiControlModel
        {
            Kind = Kind,
            Name = Title,
            X = x,
            Y = y,
            Width = DefaultWidth,
            Height = DefaultHeight
        };

        switch (Kind)
        {
            case HmiControlKind.Text:
                model.Text = "文本";
                model.FontSize = 15;
                break;
            case HmiControlKind.NumberInput:
                model.Text = "0";
                model.Height = 30;
                break;
            case HmiControlKind.Button:
                model.Text = "按钮";
                model.Kind = HmiControlKind.Button;
                model.Binding.Direction = HmiBindingDirection.Command;
                model.Binding.TriggerScope = HmiTriggerScope.Workflow;
                break;
            case HmiControlKind.Slider:
                model.MinValue = 0;
                model.MaxValue = 100;
                model.Step = 1;
                model.Height = 46;
                model.Binding.Direction = HmiBindingDirection.Input;
                model.Binding.Source = HmiBindingSource.Parameter;
                break;
            case HmiControlKind.ProgressBar:
                model.MinValue = 0;
                model.MaxValue = 100;
                model.Height = 20;
                break;
            case HmiControlKind.StatusLight:
                model.Width = 96;
                model.Height = 96;
                model.Text = "状态";
                break;
            case HmiControlKind.Image:
                model.Width = 380;
                model.Height = 280;
                model.Binding.Source = HmiBindingSource.Preview;
                break;
            case HmiControlKind.Table:
                model.Width = 420;
                model.Height = 220;
                model.Binding.Source = HmiBindingSource.OutputPort;
                model.Binding.Key = string.Empty;
                break;
        }

        return model;
    }
}

/// <summary>控件工具箱目录。</summary>
public static class HmiControlCatalog
{
    public static IReadOnlyList<HmiControlCatalogItem> Items { get; } = new List<HmiControlCatalogItem>
    {
        new(HmiControlKind.Text, "文本", "FormatText", "显示固定文字或绑定节点输出", 180, 30),
        new(HmiControlKind.NumberInput, "数值输入", "FormTextbox", "输入数值并写回节点参数", 140, 30),
        new(HmiControlKind.Button, "按钮", "GestureTap", "触发整个流程或运行到指定节点", 120, 36),
        new(HmiControlKind.Slider, "滑块", "TuneVariant", "拖动调整数值参数", 220, 46),
        new(HmiControlKind.ProgressBar, "进度条", "ChartBar", "显示进度或数值占比", 220, 20),
        new(HmiControlKind.StatusLight, "状态灯", "TrafficLight", "按数值/布尔结果显示 OK/NG", 96, 96),
        new(HmiControlKind.Image, "图像", "ImageOutline", "显示节点中间图或结果图", 380, 280),
        new(HmiControlKind.Table, "表格", "TableLarge", "列出节点输出端口的键值结果", 420, 220)
    };

    public static HmiControlCatalogItem Find(HmiControlKind kind)
        => Items.FirstOrDefault(i => i.Kind == kind) ?? Items[0];

    public static string TitleOf(HmiControlKind kind) => Find(kind).Title;

    public static string IconOf(HmiControlKind kind) => Find(kind).Icon;
}