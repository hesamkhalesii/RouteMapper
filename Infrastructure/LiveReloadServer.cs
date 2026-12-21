using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace RouteMapper.Infrastructure;

public class LiveReloadServer : IDisposable
{
    private sealed class ClientConn
    {
        public TcpClient Tcp { get; init; } = null!;
        public NetworkStream Stream { get; init; } = null!;
        public readonly object WriteLock = new();
    }

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<Guid, ClientConn> _clients = new();
    private System.Threading.Timer? _heartbeatTimer;

    public int Port { get; private set; }

    public bool Start(int preferredPort = 47821)
    {
        if (_listener != null) return true;

        // پیدا کردن اولین پورت آزاد روی 127.0.0.1
        for (int p = preferredPort; p < preferredPort + 30; p++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, p);
                listener.Start();
                _listener = listener;
                Port = p;
                break;
            }
            catch (SocketException)
            {
                // پورت اشغال است؛ پورت بعدی امتحان شود
            }
        }

        if (_listener == null) return false;

        _cts = new CancellationTokenSource();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));

        // Heartbeat هر ۱۵ ثانیه تا اتصال مرورگر قطع نشود
        _heartbeatTimer = new System.Threading.Timer(
            _ => BroadcastRaw(": ping\n\n"),
            null,
            15000,
            15000);

        return true;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                var tcp = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(tcp, ct), ct);
            }
            catch
            {
                if (ct.IsCancellationRequested) break;
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        NetworkStream? stream = null;
        try
        {
            stream = tcp.GetStream();
            tcp.NoDelay = true;

            // خواندن هدر HTTP
            var buffer = new byte[4096];
            var reqBuilder = new StringBuilder();
            while (true)
            {
                int read = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
                if (read <= 0) return;
                reqBuilder.Append(Encoding.ASCII.GetString(buffer, 0, read));
                if (reqBuilder.ToString().Contains("\r\n\r\n")) break;
                if (reqBuilder.Length > 16384) return;
            }

            string firstLine = reqBuilder.ToString().Split('\n')[0].Trim();

            if (firstLine.Contains("/events"))
            {
                // پاسخ SSE
                string headers =
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: text/event-stream; charset=utf-8\r\n" +
                    "Cache-Control: no-cache\r\n" +
                    "Connection: keep-alive\r\n" +
                    "Access-Control-Allow-Origin: *\r\n" +
                    "\r\n";

                var headerBytes = Encoding.UTF8.GetBytes(headers);
                await stream.WriteAsync(headerBytes, 0, headerBytes.Length, ct);
                await stream.FlushAsync(ct);

                var id = Guid.NewGuid();
                var conn = new ClientConn { Tcp = tcp, Stream = stream };
                _clients[id] = conn;

                await WriteToClientAsync(conn, "data: {\"type\":\"connected\"}\n\n");

                try
                {
                    while (!ct.IsCancellationRequested && tcp.Connected)
                    {
                        int r = await stream.ReadAsync(buffer, 0, buffer.Length, ct);
                        if (r <= 0) break;
                    }
                }
                catch { }

                _clients.TryRemove(id, out _);
                try { tcp.Close(); } catch { }
            }
            else
            {
                // پاسخ ساده برای / یا /ping
                string body = "{\"status\":\"RouteMapper live server\",\"port\":" + Port + "}";
                string resp =
                    "HTTP/1.1 200 OK\r\n" +
                    "Content-Type: application/json; charset=utf-8\r\n" +
                    "Access-Control-Allow-Origin: *\r\n" +
                    $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
                    "Connection: close\r\n\r\n" + body;

                var respBytes = Encoding.UTF8.GetBytes(resp);
                await stream.WriteAsync(respBytes, 0, respBytes.Length, ct);
                tcp.Close();
            }
        }
        catch
        {
            try { tcp.Close(); } catch { }
        }
    }

    private Task WriteToClientAsync(ClientConn conn, string text)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            lock (conn.WriteLock)
            {
                conn.Stream.Write(bytes, 0, bytes.Length);
                conn.Stream.Flush();
            }
        }
        catch
        {
            try { conn.Tcp.Close(); } catch { }
        }
        return Task.CompletedTask;
    }

    private void BroadcastRaw(string rawText)
    {
        foreach (var kv in _clients)
        {
            _ = WriteToClientAsync(kv.Value, rawText);
        }
    }

    public void NotifyReload(string folder)
    {
        string payload = JsonSerializer.Serialize(new
        {
            type = "reload",
            folder,
            time = DateTime.Now.ToString("HH:mm:ss")
        });

        BroadcastRaw($"data: {payload}\n\n");
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _heartbeatTimer?.Dispose();

        foreach (var kv in _clients)
        {
            try { kv.Value.Tcp.Close(); } catch { }
        }
        _clients.Clear();
    }
}