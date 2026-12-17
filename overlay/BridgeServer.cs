using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ChromeTabInserter;

internal sealed class BridgeServer : IDisposable
{
    private const int DefaultPort = 17325;
    private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<Guid, WebSocket> _clients = new();
    private TcpListener? _listener;
    private long _requestCounter;

    public event Action<int>? ClientCountChanged;
    public event Action? TabsChangedReceived;

    public int ConnectedClientCount => _clients.Count;

    public BridgeServer(int port = DefaultPort)
    {
        _port = port;
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, _port);
        _listener.Start();
        _ = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public async Task<bool> SendInsertTabAsync(
        string windowTitle,
        string beforeTitle,
        string afterTitle,
        string prev2Title,
        string next2Title,
        bool activate)
    {
        if (_clients.IsEmpty)
        {
            return false;
        }

        long reqId = Interlocked.Increment(ref _requestCounter);
        string json = JsonSerializer.Serialize(new
        {
            type = "insert_tab",
            requestId = reqId,
            windowTitle,
            beforeTitle,
            afterTitle,
            prev2Title,
            next2Title,
            activate
        });

        byte[] payload = Encoding.UTF8.GetBytes(json);
        bool sentAny = false;

        foreach (var kv in _clients)
        {
            var ws = kv.Value;
            if (ws.State != WebSocketState.Open) continue;
            try
            {
                await ws.SendAsync(payload, WebSocketMessageType.Text, true, _cts.Token);
                sentAny = true;
                break; // one active Chrome bridge extension is enough
            }
            catch
            {
                RemoveClient(kv.Key, ws);
            }
        }

        return sentAny;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _listener != null)
        {
            try
            {
                TcpClient tcp = await _listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(tcp, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                await Task.Delay(200, ct);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient tcp, CancellationToken ct)
    {
        using (tcp)
        {
            tcp.NoDelay = true;
            using NetworkStream stream = tcp.GetStream();

            string? secKey = await ReadWebSocketKeyAsync(stream, ct);
            if (string.IsNullOrEmpty(secKey))
            {
                return;
            }

            string acceptKey = ComputeWebSocketAcceptKey(secKey);
            string response =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";

            byte[] respBytes = Encoding.ASCII.GetBytes(response);
            await stream.WriteAsync(respBytes, ct);
            await stream.FlushAsync(ct);

            using WebSocket ws = WebSocket.CreateFromStream(
                stream,
                isServer: true,
                subProtocol: null,
                keepAliveInterval: TimeSpan.FromSeconds(25));

            Guid id = Guid.NewGuid();
            _clients[id] = ws;
            ClientCountChanged?.Invoke(_clients.Count);

            try
            {
                await ReceiveLoopAsync(ws, ct);
            }
            finally
            {
                RemoveClient(id, ws);
            }
        }
    }

    private async Task ReceiveLoopAsync(WebSocket ws, CancellationToken ct)
    {
        byte[] buffer = new byte[4096];
        var sb = new StringBuilder();

        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            WebSocketReceiveResult result;
            try
            {
                result = await ws.ReceiveAsync(buffer, ct);
            }
            catch
            {
                break;
            }

            if (result.MessageType == WebSocketMessageType.Close)
            {
                try
                {
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", ct);
                }
                catch { }
                break;
            }

            if (result.MessageType == WebSocketMessageType.Text)
            {
                sb.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (result.EndOfMessage)
                {
                    string message = sb.ToString();
                    sb.Clear();
                    await ProcessIncomingMessageAsync(ws, message, ct);
                }
            }
        }
    }

    private async Task ProcessIncomingMessageAsync(WebSocket ws, string message, CancellationToken ct)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(message);
            if (!doc.RootElement.TryGetProperty("type", out var typeProp)) return;
            string? msgType = typeProp.GetString();

            if (msgType == "ping")
            {
                byte[] pong = Encoding.UTF8.GetBytes("{\"type\":\"pong\"}");
                if (ws.State == WebSocketState.Open)
                {
                    await ws.SendAsync(pong, WebSocketMessageType.Text, true, ct);
                }
            }
            else if (msgType == "tabs_changed")
            {
                TabsChangedReceived?.Invoke();
            }
        }
        catch
        {
            // ignore malformed messages
        }
    }

    private void RemoveClient(Guid id, WebSocket ws)
    {
        if (_clients.TryRemove(id, out _))
        {
            try { ws.Dispose(); } catch { }
            ClientCountChanged?.Invoke(_clients.Count);
        }
    }

    private static async Task<string?> ReadWebSocketKeyAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        int total = 0;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), timeoutCts.Token);
            if (read <= 0) return null;
            total += read;

            string text = Encoding.ASCII.GetString(buffer, 0, total);
            int headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd >= 0)
            {
                string[] lines = text[..headerEnd].Split("\r\n");
                foreach (string line in lines)
                {
                    if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                    {
                        return line["Sec-WebSocket-Key:".Length..].Trim();
                    }
                }
                return null;
            }
        }

        return null;
    }

    private static string ComputeWebSocketAcceptKey(string secKey)
    {
        byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(secKey + WebSocketGuid));
        return Convert.ToBase64String(hash);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        foreach (var kv in _clients)
        {
            try { kv.Value.Dispose(); } catch { }
        }
        _clients.Clear();
        _cts.Dispose();
    }
}
