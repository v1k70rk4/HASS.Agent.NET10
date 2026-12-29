using System.Buffers;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Http;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Media;
using HASS.Agent.Companion.SystemCommands;

namespace HASS.Agent.Companion.Mqtt;

/// <summary>
/// Manages a WebSocket connection to the Home Assistant WebSocket API.
/// Used as a failover transport when MQTT is unavailable.
/// Protocol: <see href="https://developers.home-assistant.io/docs/api/websocket"/>
/// </summary>
internal sealed class HaWebSocketService : IDisposable
{
    public const string IntegrationDomain = "hass_agent";
    public const string MinimumIntegrationVersion = "10.6.7";

    /// <summary>How often Home Assistant is asked whether it is still there.</summary>
    internal TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long connecting may take, from the first packet to the subscription.</summary>
    internal TimeSpan ConnectPatience { get; init; } = TimeSpan.FromSeconds(60);

    // After this many heartbeats in a row with nothing heard, the connection is given up.
    private const int MaxUnansweredHeartbeats = 2;

    // Every message that came in, whatever it was: what tells a live connection from one that
    // is only still open on this side.
    private int _messagesHeard;

    // Why this side gave the connection up, for the log; null when it did not.
    private volatile string? _givenUp;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly CompanionSettings _settings;
    private readonly FileLog _log;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _ws;
    private int _messageId;
    private int? _commandSubscriptionId;

    // The integration's own commands (10.9.1+): hass_agent/fire and hass_agent/subscribe,
    // which a token of a user who is not an administrator may use. Without them, Home
    // Assistant's fire_event and subscribe_events, which take an administrator's token.
    private bool _ownCommands;
    private bool _approvalNoticeLogged;

    // The integration's command for the cover of what plays (10.14.1+).
    internal const string MediaThumbnailCommand = "hass_agent/media_thumbnail";

    // The commands that take a picture, as the integration named them in its answer to the
    // subscription (10.14.1+). An older one names none.
    private static readonly IReadOnlySet<string> NoCommands = new HashSet<string>();
    private IReadOnlySet<string> _integrationCommands = NoCommands;

    // Requests made while the receive loop runs: their result comes in through HandleMessage.
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();

    /// <summary>The Home Assistant user the token belongs to; null when not known.</summary>
    public HaTokenUser? TokenUser { get; private set; }

    /// <summary>The integration offers its own commands (10.9.1+), provisioning among them.</summary>
    public bool HasOwnCommands => _ownCommands;

    // What this connection was made with: after the settings change it may still be the
    // earlier token's (or address's) until it reconnects.
    private string? _connectedUrl;
    private string? _connectedToken;

    /// <summary>Whether this connection is up and was made with this address and token.</summary>
    public bool IsConnectedWith(string url, string token) =>
        IsConnected && _connectedUrl == url && _connectedToken == token;

    /// <summary>Fired when a notification is received from HA via the event bus.</summary>
    public event Action<NotificationPayload>? NotificationReceived;

    /// <summary>Fired when a media command is received from HA via the event bus.</summary>
    public event Action<MediaCommand>? MediaCommandReceived;

    /// <summary>Fired when a button/system command is received from HA via the event bus.</summary>
    /// <summary>
    /// Raised for an incoming button command. The second argument is the role the
    /// integration addressed it to ("app"/"service"), or null when it came from an
    /// older integration that does not target commands.
    /// </summary>
    public event Action<SystemCommandMessage, string?>? ButtonCommandReceived;

    /// <summary>Raised when Home Assistant's update entity asks us to install.</summary>
    public event Action? UpdateInstallRequested;

    /// <summary>
    /// The integration asks for the device data again (10.9.0+): it has just been set up,
    /// and what was sent on connect may have arrived before it listened.
    /// </summary>
    public event Action? AnnounceRequested;
    /// <summary>The tray app asks the service to run the silent install (internal, addressed to the service role).</summary>
    public event Action<string?>? SilentInstallRequested;

    public bool IsConnected => _ws is { State: WebSocketState.Open };

    public HaWebSocketService(CompanionSettings settings, FileLog log)
    {
        _settings = settings;
        _log = log;
    }

    /// <summary>
    /// Connects to the HA WebSocket API, authenticates, and subscribes to command events.
    /// Returns when the connection is ready to use, or fails: no step of it waits for ever for
    /// a Home Assistant that took the connection and then says nothing.
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        patience.CancelAfter(ConnectPatience);
        try
        {
            await ConnectStepsAsync(patience.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Home Assistant did not answer in {ConnectPatience.TotalSeconds:0}s");
        }
    }

