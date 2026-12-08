using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Scripting;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;
using VisionFlow.Core.Scripting;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// C# 脚本节点：双击节点打开内置脚本编辑器，运行时用 Roslyn 编译并执行用户代码。
/// </summary>
[AlgorithmNode("script.csharp")]
public sealed class CSharpScriptNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "script.csharp",
        DisplayName = "C# 脚本",
        Category = "脚本",
        Description = "编写 C# 代码处理上游数据。双击节点打开脚本编辑器，输入“.”可列出属性和方法，可使用第三方程序集并读写端口。",
        Icon = "LanguageCsharp",
        AccentColor = "#5C6BC0",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("Value", "数据", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Value", "数据", "Any"),
            new("Text", "文本", "Text"),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Multiline("Code", "脚本代码", ScriptCompiler.DefaultScript,
                "入口：public static object? Run(ScriptContext ctx)。双击节点可用独立编辑器编写。"),
            ParameterDefinition.Text("References", "引用程序集", string.Empty,
                "第三方程序集名称、DLL 路径或 DLL 所在目录，多个用分号分隔，例如：Newtonsoft.Json;D:\\test\\HslCommunication.dll;D:\\Libs。"
                + "留空时也会自动加载默认目录 %AppData%\\VisionFlow\\cs-script\\libs（脚本编辑器中可一键打开），把 DLL 放进去即可直接 using。"),
            ParameterDefinition.Integer("TimeoutMs", "超时", 5000, 100, 600_000, 100, "ms")
        }
    };

    public override async Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var code = context.Parameters.GetString("Code", ScriptCompiler.DefaultScript);
        var references = context.Parameters.GetString("References", string.Empty);

        var compiled = ScriptCompiler.Compile(code, references);
        if (!compiled.Success || compiled.Runner is null)
        {
            var error = compiled.Error ?? "脚本编译失败。";
            if (NeedsReferenceHint(compiled.Diagnostics))
            {
                error += Environment.NewLine
                    + $"提示：找不到类型或命名空间时，请把依赖 DLL 放入默认目录“{ScriptCompiler.EnsureReferenceDirectory()}”，"
                    + "或在“引用程序集”里填写 DLL 所在目录。";
            }

            return NodeResult.Failure(error);
        }

        var scriptContext = new ScriptContext
        {
            Inputs = context.Inputs,
            CancellationToken = context.CancellationToken
        };

        var timeoutMs = Math.Clamp(context.Parameters.GetInt("TimeoutMs", 5000), 100, 600_000);
        context.Report(0.2, "正在执行脚本");

        object? returned;
        try
        {
            var task = Task.Run(() => compiled.Runner(scriptContext), context.CancellationToken);
            returned = await task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), context.CancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            return NodeResult.Failure($"脚本执行超时（{timeoutMs} ms）。");
        }
        catch (Exception ex)
        {
            return NodeResult.Failure($"脚本执行失败：{ex.Message}", ex.ToString());
        }

        context.Report(1);

        var inputImage = context.GetInput("Image");
        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        object? image = null;

        foreach (var (port, value) in scriptContext.Outputs)
        {
            outputs[port] = WrapMat(value);
            if (string.Equals(port, "Image", StringComparison.OrdinalIgnoreCase))
            {
                image = outputs[port];
            }
        }

        // 没有显式输出图像时，默认把输入图像透传下去，方便把脚本插入既有图像链路。
        image ??= WrapMat(inputImage);

        outputs["Image"] = image;
        outputs["Value"] = scriptContext.Outputs.TryGetValue("Value", out var valueOutput)
            ? WrapMat(valueOutput)
            : returned;
        outputs["Text"] = scriptContext.Outputs.TryGetValue("Text", out var textOutput)
            ? textOutput?.ToString() ?? string.Empty
            : string.Join("\n", scriptContext.Logs);
        outputs["Success"] = "true";

        return NodeResult.Ok(outputs, image, new Dictionary<string, double>(scriptContext.Metrics));
    }

    private static object? WrapMat(object? value)
        => value is Mat mat ? new OpenCvImagePayload(mat) : value;

    /// <summary>编译错误是不是“找不到类型/命名空间”，用于附加默认引用目录提示。</summary>
    private static bool NeedsReferenceHint(IReadOnlyList<ScriptDiagnostic> diagnostics)
        => diagnostics.Any(d => d.IsError && d.Id is "CS0246" or "CS0234" or "CS0012" or "CS0103");
}
