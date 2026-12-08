using System.Net;
using System.Net.Sockets;
using System.Text;

namespace VisionFlow.UI.Services;

public sealed class ExternalTriggerEventArgs : EventArgs
{
    public ExternalTriggerEventArgs(string protocol, string message, string remote)
    {
        Protocol = protocol;
        Message = message;
        Remote = remote;
    }

    public string Protocol { get; }

    public string Message { get; }

    public string Remote { get; }
}

/// <summary>
/// 外部触发监听：通过 TCP 或 UDP 接收设备触发报文，并向调用方抛出 Triggered 事件。
/// 事件在后台线程触发，订阅方需自行切回 UI 线程。
/// </summary>
public sealed class ExternalTriggerService : IDisposable
{
    private CancellationTokenSource? _cancellation;
    private TcpListener? _tcpListener;
    private UdpClient? _udpClient;

    public event EventHandler<ExternalTriggerEventArgs>? Triggered;

    public bool IsRunning => _cancellation is not null;

    public string Protocol { get; private set; } = "TCP";

    public int Port { get; private set; }

    public string Status { get; private set; } = "未启动";

    public void Start(string protocol, int port)
    {
        Stop();

        Protocol = string.Equals(protocol, "UDP", StringComparison.OrdinalIgnoreCase) ? "UDP" : "TCP";
        Port = port;
        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;

        try
        {
            if (Protocol == "UDP")
            {
                _udpClient = new UdpClient(new IPEndPoint(IPAddress.Any, port));
                Status = $"UDP 监听 0.0.0.0:{port}";
                _ = Task.Run(() => ListenUdpAsync(token), token);
            }
            else
            {
                _tcpListener = new TcpListener(IPAddress.Any, port);
                _tcpListener.Start();
                Status = $"TCP 监听 0.0.0.0:{port}";
                _ = Task.Run(() => ListenTcpAsync(token), token);
            }
        }
        catch (Exception ex)
        {
            Stop();
            Status = $"启动失败：{ex.Message}";
            throw;
        }
    }

    public void Stop()
    {
        try
        {
            _cancellation?.Cancel();
        }
        catch
        {
            // ignored
        }

        try
        {
            _tcpListener?.Stop();
        }
        catch
        {
            // ignored
        }

        try
        {
            _udpClient?.Dispose();
        }
        catch
        {
            // ignored
        }

        _tcpListener = null;
        _udpClient = null;
        _cancellation?.Dispose();
        _cancellation = null;
        Status = "未启动";
    }

    private async Task ListenTcpAsync(CancellationToken token)
    {
        var listener = _tcpListener;
        if (listener is null)
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                using var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                var remote = client.Client.RemoteEndPoint?.ToString() ?? "unknown";
                var message = await ReadMessageAsync(client, token).ConfigureAwait(false);
                Raise("TCP", message, remote);

                try
                {
                    await using var stream = client.GetStream();
                    var reply = Encoding.UTF8.GetBytes("OK");
                    await stream.WriteAsync(reply, token).ConfigureAwait(false);
                }
                catch
                {
                    // 设备可能只发不收，回复失败不影响触发。
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Status = $"TCP 监听异常：{ex.Message}";
            }
        }
    }

    private async Task ListenUdpAsync(CancellationToken token)
    {
        var client = _udpClient;
        if (client is null)
        {
            return;
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                var received = await client.ReceiveAsync(token).ConfigureAwait(false);
                var message = Encoding.UTF8.GetString(received.Buffer);
                Raise("UDP", message.Trim(), received.RemoteEndPoint.ToString());

                try
                {
                    var reply = Encoding.UTF8.GetBytes("OK");
                    await client.SendAsync(reply, received.RemoteEndPoint, token).ConfigureAwait(false);
                }
                catch
                {
                    // ignored
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Status = $"UDP 监听异常：{ex.Message}";
            }
        }
    }

    private static async Task<string> ReadMessageAsync(TcpClient client, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(500));

        try
        {
            var buffer = new byte[4096];
            var read = await client.GetStream().ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
            return read <= 0 ? "TRIGGER" : Encoding.UTF8.GetString(buffer, 0, read).Trim();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return "TRIGGER";
        }
    }

    private void Raise(string protocol, string message, string remote)
    {
        Triggered?.Invoke(this, new ExternalTriggerEventArgs(protocol,
            string.IsNullOrWhiteSpace(message) ? "TRIGGER" : message, remote));
    }

    public void Dispose() => Stop();
}