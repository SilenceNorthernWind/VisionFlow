using System.Globalization;
using System.Text.Json;
using OpenCvSharp;
using VisionFlow.Algorithms.Base;
using VisionFlow.Algorithms.Imaging;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 轮廓匹配（VisionMaster 风格的模板定位）：从图像（或 ROI）学习模板，
/// 在角度/尺度范围内搜索最佳轮廓位置，输出匹配分数与位姿，
/// 位姿可直接交给“位置修正”节点，使下游 ROI/卡尺跟随目标移动。
/// </summary>
[AlgorithmNode("vision.contourtemplate")]
public sealed class ContourTemplateNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "vision.contourtemplate",
        DisplayName = "轮廓匹配",
        Category = "定位",
        Description = "先用“学习模板”从 ROI 建立模板，再在设定范围内搜索位置、角度和尺度，输出匹配分数与位姿。",
        Icon = "VectorSquare",
        AccentColor = "#00ACC1",
        SupportsRoi = true,
        SupportsTemplate = true,
        Inputs = new List<PortDefinition> { new("Image", "图像", "Image") },
        Outputs = new List<PortDefinition>
        {
            new("Image", "标注图", "Image"),
            new("Score", "匹配分数", "Number"),
            new("X", "中心 X", "Number"),
            new("Y", "中心 Y", "Number"),
            new("Angle", "角度", "Number"),
            new("Scale", "尺度", "Number"),
            new("Pose", "位姿", "Pose"),
            new("Passed", "是否合格", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.File("TemplatePath", "模板图片路径", "点击属性面板的“学习模板”生成"),
            ParameterDefinition.Number("ReferenceX", "模板基准 X", 0, -100_000, 100_000, 1, "px",
                "学习模板时自动写入：模板中心在原图中的 X。"),
            ParameterDefinition.Number("ReferenceY", "模板基准 Y", 0, -100_000, 100_000, 1, "px",
                "学习模板时自动写入：模板中心在原图中的 Y。"),
            ParameterDefinition.Number("MinScore", "最低匹配分数", 0.35, 0, 1, 0.01),
            ParameterDefinition.Number("AngleRange", "角度搜索范围", 10, 0, 180, 1, "°",
                "在 ±该角度内搜索，0 表示只匹配 0°。"),
            ParameterDefinition.Number("AngleStep", "角度步长", 2, 0.2, 45, 0.2, "°"),
            ParameterDefinition.Number("ScaleMin", "最小尺度", 0.9, 0.2, 4, 0.01),
            ParameterDefinition.Number("ScaleMax", "最大尺度", 1.1, 0.2, 4, 0.01),
            ParameterDefinition.Number("ScaleStep", "尺度步长", 0.05, 0.01, 1, 0.01),
            ParameterDefinition.Boolean("UseEdges", "使用边缘轮廓", true,
                "勾选后对灰度图做 Canny 再匹配，抗光照变化更强。"),
            ParameterDefinition.Boolean("Draw", "绘制结果", true),
            ParameterDefinition.Choice("LearnMode", "学习模式", new[] { "自动", "手动" }, "自动",
                "自动模式根据灰度分布自适应阈值；手动模式使用下面的对比度/链长等参数。"),
            ParameterDefinition.Number("ContrastThreshold", "灰度/对比度阈值", 60, 0, 255, 1, null,
                "手动模式下的 Canny 高阈值；自动模式下作为参考值。"),
            ParameterDefinition.Integer("MinChainLength", "最小链长", 12, 2, 500, 1, "px",
                "轮廓点数少于此值时不参与特征点模板。"),
            ParameterDefinition.Number("FeatureSpacing", "特征点间距", 4, 1, 40, 1, "px",
                "沿轮廓采样特征点的最小间隔。"),
            ParameterDefinition.Integer("MaxFeatures", "最多特征点", 80, 8, 500, 1, "个",
                "模板保留的特征点上限，过多会影响匹配速度。"),
            ParameterDefinition.Multiline("MaskRegions", "掩膜区域(JSON)", "[]",
                "屏蔽多余特征，坐标相对 ROI。例如 [{\"type\":\"rect\",\"x\":10,\"y\":10,\"width\":30,\"height\":20}]，也支持 circle / polygon。"),
            ParameterDefinition.Boolean("ShowFeatures", "显示特征点", true,
                "在标注图上绘制匹配后的模板特征点。"),
            ParameterDefinition.Choice("MatchMode", "模板模式", new[] { "单模板", "多模板" }, "单模板",
                "默认单模板；多模板会逐一匹配 TemplateGroup 中的模板并取最高分。"),
            ParameterDefinition.Multiline("TemplateGroup", "多模板列表", string.Empty,
                "每行一个模板图片路径，仅在“多模板”模式下生效。")
        }.Concat(RoiSupport.CreateParameterDefinitions()).ToList()
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var source = RequireImage(context);
        var templatePath = context.Parameters.GetString("TemplatePath").Trim();
        var templatePaths = ResolveTemplatePaths(context.Parameters, templatePath);
        var hasTemplate = templatePaths.Count > 0;

        // 已经学习过模板时，运行默认以整幅输入图作为搜索区域；
        // 未学习模板（首次调试）才按节点 ROI 裁剪。
        using var roi = hasTemplate
            ? new RoiScope(source, new Rect(0, 0, source.Width, source.Height), hasRoi: false, ownsImage: false)
            : ApplyRoi(context, source);

        if (!hasTemplate)
        {
            return Task.FromResult(Fail("请双击节点打开学习窗口生成模板，或配置有效的模板路径"));
        }

        // 特征点模板：优先读取学习时生成的旁车文件；没有时按当前参数即时学习。
        var learnOptions = new ContourLearnOptions
        {
            Automatic = !string.Equals(context.Parameters.GetString("LearnMode", "自动").Trim(), "手动", StringComparison.Ordinal),
            ContrastThreshold = context.Parameters.GetDouble("ContrastThreshold", 60),
            MinChainLength = context.Parameters.GetInt("MinChainLength", 12),
            Spacing = Math.Max(1, context.Parameters.GetDouble("FeatureSpacing", 4)),
            MaxFeatures = context.Parameters.GetInt("MaxFeatures", 80),
            Masks = ContourTemplateLearner.ParseMasks(context.Parameters.GetString("MaskRegions", "[]"))
        };

        context.Report(0.1);

        using var sourceGray = EnsureGray(roi.Image);
        using var search = Prepare(sourceGray, context.Parameters.GetBool("UseEdges", true));

        var angleRange = Math.Abs(context.Parameters.GetDouble("AngleRange", 10));
        var angleStep = Math.Max(0.2, Math.Abs(context.Parameters.GetDouble("AngleStep", 2)));
        var scaleMin = Math.Clamp(context.Parameters.GetDouble("ScaleMin", 0.9), 0.2, 4);
        var scaleMax = Math.Clamp(context.Parameters.GetDouble("ScaleMax", 1.1), 0.2, 4);
        if (scaleMax < scaleMin)
        {
            (scaleMin, scaleMax) = (scaleMax, scaleMin);
        }

        var scaleStep = Math.Max(0.01, Math.Abs(context.Parameters.GetDouble("ScaleStep", 0.05)));
        var angles = BuildValues(-angleRange, angleRange, angleStep);
        var scales = BuildValues(scaleMin, scaleMax, scaleStep);

        // 组合过多时自动放宽步长，避免一台低配机器长时间卡在搜索上。
        var combinations = angles.Count * scales.Count;
        if (combinations > 240)
        {
            var factor = Math.Ceiling(Math.Sqrt(combinations / 240d));
            angles = Decimate(angles, (int)factor);
            scales = Decimate(scales, (int)factor);
        }

        var bestScore = -1d;
        var bestAngle = 0d;
        var bestScale = 1d;
        var bestLocation = new Point();
        var bestSize = new Size(0, 0);
        ContourFeatureTemplate? bestFeatures = null;

        var processed = 0;
        var totalSteps = Math.Max(1, templatePaths.Count * combinations);
        foreach (var path in templatePaths)
        {
            using var template = Cv2.ImRead(path, ImreadModes.Color);
            if (template.Empty())
            {
                continue;
            }

            // 每个模板一条特征点旁车文件；缺失时按当前学习参数即时学习。
            var featureTemplate = ContourFeatureTemplate.Load(path)
                ?? ContourTemplateLearner.Learn(template, new Rect(0, 0, template.Width, template.Height), learnOptions);
            using var templateGray = EnsureGray(template);
            using var pattern = Prepare(templateGray, context.Parameters.GetBool("UseEdges", true));

            foreach (var angle in angles)
            {
                foreach (var scale in scales)
                {
                    using var variant = BuildVariant(pattern, angle, scale);
                    if (variant.Empty() || variant.Width > search.Width || variant.Height > search.Height)
                    {
                        continue;
                    }

                    using var result = new Mat();
                    Cv2.MatchTemplate(search, variant, result, TemplateMatchModes.CCoeffNormed);
                    Cv2.MinMaxLoc(result, out _, out var maxValue, out _, out var maxLocation);

                    if (maxValue > bestScore)
                    {
                        bestScore = maxValue;
                        bestAngle = angle;
                        bestScale = scale;
                        bestLocation = maxLocation;
                        bestSize = variant.Size();
                        bestFeatures = featureTemplate;
                    }

                    processed++;
                    if (processed % 8 == 0)
                    {
                        context.Report(0.15 + 0.75 * processed / (double)totalSteps);
                    }
                }
            }
        }

        if (bestScore < 0)
        {
            return Task.FromResult(Fail("模板尺寸大于搜索图像，无法匹配"));
        }

        var variantCenter = new Point2d(
            bestLocation.X + bestSize.Width / 2d,
            bestLocation.Y + bestSize.Height / 2d);
        var center = new Point((int)Math.Round(variantCenter.X), (int)Math.Round(variantCenter.Y));
        var mappedCenter = roi.Map(center);

        // 模板特征点的梯度方向评分，与灰度模板分数融合，降低误匹配。
        var featureCount = bestFeatures?.Points.Count ?? 0;
        var featureScore = featureCount > 0
            ? ContourTemplateLearner.ScoreFeatures(sourceGray, bestFeatures!, bestAngle, bestScale, variantCenter)
            : 0d;
        var finalScore = featureCount > 0
            ? Math.Clamp(0.7 * Math.Max(0, bestScore) + 0.3 * featureScore, 0, 1)
            : bestScore;

        var referenceX = context.Parameters.GetDouble("ReferenceX", 0);
        var referenceY = context.Parameters.GetDouble("ReferenceY", 0);
        if (Math.Abs(referenceX) < 0.001 && Math.Abs(referenceY) < 0.001)
        {
            // 未学习过基准时以当前匹配中心为基准，避免产生错误的位移修正。
            referenceX = mappedCenter.X;
            referenceY = mappedCenter.Y;
        }

        var pose = new PoseOffset
        {
            DeltaX = mappedCenter.X - referenceX,
            DeltaY = mappedCenter.Y - referenceY,
            AngleDegrees = bestAngle,
            Scale = bestScale,
            ReferenceX = referenceX,
            ReferenceY = referenceY
        };

        var minScore = context.Parameters.GetDouble("MinScore", 0.35);
        var passed = finalScore >= minScore ? 1d : 0d;
        var annotated = EnsureBgr(roi.Image);

        if (context.Parameters.GetBool("Draw", true))
        {
            var rect = new Rect(bestLocation.X, bestLocation.Y, bestSize.Width, bestSize.Height);
            Cv2.Rectangle(annotated, rect, passed > 0 ? new Scalar(80, 230, 120) : new Scalar(80, 80, 255), 2, LineTypes.AntiAlias);
            Cv2.Circle(annotated, center, 4, new Scalar(0, 220, 255), -1, LineTypes.AntiAlias);
            Cv2.PutText(annotated,
                $"s={finalScore:0.000} f={featureScore:0.000} a={bestAngle:0.0} k={bestScale:0.00}",
                new Point(rect.X, Math.Max(16, rect.Y - 8)),
                HersheyFonts.HersheyPlain, 0.75, new Scalar(200, 240, 255), 1, LineTypes.AntiAlias);
        }

        if (context.Parameters.GetBool("ShowFeatures", true) && featureCount > 0 && bestFeatures is not null)
        {
            DrawFeatures(annotated, bestFeatures, bestAngle, bestScale, variantCenter);
        }

        var payload = Wrap(annotated);
        context.Report(1);

        var poseJson = pose.ToJson();
        var metrics = new Dictionary<string, double>
        {
            ["Score"] = finalScore,
            ["TemplateScore"] = bestScore,
            ["FeatureScore"] = featureScore,
            ["FeaturePoints"] = featureCount,
            ["X"] = mappedCenter.X,
            ["Y"] = mappedCenter.Y,
            ["Angle"] = bestAngle,
            ["Scale"] = bestScale,
            ["Passed"] = passed,
            ["Templates"] = templatePaths.Count,
            ["SearchCombinations"] = processed
        };
        roi.AddMetrics(metrics);

        return Task.FromResult(NodeResult.Ok(
            new Dictionary<string, object?>
            {
                ["Image"] = payload,
                ["Score"] = finalScore,
                ["X"] = (double)mappedCenter.X,
                ["Y"] = (double)mappedCenter.Y,
                ["Angle"] = bestAngle,
                ["Scale"] = bestScale,
                ["Pose"] = new PoseData(pose.DeltaX, pose.DeltaY, pose.AngleDegrees, pose.Scale),
                ["PoseText"] = poseJson,
                ["Passed"] = passed
            },
            payload,
            metrics));
    }

    /// <summary>解析参与匹配的模板路径：多模板模式下合并 TemplateGroup，单模板只用主模板。</summary>
    private static List<string> ResolveTemplatePaths(NodeParameters parameters, string primary)
    {
        var result = new List<string>();

        void Add(string? path)
        {
            var trimmed = (path ?? string.Empty).Trim();
            if (trimmed.Length > 0
                && File.Exists(trimmed)
                && !result.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
            {
                result.Add(trimmed);
            }
        }

        var mode = parameters.GetString("MatchMode", "单模板");
        if (mode.Contains("多", StringComparison.Ordinal))
        {
            foreach (var line in parameters.GetString("TemplateGroup", string.Empty)
                         .Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                Add(line);
            }
        }

        Add(primary);
        return result;
    }

    /// <summary>把模板特征点按当前角度/尺度变换到搜索图，绘制点位与梯度方向。</summary>
    private static void DrawFeatures(
        Mat canvas,
        ContourFeatureTemplate template,
        double angle,
        double scale,
        Point2d variantCenter)
    {
        var radians = angle * Math.PI / 180d;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var positions = ContourTemplateLearner.TransformPoints(template, angle, scale, variantCenter);

        for (var i = 0; i < positions.Count && i < template.Points.Count; i++)
        {
            var position = positions[i];
            var feature = template.Points[i];
            var center = new Point((int)Math.Round(position.X), (int)Math.Round(position.Y));
            if (center.X <= 0 || center.Y <= 0 || center.X >= canvas.Width - 1 || center.Y >= canvas.Height - 1)
            {
                continue;
            }

            var tip = new Point(
                (int)Math.Round(center.X + (feature.DX * cos - feature.DY * sin) * 5),
                (int)Math.Round(center.Y + (feature.DX * sin + feature.DY * cos) * 5));

            Cv2.Circle(canvas, center, 2, new Scalar(80, 230, 120), -1, LineTypes.AntiAlias);
            Cv2.Line(canvas, center, tip, new Scalar(0, 220, 255), 1, LineTypes.AntiAlias);
        }
    }

    private static Mat Prepare(Mat gray, bool useEdges)
    {
        if (!useEdges)
        {
            var blurred = new Mat();
            Cv2.GaussianBlur(gray, blurred, new Size(3, 3), 0);
            return blurred;
        }

        var edges = new Mat();
        Cv2.Canny(gray, edges, 40, 120);
        var dilated = new Mat();
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
        Cv2.Dilate(edges, dilated, kernel);
        edges.Dispose();
        return dilated;
    }

    private static Mat BuildVariant(Mat pattern, double angle, double scale)
    {
        Mat rotated = pattern;
        var ownsRotated = false;

        if (Math.Abs(angle) > 0.001)
        {
            var center = new Point2f(pattern.Width / 2f, pattern.Height / 2f);
            using var matrix = Cv2.GetRotationMatrix2D(center, angle, 1);
            rotated = new Mat();
            Cv2.WarpAffine(pattern, rotated, matrix, pattern.Size(),
                InterpolationFlags.Linear, BorderTypes.Constant, Scalar.All(0));
            ownsRotated = true;
        }

        if (Math.Abs(scale - 1) < 0.001)
        {
            return ownsRotated ? rotated : rotated.Clone();
        }

        var resized = new Mat();
        Cv2.Resize(rotated, resized, new Size(
            Math.Max(8, (int)Math.Round(rotated.Width * scale)),
            Math.Max(8, (int)Math.Round(rotated.Height * scale))), 0, 0, InterpolationFlags.Area);

        if (ownsRotated)
        {
            rotated.Dispose();
        }

        return resized;
    }

    private static List<double> BuildValues(double min, double max, double step)
    {
        var values = new List<double>();
        if (Math.Abs(max - min) < 1e-6)
        {
            values.Add(min);
            return values;
        }

        for (var value = min; value <= max + 1e-6; value += step)
        {
            values.Add(Math.Round(value, 4));
        }

        if (!values.Contains(max))
        {
            values.Add(max);
        }

        return values;
    }

    private static List<double> Decimate(List<double> values, int factor)
    {
        if (factor <= 1 || values.Count <= 2)
        {
            return values;
        }

        var result = values.Where((_, index) => index % factor == 0).ToList();
        if (!result.Contains(values[^1]))
        {
            result.Add(values[^1]);
        }

        return result;
    }
}