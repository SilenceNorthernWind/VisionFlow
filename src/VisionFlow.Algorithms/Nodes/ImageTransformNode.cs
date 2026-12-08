using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 几何变换：缩放、旋转、镜像与裁剪，补齐预处理阶段常用的图像摆正能力。
/// 与 VisionMaster 的“图像变换”工具对齐。
/// </summary>
[AlgorithmNode("image.transform")]
public sealed class ImageTransformNode : AlgorithmNodeBase
{
    private static readonly string[] Modes = { "缩放", "旋转", "镜像", "裁剪" };
    private static readonly string[] FlipModes = { "水平", "垂直", "双向" };
    private static readonly string[] Interpolations = { "双线性", "最近邻", "三次", "面积" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "image.transform",
        DisplayName = "几何变换",
        Category = "预处理",
        Description = "对图像做缩放、旋转、镜像或裁剪，输出变换后的图像与尺寸。",
        Icon = "RotateRight",
        AccentColor = "#FFB300",
        SupportsRoi = true,
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image")
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("Width", "宽", "Number"),
            new("Height", "高", "Number"),
            new("Passed", "完成", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Choice("TransformMode", "变换方式", Modes, "缩放"),
            ParameterDefinition.Number("ScaleX", "X 缩放", 1, 0.01, 20, 0.05),
            ParameterDefinition.Number("ScaleY", "Y 缩放", 1, 0.01, 20, 0.05),
            ParameterDefinition.Number("Angle", "旋转角度", 0, -360, 360, 1, "°"),
            ParameterDefinition.Choice("FlipMode", "镜像方向", FlipModes, "水平"),
            ParameterDefinition.Integer("CropX", "裁剪 X", 0, -100_000, 100_000, 1, "px"),
            ParameterDefinition.Integer("CropY", "裁剪 Y", 0, -100_000, 100_000, 1, "px"),
            ParameterDefinition.Integer("CropWidth", "裁剪宽", 0, 0, 100_000, 1, "px",
                "0 表示保留到图像右边界。"),
            ParameterDefinition.Integer("CropHeight", "裁剪高", 0, 0, 100_000, 1, "px",
                "0 表示保留到图像下边界。"),
            ParameterDefinition.Choice("Interpolation", "插值方式", Interpolations, "双线性")
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        using var roi = ApplyRoi(context, source);
        var input = roi.Image;
        var mode = context.Parameters.GetString("TransformMode", "缩放");
        var interpolation = ParseInterpolation(context.Parameters.GetString("Interpolation", "双线性"));

        Mat output;

        switch (mode)
        {
            case "旋转":
            {
                var angle = context.Parameters.GetDouble("Angle", 0);
                var scale = Math.Clamp(context.Parameters.GetDouble("ScaleX", 1), 0.01, 20);
                var center = new Point2f(input.Width / 2f, input.Height / 2f);
                using var matrix = Cv2.GetRotationMatrix2D(center, angle, scale);
                output = new Mat();
                Cv2.WarpAffine(input, output, matrix, new Size(input.Width, input.Height),
                    interpolation, BorderTypes.Replicate, Scalar.All(0));
                break;
            }
            case "镜像":
            {
                var flip = context.Parameters.GetString("FlipMode", "水平") switch
                {
                    "垂直" => 0,
                    "双向" => -1,
                    _ => 1
                };
                output = new Mat();
                Cv2.Flip(input, output, (FlipMode)flip);
                break;
            }
            case "裁剪":
            {
                var x = Math.Clamp(context.Parameters.GetInt("CropX"), 0, Math.Max(0, input.Width - 1));
                var y = Math.Clamp(context.Parameters.GetInt("CropY"), 0, Math.Max(0, input.Height - 1));
                var width = context.Parameters.GetInt("CropWidth");
                var height = context.Parameters.GetInt("CropHeight");
                width = width <= 0 ? input.Width - x : Math.Clamp(width, 1, input.Width - x);
                height = height <= 0 ? input.Height - y : Math.Clamp(height, 1, input.Height - y);

                using var crop = new Mat(input, new Rect(x, y, width, height));
                output = crop.Clone();
                break;
            }
            default:
            {
                var scaleX = Math.Clamp(context.Parameters.GetDouble("ScaleX", 1), 0.01, 20);
                var scaleY = Math.Clamp(context.Parameters.GetDouble("ScaleY", 1), 0.01, 20);
                var width = Math.Max(1, (int)Math.Round(input.Width * scaleX));
                var height = Math.Max(1, (int)Math.Round(input.Height * scaleY));
                output = new Mat();
                Cv2.Resize(input, output, new Size(width, height), 0, 0, interpolation);
                break;
            }
        }

        var payload = Wrap(output);
        context.Report(1);

        var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Width"] = output.Width,
            ["Height"] = output.Height,
            ["Passed"] = 1
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = payload,
                ["Width"] = (double)output.Width,
                ["Height"] = (double)output.Height,
                ["Passed"] = 1d
            },
            payload,
            metrics));
    }

    private static InterpolationFlags ParseInterpolation(string mode)
        => mode switch
        {
            "最近邻" => InterpolationFlags.Nearest,
            "三次" => InterpolationFlags.Cubic,
            "面积" => InterpolationFlags.Area,
            _ => InterpolationFlags.Linear
        };
}
