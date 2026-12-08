using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using VisionFlow.Core.Models;
using VisionFlow.UI.ViewModels;

namespace VisionFlow.UI.Converters;

public sealed class ParameterTemplateSelector : DataTemplateSelector
{
    public DataTemplate? TextTemplate { get; set; }

    public DataTemplate? MultilineTemplate { get; set; }

    public DataTemplate? NumberTemplate { get; set; }

    public DataTemplate? BooleanTemplate { get; set; }

    public DataTemplate? ChoiceTemplate { get; set; }

    public DataTemplate? FileTemplate { get; set; }

    public override DataTemplate? SelectTemplate(object item, System.Windows.DependencyObject container)
    {
        if (item is not ParameterViewModel parameter)
        {
            return base.SelectTemplate(item, container);
        }

        return parameter.Kind switch
        {
            ParameterKind.Multiline => MultilineTemplate,
            ParameterKind.Number or ParameterKind.Integer => NumberTemplate,
            ParameterKind.Boolean => BooleanTemplate,
            ParameterKind.Choice => ChoiceTemplate,
            ParameterKind.FilePath or ParameterKind.FolderPath => FileTemplate,
            _ => TextTemplate
        } ?? base.SelectTemplate(item, container);
    }
}
