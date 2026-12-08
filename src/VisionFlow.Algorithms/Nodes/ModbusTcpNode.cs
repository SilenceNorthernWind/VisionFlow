using System.Globalization;
using System.Net.Sockets;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// Modbus TCP 主站：读写保持寄存器（FC3/FC6/FC16），
/// 用于和 PLC 交换触发位、检测结果、测量值与坐标。
/// </summary>
[AlgorithmNode("comm.modbus")]
public sealed class ModbusTcpNode : AlgorithmNodeBase
{
    private static readonly string[] Functions = { "读保持寄存器(03)", "写单个寄存器(06)", "写多个寄存器(16)" };
    private static int _transactionId;

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "comm.modbus",
        DisplayName = "Modbus TCP",
        Category = "通信",
        Description = "作为 Modbus TCP 主站读写保持寄存器，支持 FC03/FC06/FC16。",
        Icon = "Lan",
        AccentColor = "#78909C",
        Inputs = new List<PortDefinition>
        {
            new("Value", "写入值", "Number", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Success", "成功", "Boolean"),
            new("Value", "首值", "Number"),
            new("Values", "寄存器值", "Text"),
            new("Count", "寄存器数量", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("Host", "主机", "127.0.0.1"),
            ParameterDefinition.Integer("Port", "端口", 502, 1, 65535, 1),
            ParameterDefinition.Integer("UnitId", "站号", 1, 0, 255, 1),
            ParameterDefinition.Choice("Function", "功能码", Functions, "读保持寄存器(03)"),
            ParameterDefinition.Integer("Address", "起始地址", 0, 0, 65535, 1),
            ParameterDefinition.Integer("RegisterCount", "读取数量", 1, 1, 125, 1),
            ParameterDefinition.Integer("WriteValue", "写入值", 0, 0, 65535, 1),
            ParameterDefinition.Text("WriteValues", "批量写入值", "0,0", "FC16 时使用，逗号或空格分隔。"),
            ParameterDefinition.Integer("TimeoutMs", "超时", 1500, 100, 60000, 100, "ms"),
            ParameterDefinition.Boolean("AllowOffline", "允许离线", true)
        }
    };

    public override async Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var host = context.Parameters.GetString("Host", "127.0.0.1");
        var port = context.Parameters.GetInt("Port", 502);
        var unitId = (byte)Math.Clamp(context.Parameters.GetInt("UnitId", 1), 0, 255);
        var function = context.Parameters.GetString("Function", "读保持寄存器(03)");
        var address = (ushort)Math.Clamp(context.Parameters.GetInt("Address", 0), 0, 65535);
        var count = (ushort)Math.Clamp(context.Parameters.GetInt("RegisterCount", 1), 1, 125);
        var timeoutMs = context.Parameters.GetInt("TimeoutMs", 1500);
        var allowOffline = context.Parameters.GetBool("AllowOffline", true);

        context.Report(0.2);

        try
        {
            var pdu = function switch
            {
                "写单个寄存器(06)" => BuildWriteSingle(address, ResolveWriteValue(context)),
                "写多个寄存器(16)" => BuildWriteMultiple(address, context),
                _ => BuildRead(address, count)
            };

            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            timeoutSource.CancelAfter(TimeSpan.FromMilliseconds(timeoutMs));

            var body = await ExchangeAsync(host, port, unitId, pdu, timeoutSource.Token).ConfigureAwait(false);
            if (body.Length == 0)
            {
                return Fail("Modbus 响应为空。");
            }

            if ((body[0] & 0x80) != 0)
            {
                var code = body.Length > 1 ? body[1] : (byte)0;
                return Fail($"Modbus 异常响应，功能码 0x{body[0]:X2}，异常码 {code}。");
            }

            var values = new List<ushort>();
            if (body[0] == 0x03)
            {
                var byteCount = body.Length > 1 ? body[1] : 0;
                for (var offset = 2; offset + 1 < 2 + byteCount && offset + 1 < body.Length; offset += 2)
                {
                    values.Add((ushort)((body[offset] << 8) | body[offset + 1]));
                }
            }
            else if (body[0] == 0x06 && body.Length >= 5)
            {
                values.Add((ushort)((body[3] << 8) | body[4]));
            }
            else if (body[0] == 0x10 && body.Length >= 5)
            {
                values.Add((ushort)((body[3] << 8) | body[4]));
            }

            var text = string.Join(", ", values);
            context.Report(1);

            var metrics = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["Success"] = 1,
                ["Count"] = values.Count,
                ["Value"] = values.Count > 0 ? values[0] : 0
            };

            return NodeResult.Ok(
                new Dictionary<string, object?>
                {
                    ["Success"] = true,
                    ["Value"] = (double)(values.Count > 0 ? values[0] : 0),
                    ["Values"] = text,
                    ["Count"] = (double)values.Count
                },
                null,
                metrics);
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
                        ["Success"] = false,
                        ["Value"] = 0d,
                        ["Values"] = ex.Message,
                        ["Count"] = 0d
                    },
                    null,
                    new Dictionary<string, double> { ["Success"] = 0 });
                offline.AddMetric("Offline", 1);
                return offline;
            }

            return Fail($"Modbus TCP 通信失败：{ex.Message}");
        }
    }

    private static ushort ResolveWriteValue(NodeExecutionContext context)
    {
        var value = context.GetInput("Value");
        if (value is null)
        {
            return (ushort)Math.Clamp(context.Parameters.GetInt("WriteValue", 0), 0, 65535);
        }

        var parsed = Convert.ToDouble(value, CultureInfo.InvariantCulture);
        return (ushort)Math.Clamp((int)Math.Round(parsed), 0, 65535);
    }

    private static byte[] BuildRead(ushort address, ushort count)
        => new byte[]
        {
            0x03,
            (byte)(address >> 8), (byte)address,
            (byte)(count >> 8), (byte)count
        };

    private static byte[] BuildWriteSingle(ushort address, ushort value)
        => new byte[]
        {
            0x06,
            (byte)(address >> 8), (byte)address,
            (byte)(value >> 8), (byte)value
        };

    private static byte[] BuildWriteMultiple(ushort address, NodeExecutionContext context)
    {
        var raw = context.Parameters.GetString("WriteValues", "0,0");
        var values = raw
            .Split(new[] { ',', ';', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => ushort.TryParse(part, out var value) ? value : (ushort)0)
            .Take(123)
            .ToArray();

        if (values.Length == 0)
        {
            values = new[] { (ushort)0 };
        }

        var pdu = new byte[6 + values.Length * 2];
        pdu[0] = 0x10;
        pdu[1] = (byte)(address >> 8);
        pdu[2] = (byte)address;
        pdu[3] = (byte)(values.Length >> 8);
        pdu[4] = (byte)values.Length;
        pdu[5] = (byte)(values.Length * 2);

        for (var i = 0; i < values.Length; i++)
        {
            pdu[6 + i * 2] = (byte)(values[i] >> 8);
            pdu[7 + i * 2] = (byte)values[i];
        }

        return pdu;
    }

    private static async Task<byte[]> ExchangeAsync(string host, int port, byte unitId, byte[] pdu,
        CancellationToken token)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, token).ConfigureAwait(false);
        await using var stream = client.GetStream();

        var transaction = (ushort)(Interlocked.Increment(ref _transactionId) & 0xFFFF);
        var frame = new byte[7 + pdu.Length];
        frame[0] = (byte)(transaction >> 8);
        frame[1] = (byte)transaction;
        frame[2] = 0;
        frame[3] = 0;
        var length = pdu.Length + 1;
        frame[4] = (byte)(length >> 8);
        frame[5] = (byte)length;
        frame[6] = unitId;
        Buffer.BlockCopy(pdu, 0, frame, 7, pdu.Length);

        await stream.WriteAsync(frame, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);

        var header = new byte[7];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        var bodyLength = ((header[4] << 8) | header[5]) - 1;
        if (bodyLength <= 0)
        {
            return Array.Empty<byte>();
        }

        var body = new byte[bodyLength];
        await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
        return body;
    }
}