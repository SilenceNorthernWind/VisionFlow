using System.Net.Sockets;
using System.Text;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// TCP 结果上报节点。默认允许离线（AllowOffline=true），没有对端服务时返回 Sent=false 而不是让流程失败，
/// 便于演示流程在没有 PLC/上位机的情况下直接运行。
/// </summary>
[AlgorithmNode("comm.tcp")]
public sealed class TcpCommunicationNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "comm.tcp",
        DisplayName = "TCP 上报",
        Category = "通信",
        Description = "将消息发送到远端 TCP 服务，可选用上游数据作为消息内容。",
        Icon = "LanConnect",
        AccentColor = "#78909C",
        Inputs = new List<PortDefinition>
        {
            new("Data", "数据", "Any", true),
            new("Image", "图像", "Image", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Sent", "已发送", "Boolean"),
            new("Response", "响应", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("Host", "主机", "127.0.0.1"),
            ParameterDefinition.Integer("Port", "端口", 9000, 1, 65535, 1),
            ParameterDefinition.Text("Message", "消息", "VISION_OK"),
            ParameterDefinition.Boolean("UseUpstreamData", "使用上游数据", false),
            ParameterDefinition.Integer("TimeoutMs", "超时", 1500, 100, 60000, 100, "ms"),
            ParameterDefinition.Boolean("AllowOffline", "允许离线", true)
        }
    };

    public override async Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var host = context.Parameters.GetString("Host", "127.0.0.1");
        var port = context.Parameters.GetInt("Port", 9000);
        var timeoutMs = context.Parameters.GetInt("TimeoutMs", 1500);
        var allowOffline = context.Parameters.GetBool("AllowOffline", true);
        var message = BuildMessage(context);

        context.Report(0.2);
        using var client = new TcpClient();
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

        try
        {
            await client.ConnectAsync(host, port, timeoutSource.Token).ConfigureAwait(false);
            context.Report(0.5);

            await using var stream = client.GetStream();
            var payload = Encoding.UTF8.GetBytes(message);
            await stream.WriteAsync(payload, timeoutSource.Token).ConfigureAwait(false);
            await stream.FlushAsync(timeoutSource.Token).ConfigureAwait(false);
            context.Report(0.75);

            var response = string.Empty;
            try
            {
                using var readSource = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                readSource.CancelAfter(300);
                var buffer = new byte[4096];
                var read = await stream.ReadAsync(buffer, readSource.Token).ConfigureAwait(false);
                if (read > 0)
                {
                    response = Encoding.UTF8.GetString(buffer, 0, read);
                }
            }
            catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
            {
                // 无响应视为正常：工业现场很多 PLC 只收不回。
            }

            context.Report(1);
            return NodeResult.Ok(
                new Dictionary<string, object?>
                {
                    ["Sent"] = true,
                    ["Response"] = response
                },
                null,
                new Dictionary<string, double>
                {
                    ["Sent"] = 1,
                    ["MessageLength"] = message.Length,
                    ["ResponseLength"] = response.Length
                });
        }
        catch (OperationCanceledException) when (context.CancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (allowOffline)
            {
                context.Report(1);
                var offlineResult = NodeResult.Ok(
                    new Dictionary<string, object?>
                    {
                        ["Sent"] = false,
                        ["Response"] = ex.Message
                    },
                    null,
                    new Dictionary<string, double> { ["Sent"] = 0 });

                offlineResult.AddMetric("Offline", 1);
                offlineResult.AddMetric("MessageLength", message.Length);
                return offlineResult;
            }

            return Fail($"TCP 发送失败：{ex.Message}");
        }
    }

    private static string BuildMessage(NodeExecutionContext context)
    {
        var message = context.Parameters.GetString("Message", "VISION_OK");

        if (context.Parameters.GetBool("UseUpstreamData", false))
        {
            var data = context.GetInput("Data");
            if (data is string text && !string.IsNullOrWhiteSpace(text))
            {
                return text;
            }
        }

        var image = context.GetInput("Image");
        if (image is IImagePayload imagePayload)
        {
            return $"{message}|IMAGE={imagePayload.Width}x{imagePayload.Height}x{imagePayload.Channels}";
        }

        return message;
    }
}
