using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// As much of Home Assistant's websocket as a connecting client talks to: the login, the
/// integration's version, the token's user (an administrator), and the subscription with
/// the answer given here; with no answer given, the integration's subscription is a
/// command it does not know. Everything the client sends is kept, without its id.
/// It can also stop answering while the connection stays up, and hang up.
/// </summary>
internal sealed class MadeUpHomeAssistant : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<(string Type, string Message)> _received = Channel.CreateUnbounded<(string, string)>();
    private readonly string? _subscribed;
    private readonly Channel<int> _connected = Channel.CreateUnbounded<int>();
    private readonly Task _serving;
    private volatile bool _silent;
    private volatile TcpClient? _current;
    private int _connections;

    public MadeUpHomeAssistant(string? subscribed)
    {
        _subscribed = subscribed;
        _listener.Start();
        Address = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _serving = ServeAsync();
    }

    public string Address { get; }

    /// <summary>From here on it takes in what it is sent and answers nothing, with the connection left up.</summary>
    public void GoSilent() => _silent = true;

    /// <summary>The connection is cut off, with no goodbye on the websocket.</summary>
    public void HangUp() => _current?.Client.Close(timeout: 0);

    /// <summary>Waits until a client has subscribed; gives which one it was (1 is the first). Fails after the time given.</summary>
    public async Task<int> SubscribedAsync(TimeSpan patience)
    {
        using var limit = new CancellationTokenSource(patience);
        return await _connected.Reader.ReadAsync(limit.Token);
    }

    /// <summary>The first message the client sent once it was connected: its type, and the whole of it without the id.</summary>
    public async Task<(string Type, string Message)> AfterConnectingAsync()
    {
        string[] connecting = ["manifest/get", "auth/current_user", "hass_agent/subscribe", "subscribe_events"];
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var received in _received.Reader.ReadAllAsync(patience.Token))
        {
            if (!connecting.Contains(received.Type))
            {
                return received;
            }
        }

        throw new InvalidOperationException("the client hung up before it sent anything of its own");
    }

    /// <summary>
    /// What the client sends from now on, as it comes: the whole of each message without its id.
    /// Ends when the time given is over; messages read here are not given a second time.
    /// </summary>
    public async Task<List<string>> ReceivedForAsync(TimeSpan time, Func<string, bool>? until = null)
    {
        var messages = new List<string>();
        using var limit = new CancellationTokenSource(time);
        try
        {
            await foreach (var received in _received.Reader.ReadAllAsync(limit.Token))
            {
                messages.Add(received.Message);
                if (until?.Invoke(received.Message) == true)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The time is over.
        }

        return messages;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        try
        {
            await _serving;
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException or IOException or WebSocketException)
        {
            // Stopped while it waited for a client or for a message.
        }

        _stop.Dispose();
    }

    private async Task ServeAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            using var connection = await _listener.AcceptTcpClientAsync(_stop.Token);
            _current = connection;
            _connections++;
            try
            {
                await TalkAsync(connection.GetStream());
            }
            catch (Exception ex) when (ex is IOException or WebSocketException or ObjectDisposedException)
            {
                // The client went; the next one may come.
            }
        }
    }

    private async Task TalkAsync(NetworkStream stream)
    {
        var key = await ReadUpgradeKeyAsync(stream);
        var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), _stop.Token);

        using var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true });
        await SendAsync(socket, """{"type":"auth_required"}""");

        var buffer = new byte[64 * 1024];
        while (socket.State == WebSocketState.Open)
        {
            using var text = new MemoryStream();
            WebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer, _stop.Token);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                text.Write(buffer, 0, part.Count);
            }
            while (!part.EndOfMessage);

            using var message = JsonDocument.Parse(text.ToArray());
            var type = message.RootElement.GetProperty("type").GetString()!;
            if (_silent)
            {
                continue;
            }

            if (type == "auth")
            {
                await SendAsync(socket, """{"type":"auth_ok"}""");
                continue;
            }

            var id = message.RootElement.GetProperty("id").GetInt32();
            var withoutId = JsonSerializer.Serialize(message.RootElement.EnumerateObject()
                .Where(property => property.Name != "id")
                .ToDictionary(property => property.Name, property => property.Value));
            _received.Writer.TryWrite((type, withoutId));

            if (type == "ping")
            {
                await SendAsync(socket, $$"""{"id":{{id}},"type":"pong"}""");
                continue;
            }

            if (type == "hass_agent/subscribe" && _subscribed is null)
            {
                await SendAsync(socket, $$"""{"id":{{id}},"type":"result","success":false,"error":{"code":"unknown_command"} }""");
                continue;
            }

            var result = type switch
            {
                "manifest/get" => """{"version":"10.14.1"}""",
                "auth/current_user" => """{"id":"a-user","name":"MY-PC","is_admin":true}""",
                "hass_agent/subscribe" => _subscribed,
                _ => "null"
            };
            await SendAsync(socket, $$"""{"id":{{id}},"type":"result","success":true,"result":{{result}}}""");
            if (type == "hass_agent/subscribe")
            {
                _connected.Writer.TryWrite(_connections);
            }
        }
    }

    private async Task<string> ReadUpgradeKeyAsync(NetworkStream stream)
    {
        var request = new StringBuilder();
        var one = new byte[1];
        while (!request.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(one, _stop.Token) == 0)
            {
                throw new IOException("the client hung up before it asked for a websocket");
            }

            request.Append((char)one[0]);
        }

        return request.ToString()
            .Split("\r\n")
            .First(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
            .Split(':', 2)[1]
            .Trim();
    }

    private Task SendAsync(WebSocket socket, string json) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, endOfMessage: true, _stop.Token);
}
