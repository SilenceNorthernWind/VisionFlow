using System.Net;
using System.Net.Sockets;
using System.Text;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// UDP 结果上报：向 PLC、机器人或上位系统发送文本消息，可选等待一次回复。
/// 默认允许离线，便于在没有对端设备时直接运行流程。
/// </summary>
[AlgorithmNode("comm.udp")]
public sealed class UdpCommunicationNode : AlgorithmNodeBase
{
    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "comm.udp",
        DisplayName = "UDP 通信",
        Category = "通信",
        Description = "向指定主机/端口发送 UDP 文本，可等待一次回复，适合轻量触发与结果广播。",
        Icon = "AccessPointNetwork",
        AccentColor = "#78909C",
        Inputs = new List<PortDefinition>
        {
            new("Data", "数据", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Sent", "已发送", "Boolean"),
            new("Response", "响应", "Text")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("Host", "主机", "127.0.0.1"),
            ParameterDefinition.Integer("Port", "端口", 9001, 1, 65535, 1),
            ParameterDefinition.Text("Message", "消息", "VISION_OK"),
            ParameterDefinition.Boolean("UseUpstreamData", "使用上游数据", false),
            ParameterDefinition.Boolean("ExpectResponse", "等待回复", false),
            ParameterDefinition.Integer("TimeoutMs", "超时", 1000, 100, 60000, 100, "ms"),
            ParameterDefinition.Boolean("AllowOffline", "允许离线", true)
        }
    };

    public override async Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var host = context.Parameters.GetString("Host", "127.0.0.1");
        var port = context.Parameters.GetInt("Port", 9001);
        var timeoutMs = context.Parameters.GetInt("TimeoutMs", 1000);
        var allowOffline = context.Parameters.GetBool("AllowOffline", true);
        var expectResponse = context.Parameters.GetBool("ExpectResponse", false);
        var message = BuildMessage(context);

        context.Report(0.2);
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        timeoutSource.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

        try
        {
            var endpoint = await ResolveEndpointAsync(host, port, timeoutSource.Token).ConfigureAwait(false);
            using var client = new UdpClient(endpoint.AddressFamily);
            var payload = Encoding.UTF8.GetBytes(message);

            await client.SendAsync(payload, endpoint, timeoutSource.Token).ConfigureAwait(false);
            context.Report(0.6);

            var response = string.Empty;
            if (expectResponse)
            {
                var received = await client.ReceiveAsync(timeoutSource.Token).ConfigureAwait(false);
                response = Encoding.UTF8.GetString(received.Buffer);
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
                    ["MessageLength"] = payload.Length,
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
                var offline = NodeResult.Ok(
                    new Dictionary<string, object?>
                    {
                        ["Sent"] = false,
                        ["Response"] = ex.Message
                    },
                    null,
                    new Dictionary<string, double> { ["Sent"] = 0 });
                offline.AddMetric("Offline", 1);
                offline.AddMetric("MessageLength", message.Length);
                return offline;
            }

            return Fail($"UDP 发送失败：{ex.Message}");
        }
    }

    private static async Task<IPEndPoint> ResolveEndpointAsync(string host, int port, CancellationToken token)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            return new IPEndPoint(address, port);
        }

        var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        var target = addresses.FirstOrDefault(item => item.AddressFamily == AddressFamily.InterNetwork)
                     ?? addresses.FirstOrDefault()
                     ?? throw new InvalidOperationException($"无法解析主机 {host}");
        return new IPEndPoint(target, port);
    }

    private static string BuildMessage(NodeExecutionContext context)
    {
        var message = context.Parameters.GetString("Message", "VISION_OK");
        if (!context.Parameters.GetBool("UseUpstreamData", false))
        {
            return message;
        }

        return context.GetInput("Data") switch
        {
            string text when !string.IsNullOrWhiteSpace(text) => text,
            IImagePayload image => $"{message}|IMAGE={image.Width}x{image.Height}x{image.Channels}",
            null => message,
            var value => $"{message}|{value}"
        };
    }
}