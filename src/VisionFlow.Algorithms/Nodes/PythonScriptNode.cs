using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Scripting;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// Python 脚本节点：调用本机 Python 解释器执行脚本，输入输出与 C# 脚本节点保持一致
/// （Image / Text / Value / Result），因此两种脚本可以前后串联运行。
/// </summary>
[AlgorithmNode("script.python")]
public sealed class PythonScriptNode : AlgorithmNodeBase
{
    public const string DefaultScript = """
# ctx.get_input("Value") 读取上游数据
# ctx.get_input("Image") 返回输入图像的文件路径
# ctx.set_output("Image", r"D:\result.png") 或 Base64 字符串写回图像
# ctx.set_output("Text", "..."), ctx.set_output("Value", 123)
value = ctx.get_input("Value")
try:
    value = float(value)
except Exception:
    value = 0.0

result = value * 2
ctx.set_output("Value", result)
ctx.set_output("Result", result)
ctx.set_output("Text", "Python 计算结果：%s" % result)
ctx.log("收到输入：%s" % value)
""";

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "script.python",
        DisplayName = "Python 脚本",
        Category = "脚本",
        Description = "用本机 Python 运行脚本，读写 Image/Text/Value/Result，可与 C# 脚本节点联合运行。双击节点可打开编辑器预运行。",
        Icon = "LanguagePython",
        AccentColor = "#FFCA28",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true),
            new("Value", "数据", "Any", true),
            new("Text", "文本", "Text", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Value", "数据", "Any"),
            new("Text", "文本", "Text"),
            new("Result", "结果", "Any"),
            new("Logs", "日志", "Text"),
            new("Success", "成功", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("PythonPath", "Python 解释器", "python", "留空或填 python/auto 时自动查找最新可用解释器（优先 VISIONFLOW_PYTHON），也可填绝对路径。"),
            ParameterDefinition.Multiline("Script", "脚本代码", DefaultScript,
                "通过 ctx.get_input / ctx.set_output 与工作流交换数据。"),
            ParameterDefinition.Folder("WorkingDirectory", "工作目录", "留空使用 %AppData%\\VisionFlow\\python。运行目录会显示在编辑器和报错信息中；自建模块放在该目录即可直接 import。"),
            ParameterDefinition.Text("PackagePaths", "第三方包路径", string.Empty,
                "可选。填写 site-packages 或自建库目录，多个用分号分隔；会加入 sys.path，供脚本 import 该目录下的包（如 paddleocr、paddle）。"),
            ParameterDefinition.Integer("TimeoutMs", "超时", 60_000, 500, 600_000, 500, "ms")
        }
    };

    public override async Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var script = context.Parameters.GetString("Script", DefaultScript);
        var pythonPath = context.Parameters.GetString("PythonPath", "python");
        var workingDirectory = context.Parameters.GetString("WorkingDirectory");
        var packagePaths = context.Parameters.GetString("PackagePaths");
        var timeoutMs = Math.Clamp(context.Parameters.GetInt("TimeoutMs", 60_000), 500, 600_000);

        var inputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var images = new Dictionary<string, Mat>(StringComparer.OrdinalIgnoreCase);

        foreach (var port in new[] { "Image", "Value", "Text" })
        {
            var inputValue = context.GetInput(port);
            if (inputValue is null) continue;

            if (inputValue is OpenCvImagePayload payload)
            {
                images[port] = payload.Mat;
            }
            else if (inputValue is Mat mat)
            {
                images[port] = mat;
            }
            else
            {
                inputs[port] = inputValue;
            }
        }

        context.Report(0.1, $"正在启动 Python（目录：{PythonRunner.ResolveWorkingDirectory(workingDirectory)}）");

        PythonExecutionResult execution;
        try
        {
            execution = await PythonRunner.RunAsync(
                pythonPath,
                script,
                inputs,
                images,
                timeoutMs,
                workingDirectory,
                context.CancellationToken,
                PythonRunner.SplitPaths(packagePaths)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }

        context.Report(0.9, "正在整理输出");

        if (!execution.Success)
        {
            var details = string.Join(Environment.NewLine, new[]
            {
                execution.Error,
                execution.StdErr,
                string.IsNullOrWhiteSpace(execution.WorkingDirectory) ? null : $"运行目录：{execution.WorkingDirectory}",
                IsImportError(execution)
                    ? "提示：Python 只会在“工作目录”和“第三方包路径”中查找模块。把自建包放到工作目录、或在“第三方包路径”里填写 site-packages 目录后重试；也可以在脚本开头执行 sys.path.append(目录)。"
                    : null,
                string.Join(Environment.NewLine, execution.Logs)
            }.Where(s => !string.IsNullOrWhiteSpace(s)));

            return NodeResult.Failure(execution.Error ?? "Python 脚本执行失败。", details);
        }

        var outputImage = execution.Outputs.TryGetValue("Image", out var imageValue)
            ? imageValue as IImagePayload
            : null;
        outputImage ??= context.GetInput("Image") as IImagePayload;

        var text = execution.Outputs.TryGetValue("Text", out var textValue) && textValue is not null
            ? textValue.ToString() ?? string.Empty
            : string.Join(Environment.NewLine, execution.Logs);

        var value = execution.Outputs.TryGetValue("Value", out var valueOutput)
            ? valueOutput
            : execution.ReturnValue;

        var result = execution.Outputs.TryGetValue("Result", out var resultOutput)
            ? resultOutput
            : execution.ReturnValue;

        var logs = string.Join(Environment.NewLine, execution.Logs);

        var metrics = new Dictionary<string, double>(execution.Metrics, StringComparer.OrdinalIgnoreCase);
        if (value is IConvertible convertible)
        {
            try
            {
                metrics["Value"] = convertible.ToDouble(System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                // 非数值输出不登记为指标。
            }
        }

        context.Report(1);

        return NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = outputImage,
                ["Value"] = value,
                ["Text"] = text,
                ["Result"] = result,
                ["Logs"] = logs,
                ["Success"] = "true"
            },
            outputImage,
            metrics);
    }

    private static bool IsImportError(PythonExecutionResult execution)
        => (execution.Error ?? string.Empty).Contains("ModuleNotFoundError", StringComparison.Ordinal)
           || (execution.Error ?? string.Empty).Contains("ImportError", StringComparison.Ordinal)
           || execution.StdErr.Contains("ModuleNotFoundError", StringComparison.Ordinal);
}
