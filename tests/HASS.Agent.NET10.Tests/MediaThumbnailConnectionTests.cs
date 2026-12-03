using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Mqtt;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// The whole way of a cover over the HA API, against a Home Assistant that is made up here:
/// what the integration answered to the subscription decides how the cover is sent on that
/// connection, and on that connection only.
/// </summary>
public sealed class MediaThumbnailConnectionTests : IDisposable
{
    private const string Serial = "0123456789abcdef0123456789abcdef";
    private const string Named = """{"commands":["hass_agent/media_thumbnail","hass_agent/screenshot"]}""";
    private static readonly byte[] Cover = [1, 2, 3];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hass-agent-cover-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // The log may still be held for a moment; the temp folder is cleaned by Windows.
        }
    }

    [Fact]
    public async Task An_integration_that_named_the_command_gets_the_cover_through_it()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: Named);
        using var log = new FileLog(Path.Combine(_folder, "named.log"));
        using var client = new HaWebSocketService(SettingsFor(homeAssistant), log);

        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await client.PublishMediaThumbnailAsync(Cover, TestContext.Current.CancellationToken);

        Assert.Equal(
            ("hass_agent/media_thumbnail", $$"""{"type":"hass_agent/media_thumbnail","serial_number":"{{Serial}}","thumbnail":"AQID"}"""),
            await homeAssistant.AfterConnectingAsync());
    }

    [Fact]
    public async Task An_integration_that_answered_with_nothing_gets_the_event()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "older.log"));
        using var client = new HaWebSocketService(SettingsFor(homeAssistant), log);

        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await client.PublishMediaThumbnailAsync(Cover, TestContext.Current.CancellationToken);

        var (type, message) = await homeAssistant.AfterConnectingAsync();
        Assert.Equal("hass_agent/fire", type);
        Assert.Contains("\"event_type\":\"hass_agent_media_thumbnail\"", message);
    }

    [Fact]
    public async Task What_one_Home_Assistant_named_is_forgotten_when_connecting_to_another()
    {
        // The address changed in the settings, or the integration is not there any more: the
        // next connection must not go by the last one's answer. This one does not even know
        // the subscription (an integration before 10.9.1), so nothing new is answered.
        await using var newer = new MadeUpHomeAssistant(subscribed: Named);
        await using var older = new MadeUpHomeAssistant(subscribed: null);
        var settings = SettingsFor(newer);
        using var log = new FileLog(Path.Combine(_folder, "moved.log"));
        using var client = new HaWebSocketService(settings, log);

        await client.ConnectAsync(TestContext.Current.CancellationToken);
        settings.HaApiUrl = older.Address;
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await client.PublishMediaThumbnailAsync(Cover, TestContext.Current.CancellationToken);

        Assert.Equal("fire_event", (await older.AfterConnectingAsync()).Type);
    }

    private static CompanionSettings SettingsFor(MadeUpHomeAssistant homeAssistant) =>
        new() { SerialNumber = Serial, HaApiUrl = homeAssistant.Address };

    /// <summary>
    /// As much of Home Assistant's websocket as a connecting client talks to: the login, the
    /// integration's version, the token's user (an administrator), and the subscription with
    /// the answer given here; with no answer given, the integration's subscription is a
    /// command it does not know. Everything the client sends is kept, without its id.
    /// </summary>
    private sealed class MadeUpHomeAssistant : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Channel<(string Type, string Message)> _received = Channel.CreateUnbounded<(string, string)>();
        private readonly string? _subscribed;
        private readonly Task _serving;

        public MadeUpHomeAssistant(string? subscribed)
        {
            _subscribed = subscribed;
            _listener.Start();
            Address = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _serving = ServeAsync();
        }

        public string Address { get; }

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
                try
                {
                    await TalkAsync(connection.GetStream());
                }
                catch (Exception ex) when (ex is IOException or WebSocketException)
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
}