    private async Task ConnectStepsAsync(CancellationToken cancellationToken)
    {
        _ws?.Dispose();
        _ws = new ClientWebSocket();
        _givenUp = null;
        _messageId = 0;
        _commandSubscriptionId = null;
        _ownCommands = false;
        _integrationCommands = NoCommands;
        _approvalNoticeLogged = false;
        TokenUser = null;
        _connectedUrl = null;
        _connectedToken = null;

        // The address and token this connection is made with, taken once: the settings may
        // change while it connects, and IsConnectedWith must describe this very socket.
        var url = _settings.HaApiUrl;
        var wsUrl = BuildWebSocketUrl(url);
        _log.Info($"HA WebSocket connecting to {wsUrl}");

        await _ws.ConnectAsync(new Uri(wsUrl), cancellationToken);
        _log.Info("HA WebSocket TCP connected, awaiting auth_required.");

        // Step 1: Read the auth_required message.
        using var authRequired = await ReceiveMessageAsync(cancellationToken);
        var authType = authRequired.RootElement.GetProperty("type").GetString();
        if (authType != "auth_required")
        {
            throw new InvalidOperationException($"Expected auth_required, got: {authType}");
        }

        // Step 2: Send auth message.
        var token = _settings.GetHaApiToken();
        await SendAsync(new { type = "auth", access_token = token }, cancellationToken);

        // Step 3: Read auth result.
        using var authResult = await ReceiveMessageAsync(cancellationToken);
        var resultType = authResult.RootElement.GetProperty("type").GetString();
        if (resultType == "auth_invalid")
        {
            var message = authResult.RootElement.TryGetProperty("message", out var msg) ? msg.GetString() : "unknown";
            throw new InvalidOperationException($"HA WebSocket authentication failed: {message}");
        }

        if (resultType != "auth_ok")
        {
            throw new InvalidOperationException($"Expected auth_ok, got: {resultType}");
        }

        _log.Info("HA WebSocket authenticated.");

        // Step 4: Check the installed HASS.Agent integration version.
        await LogIntegrationVersionCompatibilityAsync(cancellationToken);

        // Step 5: whose token this is (shown on the HA API page). An administrator's token
        // can be swapped for a user of the PC's own, which the integration's commands allow.
        // Known before the subscription: it decides what to try when the integration is not up.
        var userId = await SendWithIdAsync(i => new { id = i, type = "auth/current_user" }, cancellationToken);
        var (ok, _, _, result) = await ReadResultAsync(userId, cancellationToken);
        TokenUser = ok ? HaTokenUser.From(result) : null;

        // Step 6: Subscribe to this PC's commands.
        await SubscribeToCommandEventsAsync(cancellationToken);

        // Only now, with the connection authenticated and its user known, does it answer for
        // this address and token; until then the short check does.
        _connectedUrl = url;
        _connectedToken = token;
    }

