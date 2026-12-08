using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using VisionFlow.Algorithms.Base;
using VisionFlow.Core.Algorithms;
using VisionFlow.Core.Models;

namespace VisionFlow.Algorithms.Nodes;

/// <summary>
/// 串口通信：通过 Win32 串口 API 打开 COM 口，发送文本或十六进制数据，可选读取回复。
/// 不依赖额外 NuGet 包，适用于与 PLC、扫码器、传感器做简单协议交互。
/// </summary>
[AlgorithmNode("comm.serial")]
public sealed class SerialCommunicationNode : AlgorithmNodeBase
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;
    private const uint FileAttributeNormal = 0x80;

    private static readonly string[] ParityOptions = { "无", "奇校验", "偶校验", "标记", "空格" };
    private static readonly string[] StopBitOptions = { "1", "1.5", "2" };
    private static readonly string[] Encodings = { "ASCII", "UTF8", "HEX" };

    public override NodeTypeDescriptor Descriptor { get; } = new()
    {
        TypeKey = "comm.serial",
        DisplayName = "串口通信",
        Category = "通信",
        Description = "打开 COM 口发送 ASCII/UTF8/HEX 数据，可选读取设备回复。",
        Icon = "SerialPort",
        AccentColor = "#78909C",
        Inputs = new List<PortDefinition>
        {
            new("Data", "数据", "Any", true)
        },
        Outputs = new List<PortDefinition>
        {
            new("Sent", "已发送", "Boolean"),
            new("Response", "响应", "Text"),
            new("Bytes", "发送字节数", "Number")
        },
        Parameters = new List<ParameterDefinition>
        {
            ParameterDefinition.Text("PortName", "串口号", "COM1"),
            ParameterDefinition.Integer("BaudRate", "波特率", 9600, 300, 4_000_000, 1),
            ParameterDefinition.Integer("DataBits", "数据位", 8, 5, 8, 1),
            ParameterDefinition.Choice("Parity", "校验位", ParityOptions, "无"),
            ParameterDefinition.Choice("StopBits", "停止位", StopBitOptions, "1"),
            ParameterDefinition.Choice("Encoding", "编码", Encodings, "ASCII"),
            ParameterDefinition.Text("Message", "发送内容", "VISION_OK"),
            ParameterDefinition.Boolean("UseUpstreamData", "使用上游数据", false),
            ParameterDefinition.Boolean("ReadResponse", "读取回复", false),
            ParameterDefinition.Integer("ReadTimeoutMs", "读取超时", 300, 10, 60000, 10, "ms"),
            ParameterDefinition.Boolean("AllowOffline", "允许离线", true)
        }
    };

    public override Task<NodeResult> ExecuteAsync(NodeExecutionContext context)
    {
        var portName = context.Parameters.GetString("PortName", "COM1").Trim();
        var allowOffline = context.Parameters.GetBool("AllowOffline", true);

        try
        {
            var message = BuildMessage(context);
            var encoding = context.Parameters.GetString("Encoding", "ASCII");
            var payload = Encode(message, encoding);
            var baudRate = (uint)Math.Clamp(context.Parameters.GetInt("BaudRate", 9600), 300, 4_000_000);
            var dataBits = (byte)Math.Clamp(context.Parameters.GetInt("DataBits", 8), 5, 8);
            var parity = context.Parameters.GetString("Parity", "无") switch
            {
                "奇校验" => (byte)1,
                "偶校验" => (byte)2,
                "标记" => (byte)3,
                "空格" => (byte)4,
                _ => (byte)0
            };
            var stopBits = context.Parameters.GetString("StopBits", "1") switch
            {
                "1.5" => (byte)1,
                "2" => (byte)2,
                _ => (byte)0
            };

            using var handle = CreateFile($@"\\.\{portName}", GenericRead | GenericWrite, 0, IntPtr.Zero,
                OpenExisting, FileAttributeNormal, IntPtr.Zero);

            if (handle.IsInvalid)
            {
                throw new IOException($"打开 {portName} 失败，Win32 错误码 {Marshal.GetLastWin32Error()}");
            }

            var dcb = new Dcb
            {
                DCBlength = (uint)Marshal.SizeOf<Dcb>(),
                BaudRate = baudRate,
                Flags = 0x1 | (1u << 4) | (2u << 12) | (parity != 0 ? 0x2u : 0u),
                ByteSize = dataBits,
                Parity = parity,
                StopBits = stopBits
            };

            if (!SetCommState(handle, ref dcb))
            {
                throw new IOException($"配置串口失败，Win32 错误码 {Marshal.GetLastWin32Error()}");
            }

            var timeoutMs = (uint)Math.Clamp(context.Parameters.GetInt("ReadTimeoutMs", 300), 10, 60000);
            var timeouts = new CommTimeouts
            {
                ReadIntervalTimeout = Math.Min(50, timeoutMs),
                ReadTotalTimeoutConstant = timeoutMs,
                WriteTotalTimeoutConstant = timeoutMs
            };

            if (!SetCommTimeouts(handle, ref timeouts))
            {
                throw new IOException($"设置串口超时失败，Win32 错误码 {Marshal.GetLastWin32Error()}");
            }

            PurgeComm(handle, 0x0002 | 0x0004);

            if (!WriteFile(handle, payload, (uint)payload.Length, out var written, IntPtr.Zero))
            {
                throw new IOException($"串口发送失败，Win32 错误码 {Marshal.GetLastWin32Error()}");
            }

            var response = string.Empty;
            if (context.Parameters.GetBool("ReadResponse", false))
            {
                var buffer = new byte[4096];
                if (ReadFile(handle, buffer, (uint)buffer.Length, out var read, IntPtr.Zero) && read > 0)
                {
                    response = Decode(buffer, (int)read, encoding);
                }
            }

            context.Report(1);
            return Task.FromResult(NodeResult.Ok(
                new Dictionary<string, object?>
                {
                    ["Sent"] = true,
                    ["Response"] = response,
                    ["Bytes"] = (double)written
                },
                null,
                new Dictionary<string, double>
                {
                    ["Sent"] = 1,
                    ["Bytes"] = written,
                    ["ResponseLength"] = response.Length
                }));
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
                        ["Response"] = ex.Message,
                        ["Bytes"] = 0d
                    },
                    null,
                    new Dictionary<string, double> { ["Sent"] = 0 });
                offline.AddMetric("Offline", 1);
                return Task.FromResult(offline);
            }

            return Task.FromResult(Fail($"串口通信失败：{ex.Message}"));
        }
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

    private static byte[] Encode(string message, string encoding)
    {
        if (string.Equals(encoding, "HEX", StringComparison.OrdinalIgnoreCase))
        {
            var parts = message
                .Split(new[] { ' ', ',', ';', '-', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(part => byte.TryParse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _));
            return parts.Select(part => byte.Parse(part, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
        }

        return string.Equals(encoding, "UTF8", StringComparison.OrdinalIgnoreCase)
            ? Encoding.UTF8.GetBytes(message)
            : Encoding.ASCII.GetBytes(message);
    }

    private static string Decode(byte[] buffer, int count, string encoding)
    {
        if (string.Equals(encoding, "HEX", StringComparison.OrdinalIgnoreCase))
        {
            return Convert.ToHexString(buffer, 0, count);
        }

        return string.Equals(encoding, "UTF8", StringComparison.OrdinalIgnoreCase)
            ? Encoding.UTF8.GetString(buffer, 0, count)
            : Encoding.ASCII.GetString(buffer, 0, count);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dcb
    {
        public uint DCBlength;
        public uint BaudRate;
        public uint Flags;
        public ushort wReserved;
        public ushort XonLim;
        public ushort XoffLim;
        public byte ByteSize;
        public byte Parity;
        public byte StopBits;
        public sbyte XonChar;
        public sbyte XoffChar;
        public sbyte ErrorChar;
        public sbyte EofChar;
        public sbyte EvtChar;
        public ushort wReserved1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CommTimeouts
    {
        public uint ReadIntervalTimeout;
        public uint ReadTotalTimeoutMultiplier;
        public uint ReadTotalTimeoutConstant;
        public uint WriteTotalTimeoutMultiplier;
        public uint WriteTotalTimeoutConstant;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommState(SafeFileHandle file, ref Dcb dcb);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetCommTimeouts(SafeFileHandle file, ref CommTimeouts timeouts);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle file, byte[] buffer, uint bytesToWrite,
        out uint bytesWritten, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle file, byte[] buffer, uint bytesToRead,
        out uint bytesRead, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PurgeComm(SafeFileHandle file, uint flags);
}