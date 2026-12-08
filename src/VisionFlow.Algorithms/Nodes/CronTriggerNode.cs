using System.Globalization;
using OpenCvSharp;
using TimeCrontab;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 定时触发：用 TimeCrontab 解析 cron 表达式，判断当前时间是否落在触发窗口内，
/// 或等待到下一次触发时刻，适合按分钟/小时节拍做班次统计与周期性检测。
/// </summary>
[AlgorithmNode("logic.cron")]
public sealed class CronTriggerNode : AlgorithmNodeBase
{
    private static readonly string[] FormatOptions = { "分 时 天 月 周", "秒 分 时 天 月 周", "分 时 天 月 周 年", "秒 分 时 天 月 周 年" };
    private static readonly string[] ModeOptions = { "命中判断", "等待到下一次" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "logic.cron",
        DisplayName = "定时触发",
        Category = "逻辑",
        Description = "按 cron 计划判断当前是否到达触发时刻，或等待到下一次触发；可用于周期检测、班次记录。",
        Icon = "CalendarClock",
        AccentColor = "#0097A7",
        Inputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Image", "图像", "Image"),
            new("IsDue", "是否触发", "Number"),
            new("NextTime", "下次触发", "Text"),
            new("WaitMs", "等待时长", "Number"),
            new("Done", "完成", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("Cron", "cron 表达式", "*/5 * * * *",
                "支持标准 5 段，或按下方格式选择秒/年；也支持 @minutely、@hourly、@daily、@workday 等宏。"),
            ParameterDefinition.Choice("Format", "表达式格式", FormatOptions, "分 时 天 月 周"),
            ParameterDefinition.Choice("Mode", "处理方式", ModeOptions, "命中判断",
                "命中判断：当前时间处于该计划内则 IsDue=1；等待到下一次：睡眠到下一个触发点后返回 IsDue=1。"),
            ParameterDefinition.Number("WindowSeconds", "命中窗口", 30, 0.001, 3600, 1, "s",
                "距离上一触发时刻不超过该窗口即视为命中。"),
            ParameterDefinition.Number("MaxWaitSeconds", "最大等待", 60, 0, 86_400, 1, "s",
                "等待模式下的上限，0 表示不限制。"),
            ParameterDefinition.Boolean("PassImage", "透传图像", true)
        }
    };

    public override async Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var expression = context.Parameters.GetString("Cron", "*/5 * * * *").Trim();
        if (expression.Length == 0)
        {
            return Fail("未配置 cron 表达式");
        }

        Crontab crontab;
        try
        {
            crontab = Crontab.Parse(expression, ResolveFormat(context.Parameters.GetString("Format", FormatOptions[0])));
        }
        catch (Exception ex)
        {
            return Fail($"cron 表达式无效：{expression}（{ex.Message}）");
        }

        context.Report(0.2);

        var now = DateTime.Now;
        var next = crontab.GetNextOccurrence(now);
        var previous = crontab.GetPreviousOccurrence(now);
        var window = TimeSpan.FromSeconds(Math.Max(0.001, context.Parameters.GetDouble("WindowSeconds", 30)));
        var isDue = previous != DateTime.MinValue && now - previous <= window;

        var waitMs = 0d;
        var mode = context.Parameters.GetString("Mode", ModeOptions[0]);
        if (string.Equals(mode, ModeOptions[1], StringComparison.OrdinalIgnoreCase))
        {
            var wait = next == DateTime.MinValue ? TimeSpan.Zero : next - now;
            if (wait < TimeSpan.Zero)
            {
                wait = TimeSpan.Zero;
            }

            var maxWait = TimeSpan.FromSeconds(context.Parameters.GetDouble("MaxWaitSeconds", 60));
            var capped = maxWait > TimeSpan.Zero && wait > maxWait;
            if (capped)
            {
                wait = maxWait;
            }

            waitMs = wait.TotalMilliseconds;
            context.Report(0.3, IsThreeDigits(waitMs));

            if (wait > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(wait, context.CancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return Fail("定时触发等待被取消");
                }
            }

            isDue = !capped;
            now = DateTime.Now;
            next = crontab.GetNextOccurrence(now);
        }

        var image = context.Parameters.GetBool("PassImage", true) ? Passthrough(context.GetInput("Image")) : null;
        context.Report(1);

        var nextText = next == DateTime.MinValue
            ? "无"
            : next.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        return NodeResult.Ok(
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Image"] = image,
                ["IsDue"] = isDue ? 1d : 0d,
                ["NextTime"] = nextText,
                ["WaitMs"] = waitMs,
                ["Done"] = isDue ? "true" : "false"
            },
            image,
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["IsDue"] = isDue ? 1 : 0,
                ["WaitMs"] = waitMs
            });
    }

    private static string IsThreeDigits(double waitMs)
        => waitMs >= 1000 ? $"等待 {waitMs / 1000:0.###} s" : $"等待 {waitMs:0} ms";

    private static CronStringFormat ResolveFormat(string name) => name switch
    {
        "秒 分 时 天 月 周" => CronStringFormat.WithSeconds,
        "分 时 天 月 周 年" => CronStringFormat.WithYears,
        "秒 分 时 天 月 周 年" => CronStringFormat.WithSecondsAndYears,
        _ => CronStringFormat.Default
    };

    private static object? Passthrough(object? value)
        => value is Mat mat ? new OpenCvImagePayload(mat) : value;
}