    /// <summary>
    /// Asks the integration for a Home Assistant user of this PC's own, not an administrator,
    /// and a token for it (an administrator's token only). Returns the token and the user's name.
    /// </summary>
    public async Task<(string Token, string User)> ProvisionUserAsync(CancellationToken cancellationToken)
    {
        if (!IsConnected || !_ownCommands)
        {
            throw new InvalidOperationException("not connected to a HASS.Agent integration 10.9.1 or newer");
        }

        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        int requestId = 0;
        await SendWithIdAsync(id =>
        {
            requestId = id;
            _pending[id] = completion;
            return new { id, type = "hass_agent/provision", serial_number = _settings.SerialNumber };
        }, cancellationToken);

        try
        {
            var result = await completion.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return ReadProvisioned(result) ?? throw new InvalidOperationException("Home Assistant returned no token");
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    /// <summary>
    /// Main receive loop. Processes incoming messages (event subscriptions, pong responses).
    /// Blocks until the connection closes or cancellation is requested.
    /// </summary>
    public async Task ReceiveLoopAsync(CancellationToken cancellationToken)
    {
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeatTask = HeartbeatLoopAsync(heartbeatCts.Token);

        try
        {
            while (!cancellationToken.IsCancellationRequested && IsConnected)
            {
                JsonDocument message;
                try
                {
                    message = await ReceiveMessageAsync(cancellationToken);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (ex.Message == MessageTooBig)
                    {
                        _log.Warning($"HA WebSocket: {ex.Message}");
                    }
                    else
                    {
                        _log.Info($"HA WebSocket connection lost: {_givenUp ?? ex.Message}");
                    }

                    // With nobody receiving any more it must not pass for a live connection.
                    _ws?.Abort();
                    break;
                }

                Interlocked.Increment(ref _messagesHeard);
                using (message)
                {
                    try
                    {
                        HandleMessage(message);
                    }
                    catch (Exception ex)
                    {
                        _log.Warning($"HA WebSocket message handling error: {ex.Message}");
                    }
                }
            }
        }
        finally
        {
            await heartbeatCts.CancelAsync();
            try
            {
                await heartbeatTask;
            }
            catch (OperationCanceledException)
            {
                // Expected.
            }
        }
    }

    /// <summary>Fires a custom event on the HA event bus via the WebSocket API.</summary>
    public async Task FireEventAsync(string eventType, object eventData, CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            return;
        }

        await SendWithIdAsync(id => EventMessage(id, eventType, eventData, _ownCommands), cancellationToken);
    }

    /// <summary>
    /// The message that puts an event on the bus: through the integration's own command where
    /// it has one, through Home Assistant's fire_event (an administrator's token) where not.
    /// </summary>
    internal static object EventMessage(int id, string eventType, object eventData, bool ownCommands) => new
    {
        id,
        type = ownCommands ? "hass_agent/fire" : "fire_event",
        event_type = eventType,
        event_data = eventData
    };

    /// <summary>The message as it goes out: a value that is null is left out.</summary>
    internal static string ToJson(object message) => JsonSerializer.Serialize(message, JsonOptions);

    /// <summary>Publishes a device discovery payload as a hass_agent_device_update event.</summary>
    public async Task PublishDeviceDiscoveryAsync(object discoveryPayload, CancellationToken cancellationToken)
    {
        await FireEventAsync("hass_agent_device_update", discoveryPayload, cancellationToken);
    }

    /// <summary>
    /// Publishes the system service's own status as a hass_agent_service_update event.
    /// Mirrors the dedicated MQTT service topic: the app and the service each advertise
    /// what they can handle, and the integration merges the two.
    /// </summary>
    public async Task PublishServiceStatusAsync(object statusPayload, CancellationToken cancellationToken)
    {
        await FireEventAsync("hass_agent_service_update", statusPayload, cancellationToken);
    }

    /// <summary>
    /// Publishes the app update state as a hass_agent_update_state event. Over MQTT the
    /// update entity comes from Home Assistant's own discovery, which needs a broker;
    /// on this transport the integration builds it from these events instead.
    /// </summary>
    public async Task PublishUpdateStateAsync(object statePayload, CancellationToken cancellationToken)
    {
        await FireEventAsync("hass_agent_update_state", statePayload, cancellationToken);
    }

    /// <summary>Publishes sensor state data as a hass_agent_sensor_update event.</summary>
    public async Task PublishSensorStateAsync(object sensorPayload, CancellationToken cancellationToken)
    {
        await FireEventAsync("hass_agent_sensor_update", sensorPayload, cancellationToken);
    }

    /// <summary>Publishes media player state as a hass_agent_media_update event.</summary>
    public async Task PublishMediaStateAsync(MediaStateMessage state, CancellationToken cancellationToken)
    {
        await FireEventAsync("hass_agent_media_update", new
        {
            serial_number = _settings.SerialNumber,
            state
        }, cancellationToken);
    }

    /// <summary>Hands the cover of what plays to this PC's media player; none takes the cover off.</summary>
    public async Task PublishMediaThumbnailAsync(byte[]? thumbnail, CancellationToken cancellationToken)
    {
        if (!IsConnected)
        {
            return;
        }

        await SendWithIdAsync(
            id => MediaThumbnailMessage(id, _settings.SerialNumber, thumbnail, _integrationCommands, _ownCommands),
            cancellationToken);
    }

    /// <summary>
    /// The message that carries a cover, in base64. Through the integration's command for it
    /// when the integration named one (10.14.1+): as an event on the bus, Home Assistant's
    /// recorder takes the cover for something to store, warns in the log about each one over
    /// 32 KB, which most are, and keeps the smaller ones in its database. An older
    /// integration only knows the event.
    /// </summary>
    internal static object MediaThumbnailMessage(
        int id, string serialNumber, byte[]? thumbnail, IReadOnlySet<string> integrationCommands, bool ownCommands)
    {
        var base64 = thumbnail is { Length: > 0 } ? Convert.ToBase64String(thumbnail) : null;
        if (integrationCommands.Contains(MediaThumbnailCommand))
        {
            return new { id, type = MediaThumbnailCommand, serial_number = serialNumber, thumbnail = base64 };
        }

        return EventMessage(
            id, "hass_agent_media_thumbnail", new { serial_number = serialNumber, thumbnail = base64 }, ownCommands);
    }

    /// <summary>
    /// The commands the integration named in its answer to the subscription. One before
    /// 10.14.1 answers with nothing, and has none of them.
    /// </summary>
    internal static IReadOnlySet<string> CommandsOf(JsonElement? subscribed)
    {
        if (subscribed is not { ValueKind: JsonValueKind.Object } answer
            || !answer.TryGetProperty("commands", out var commands)
            || commands.ValueKind != JsonValueKind.Array)
        {
            return NoCommands;
        }

        return commands.EnumerateArray()
            .Where(command => command.ValueKind == JsonValueKind.String)
            .Select(command => command.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Hands a screenshot to this PC's image entity (integration 10.13.1+). Through a command
    /// of the integration and not as an event: on the bus, everything that listens to all
    /// events would be given the picture. False when it was not sent.
    /// </summary>
    public async Task<bool> PublishScreenshotAsync(byte[] jpeg, CancellationToken cancellationToken)
    {
        if (!IsConnected || !_ownCommands)
        {
            return false;
        }

        await SendWithIdAsync(id => new
        {
            id,
            type = "hass_agent/screenshot",
            serial_number = _settings.SerialNumber,
            image = Convert.ToBase64String(jpeg)
        }, cancellationToken);
        return true;
    }

    /// <summary>Publishes a notification action response.</summary>
    public async Task PublishNotificationActionAsync(
        string action,
        IReadOnlyDictionary<string, string>? input,
        CancellationToken cancellationToken)
    {
        await FireEventAsync("hass_agent_notification_action", new
        {
            serial_number = _settings.SerialNumber,
            action,
            input,
            created_at = DateTimeOffset.UtcNow
        }, cancellationToken);
    }

    /// <summary>A registered hotkey was pressed.</summary>
    public async Task PublishHotkeyAsync(HotkeyDefinition hotkey, CancellationToken cancellationToken)
    {
        await FireEventAsync("hass_agent_hotkey", new
        {
            serial_number = _settings.SerialNumber,
            id = hotkey.Id,
            hotkey = hotkey.Name,
            keys = hotkey.Keys,
            created_at = DateTimeOffset.UtcNow
        }, cancellationToken);
    }

    /// <summary>Asks the integration to create a Home Assistant persistent notification.</summary>
    public async Task PublishPersistentNotificationAsync(string title, string message, CancellationToken cancellationToken)
    {
        await FireEventAsync("hass_agent_persistent_notification", new
        {
            serial_number = _settings.SerialNumber,
            title,
            message
        }, cancellationToken);
    }

    /// <summary>Reports device availability (online/offline) over the WebSocket transport.</summary>
    public async Task PublishAvailabilityAsync(bool online, CancellationToken cancellationToken)
    {
        await FireEventAsync("hass_agent_availability", new
        {
            serial_number = _settings.SerialNumber,
            online
        }, cancellationToken);
    }

    /// <summary>
    /// Tests the connection by connecting, reading the HA and integration versions, and disconnecting.
    /// Returns version details on success, or throws on connection/auth failure.
    /// </summary>
    public async Task<HaConnectionTestResult> TestConnectionAsync(string url, string token, CancellationToken cancellationToken)
    {
        using var ws = new ClientWebSocket();
        var wsUrl = BuildWebSocketUrl(url);
        var messageId = 0;

        await ws.ConnectAsync(new Uri(wsUrl), cancellationToken);

        using var authRequired = await ReceiveMessageAsync(ws, cancellationToken);
        var haVersion = authRequired.RootElement.TryGetProperty("ha_version", out var ver) ? ver.GetString() : null;

        await SendAsync(ws, new { type = "auth", access_token = token }, cancellationToken);

        using var authResult = await ReceiveMessageAsync(ws, cancellationToken);
        var resultType = authResult.RootElement.GetProperty("type").GetString();
        if (resultType == "auth_invalid")
        {
            var msg = authResult.RootElement.TryGetProperty("message", out var m) ? m.GetString() : "unknown";
            throw new InvalidOperationException(msg ?? "Authentication failed");
        }

        if (resultType != "auth_ok")
        {
            throw new InvalidOperationException($"Unexpected response: {resultType}");
        }

        var integration = await TryGetIntegrationVersionAsync(ws, NextTestId(ref messageId), cancellationToken);
        var tokenUser = await TryGetCurrentUserAsync(ws, NextTestId(ref messageId), cancellationToken);

        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "test", cancellationToken);
        return new HaConnectionTestResult(
            haVersion ?? "unknown",
            integration.Version,
            integration.Error,
            tokenUser);
    }

    /// <summary>
    /// Whose a token is, and whether the integration has its own commands, over a short
    /// connection of its own: for a PC on MQTT, whose HA API connection only comes up when
    /// MQTT fails.
    /// </summary>
    public static async Task<(HaTokenUser? User, bool CanProvision)> ProbeTokenAsync(
        string url, string token, string serialNumber, CancellationToken cancellationToken)
    {
        using var ws = await OpenAuthenticatedAsync(url, token, cancellationToken);
        var messageId = 0;
        var user = await TryGetCurrentUserAsync(ws, NextTestId(ref messageId), cancellationToken);
        var subscribeId = NextTestId(ref messageId);
        var (ownCommands, _, _) = await RequestAsync(
            ws, subscribeId, new { id = subscribeId, type = "hass_agent/subscribe", serial_number = serialNumber }, cancellationToken);
        await CloseQuietlyAsync(ws, cancellationToken);
        return (user, ownCommands);
    }

    /// <summary>
    /// Asks the integration for a Home Assistant user of the PC's own over a short connection
    /// of its own (an administrator's token only), for a PC whose HA API connection is not up.
    /// </summary>
    public static async Task<(string Token, string User)> ProvisionOnceAsync(
        string url, string token, string serialNumber, CancellationToken cancellationToken)
    {
        using var ws = await OpenAuthenticatedAsync(url, token, cancellationToken);
        var (ok, result, error) = await RequestAsync(
            ws, 1, new { id = 1, type = "hass_agent/provision", serial_number = serialNumber }, cancellationToken);
        await CloseQuietlyAsync(ws, cancellationToken);
        return (ok ? ReadProvisioned(result) : null)
            ?? throw new InvalidOperationException(error ?? "Home Assistant returned no token");
    }

    /// <summary>The token and the user's name out of hass_agent/provision's result; null when there is no token.</summary>
    internal static (string Token, string User)? ReadProvisioned(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } answer
            || !answer.TryGetProperty("access_token", out var token)
            || token.ValueKind != JsonValueKind.String
            || token.GetString() is not { Length: > 0 } value)
        {
            return null;
        }

        var user = answer.TryGetProperty("user", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
        return (value, user ?? string.Empty);
    }

    private static async Task<ClientWebSocket> OpenAuthenticatedAsync(string url, string token, CancellationToken cancellationToken)
    {
        var ws = new ClientWebSocket();
        try
        {
            await ws.ConnectAsync(new Uri(BuildWebSocketUrl(url)), cancellationToken);
            using (await ReceiveMessageAsync(ws, cancellationToken))
            {
                // auth_required
            }

            await SendAsync(ws, new { type = "auth", access_token = token }, cancellationToken);
            using var authResult = await ReceiveMessageAsync(ws, cancellationToken);
            if (authResult.RootElement.GetProperty("type").GetString() != "auth_ok")
            {
                throw new InvalidOperationException("Home Assistant did not accept the token");
            }

            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    /// <summary>One request and its result, on a connection nothing else reads.</summary>
    private static async Task<(bool Ok, JsonElement? Result, string? Error)> RequestAsync(
        ClientWebSocket ws, int id, object message, CancellationToken cancellationToken)
    {
        await SendAsync(ws, message, cancellationToken);
        while (!cancellationToken.IsCancellationRequested)
        {
            using var reply = await ReceiveMessageAsync(ws, cancellationToken);
            if (!reply.RootElement.TryGetProperty("type", out var type) || type.GetString() != "result"
                || !reply.RootElement.TryGetProperty("id", out var idElement) || idElement.GetInt32() != id)
            {
                continue;
            }

            if (reply.RootElement.TryGetProperty("success", out var success) && success.GetBoolean())
            {
                return (true, reply.RootElement.TryGetProperty("result", out var result) ? result.Clone() : null, null);
            }

            return (false, null, reply.RootElement.TryGetProperty("error", out var error)
                && error.TryGetProperty("message", out var text) ? text.GetString() : "refused");
        }

        throw new OperationCanceledException(cancellationToken);
    }

    private static async Task CloseQuietlyAsync(ClientWebSocket ws, CancellationToken cancellationToken)
    {
        try
        {
            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Closing a connection that is done with anyway.
        }
    }

    private static async Task<HaTokenUser?> TryGetCurrentUserAsync(ClientWebSocket ws, int id, CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(ws, new { id, type = "auth/current_user" }, cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                using var message = await ReceiveMessageAsync(ws, cancellationToken);
                if (message.RootElement.TryGetProperty("type", out var type) && type.GetString() == "result"
                    && message.RootElement.TryGetProperty("id", out var idElement) && idElement.GetInt32() == id)
                {
                    return message.RootElement.TryGetProperty("success", out var success) && success.GetBoolean()
                        && message.RootElement.TryGetProperty("result", out var result)
                            ? HaTokenUser.From(result)
                            : null;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Only for the page; the test itself went through.
        }

        return null;
    }

    public static bool IsIntegrationVersionSupported(string? version)
    {
        return TryParseVersion(version, out var installed) &&
            TryParseVersion(MinimumIntegrationVersion, out var minimum) &&
            installed >= minimum;
    }

    public async Task DisconnectAsync()
    {
        if (_ws is { State: WebSocketState.Open })
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "closing", cts.Token);
            }
            catch
            {
                // Best effort close.
            }
        }

        _ws?.Dispose();
        _ws = null;
    }

    public void Dispose()
    {
        _ws?.Dispose();
        _sendLock.Dispose();
    }

    // ───── Private helpers ─────

    private string BuildWebSocketUrl()
    {
        return BuildWebSocketUrl(_settings.HaApiUrl);
    }

    internal static string BuildWebSocketUrl(string url)
    {
        url = url.Trim().TrimEnd('/');
        if (url.Length > 0 && !url.Contains("://", StringComparison.Ordinal))
        {
            // No scheme: plain only inside the home network (see CompanionSettings.IsLocalAddress).
            url = (CompanionSettings.IsLocalAddress(url) ? "ws://" : "wss://") + url;
        }

        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = "wss://" + url["https://".Length..];
        }
        else if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            url = "ws://" + url["http://".Length..];
        }
        else if (!url.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
                 !url.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            url = "ws://" + url;
        }

        if (!url.EndsWith("/api/websocket", StringComparison.OrdinalIgnoreCase))
        {
            url += "/api/websocket";
        }

        return url;
    }

    private async Task SubscribeToCommandEventsAsync(CancellationToken cancellationToken)
    {
        // The integration's own subscription first: it only carries this PC's commands, and
        // works with a token of a user who is not an administrator.
        var ownId = await SendWithIdAsync(id => new
        {
            id,
            type = "hass_agent/subscribe",
            serial_number = _settings.SerialNumber
        }, cancellationToken);
        var (ok, code, message, subscribed) = await ReadResultAsync(ownId, cancellationToken);
        if (ok)
        {
            _commandSubscriptionId = ownId;
            _ownCommands = true;
            _integrationCommands = CommandsOf(subscribed);
            _log.Info("HA WebSocket subscribed to this PC's commands (the token's user need not be an administrator).");
            return;
        }

        if (code != "unknown_command")
        {
            throw new InvalidOperationException($"HA WebSocket hass_agent/subscribe failed: {code} {message}");
        }

        if (!FallsBackToSubscribeEvents(TokenUser))
        {
            // Home Assistant is still starting (right after its restart the PC is in before the
            // integration is loaded), or the integration is not set up. Nothing to try meanwhile:
            // subscribe_events needs an administrator, and asking would only put an error in Home
            // Assistant's log. The next attempt gets in once the integration is up.
            throw new InvalidOperationException(
                "HA WebSocket: the HASS.Agent integration is not loaded yet, so this PC's commands cannot be subscribed to; " +
                "trying again in a moment.");
        }

        // An integration older than 10.9.1, or one that is not set up yet.
        var subscriptionId = await SendWithIdAsync(id => new
        {
            id,
            type = "subscribe_events",
            event_type = "hass_agent_command"
        }, cancellationToken);
        _commandSubscriptionId = subscriptionId;

        (ok, code, message, _) = await ReadResultAsync(subscriptionId, cancellationToken);
        if (!ok)
        {
            throw new InvalidOperationException(code == "unauthorized"
                ? "HA WebSocket: Home Assistant refused the subscription. Either Home Assistant is still starting and " +
                  "the HASS.Agent integration is not loaded yet (a later attempt gets in once it has), or the token's user is not " +
                  "an administrator, which needs the integration 10.9.1 or newer, set up with at least one device; " +
                  "or add this PC with the integration's \"HA API\" option, which waits for it."
                : $"HA WebSocket subscribe_events failed: {code} {message}");
        }

        _log.Info("HA WebSocket subscribed to hass_agent_command events.");
    }

    /// <summary>
    /// Whether Home Assistant's own subscribe_events is worth a try when the integration's
    /// subscription is not there: only with an administrator's token (an integration older than
    /// 10.9.1 is only ever used with one), or a token whose user could not be asked. A user who is
    /// not an administrator is only ever set up with the newer integration, so the integration is
    /// simply not up yet, and the request would be refused and logged as an error over there.
    /// </summary>
    internal static bool FallsBackToSubscribeEvents(HaTokenUser? tokenUser) => tokenUser is not { IsAdmin: false };

    /// <summary>The result of one command: success with its result, or the error code and message Home Assistant gave.</summary>
    private async Task<(bool Success, string? Code, string? Message, JsonElement? Result)> ReadResultAsync(int id, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            using var message = await ReceiveMessageAsync(cancellationToken);
            if (!message.RootElement.TryGetProperty("type", out var typeElement) ||
                typeElement.GetString() != "result" ||
                !message.RootElement.TryGetProperty("id", out var idElement) ||
                idElement.GetInt32() != id)
            {
                HandleMessage(message);
                continue;
            }

            if (message.RootElement.TryGetProperty("success", out var successElement) && successElement.GetBoolean())
            {
                return (true, null, null,
                    message.RootElement.TryGetProperty("result", out var resultElement) ? resultElement.Clone() : null);
            }

            string? code = null, text = null;
            if (message.RootElement.TryGetProperty("error", out var error))
            {
                code = error.TryGetProperty("code", out var codeElement) ? codeElement.GetString() : null;
                text = error.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;
            }

            return (false, code, text, null);
        }

        throw new OperationCanceledException(cancellationToken);
    }

    private async Task LogIntegrationVersionCompatibilityAsync(CancellationToken cancellationToken)
    {
        try
        {
            var ws = _ws ?? throw new InvalidOperationException("WebSocket is not connected.");
            var integration = await TryGetIntegrationVersionAsync(ws, NextId(), cancellationToken);
            if (!string.IsNullOrWhiteSpace(integration.Error))
            {
                _log.Warning($"Unable to check HASS.Agent integration version: {integration.Error}");
                return;
            }

            if (string.IsNullOrWhiteSpace(integration.Version))
            {
                _log.Warning($"HASS.Agent integration '{IntegrationDomain}' was not found in Home Assistant. Required version: {MinimumIntegrationVersion}+.");
                return;
            }

            if (!IsIntegrationVersionSupported(integration.Version))
            {
                _log.Warning($"HASS.Agent integration version {integration.Version} is older than required {MinimumIntegrationVersion}. Please update the Home Assistant integration.");
                return;
            }

            _log.Info($"HASS.Agent integration version OK: {integration.Version}.");
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to check HASS.Agent integration version: {ex.Message}");
        }
    }

    private static async Task<HaIntegrationVersionInfo> TryGetIntegrationVersionAsync(ClientWebSocket ws, int id, CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(ws, new
            {
                id,
                type = "manifest/get",
                integration = IntegrationDomain
            }, cancellationToken);

            while (!cancellationToken.IsCancellationRequested)
            {
                using var message = await ReceiveMessageAsync(ws, cancellationToken);
                if (!message.RootElement.TryGetProperty("type", out var typeElement) ||
                    typeElement.GetString() != "result")
                {
                    continue;
                }

                if (!message.RootElement.TryGetProperty("id", out var idElement) ||
                    idElement.GetInt32() != id)
                {
                    continue;
                }

                var success = message.RootElement.TryGetProperty("success", out var successElement) &&
                    successElement.GetBoolean();
                if (!success)
                {
                    if (message.RootElement.TryGetProperty("error", out var errorElement) &&
                        errorElement.TryGetProperty("code", out var codeElement) &&
                        codeElement.GetString() == "not_found")
                    {
                        return new HaIntegrationVersionInfo(null, null);
                    }

                    return new HaIntegrationVersionInfo(
                        null,
                        message.RootElement.TryGetProperty("error", out var error)
                            ? error.ToString()
                            : "unknown error");
                }

                if (!message.RootElement.TryGetProperty("result", out var resultElement))
                {
                    return new HaIntegrationVersionInfo(null, "manifest response has no result");
                }

                var version = resultElement.TryGetProperty("version", out var versionElement)
                    ? versionElement.GetString()
                    : null;
                return new HaIntegrationVersionInfo(version, null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new HaIntegrationVersionInfo(null, ex.Message);
        }

        return new HaIntegrationVersionInfo(null, "cancelled");
    }

    private void HandleMessage(JsonDocument message)
    {
        if (!message.RootElement.TryGetProperty("type", out var typeElement))
        {
            return;
        }

        var type = typeElement.GetString();

        if (type == "event" && message.RootElement.TryGetProperty("event", out var eventElement))
        {
            HandleEvent(eventElement);
            return;
        }

        if (type == "pong")
        {
            // Heartbeat response — connection is alive.
            return;
        }

        if (type == "result"
            && message.RootElement.TryGetProperty("id", out var resultId)
            && _pending.TryRemove(resultId.GetInt32(), out var waiting))
        {
            // The answer to a request made while the loop runs (ProvisionUserAsync).
            if (message.RootElement.TryGetProperty("success", out var answered) && answered.GetBoolean())
            {
                waiting.TrySetResult(message.RootElement.TryGetProperty("result", out var answer) ? answer.Clone() : default);
            }
            else
            {
                var reason = message.RootElement.TryGetProperty("error", out var failure) && failure.TryGetProperty("message", out var text)
                    ? text.GetString()
                    : "refused";
                waiting.TrySetException(new InvalidOperationException(reason));
            }

            return;
        }

        if (type == "result")
        {
            // fire_event / subscribe_events result — check for errors.
            if (message.RootElement.TryGetProperty("success", out var success) && !success.GetBoolean())
            {
                var unauthorized = message.RootElement.TryGetProperty("error", out var err)
                    && err.TryGetProperty("code", out var code) && code.GetString() == "unauthorized";
                if (_ownCommands && unauthorized)
                {
                    // Every message is refused until an administrator approves this PC for the
                    // token's user; one line per connection says so.
                    if (!_approvalNoticeLogged)
                    {
                        _approvalNoticeLogged = true;
                        _log.Warning("Home Assistant has not approved this PC for the token's user yet. An administrator " +
                            "confirms it in Home Assistant under Settings > Devices & services (Discovered).");
                    }

                    return;
                }

                _log.Warning($"HA WebSocket command error: {(message.RootElement.TryGetProperty("error", out var error) ? error.ToString() : "unknown")}");
            }
        }
    }

    internal void HandleEvent(JsonElement eventElement)
    {
        if (!eventElement.TryGetProperty("data", out var data))
        {
            return;
        }

        // Filter: only process commands addressed to this installation.
        if (!data.TryGetProperty("serial_number", out var serialNumber) ||
            !string.Equals(serialNumber.GetString(), _settings.SerialNumber, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!data.TryGetProperty("command_type", out var commandTypeElement))
        {
            return;
        }

        var commandType = commandTypeElement.GetString();

        try
        {
            switch (commandType)
            {
                case "notification":
                    if (data.TryGetProperty("payload", out var notifPayload))
                    {
                        var notification = JsonSerializer.Deserialize<NotificationPayload>(notifPayload.GetRawText(), JsonOptions);
                        if (notification is not null && !string.IsNullOrWhiteSpace(notification.Message))
                        {
                            NotificationReceived?.Invoke(notification);
                        }
                    }
                    break;

                case "media_command":
                    if (data.TryGetProperty("payload", out var mediaPayload))
                    {
                        var command = JsonSerializer.Deserialize<MediaCommand>(mediaPayload.GetRawText(), JsonOptions);
                        if (command is not null)
                        {
                            MediaCommandReceived?.Invoke(command);
                        }
                    }
                    break;

                case "button_command":
                    if (data.TryGetProperty("payload", out var btnPayload))
                    {
                        var command = JsonSerializer.Deserialize<SystemCommandMessage>(btnPayload.GetRawText(), JsonOptions);
                        if (command is not null)
                        {
                            var target = data.TryGetProperty("target", out var targetElement)
                                ? targetElement.GetString()
                                : null;
                            ButtonCommandReceived?.Invoke(command, target);
                        }
                    }
                    break;

                case "update_install":
                    UpdateInstallRequested?.Invoke();
                    break;

                case "announce":
                    AnnounceRequested?.Invoke();
                    break;

                case "install_update":
                    // Fired by the tray app itself when the broker is not there to carry the
                    // service command; every instance sees it, so it names the role it means.
                    SilentInstallRequested?.Invoke(
                        data.TryGetProperty("target", out var installTarget) ? installTarget.GetString() : null);
                    break;

                default:
                    _log.Warning($"HA WebSocket unknown command type: {commandType}");
                    break;
            }
        }
        catch (JsonException ex)
        {
            _log.Warning($"HA WebSocket malformed command payload ({commandType}): {ex.Message}");
        }
    }

    /// <summary>
    /// Asks Home Assistant regularly whether it is still there, and gives the connection up when
    /// nothing comes back. The socket alone does not tell: after a sleep, or behind a proxy, it
    /// can stay open on this side with nobody at the other end, and what is sent is taken in
    /// without an error. Giving it up ends the receive loop, and with it the connection.
    /// </summary>
    private async Task HeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        var heard = Volatile.Read(ref _messagesHeard);
        var unanswered = 0;
        var asked = false;
        while (!cancellationToken.IsCancellationRequested && IsConnected)
        {
            await Task.Delay(HeartbeatInterval, cancellationToken);

            if (!IsConnected)
            {
                break;
            }

            var heardNow = Volatile.Read(ref _messagesHeard);
            unanswered = asked && heardNow == heard ? unanswered + 1 : 0;
            heard = heardNow;
            if (unanswered >= MaxUnansweredHeartbeats)
            {
                GiveUp($"Home Assistant did not answer {unanswered} heartbeats in a row");
                break;
            }

            try
            {
                // Not without a limit: with nobody at the other end a send can wait for ever,
                // this one or the one before it that holds the lock. It counts as asked.
                asked = true;
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                patience.CancelAfter(HeartbeatInterval);
                await SendWithIdAsync(id => new { id, type = "ping" }, patience.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _log.Debug("HA WebSocket heartbeat could not be sent in time.");
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                GiveUp($"the heartbeat could not be sent ({ex.Message})");
                break;
            }
        }
    }

    /// <summary>
    /// Ends this connection for the reason given: the receive loop stops, and whoever runs the
    /// connection makes a new one. Also for a caller whose message could not be sent in time
    /// and must not be lost: a new connection starts with what is true then.
    /// </summary>
    internal void GiveUp(string reason)
    {
        _givenUp = reason;
        _ws?.Abort();
    }

    /// <summary>
    /// For tests: holds every send back until the returned task source is completed, as a send
    /// that hangs on the socket holds back the ones after it.
    /// </summary>
    internal async Task<TaskCompletionSource> HoldSendsAsync()
    {
        await _sendLock.WaitAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = release.Task.ContinueWith(_ => _sendLock.Release(), TaskScheduler.Default);
        return release;
    }

    private int NextId() => Interlocked.Increment(ref _messageId);

    private static int NextTestId(ref int messageId) => Interlocked.Increment(ref messageId);

    private static bool TryParseVersion(string? value, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var normalized = value.Trim().TrimStart('v', 'V');
        var suffixIndex = normalized.IndexOfAny(new[] { '-', '+' });
        if (suffixIndex >= 0)
        {
            normalized = normalized[..suffixIndex];
        }

        if (!Version.TryParse(normalized, out var parsed))
        {
            return false;
        }

        version = parsed;
        return true;
    }

    /// <summary>Sends a message that carries no id (the authentication).</summary>
    private async Task SendAsync(object payload, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            if (_ws is null)
            {
                throw new InvalidOperationException("WebSocket is not connected.");
            }

            await SendAsync(_ws, payload, cancellationToken);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    /// <summary>
    /// Sends a message that carries an id, and returns the id. Home Assistant insists on
    /// ids that grow from one message to the next, so the id is taken under the same lock
    /// that orders the sends: taken before it, two senders could pass each other, and the
    /// one with the lower id was refused ("id_reuse") and its message lost.
    /// </summary>
    private async Task<int> SendWithIdAsync(Func<int, object> build, CancellationToken cancellationToken)
    {
        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            if (_ws is null)
            {
                throw new InvalidOperationException("WebSocket is not connected.");
            }

            var id = NextId();
            await SendAsync(_ws, build(id), cancellationToken);
            return id;
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private static async Task SendAsync(ClientWebSocket ws, object payload, CancellationToken cancellationToken)
    {
        var json = ToJson(payload);
        var bytes = Encoding.UTF8.GetBytes(json);
        await ws.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
    }

    private Task<JsonDocument> ReceiveMessageAsync(CancellationToken cancellationToken)
    {
        if (_ws is null)
        {
            throw new InvalidOperationException("WebSocket is not connected.");
        }

        return ReceiveMessageAsync(_ws, cancellationToken);
    }

    /// <summary>
    /// The most one message from the server may be, the same as over MQTT. Home Assistant's own
    /// messages are a few kilobytes; whatever answers at the address is not trusted to keep
    /// sending until the memory runs out.
    /// </summary>
    internal const int MaxIncomingMessage = MqttCompanionService.MaxIncomingPayload;

    internal static async Task<JsonDocument> ReceiveMessageAsync(WebSocket ws, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            using var ms = new MemoryStream();
            WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    throw new WebSocketException("Server closed the connection.");
                }

                // Checked fragment by fragment: the size of a message is only known at its end.
                if (ms.Length + result.Count > MaxIncomingMessage)
                {
                    await CloseTooBigAsync(ws);
                    throw new WebSocketException(WebSocketError.Faulted, MessageTooBig);
                }

                ms.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            ms.Position = 0;
            return await JsonDocument.ParseAsync(ms, cancellationToken: cancellationToken);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Tells the server why, when it still listens; the connection is dropped either way.
    private static async Task CloseTooBigAsync(WebSocket ws)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await ws.CloseOutputAsync(WebSocketCloseStatus.MessageTooBig, "message too big", timeout.Token);
        }
        catch (Exception)
        {
            // The connection is being dropped anyway.
        }
    }

    internal const string MessageTooBig = "a message from the server is larger than 1 MiB; the connection was closed.";
}

/// <summary>The Home Assistant user a token belongs to.</summary>
internal sealed record HaTokenUser(string Name, bool IsAdmin)
{
    public static HaTokenUser? From(JsonElement? result) =>
        result is { ValueKind: JsonValueKind.Object } user
            ? new HaTokenUser(
                user.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
                user.TryGetProperty("is_admin", out var admin) && admin.ValueKind == JsonValueKind.True)
            : null;
}

internal sealed record HaConnectionTestResult(
    string HomeAssistantVersion,
    string? IntegrationVersion,
    string? IntegrationVersionError,
    HaTokenUser? TokenUser = null);

internal sealed record HaIntegrationVersionInfo(string? Version, string? Error);
