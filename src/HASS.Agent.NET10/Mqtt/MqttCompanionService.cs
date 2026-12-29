using System.Buffers;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Http;
using HASS.Agent.Companion.Localization;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.SystemService;
using HASS.Agent.Companion.Media;
using HASS.Agent.Companion.SystemCommands;
using HASS.Agent.Companion.SystemStatus;
using HASS.Agent.Companion.Runtime;
using HASS.Agent.Companion.Security;
using MQTTnet;
using MQTTnet.Protocol;

namespace HASS.Agent.Companion.Mqtt;

internal sealed class MqttCompanionService : IDisposable
{
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromHours(6);

    // A failed check is tried again after a minute, a few times: right after boot the service
    // asks before the network can resolve names, and six hours is long to wait for a retry.
    private static readonly TimeSpan UpdateRetryInterval = TimeSpan.FromMinutes(1);
    private const int MaxUpdateRetries = 3;
    private int _updateRetries;

    // The connect handler publishes the update state on every (re)connect. The unauthenticated
    // GitHub API allows only 60 requests/hour per IP, so with frequent reconnects (and several
    // devices behind one IP) that hits a 403 rate limit. Reuse a cached result within this
    // window and only actually query GitHub once it has elapsed.
    private static readonly TimeSpan UpdateCheckThrottle = TimeSpan.FromHours(1);
    private DateTimeOffset _lastUpdateCheck = DateTimeOffset.MinValue;
    private AppUpdateState? _lastUpdateState;

    // A picture (a media thumbnail, a screenshot) is the one payload that can outgrow a
    // broker's packet limit; nothing else the agent publishes comes anywhere near. The broker's
    // own limit (MQTT 5 CONNACK) wins when it is lower, minus room for the topic and the
    // packet header.
    private const int MaxThumbnailBytes = 512 * 1024;

    // What the integration tells the agent about itself, as a retained message on
    // hass.agent/integration/{id}. Integration 10.7.3+ builds the update entity itself
    // on MQTT too; an older one says nothing, and then the agent's own MQTT discovery
    // provides the entity, as it always has.
    private static readonly TimeSpan IntegrationInfoWait = TimeSpan.FromSeconds(3);
    private volatile bool _integrationOwnsUpdateEntity;
    private TaskCompletionSource<bool> _integrationInfoReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _discoveryPublished;
    private const int ThumbnailPacketOverhead = 256;
    private uint? _brokerMaximumPacketSize;
    private bool _lastUpdateBeta;
    // The proxy the last check went through: a new one is tried at once, not after the hour.
    private UpdateProxyFields? _lastUpdateProxy;
    // The four above change together under this lock. A result is taken only from a check that
    // started after the one whose result is kept: an older check that ends last replaces nothing.
    private readonly object _updateResultGate = new();
    private long _acceptedCheckStart = long.MinValue;

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly CompanionSettings _settings;
    private readonly INotificationSink _notificationSink;
    private readonly Queue<string> _recentPublishes = new();
    private OutgoingPacketCheck? _packetCheck;
    private readonly MediaSessionService? _mediaSessionService;
    private readonly SystemMetricsService? _systemMetricsService;
    private readonly SystemCommandService _systemCommandService;
    private readonly CompanionRuntimeRole _role;
    private readonly FileLog _log;
    private readonly MqttClientFactory _factory = new();
    private IMqttClient? _client;
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private readonly SemaphoreSlim _restartLock = new(1, 1);
    private HaWebSocketService? _haWs;

    /// <summary>The HA API connection of this runtime, for the tests that hold its sends back.</summary>
    internal HaWebSocketService? HaApi => _haWs;
    private bool _isOnWebSocket;
    private string? _pendingUpdateCompletedFrom;
    private int _updateInstallInProgress;
    private volatile bool _forceReconnect;
    // Consecutive MQTT sessions that died within seconds of connecting: the reconnect
    // backs off instead of hammering a broker that keeps dropping us.
    private int _shortLivedConnections;

    internal static int ShortLivedAfter(TimeSpan lifetime, int shortLivedBefore) =>
        lifetime < TimeSpan.FromSeconds(30) ? shortLivedBefore + 1 : 0;

    internal static int ReconnectSeconds(int shortLived) => Math.Min(60, 5 << Math.Min(shortLived, 4));

    /// <summary>
    /// One lost session that had lived is what a PC waking from sleep or a broker restart looks
    /// like, and the reconnect follows in seconds; a reconnect that fails warns on its own. A
    /// session that died right after connecting is the trouble worth a warning.
    /// </summary>
    internal static bool LossIsWorthAWarning(int shortLived) => shortLived > 0;

    // Event-driven ("push") sensor updates: interactive state sources (monitor power,
    // session lock, AC/battery) signal here so the sensor loop publishes immediately
    // instead of waiting for the next poll. Debounced to coalesce rapid changes.
    // A publish must never block forever: when the monitor powers off, Wi-Fi power
    // save can leave the TCP connection half-open and the socket write hangs. Cap it
    // and drop the connection so the run loop reconnects.
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(10);

    // Nor may the end of a connection: the next one is made only after its parts have stopped,
    // and one that is stuck (in a call into Windows after a sleep) would hold that up for good.
    private static readonly TimeSpan PartPatience = TimeSpan.FromSeconds(10);

    /// <summary>The largest MQTT message the app takes in: 1 MB.</summary>
    internal const int MaxIncomingPayload = 1024 * 1024;
    private static readonly TimeSpan PushDebounce = TimeSpan.FromMilliseconds(600);
    private static readonly IReadOnlySet<SensorPollingProfile> PushProfiles =
        new HashSet<SensorPollingProfile> { SensorPollingProfile.Fast, SensorPollingProfile.Normal };
    private readonly SemaphoreSlim _pushSignal = new(0, 1);
    // Serializes publishes so the push extra-publish never races the media/sensor
    // publish on the shared MQTT client (a likely cause of the dimmed-state freeze).
    private readonly SemaphoreSlim _publishLock = new(1, 1);
    // One update check and send at a time: each in its turn decides, with the settings saved
    // then, whether the kept result will do or a check is due, so of two the later one sends
    // the newer result, and no two checks ask GitHub at once.
    private readonly SemaphoreSlim _updatePublishLock = new(1, 1);
    private readonly object _pushDebounceLock = new();
    private System.Threading.Timer? _pushDebounceTimer;

    // Connection state tracking — when only capabilities/sensors change,
    // we refresh discovery without restarting the whole MQTT connection.
    private string? _connectedHost;
    private int _connectedPort;
    private string? _connectedUser;
    private string? _connectedPassword;
    private bool _connectedTls;
    private string? _connectedDeviceName;
    private bool _connectedHaApiEnabled;
    private string? _connectedHaApiUrl;
    private string? _connectedHaApiToken;
    private bool _subscribedNotifications;
    private bool _subscribedMediaPlayer;
    private bool _subscribedButtons;
    private bool _startedSystemSensors;

    public MqttCompanionService(
        CompanionSettings settings,
        INotificationSink notificationSink,
        MediaSessionService? mediaSessionService,
        SystemMetricsService? systemMetricsService,
        SystemCommandService systemCommandService,
        CompanionRuntimeRole role,
        FileLog log)
    {
        _settings = settings;
        _notificationSink = notificationSink;
        _mediaSessionService = mediaSessionService;
        _systemMetricsService = systemMetricsService;
        _systemCommandService = systemCommandService;
        _role = role;
        _log = log;
        settings.ApplyLibreHardwareMonitor();
    }

    public void Start()
    {
        if (_cts is not null)
        {
            return;
        }

        if (!_settings.MqttEnabled && !_settings.HaApiEnabled)
        {
            _log.Info("MQTT and HA API both disabled.");
            return;
        }

        _cts = new CancellationTokenSource();
        _worker = Task.Run(() => RunAsync(_cts.Token));
    }

    public async Task RestartAsync()
    {
        await _restartLock.WaitAsync();
        try
        {
            if (!_settings.MqttEnabled)
            {
                // Turned off: a goodbye on the broker first, so Home Assistant does not go on
                // taking the PC for one on MQTT by the retained messages. With the HA API on,
                // the runtime starts again on that alone; NeedsReconnect below does not see
                // the switch itself, and a connected client would otherwise just carry on.
                await StopAsync(publishOffline: false, leaveBroker: true);
                if (_settings.HaApiEnabled)
                {
                    _log.Info("Continuing on the HA WebSocket API.");
                    Start();
                }

                return;
            }

            // When only capabilities/sensors changed (not connection settings),
            // just refresh discovery on the existing connection — no need to
            // restart MQTT, which would briefly take the media player offline.
            if (_client is { IsConnected: true } && !NeedsReconnect())
            {
                _log.Info("Refreshing MQTT discovery (connection unchanged).");
                await PublishDiscoveryAsync();
                await PublishLegacyTopicCleanupAsync();
                return;
            }

            _log.Info("Restarting MQTT runtime.");
            await StopAsync(publishOffline: false);
            Start();
        }
        finally
        {
            _restartLock.Release();
        }
    }

    private bool NeedsReconnect()
    {
        return _connectedHost != _settings.MqttHost
            || _connectedPort != _settings.MqttPort
            || _connectedUser != _settings.MqttUsername
            || _connectedPassword != _settings.GetMqttPassword()
            || _connectedTls != _settings.MqttUseTls
            || _connectedDeviceName != _settings.DeviceName
            || _connectedHaApiEnabled != _settings.HaApiEnabled
            || _connectedHaApiUrl != _settings.HaApiUrl
            || _connectedHaApiToken != _settings.GetHaApiToken()
            || !StartedAsTheSettingsAsk(
                _subscribedNotifications,
                _subscribedMediaPlayer,
                _subscribedButtons,
                _startedSystemSensors,
                _settings,
                SystemSensorsWanted());
    }

    /// <summary>
    /// What a connection listens to, and whether the sensors go out on it, is decided when it
    /// is made. A save that changes one of those needs the connection made again: telling
    /// Home Assistant of it alone would announce sensors (and the volume and mute of the
    /// chosen audio devices, which go with them) that never send a value.
    /// </summary>
    internal static bool StartedAsTheSettingsAsk(
        bool notifications,
        bool mediaPlayer,
        bool buttons,
        bool systemSensors,
        CompanionSettings settings,
        bool systemSensorsWanted)
    {
        return notifications == settings.MqttNotificationsEnabled
            && mediaPlayer == settings.MqttMediaPlayerEnabled
            && buttons == settings.MqttButtonsEnabled
            && systemSensors == systemSensorsWanted;
    }

    private bool SystemSensorsWanted() => ShouldPublishSystemSensors() && _systemMetricsService is not null;

    public async Task PublishNotificationActionAsync(string action, IReadOnlyDictionary<string, string>? input = null)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            return;
        }

        var trimmedAction = action.Trim();
        _log.Info($"Publishing notification action: {trimmedAction}");

        // What was typed into the notification's text fields, by field id. Left out when
        // there is none, as before.
        if (input is { Count: 0 })
        {
            input = null;
        }

        if (_isOnWebSocket && _haWs is not null)
        {
            await _haWs.PublishNotificationActionAsync(trimmedAction, input, _cts?.Token ?? CancellationToken.None);
            return;
        }

        await PublishJsonAsync(
            $"hass.agent/notifications/{TopicId}/actions",
            new NotificationActionMessage(_settings.DeviceName, trimmedAction, DateTimeOffset.UtcNow, input),
            retain: false);
    }

    /// <summary>
    /// Whose this PC's HA API token is, and whether the integration can give the PC a user of
    /// its own (10.9.1+); the user is null without a live HA API connection.
    /// </summary>
    public (HaTokenUser? User, bool CanProvision) HaTokenStatus
    {
        get
        {
            var token = _settings.HaApiEnabled && !string.IsNullOrWhiteSpace(_settings.HaApiUrl) ? _settings.GetHaApiToken() : string.Empty;
            if (string.IsNullOrWhiteSpace(token))
            {
                return (null, false);
            }

            // Only a connection made with the token now saved speaks for it: right after a
            // change the one still up may be the earlier token's.
            if (_haWs is { } ws && ws.IsConnectedWith(_settings.HaApiUrl, token))
            {
                return (ws.TokenUser, ws.HasOwnCommands);
            }

            // On MQTT the HA API connection is only up while MQTT fails: a short connection of
            // its own answers, at most once a minute, and the last answer stands meanwhile.

            var url = _settings.HaApiUrl;
            var probe = _tokenProbe;
            var current = probe is not null && probe.Url == url && probe.Token == token;
            if (!current || DateTime.UtcNow - probe!.At > TimeSpan.FromMinutes(1))
            {
                StartTokenProbe(url, token);
            }

            return current ? (probe!.User, probe.CanProvision) : (null, false);
        }
    }

    private sealed record TokenProbe(string Url, string Token, HaTokenUser? User, bool CanProvision, DateTime At);

    private volatile TokenProbe? _tokenProbe;

    // The check running now and what it asks about. A newly saved token does not wait for the
    // previous token's check: that one is cancelled, and its answer is not kept.
    private readonly object _probeGate = new();
    private CancellationTokenSource? _probeRun;
    private (string Url, string Token)? _probeTarget;

    private void StartTokenProbe(string url, string token)
    {
        CancellationTokenSource run;
        lock (_probeGate)
        {
            if (_probeTarget is { } target && target.Url == url && target.Token == token)
            {
                return;
            }

            _probeRun?.Cancel();
            _probeRun = run = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _probeTarget = (url, token);
        }

        _ = Task.Run(async () =>
        {
            TokenProbe answer;
            try
            {
                var (user, canProvision) = await HaWebSocketService.ProbeTokenAsync(
                    url, token, _settings.SerialNumber, run.Token);
                answer = new TokenProbe(url, token, user, canProvision, DateTime.UtcNow);
            }
            catch (Exception ex)
            {
                _log.Debug($"Unable to ask Home Assistant whose the HA API token is: {ex.Message}");
                answer = new TokenProbe(url, token, null, false, DateTime.UtcNow);
            }

            lock (_probeGate)
            {
                // A check that a newer one replaced keeps its answer to itself.
                if (ReferenceEquals(_probeRun, run))
                {
                    _tokenProbe = answer;
                    _probeRun = null;
                    _probeTarget = null;
                }
            }

            run.Dispose();
        });
    }

    /// <summary>Asks the integration for a Home Assistant user of this PC's own and a token for it.</summary>
    public async Task<(string Token, string User)> ProvisionHaUserAsync()
    {
        // The live connection only when it was made with the saved token: the user is made in
        // the account that token belongs to.
        if (_haWs is { HasOwnCommands: true } ws && ws.IsConnectedWith(_settings.HaApiUrl, _settings.GetHaApiToken()))
        {
            return await ws.ProvisionUserAsync(_cts?.Token ?? CancellationToken.None);
        }

        // Otherwise a short connection of its own, with the saved token.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await HaWebSocketService.ProvisionOnceAsync(
            _settings.HaApiUrl, _settings.GetHaApiToken(), _settings.SerialNumber, timeout.Token);
        _tokenProbe = null;
        return result;
    }

    /// <summary>Re-sends the device discovery on the active transport. Returns false when not connected.</summary>
    public async Task<bool> RepublishDiscoveryAsync()
    {
        if (_isOnWebSocket && _haWs is not null)
        {
            await PublishDiscoveryViaWebSocketAsync(_cts?.Token ?? CancellationToken.None);
            _log.Info("Discovery republished over HA WebSocket API.");
            return true;
        }

        if (_client is { IsConnected: true })
        {
            await PublishDiscoveryAsync();
            _log.Info("Discovery republished over MQTT.");
            return true;
        }

        _log.Warning("Discovery republish requested but no transport is connected.");
        return false;
    }

    /// <summary>
    /// Reports the result of an update check made outside the six-hour loop (the About page's
    /// "Check for updates" button). Without this the app knew about a new release while Home
    /// Assistant kept showing "up to date" until the next scheduled check or a tray restart.
    /// <paramref name="origin"/> is what the check was made with, not what is saved by now: an
    /// answer through the old proxy must not pass for the new one's.
    /// </summary>
    public async Task ReportUpdateStateAsync(AppUpdateState state, UpdateCheckOrigin origin)
    {
        if (!string.IsNullOrWhiteSpace(state.Error))
        {
            return;
        }

        if (!TryKeepUpdateResult(state, origin, DateTimeOffset.UtcNow))
        {
            return;
        }

        if (!(_isOnWebSocket && _haWs is not null) && !OnBroker)
        {
            // Not connected right now: the state is kept, and goes out with the next connect.
            return;
        }

        try
        {
            await PublishUpdateStateAsync(cancellationToken: _cts?.Token ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to publish the manual update check: {ex.Message}");
        }
    }

    /// <summary>Queues an "updated to X" persistent notification for the next connect.</summary>
    public void NotifyUpdateCompleted(string previousVersion)
    {
        _pendingUpdateCompletedFrom = previousVersion;
    }

    /// <summary>
    /// Called once the queued "updated to X" notification is sent. Until then whoever
    /// queued it should keep it for the next start.
    /// </summary>
    public Action? UpdateCompletionHandled { get; set; }

    /// <summary>Creates a Home Assistant persistent notification on the active transport.</summary>
    public async Task PublishPersistentNotificationAsync(string title, string message)
    {
        if (_isOnWebSocket && _haWs is not null)
        {
            await _haWs.PublishPersistentNotificationAsync(title, message, _cts?.Token ?? CancellationToken.None);
            return;
        }

        await PublishJsonAsync(PersistentNotificationTopic, new PersistentNotificationMessage(title, message), retain: false);
    }

    private async Task PublishPendingUpdateNotificationAsync()
    {
        var previousVersion = _pendingUpdateCompletedFrom;
        if (previousVersion is null)
        {
            return;
        }

        _pendingUpdateCompletedFrom = null;
        await PublishPersistentNotificationAsync(
            Strings.GetHa("HaPn.UpdateTitle"),
            string.Format(Strings.GetHa("HaPn.UpdateCompleted"), _settings.DeviceName, previousVersion, _settings.SoftwareVersion));
        _log.Info($"Reported the finished update ({previousVersion} to {_settings.SoftwareVersion}) to Home Assistant.");
        UpdateCompletionHandled?.Invoke();
    }

    /// <summary>
    /// Once per PC, from the tray app: the settings are still open to every user of the PC and
    /// one of them is not known to be an administrator. Home Assistant says so, and that the choice is made
    /// in the app's window (SettingsAccessForm). A marker in the settings folder keeps it to once.
    /// </summary>
    private async Task PublishSettingsAccessNoticeAsync()
    {
        var folder = AppPaths.ConfigDirectoryPath;
        var marker = Path.Combine(folder, "settings-access-notified");
        IReadOnlyList<string> others;
        try
        {
            // A kiosk user's app cannot write the marker, so it would tell Home Assistant at every
            // start; the choice is an administrator's, whose app tells it.
            if (_settings.SettingsAccessDecided || File.Exists(marker) || SettingsAccess.IsRestricted(folder)
                || KioskMode.AppliesToCurrentUser())
            {
                return;
            }

            others = SettingsAccess.UsersNotKnownToBeAdministrators();
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to check who may use the settings: {ex.Message}");
            return;
        }

        if (others.Count == 0)
        {
            return;
        }

        await PublishPersistentNotificationAsync(
            Strings.GetHa("HaPn.AccessTitle"),
            string.Format(Strings.GetHa("HaPn.AccessOpen"), _settings.DeviceName, string.Join(", ", others)));
        try
        {
            SafeFiles.WriteAllText(marker, DateTimeOffset.Now.ToString("O"));
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to remember the settings access notice: {ex.Message}");
        }

        _log.Info($"Told Home Assistant that every user of this PC may use the settings (users not known to be administrators: {string.Join(", ", others)}).");
    }

    /// <summary>
    /// The Install button of the HA update entity, on either transport. The tray app takes
    /// it when it runs: it hands the install to the service and starts the watchdog that
    /// brings the tray app back afterwards. With nobody logged in there is no tray app,
    /// and the service takes the request itself; there is nothing to relaunch then.
    /// </summary>
    private void OnUpdateInstallRequested()
    {
        if (_role == CompanionRuntimeRole.App)
        {
            _ = Task.Run(HandleUpdateInstallRequestAsync);
        }
        else if (!IsTrayAppRunning())
        {
            _log.Info("Update install requested from Home Assistant; no tray app is running, the service takes it.");
            _ = Task.Run(() => RunSilentUpdateInstallAsync(announce: true));
        }
    }

    /// <summary>
    /// The HA API's two install requests, handed to what the MQTT topics end in: the update
    /// entity's button, and the tray app's handover to the service.
    /// </summary>
    internal void WireUpdateRequests(HaWebSocketService ws)
    {
        ws.UpdateInstallRequested += OnUpdateInstallRequested;
        ws.SilentInstallRequested += target =>
        {
            // The WebSocket counterpart of the MQTT service command topic.
            if (_role == CompanionRuntimeRole.Service
                && string.Equals(target, _role.Token(), StringComparison.OrdinalIgnoreCase))
            {
                _ = Task.Run(() => RunSilentUpdateInstallAsync());
            }
        };
    }

    /// <summary>
    /// The About page's "updates only at this PC": an install asked for from outside the PC
    /// stops here, before the release is looked up or anything is downloaded. The About
    /// page's own update does not come this way.
    /// </summary>
    private async Task<bool> RefusedAsRemoteInstallAsync(bool tellHomeAssistant)
    {
        // As the file has it now, not as this app read it when it started.
        var learned = RefreshRemoteInstallSwitch();
        if (!_settings.RemoteUpdateInstallBlocked)
        {
            if (learned)
            {
                await ReportRemoteInstallSwitchAsync();
            }

            return false;
        }

        _log.Warning("An update install was asked for from Home Assistant and refused: updates are installed only at this PC (About page).");
        if (learned)
        {
            // Home Assistant offered the button on what this app last told it.
            await ReportRemoteInstallSwitchAsync();
        }

        if (tellHomeAssistant)
        {
            try
            {
                await PublishPersistentNotificationAsync(
                    Strings.GetHa("HaPn.UpdateTitle"),
                    string.Format(Strings.GetHa("HaPn.UpdateRefused"), _settings.DeviceName));
            }
            catch (Exception ex)
            {
                _log.Warning($"Unable to send the update notification to Home Assistant: {ex.Message}");
            }
        }

        return true;
    }

    /// <summary>
    /// The settings file, where the switch is read again before an install is decided. Not set
    /// in tests: the switch is then what the settings given to this service say.
    /// </summary>
    public string? SettingsFile { get; init; }

    private readonly Func<string, string?, bool, Task>? _outbox;

    /// <summary>
    /// For the tests only: what would go to the broker (topic, payload, retain) is handed
    /// here instead, as from a connected MQTT session whose discovery went out, so a test
    /// sees the messages themselves without a broker. The app never sets it.
    /// </summary>
    internal Func<string, string?, bool, Task>? Outbox
    {
        get => _outbox;
        init
        {
            _outbox = value;
            _discoveryPublished = value is not null;
        }
    }

    /// <summary>
    /// For the tests only, with <see cref="Outbox"/>: the messages (topic, payload) the
    /// stand-in broker does not take, as when the connection drops in the middle.
    /// </summary>
    internal Func<string, string?, bool>? OutboxDrops { get; init; }

    /// <summary>A connected MQTT session (or the tests' stand-in for one).</summary>
    private bool OnBroker => _outbox is not null || _client is { IsConnected: true };

    /// <summary>
    /// Takes "updates only at this PC" over from the settings file. The app that holds the
    /// connection reads the settings whole only when it takes the connection over, and another
    /// user's app of this PC may have ticked the box since: without this, that tick would not
    /// hold until the next handover. Only this one setting is taken, which is never left
    /// unsaved in the window, so nothing typed there is lost. A file that cannot be read,
    /// or has no such setting yet, leaves the switch as it is. Returns whether it changed.
    /// </summary>
    internal bool RefreshRemoteInstallSwitch()
    {
        var file = SettingsFile;
        if (file is null)
        {
            return false;
        }

        // Under the gate a save from the settings window takes: a read from before the save
        // must not put the old value back over the one just saved.
        lock (SettingsStore.Gate)
        {
            if (SettingsStore.SavedRemoteUpdateInstallBlocked(file) is not { } saved
                || saved == _settings.RemoteUpdateInstallBlocked)
            {
                return false;
            }

            _settings.RemoteUpdateInstallBlocked = saved;
        }

        _log.Info($"\"Updates only at this PC\" was {(_settings.RemoteUpdateInstallBlocked ? "ticked" : "unticked")} by another app of this PC.");
        return true;
    }

    /// <summary>
    /// The Danger Zone's switch was just changed, in this app's window or, as this app has
    /// just learned from the file, in another user's: Home Assistant learns it now (the
    /// Install button goes or comes back), not at the next update check.
    /// </summary>
    public async Task ReportRemoteInstallSwitchAsync()
    {
        if (_role == CompanionRuntimeRole.Service && IsTrayAppRunning())
        {
            // The tray app owns the update entity while it runs, and reads the switch from
            // the file itself; the service speaks for it only when it stands in.
            return;
        }

        try
        {
            if (_isOnWebSocket && _haWs is not null)
            {
                await PublishUpdateStateAsync(cancellationToken: _cts?.Token ?? CancellationToken.None);
                return;
            }

            if (!OnBroker)
            {
                // Not connected right now: both go out with the next connect.
                return;
            }

            if (RepublishesUpdateDiscovery(_role, onWebSocket: false, _discoveryPublished, mqttConnected: true))
            {
                await PublishUpdateEntityDiscoveryAsync();
            }

            await PublishUpdateStateAsync(cancellationToken: _cts?.Token ?? CancellationToken.None);
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to tell Home Assistant about the update switch: {ex.Message}");
        }
    }

    /// <summary>A tray app is one of our processes in an interactive session (the service is in session 0).</summary>
    private static bool IsTrayAppRunning()
    {
        var processes = Process.GetProcessesByName(AppIdentity.ExecutableName);
        try
        {
            return processes.Any(process =>
            {
                try
                {
                    return process.SessionId != 0;
                }
                catch
                {
                    return false;
                }
            });
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>Handles the Install button of the HA update entity (tray app role).</summary>
    internal async Task HandleUpdateInstallRequestAsync()
    {
        if (await RefusedAsRemoteInstallAsync(tellHomeAssistant: true))
        {
            return;
        }

        if (Interlocked.Exchange(ref _updateInstallInProgress, 1) == 1)
        {
            _log.Info("Update install already in progress, ignoring request.");
            return;
        }

        try
        {
            _log.Info("Update install requested from Home Assistant.");
            var update = await AppUpdateService.CheckAsync(_settings.SoftwareVersion, _settings.BetaUpdatesEnabled, UpdateProxy.From(_settings));
            // What came of it goes into the log too, not only into Home Assistant: a failed
            // check used to say "no update" there and nothing here.
            if (!string.IsNullOrWhiteSpace(update.Error))
            {
                _log.Warning($"Update install: the check failed: {AppUpdateService.Explain(update.Error)}");
                await PublishPersistentNotificationAsync(
                    Strings.GetHa("HaPn.UpdateTitle"),
                    string.Format(Strings.GetHa("HaPn.UpdateCheckFailed"), _settings.DeviceName));
                return;
            }

            if (!update.UpdateAvailable)
            {
                _log.Info($"Update install: no newer release than {update.InstalledVersion} (latest: {update.LatestVersion}).");
                await PublishPersistentNotificationAsync(
                    Strings.GetHa("HaPn.UpdateTitle"),
                    string.Format(Strings.GetHa("HaPn.NoUpdate"), _settings.DeviceName));
                return;
            }

            if (!IsInstallerAsset(update.AssetName))
            {
                _log.Warning($"Update install: release {update.LatestVersion} has no installer asset.");
                await PublishPersistentNotificationAsync(
                    Strings.GetHa("HaPn.UpdateTitle"),
                    string.Format(Strings.GetHa("HaPn.NoInstaller"), _settings.DeviceName, update.LatestVersion));
                return;
            }

            if (CompanionServiceManager.IsRunning())
            {
                // The SYSTEM service installs without a UAC prompt; a detached
                // watchdog relaunches this tray app once the installer finishes.
                SpawnRelaunchWatchdog();
                if (_isOnWebSocket && _haWs is not null)
                {
                    // No broker: the service listens for hass_agent_command on the
                    // WebSocket, so the request goes through Home Assistant's event bus.
                    // PublishJsonAsync would have dropped it on the floor, unlogged.
                    await _haWs.FireEventAsync("hass_agent_command", new
                    {
                        serial_number = _settings.SerialNumber,
                        command_type = "install_update",
                        target = CompanionRuntimeRole.Service.Token(),
                        payload = new { }
                    }, CancellationToken.None);
                }
                else
                {
                    await PublishJsonAsync(
                        ServiceCommandTopic,
                        new SystemCommandMessage("install_update", Force: false, Time: 0, Comment: null, RestartCancel: false),
                        retain: false);
                }
                await PublishPersistentNotificationAsync(
                    Strings.GetHa("HaPn.UpdateTitle"),
                    string.Format(Strings.GetHa("HaPn.UpdateStartedSilent"), _settings.DeviceName, update.LatestVersion));
                return;
            }

            // No running service: install from the user session — someone has to confirm UAC.
            // Distinguish "installed but stopped" (just start it) from "not installed at all".
            var messageKey = CompanionServiceManager.IsInstalled()
                ? "HaPn.UpdateStartedServiceStopped"
                : "HaPn.UpdateStartedUac";
            await PublishPersistentNotificationAsync(
                Strings.GetHa("HaPn.UpdateTitle"),
                string.Format(Strings.GetHa(messageKey), _settings.DeviceName, update.LatestVersion));

            var installerPath = await AppUpdateService.DownloadAsync(update, GetUpdateDownloadDirectory(), UpdateProxy.From(_settings));
            const string installerArguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART";
            _log.Info($"Starting installer with elevation: {installerPath}");
            // Detached, not as our child: the installer closes this app with `taskkill /T`,
            // which would take a child installer down with it. Same as the About page.
            if (!DetachedUpdateLauncher.TryLaunchInstaller(installerPath, _log, installerArguments))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = installerPath,
                    Arguments = installerArguments,
                    UseShellExecute = true,
                    Verb = "runas"
                });
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"Update install failed: {AppUpdateService.Reason(ex)}");
            try
            {
                await PublishPersistentNotificationAsync(
                    Strings.GetHa("HaPn.UpdateTitle"),
                    string.Format(Strings.GetHa("HaPn.UpdateFailed"), _settings.DeviceName, AppUpdateService.Reason(ex)));
            }
            catch
            {
                // Transport may be down; the log entry above is the fallback.
            }
        }
        finally
        {
            Interlocked.Exchange(ref _updateInstallInProgress, 0);
        }
    }

    /// <summary>
    /// Service-role silent install. Downloads the installer from GitHub itself —
    /// never runs a caller-supplied path as SYSTEM.
    /// </summary>
    internal async Task RunSilentUpdateInstallAsync(bool announce = false)
    {
        // Every way here starts in Home Assistant or on the broker: the update entity's
        // button when no tray app runs, and the tray app's handover of that same button.
        // The tray app says so in Home Assistant when it refuses; a handover that arrives
        // here all the same did not come from it, and only the log hears of it.
        if (await RefusedAsRemoteInstallAsync(tellHomeAssistant: announce))
        {
            return;
        }

        // One installer at a time: a second Install while the first is still downloading
        // must not schedule a second setup. Once scheduled, the installer stops this
        // service anyway; the flag is released only when nothing was scheduled, or after
        // a grace period in case the scheduled installer never ran.
        if (Interlocked.Exchange(ref _updateInstallInProgress, 1) == 1)
        {
            _log.Info("Silent update install already in progress, ignoring request.");
            return;
        }

        var scheduled = false;

        // Best effort: the notification must not decide whether the install happens.
        async Task AnnounceAsync(string message)
        {
            try
            {
                await PublishPersistentNotificationAsync(Strings.GetHa("HaPn.UpdateTitle"), message);
            }
            catch (Exception ex)
            {
                _log.Warning($"Unable to send the update notification to Home Assistant: {ex.Message}");
            }
        }

        try
        {
            _log.Info("Silent update install requested (service role).");
            var update = await AppUpdateService.CheckAsync(_settings.SoftwareVersion, _settings.BetaUpdatesEnabled, UpdateProxy.From(_settings));
            if (!string.IsNullOrWhiteSpace(update.Error))
            {
                _log.Warning($"The update check failed, skipping silent install: {AppUpdateService.Explain(update.Error)}");
                if (announce)
                {
                    await AnnounceAsync(string.Format(Strings.GetHa("HaPn.UpdateCheckFailed"), _settings.DeviceName));
                }

                return;
            }

            if (!update.UpdateAvailable)
            {
                _log.Info("No update available, skipping silent install.");
                if (announce)
                {
                    await AnnounceAsync(string.Format(Strings.GetHa("HaPn.NoUpdate"), _settings.DeviceName));
                }

                return;
            }

            if (!IsInstallerAsset(update.AssetName))
            {
                _log.Warning($"Release {update.LatestVersion} has no installer asset, skipping silent install.");
                if (announce)
                {
                    await AnnounceAsync(string.Format(Strings.GetHa("HaPn.NoInstaller"), _settings.DeviceName, update.LatestVersion));
                }

                return;
            }

            // A folder of its own that only SYSTEM and the administrators can use, made with that
            // rule: the installer checked here is run later by a task, and nobody else may swap
            // it (or the batch) in between.
            var directory = CreatePrivateUpdateDirectory();
            var installerPath = await AppUpdateService.DownloadAsync(update, directory, UpdateProxy.From(_settings));
            _log.Info($"Downloaded installer: {installerPath}");

            // Run via Task Scheduler, NOT as a child process: the installer stops
            // this service to free the locked exe, which would kill a child process
            // (and the install) mid-way. A scheduled task survives the service stop.
            // The batch removes the installer and itself once setup has finished, and
            // the task is deleted the next time one is created (it cannot delete itself
            // while it runs).
            var batch = WriteBatch(directory, "run-update.cmd",
                $"@echo off{Environment.NewLine}" +
                $"\"{installerPath}\" /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SILENTUPDATE{Environment.NewLine}" +
                $"del /q \"{installerPath}\"{Environment.NewLine}" +
                $"(goto) 2>nul & del /q \"%~f0\" & rd /q \"%~dp0\"{Environment.NewLine}");
            RunDetachedTask("HASSAgentNet10Update", batch, asSystem: true);
            scheduled = true;
            _log.Info("Silent installer scheduled via Task Scheduler.");
            if (announce)
            {
                // Only now: the tray app sends this when it hands the install over, and
                // here the service is the one that just scheduled it.
                await AnnounceAsync(string.Format(Strings.GetHa("HaPn.UpdateStartedSilent"), _settings.DeviceName, update.LatestVersion));
            }
        }
        catch (Exception ex)
        {
            _log.Warning($"Silent update install failed: {AppUpdateService.Reason(ex)}");
            if (announce)
            {
                await AnnounceAsync(string.Format(Strings.GetHa("HaPn.UpdateFailed"), _settings.DeviceName, AppUpdateService.Reason(ex)));
            }
        }
        finally
        {
            if (!scheduled)
            {
                Interlocked.Exchange(ref _updateInstallInProgress, 0);
            }
            else
            {
                _ = Task.Delay(TimeSpan.FromMinutes(10))
                    .ContinueWith(_ => Interlocked.Exchange(ref _updateInstallInProgress, 0), TaskScheduler.Default);
            }
        }
    }

    private static string WriteBatch(string fileName, string content) =>
        WriteBatch(GetUpdateDownloadDirectory(), fileName, content);

    private static string WriteBatch(string directory, string fileName, string content)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>
    /// For the service: a new folder under its temp folder, with a name nobody can guess and,
    /// from the moment it exists, a rule that lets only SYSTEM and the administrators in. The
    /// temp folder of SYSTEM is C:\Windows\SystemTemp on current Windows, but C:\Windows\Temp
    /// on older Windows 10, where every user may create folders, so a fixed name there could be
    /// made first by someone else.
    /// </summary>
    private static string CreatePrivateUpdateDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"HASS.Agent.NET10-update-{Guid.NewGuid():N}");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(sid, null), FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        }

        // The rule comes with the folder as it is made; the fresh name means it is not one
        // someone else made first.
        new DirectoryInfo(path).Create(security);
        return path;
    }

    /// <summary>
    /// Runs a batch file via a one-shot scheduled task, fully detached from this
    /// process tree so it survives both service stop and taskkill /T on the tray app.
    /// The task is battery-friendly and deletes itself (see DetachedTaskRunner).
    /// </summary>
    private void RunDetachedTask(string taskName, string batchPath, bool asSystem)
    {
        if (!DetachedTaskRunner.RunOnce(taskName, batchPath, asSystem, _log))
        {
            // Loudly: a silently missing update task is exactly how the battery-condition
            // problem stayed invisible in the logs (#22).
            _log.Warning($"Detached task '{taskName}' could not be created or started.");
        }
    }

    private static bool IsInstallerAsset(string? assetName)
    {
        return assetName is not null &&
               assetName.Contains("Setup", StringComparison.OrdinalIgnoreCase) &&
               assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetUpdateDownloadDirectory()
    {
        return Path.Combine(Path.GetTempPath(), "HASS.Agent.NET10", "updates");
    }

    /// <summary>
    /// The installer stops this tray app (taskkill /T would kill a child watchdog),
    /// so the watchdog runs via a one-shot user scheduled task: it waits for the
    /// setup process to come and go, then relaunches the tray app in the user session.
    /// </summary>
    private void SpawnRelaunchWatchdog()
    {
        var executable = Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable))
        {
            return;
        }

        var batch = WriteBatch("relaunch.cmd", RelaunchWatchdogScript(executable));

        // User task (not SYSTEM): relaunches the tray in the visible user session.
        RunDetachedTask("HASSAgentNet10Relaunch", batch, asSystem: false);
        _log.Info("Relaunch watchdog scheduled via Task Scheduler.");
    }

    /// <summary>
    /// How long the watchdog waits, in polls of about a second, for the setup to start. The
    /// service checks for the update and downloads the installer first, and the download has
    /// no time limit: the watchdog used to give up after half a minute, so on a slow download
    /// it started the app while the old one still ran (that start exits at once) and the
    /// setup ended the old one a moment later, leaving the user without the app until the
    /// next sign-in. Fifteen minutes is longer than the service lets an install run (its
    /// guard against a second one lets go after ten); a start after that is harmless, as
    /// the app then still runs and the start exits.
    /// </summary>
    internal const int RelaunchWaitForSetupPolls = 900;

    internal static string RelaunchWatchdogScript(string executable) =>
        "@echo off" + Environment.NewLine +
        "setlocal" + Environment.NewLine +
        "set /a tries=0" + Environment.NewLine +
        ":waitappear" + Environment.NewLine +
        "timeout /t 1 /nobreak >nul" + Environment.NewLine +
        "tasklist 2>nul | find /i \"HASS.Agent.NET10-Setup\" >nul" + Environment.NewLine +
        "if not errorlevel 1 goto waitgone" + Environment.NewLine +
        "set /a tries+=1" + Environment.NewLine +
        $"if %tries% lss {RelaunchWaitForSetupPolls} goto waitappear" + Environment.NewLine +
        "goto launch" + Environment.NewLine +
        ":waitgone" + Environment.NewLine +
        "timeout /t 2 /nobreak >nul" + Environment.NewLine +
        "tasklist 2>nul | find /i \"HASS.Agent.NET10-Setup\" >nul" + Environment.NewLine +
        "if not errorlevel 1 goto waitgone" + Environment.NewLine +
        ":launch" + Environment.NewLine +
        "timeout /t 3 /nobreak >nul" + Environment.NewLine +
        $"start \"\" \"{executable}\" --quiet" + Environment.NewLine +
        "endlocal" + Environment.NewLine;

    /// <summary>How long Windows is kept waiting for the word that the PC is going away.</summary>
    public static readonly TimeSpan GoodbyePatience = TimeSpan.FromMilliseconds(1500);

    /// <summary>
    /// After that word the heartbeat keeps quiet for this long, so it does not say "here" again
    /// in the second before the PC is gone. If the PC is still running after it and nobody said
    /// it is back (a shutdown that was called off), Home Assistant is told that it is here.
    /// </summary>
    internal TimeSpan AwayFor { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How often the tray app says over the HA API that it is here. The tests set their own.</summary>
    internal TimeSpan WebSocketHeartbeat { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long one word about being here or away may take: to get its turn, and to be sent.
    /// A send that hangs on a dead connection gives the turn back after it, and does not keep
    /// every later word waiting for as long as the connection takes to be found dead.
    /// </summary>
    internal TimeSpan PresenceSendPatience { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// A "here" that did not go out is said again after this long, a number of times: over MQTT,
    /// and for the service over the HA API, no heartbeat says it later.
    /// </summary>
    internal TimeSpan ReturnRetryAfter { get; init; } = TimeSpan.FromSeconds(2);

    private const int ReturnTries = 15;

    // The goodbye that stands, and until when: read and changed together, under the lock. The
    // time is in the milliseconds of Environment.TickCount64, which also run while the PC sleeps.
    private readonly object _awayLock = new();
    private long _awayUntil = long.MinValue;
    private int _goodbyes;

    // One word about being here or away at a time: a heartbeat that is on its way out when the
    // goodbye comes goes first, and none follows it.
    private readonly SemaphoreSlim _presenceGate = new(1, 1);

    /// <summary>Whether the word that the PC is going away was said, and it is too early to take it back.</summary>
    internal bool IsAway
    {
        get
        {
            lock (_awayLock)
            {
                return Environment.TickCount64 < _awayUntil;
            }
        }
    }

    /// <summary>
    /// Windows is shutting down, the user is signing out, or the PC is going to sleep: Home
    /// Assistant is told now that this side is away. Over the HA API there is no broker with a
    /// Last Will, and a sleeping or hibernated PC closes no connection: without this word Home
    /// Assistant finds out only when three heartbeats are missing, a minute or more later. The
    /// runtime is not stopped: Windows gives a second or two here, and after a sleep the same
    /// runtime goes on. Returns whether the word went out in time.
    /// </summary>
    /// <param name="why">For the log: what is happening.</param>
    public async Task<bool> SayGoodbyeAsync(string why, TimeSpan patience)
    {
        int goodbye;
        lock (_awayLock)
        {
            goodbye = ++_goodbyes;
            _awayUntil = Environment.TickCount64 + (long)AwayFor.TotalMilliseconds;
        }

        _ = StillHereAfterAsync(goodbye);
        try
        {
            var said = PublishPresenceAsync(online: false, goodbye);
            if (await Task.WhenAny(said, Task.Delay(patience)).ConfigureAwait(false) != said)
            {
                _log.Info($"{why}: Home Assistant could not be told in {patience.TotalSeconds:0.#} s that this PC is going away.");
                return false;
            }

            if (await said.ConfigureAwait(false))
            {
                _log.Info($"{why}: told Home Assistant that this PC is going away.");
                return true;
            }
        }
        catch (Exception ex)
        {
            _log.Info($"{why}: Home Assistant could not be told that this PC is going away: {ex.Message}");
        }

        return false;
    }

    /// <summary>
    /// The PC is back from sleep, or it did not go away after all: Home Assistant is told that
    /// this side is here again. A connection that did not survive the sleep is made anew by the
    /// runtime, which announces itself then; this is for the one that did.
    /// </summary>
    public Task SayBackAsync(string why, TimeSpan patience) => ComeBackAsync(why, patience, onlyAfterGoodbye: null);

    /// <param name="onlyAfterGoodbye">
    /// For the timer of a goodbye: the goodbye it belongs to. When another goodbye or a return
    /// was said since, the timer is out of date: it takes nothing back and says nothing.
    /// </param>
    internal async Task ComeBackAsync(string why, TimeSpan patience, int? onlyAfterGoodbye)
    {
        // Looked at and changed in one step: a goodbye said just now is either seen here, and
        // left standing, or comes after this and stands as the newer one.
        int back;
        lock (_awayLock)
        {
            if (onlyAfterGoodbye is { } goodbye && goodbye != _goodbyes)
            {
                return;
            }

            back = ++_goodbyes;
            _awayUntil = long.MinValue;
        }

        // Waited for only as long as the caller has; said again all the same, for about half a
        // minute. A connection that is still not there by then says "here" itself when it is made.
        var said = SayHereUntilSaidAsync(why, back);
        await Task.WhenAny(said, Task.Delay(patience)).ConfigureAwait(false);
    }

    // "Here" is not sent while a goodbye stands, which is looked at again once it is this
    // word's turn: one said in between wins. A try that did not get its turn, or whose send
    // failed, is followed by another, until a newer goodbye or return takes over: a goodbye
    // still on its way out when the PC is back must not be the last word.
    private async Task<bool> SayHereUntilSaidAsync(string why, int back)
    {
        for (var tries = 0; tries < ReturnTries; tries++)
        {
            lock (_awayLock)
            {
                if (_goodbyes != back)
                {
                    return false;
                }
            }

            try
            {
                if (await PublishPresenceAsync(online: true).ConfigureAwait(false))
                {
                    // Sent, not known to have arrived: a connection that did not survive a sleep
                    // takes the message and loses it, and is made anew a little later.
                    _log.Info($"{why}: sent word to Home Assistant that this PC is here.");
                    TriggerPushUpdate();
                    return true;
                }
            }
            catch (Exception ex)
            {
                _log.Debug($"{why}: Home Assistant could not be told that this PC is here: {ex.Message}");
            }

            await Task.Delay(ReturnRetryAfter).ConfigureAwait(false);
        }

        return false;
    }

    // A shutdown can be called off (a program holds it up and the user goes back), and nothing
    // tells of that. If this app still runs when the quiet time is over, and no later goodbye
    // or return was said, the PC is plainly here.
    private async Task StillHereAfterAsync(int goodbye)
    {
        await Task.Delay(AwayFor).ConfigureAwait(false);
        await ComeBackAsync("The PC did not go away", TimeSpan.FromSeconds(5), goodbye).ConfigureAwait(false);
    }

    /// <summary>
    /// Says on the transport in use whether this side is here: the tray app its availability,
    /// the service its status. False when it was not said: there was nowhere to say it, the
    /// broker did not take it, its turn or its send took too long, or it was "here" while a
    /// goodbye stands. Every "here" of this side goes through this, also the one of a new
    /// connection and of an announcement.
    /// </summary>
    /// <param name="goodbye">
    /// For a goodbye: which one it is. One that waited for its turn while the PC came back, or
    /// while a newer goodbye was said, is not sent any more: it would be the last word, and wrong.
    /// </param>
    internal Task<bool> PublishPresenceAsync(bool online, int? goodbye = null) => SendInTurnAsync(async limit =>
    {
        if (online && IsAway)
        {
            return false;
        }

        if (goodbye is { } said)
        {
            lock (_awayLock)
            {
                if (_goodbyes != said)
                {
                    return false;
                }
            }
        }

        if (_isOnWebSocket && _haWs is { IsConnected: true } haApi)
        {
            if (_role == CompanionRuntimeRole.Service)
            {
                await haApi.PublishServiceStatusAsync(new
                {
                    serial_number = _settings.SerialNumber,
                    status = BuildServiceStatus(online)
                }, limit).ConfigureAwait(false);
            }
            else
            {
                await haApi.PublishAvailabilityAsync(online, limit).ConfigureAwait(false);
            }

            return true;
        }

        if (!OnBroker)
        {
            return false;
        }

        var payload = _role == CompanionRuntimeRole.Service
            ? JsonSerializer.SerializeToUtf8Bytes(BuildServiceStatus(online), JsonOptions)
            : Encoding.UTF8.GetBytes(online ? "online" : "offline");
        return await PublishRawAsync(_role == CompanionRuntimeRole.Service ? ServiceStateTopic : AvailabilityTopic, payload, retain: true).ConfigureAwait(false);
    });

    /// <summary>
    /// One send about being here or away, in its turn. The wait for the turn and the send each
    /// have <see cref="PresenceSendPatience"/>: whatever the transport, the turn is given back
    /// by then, so the next word is not kept waiting by this one. A send that is given up is a
    /// word that was not said (false), not the runtime stopping: nothing is thrown for it. The
    /// connection a send hung on is not left as it is: over the HA API a send that had begun
    /// closes it when it is cancelled, over MQTT a reconnect is asked for, and the runtime
    /// makes either anew and says what is true then. A send over the HA API that was still
    /// waiting for the socket closes nothing: a caller whose word must not be lost sees to that.
    /// </summary>
    private async Task<bool> SendInTurnAsync(Func<CancellationToken, Task<bool>> send)
    {
        if (!await _presenceGate.WaitAsync(PresenceSendPatience).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            using var limit = new CancellationTokenSource();
            var sending = send(limit.Token);
            if (await Task.WhenAny(sending, Task.Delay(PresenceSendPatience)).ConfigureAwait(false) != sending)
            {
                // Left to end alone, its failure looked at so that it is not reported as unseen.
                _ = sending.ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default);
                await limit.CancelAsync().ConfigureAwait(false);
                if (_client is { } client)
                {
                    ForceReconnect(client);
                }

                return false;
            }

            return await sending.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            _presenceGate.Release();
        }
    }

    /// <summary>
    /// Stops the runtime. With <paramref name="leaveBroker"/> (MQTT was turned off) it also
    /// takes what this app keeps on the broker off it, and does that last: after the worker
    /// and its publishers have stopped, so none of them puts a retained message back, and
    /// before the connection is closed. A leave that went through replaces the offline
    /// announcement. One that was tried and did not get through is followed by that
    /// announcement whatever <paramref name="publishOffline"/> says: a publish can time out
    /// on a connection that is still up, the close after it is a graceful one, so the broker
    /// publishes no Last Will, and the PC would stay online there for good.
    /// </summary>
    public async Task StopAsync(bool publishOffline = true, bool leaveBroker = false)
    {
        if (_cts is null)
        {
            if (leaveBroker)
            {
                // Not running: nothing publishes, and there is a broker only in the tests.
                await LeaveBrokerAsync();
            }

            return;
        }

        // The WebSocket has no Last Will, so a stopping service has to announce itself —
        // and it must do so *before* cancelling: cancellation unwinds the WebSocket worker,
        // which clears _isOnWebSocket and disconnects. Nothing re-publishes service status
        // afterwards, so sending it early cannot be overwritten.
        var announcedServiceOffline = false;
        if (publishOffline && _role == CompanionRuntimeRole.Service && _isOnWebSocket && _haWs is not null)
        {
            await _haWs.PublishServiceStatusAsync(new
            {
                serial_number = _settings.SerialNumber,
                status = BuildServiceStatus(online: false)
            }, CancellationToken.None);
            announcedServiceOffline = true;
        }

        await _cts.CancelAsync();

        var left = false;
        var leaveFailed = false;
        if (leaveBroker)
        {
            // The worker ends its publishers (the sensors, the update state, a discovery it
            // was in the middle of) and leaves the connection open; only then is it safe to
            // clear, or one of them would publish over the empty messages.
            await WorkerStoppedAsync();
            var wasOnBroker = OnBroker;
            left = await LeaveBrokerAsync();
            leaveFailed = wasOnBroker && !left;
        }

        if ((publishOffline || leaveFailed) && !left)
        {
            // Availability stays after cancellation on purpose: the heartbeat would
            // otherwise race us and mark the device online again.
            await PublishAvailabilityAsync(online: false);

            // Only the service role publishes an offline state here: that just tells Home
            // Assistant the service-handled commands are gone. The app role must NOT clear
            // its discovery — the availability topic above already marks the entities
            // unavailable, and publishing empty capabilities would make Home Assistant
            // delete them instead of keeping them (greyed out) until the device is back.
            if (_role == CompanionRuntimeRole.Service && !announcedServiceOffline)
            {
                await PublishDiscoveryAsync(offline: true);
            }
        }
        if (_mediaSessionService is not null)
        {
            await _mediaSessionService.StopAsync();
        }

        if (_client is { IsConnected: true })
        {
            await _client.DisconnectAsync();
        }

        if (_haWs is not null)
        {
            await _haWs.DisconnectAsync();
        }

        await WorkerStoppedAsync();

        _cts.Dispose();
        _cts = null;
        _worker = null;
        _isOnWebSocket = false;
    }

    private async Task WorkerStoppedAsync()
    {
        if (_worker is null)
        {
            return;
        }

        try
        {
            await _worker;
        }
        catch (OperationCanceledException)
        {
            // Expected during shutdown.
        }
    }

    /// <summary>For the tests: a worker and its cancellation, as <see cref="Start"/> sets them.</summary>
    internal void RunningAs(Task worker, CancellationTokenSource cts)
    {
        _worker = worker;
        _cts = cts;
    }

    public void Dispose()
    {
        StopAsync().GetAwaiter().GetResult();
        _haWs?.Dispose();
        lock (_pushDebounceLock)
        {
            _pushDebounceTimer?.Dispose();
            _pushDebounceTimer = null;
        }
        _pushSignal.Dispose();
        _publishLock.Dispose();
        _updatePublishLock.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        _haWs?.Dispose();
        _haWs = null;

        // Initialize HA WebSocket service if configured.
        if (_settings.HaApiEnabled && !string.IsNullOrWhiteSpace(_settings.HaApiUrl))
        {
            _haWs = new HaWebSocketService(_settings, _log);
            // Over MQTT a switched-off capability is not even subscribed to; the HA API
            // delivers every event, so the same switches are checked here.
            _haWs.NotificationReceived += notification =>
            {
                if (_settings.MqttNotificationsEnabled)
                {
                    _notificationSink.ShowNotification(notification);
                }
            };
            _haWs.MediaCommandReceived += command =>
            {
                if (_settings.MqttMediaPlayerEnabled && _mediaSessionService is not null)
                {
                    _ = _mediaSessionService.HandleCommandAsync(command);
                }
            };
            WireUpdateRequests(_haWs);
            _haWs.AnnounceRequested += () => _ = Task.Run(AnnounceOverWebSocketAsync);

            _haWs.ButtonCommandReceived += (command, target) =>
            {
                // Over MQTT the integration routes by topic; over the WebSocket every
                // instance sees the same event, so it names the role it meant instead.
                // Older integrations send no target — then each role judges for itself,
                // which is how it behaved before.
                if (target is not null && !string.Equals(target, _role.Token(), StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _ = ExecuteButtonCommandAsync(
                    command,
                    serviceRole: _role == CompanionRuntimeRole.Service,
                    transport: "the HA API WebSocket");
            };
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            CancellationTokenSource? connectionCts = null;
            Task? systemSensorsTask = null;
            Task? updateTask = null;
            TimeSpan? reconnectDelay = null;

            try
            {
                if (!_settings.MqttEnabled)
                {
                    // MQTT disabled — go straight to WebSocket if available.
                    if (_haWs is not null)
                    {
                        _log.Info("MQTT disabled, using HA WebSocket API as primary transport.");
                        await RunWebSocketFailoverAsync(tryMqttReconnect: false, cancellationToken);
                    }

                    // If WS also exits, wait and retry.
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
                    continue;
                }

                _client?.Dispose();
                _client = _factory.CreateMqttClient();
                _client.ApplicationMessageReceivedAsync += HandleMessageAsync;
                _client.DisconnectedAsync += LogDisconnectAsync;
                // Before connecting: MQTTnet only inspects packets when a handler is there then.
                if (OutgoingPacketCheck.IsSwitchedOn(_log))
                {
                    if (_packetCheck is null)
                    {
                        _log.Info($"MQTT packet diagnostics on (the '{OutgoingPacketCheck.SwitchFileName}' file).");
                    }

                    _packetCheck ??= new OutgoingPacketCheck(_log);
                    _client.InspectPacketAsync += _packetCheck.InspectAsync;
                }
                else
                {
                    _packetCheck = null;
                }

                var options = BuildOptions();
                _log.Info($"Connecting MQTT to {_settings.MqttHost}:{_settings.MqttPort}.");
                _isOnWebSocket = false;
                var connectResult = await _client.ConnectAsync(options, cancellationToken);
                if (connectResult is { ResultCode: not MqttClientConnectResultCode.Success })
                {
                    // MQTTnet 5 hands a refused CONNACK back as a result instead of throwing.
                    // Unchecked, a rejected login was logged as "MQTT connected." and retried
                    // at once, dozens of times a second, with nothing saying why.
                    var refusal = string.IsNullOrWhiteSpace(connectResult.ReasonString) ? string.Empty : $" ({connectResult.ReasonString})";
                    throw new MqttConnectRefusedException(
                        $"MQTT broker refused the connection: {connectResult.ResultCode}{refusal}. Check the MQTT username and password, and that the user still exists on the broker.");
                }

                _log.Info("MQTT connected.");
                _brokerMaximumPacketSize = BrokerPacketLimit(connectResult.MaximumPacketSize);
                if (_brokerMaximumPacketSize is { } brokerLimit)
                {
                    _log.Info($"The MQTT broker takes packets of up to {brokerLimit} bytes.");
                }
                var connectedAt = DateTime.UtcNow;
                _forceReconnect = false;
                _discoveryPublished = false;
                await SubscribeAsync(cancellationToken);
                await WaitForIntegrationInfoAsync(cancellationToken);
                await PublishDiscoveryAsync();
                _discoveryPublished = true;
                await PublishLegacyTopicCleanupAsync();
                if (_role == CompanionRuntimeRole.App)
                {
                    await PublishAvailabilityAsync(online: true);
                    await PublishUpdateStateAsync(cancellationToken: _cts?.Token ?? CancellationToken.None);
                    await PublishPendingUpdateNotificationAsync();
                    await PublishSettingsAccessNoticeAsync();
                }
                else
                {
                    // The update entity is the tray app's while it runs; a finished update
                    // is the service's to report either way.
                    if (!IsTrayAppRunning())
                    {
                        await PublishUpdateStateAsync(cancellationToken: _cts?.Token ?? CancellationToken.None);
                    }

                    await PublishPendingUpdateNotificationAsync();
                }

                // Store connection state so RestartAsync can decide whether a
                // full reconnect is needed or just a discovery refresh.
                _connectedHost = _settings.MqttHost;
                _connectedPort = _settings.MqttPort;
                _connectedUser = _settings.MqttUsername;
                _connectedPassword = _settings.GetMqttPassword();
                _connectedTls = _settings.MqttUseTls;
                _connectedDeviceName = _settings.DeviceName;
                _connectedHaApiEnabled = _settings.HaApiEnabled;
                _connectedHaApiUrl = _settings.HaApiUrl;
                _connectedHaApiToken = _settings.GetHaApiToken();
                _subscribedNotifications = _settings.MqttNotificationsEnabled;
                _subscribedMediaPlayer = _settings.MqttMediaPlayerEnabled;
                _subscribedButtons = _settings.MqttButtonsEnabled;
                _startedSystemSensors = SystemSensorsWanted();

                connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

                if (_role == CompanionRuntimeRole.App && _settings.MqttMediaPlayerEnabled && _mediaSessionService is not null)
                {
                    await StartMediaPlayerAsync(_mediaSessionService.StartAsync(
                        PublishMediaStateAsync,
                        // A cover that does not fit is published as "no artwork" rather than
                        // not at all, or the previous track's cover would stay on the card.
                        thumbnail => PublishRawAsync(
                            $"hass.agent/media_player/{TopicId}/thumbnail",
                            ThumbnailFits(thumbnail, _brokerMaximumPacketSize) ? thumbnail : null,
                            retain: false),
                        connectionCts.Token));
                }

                if (_startedSystemSensors)
                {
                    systemSensorsTask = RunSensorLoop(PublishSystemSensorsLoopAsync, connectionCts.Token);
                }

                updateTask = Task.Run(
                    () => PublishUpdateLoopAsync(connectionCts.Token),
                    connectionCts.Token);

                while (_client.IsConnected && !_forceReconnect && !cancellationToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }

                if (_forceReconnect)
                {
                    _log.Warning("Forcing MQTT reconnect after a stuck publish.");
                }
                else if (!cancellationToken.IsCancellationRequested)
                {
                    // The broker (or the network) closed the session; LogDisconnectAsync has
                    // already said why. Without this the loop reconnected at once and in
                    // silence, so a broker that rejects every session produced nothing but
                    // an endless run of "MQTT connected." lines.
                    var lifetime = DateTime.UtcNow - connectedAt;
                    _shortLivedConnections = ShortLivedAfter(lifetime, _shortLivedConnections);
                    var seconds = ReconnectSeconds(_shortLivedConnections);
                    reconnectDelay = TimeSpan.FromSeconds(seconds);
                    var hint = _shortLivedConnections >= 2
                        ? " Sessions that keep dying right after connecting usually mean the broker is closing them: another client using the same client ID, a user or ACL that was removed, or a broker restart loop."
                        : string.Empty;
                    var lost = $"MQTT connection lost after {lifetime.TotalSeconds:0}s; reconnecting in {seconds}s.{hint}";
                    if (LossIsWorthAWarning(_shortLivedConnections))
                    {
                        _log.Warning(lost);
                    }
                    else
                    {
                        _log.Info(lost);
                    }

                    // Mosquitto drops a client over a malformed packet by closing the socket,
                    // which MQTTnet reports as a normal disconnection: LogDisconnectAsync
                    // does not see a problem there, so the packets are kept from here.
                    _packetCheck?.Dump("connection-lost");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Only when this runtime is stopped. Something else that was cancelled (a request
                // that ran out of time, a socket given up) is a failure like any other: taken for
                // the stop, it ended this loop without a word and nothing connected again.
                throw;
            }
            catch (Exception ex)
            {
                // With MQTT switched off the HA API is the only transport: it is what failed,
                // and there is nothing to fail over to. The loop tries again after the delay.
                var apiOnly = !_settings.MqttEnabled;
                _log.Warning(apiOnly
                    ? $"HA WebSocket connection failed: {ex.Message}"
                    : ex is MqttConnectRefusedException ? ex.Message : $"MQTT connection loop failed: {ex.Message}");

                // MQTT failed — try WebSocket failover if configured.
                if (!apiOnly && _haWs is not null && !cancellationToken.IsCancellationRequested)
                {
                    _log.Info("Switching to HA WebSocket API failover.");
                    try
                    {
                        await RunWebSocketFailoverAsync(tryMqttReconnect: true, cancellationToken);
                        // If we get here, MQTT reconnected — loop will retry MQTT.
                        continue;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception wsEx)
                    {
                        _log.Warning($"HA WebSocket failover also failed: {wsEx.Message}");
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken);
            }
            finally
            {
                if (connectionCts is not null)
                {
                    await connectionCts.CancelAsync();
                }

                await PartEndedAsync(systemSensorsTask, "System sensor publisher");
                await PartEndedAsync(updateTask, "Update state publisher");
                connectionCts?.Dispose();
                await PartEndedAsync(_mediaSessionService?.StopAsync(), "Media player");
            }

            if (reconnectDelay is { } delay)
            {
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>The broker answered the CONNECT with a refusal (bad credentials, banned client, ...).</summary>
    private sealed class MqttConnectRefusedException(string message) : Exception(message);

    private Task LogDisconnectAsync(MqttClientDisconnectedEventArgs args)
    {
        // A connection that never came up is reported by the connect loop, with the
        // broker's result code; this is for sessions that were up and then went away.
        if (!args.ClientWasConnected)
        {
            return Task.CompletedTask;
        }

        var reason = string.IsNullOrWhiteSpace(args.ReasonString) ? string.Empty : $" ({args.ReasonString})";
        var error = args.Exception is null ? string.Empty : $": {args.Exception.Message}";
        if (args.Reason == MqttClientDisconnectReason.NormalDisconnection && args.Exception is null)
        {
            _log.Info($"MQTT disconnected{reason}.");
        }
        else
        {
            _log.Warning($"MQTT session closed: {args.Reason}{reason}{error}");

            // A broker that closes the session over what it was sent (a malformed packet, a
            // protocol error) does not say which packet it was. The last few that went out
            // are the only lead there is.
            string[] recent;
            lock (_recentPublishes)
            {
                recent = [.. _recentPublishes];
            }

            if (recent.Length > 0)
            {
                _log.Warning($"Last packets sent before that: {string.Join(" | ", recent)}");
            }

            _packetCheck?.Dump("session-closed");
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs on the WebSocket transport. Publishes discovery & sensors via HA events.
    /// If <paramref name="tryMqttReconnect"/> is true, periodically checks if MQTT is back
    /// and returns to let the main loop reconnect.
    /// </summary>
    private async Task RunWebSocketFailoverAsync(bool tryMqttReconnect, CancellationToken cancellationToken)
    {
        _isOnWebSocket = true;
        await _haWs!.ConnectAsync(cancellationToken);
        // With MQTT off this is the one transport, not a fallback.
        _log.Info(tryMqttReconnect ? "HA WebSocket connected as failover transport." : "HA WebSocket connected.");

        using var wsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Publish discovery via WebSocket.
        await PublishDiscoveryViaWebSocketAsync(wsCts.Token);
        if (_role == CompanionRuntimeRole.App)
        {
            await PublishAvailabilityAsync(online: true);
            await PublishUpdateStateAsync(cancellationToken: wsCts.Token);
            await PublishPendingUpdateNotificationAsync();
            await PublishSettingsAccessNoticeAsync();
        }
        else
        {
            // The update entity is the tray app's while it runs; a finished update is the
            // service's to report either way.
            if (!IsTrayAppRunning())
            {
                await PublishUpdateStateAsync(cancellationToken: wsCts.Token);
            }

            await PublishPendingUpdateNotificationAsync();
        }

        // Start the receive loop (handles incoming commands).
        var receiveTask = Task.Run(() => _haWs.ReceiveLoopAsync(wsCts.Token), wsCts.Token);

        // Start media player on WS transport.
        if (_role == CompanionRuntimeRole.App && _settings.MqttMediaPlayerEnabled && _mediaSessionService is not null)
        {
            await StartMediaPlayerAsync(_mediaSessionService.StartAsync(
                state => _haWs.PublishMediaStateAsync(state, wsCts.Token),
                thumbnail => _haWs.PublishMediaThumbnailAsync(ThumbnailFits(thumbnail, null) ? thumbnail : null, wsCts.Token),
                wsCts.Token));
        }

        // Keep the update entity fed here as well: with no broker there is no MQTT
        // discovery to build it from, so these events are its only source.
        var wsUpdateTask = Task.Run(() => PublishUpdateLoopAsync(wsCts.Token), wsCts.Token);

        // Start sensor publishing on WS transport.
        Task? sensorTask = null;
        if (ShouldPublishSystemSensors() && _systemMetricsService is not null)
        {
            sensorTask = RunSensorLoop(PublishSystemSensorsViaWebSocketLoopAsync, wsCts.Token);
        }

        // Heartbeat: the WS transport has no broker Last Will, so the integration
        // marks the device offline if these stop arriving (crash / network loss).
        Task? heartbeatTask = null;
        if (_role == CompanionRuntimeRole.App)
        {
            heartbeatTask = Task.Run(() => PublishWebSocketHeartbeatLoopAsync(wsCts.Token), wsCts.Token);
        }

        try
        {
            if (tryMqttReconnect)
            {
                // Periodically try MQTT reconnection in background.
                while (!cancellationToken.IsCancellationRequested && _haWs.IsConnected)
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);

                    if (await TryMqttPingAsync(cancellationToken))
                    {
                        _log.Info("MQTT broker is back online — switching back from WebSocket.");
                        break;
                    }
                }
            }
            else
            {
                // WS-only mode: just wait until connection drops or cancel.
                while (!cancellationToken.IsCancellationRequested && _haWs.IsConnected)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
                }
            }
        }
        finally
        {
            _isOnWebSocket = false;
            await wsCts.CancelAsync();
            await PartEndedAsync(wsUpdateTask, "Update state publisher");
            await PartEndedAsync(sensorTask, "System sensor publisher");
            await PartEndedAsync(heartbeatTask, "Availability publisher");
            await PartEndedAsync(receiveTask, "HA WebSocket receiver");
            await PartEndedAsync(_mediaSessionService?.StopAsync(), "Media player");
            await _haWs.DisconnectAsync();
        }
    }

    /// <summary>
    /// Waits for a part of a connection that is over to stop, but not for ever, and does not
    /// pass its failure on: neither may keep the parts after it from stopping, nor the next
    /// connection from being made.
    /// </summary>
    private async Task PartEndedAsync(Task? part, string name)
    {
        if (part is null)
        {
            return;
        }

        try
        {
            await part.WaitAsync(PartPatience);
        }
        catch (OperationCanceledException)
        {
            // Expected when the connection is stopped.
        }
        catch (TimeoutException) when (!part.IsCompleted)
        {
            _log.Warning($"{name} did not stop in {PartPatience.TotalSeconds:0}s; going on without waiting for it.");
        }
        catch (System.Net.WebSockets.WebSocketException ex)
        {
            // It was sending when the connection went; that has been logged where it was noticed.
            _log.Debug($"{name} stopped with the connection: {ex.Message}");
        }
        catch (Exception ex)
        {
            _log.Warning($"{name} stopped unexpectedly: {ex.Message}");
        }
    }

    /// <summary>
    /// Waits for the media player to start, but not for ever, and does without it when it cannot.
    /// Windows hands the media sessions to a process only from an interactive logon: started from
    /// a remote shell or a task without a desktop, the request fails with "the specified service
    /// does not exist" (0x80070424). That used to take the whole connection down and reconnect it
    /// every ten seconds; the sensors and commands do not need the media player, so the connection
    /// stays and the player is tried again on the next connect.
    /// </summary>
    private async Task StartMediaPlayerAsync(Task starting)
    {
        try
        {
            await starting.WaitAsync(PartPatience);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning($"The media player could not start, the rest keeps working: {ex.Message}");
        }
    }

    private async Task PublishDiscoveryViaWebSocketAsync(CancellationToken cancellationToken)
    {
        // The service has its own channel, exactly like its dedicated MQTT topic: it must
        // not announce itself as the app, or it would advertise tray-app capabilities and
        // then refuse the very commands it advertised.
        if (_role == CompanionRuntimeRole.Service)
        {
            // What it offers goes out as ever; that it is here, not while a goodbye stands.
            var haApi = _haWs!;
            var said = await SendInTurnAsync(async limit =>
            {
                using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit);
                await haApi.PublishServiceStatusAsync(new
                {
                    serial_number = _settings.SerialNumber,
                    status = BuildServiceStatus(online: !IsAway)
                }, either.Token);
                return true;
            });
            // The runtime stopping is still told to the caller; a send given up is not that.
            cancellationToken.ThrowIfCancellationRequested();
            if (!said)
            {
                // Nothing says later what the service offers, so it is not left unsaid: the
                // connection it could not be said on is given up, and the next one starts with it.
                _log.Warning("The service could not tell Home Assistant in time what it offers; the connection is made anew.");
                haApi.GiveUp("what the service offers could not be sent in time");
            }

            return;
        }

        var systemSensorsEnabled = _settings.MqttSystemSensorsEnabled;
        var buttonsEnabled = _settings.MqttButtonsEnabled;

        var apis = new ApiCapabilitiesResponse(
            _settings.MqttNotificationsEnabled,
            _settings.MqttMediaPlayerEnabled,
            buttonsEnabled,
            systemSensorsEnabled,
            true,
            buttonsEnabled ? BuildCommandDescriptors(_settings.TrayAppCommands) : [],
            systemSensorsEnabled ? BuildCustomSensorDescriptors(serviceRole: false) : [],
            systemSensorsEnabled ? BuildStandardSensorDescriptors(serviceRole: false) : [],
            buttonsEnabled ? BuildCustomCommandDescriptors(serviceRole: false) : [],
            BuildHotkeyDescriptors(),
            AudioDevicesFor(_settings, systemSensorsEnabled));

        await _haWs!.PublishDeviceDiscoveryAsync(new
        {
            serial_number = _settings.SerialNumber,
            device = new
            {
                name = _settings.DeviceName,
                manufacturer = _settings.Manufacturer,
                model = _settings.Model,
                sw_version = _settings.SoftwareVersion
            },
            apis
        }, cancellationToken);
    }

    /// <summary>
    /// Sends again what is sent once on connect: the device discovery (or the service
    /// status), and the update state. The HA API keeps nothing for a listener that comes
    /// later, and after a Home Assistant restart this client is connected before the
    /// integration is set up; the integration asks for this when it is.
    /// </summary>
    internal async Task AnnounceOverWebSocketAsync()
    {
        if (!_isOnWebSocket || _haWs is null)
        {
            return;
        }

        try
        {
            var cancellationToken = _cts?.Token ?? CancellationToken.None;
            await PublishDiscoveryViaWebSocketAsync(cancellationToken);
            if (_role == CompanionRuntimeRole.App)
            {
                await PublishAvailabilityAsync(online: true);
                await PublishUpdateStateAsync(cancellationToken: cancellationToken);
            }
            else if (!IsTrayAppRunning())
            {
                await PublishUpdateStateAsync(cancellationToken: cancellationToken);
            }

            TriggerPushUpdate();
            _log.Info("Announced again over the HA WebSocket API.");
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            _log.Debug($"Unable to announce again over the HA WebSocket API: {ex.Message}");
        }
    }

    private async Task PublishWebSocketHeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        var beats = 0;
        while (!cancellationToken.IsCancellationRequested && _haWs is not null)
        {
            try
            {
                // Not while a goodbye stands: it is not taken back by a beat that was due just then.
                await PublishPresenceAsync(online: true);

                // A safety net for an integration that does not ask (older than 10.9.0):
                // the discovery goes out again every ten minutes.
                if (++beats % 20 == 0)
                {
                    await PublishDiscoveryViaWebSocketAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Debug($"WS heartbeat failed: {ex.Message}");
            }

            await Task.Delay(WebSocketHeartbeat, cancellationToken);
        }
    }

    private async Task PublishSystemSensorsViaWebSocketLoopAsync(CancellationToken cancellationToken)
    {
        var intervals = new Dictionary<SensorPollingProfile, TimeSpan>
        {
            [SensorPollingProfile.Fast] = TimeSpan.FromSeconds(_settings.FastSensorIntervalSeconds),
            [SensorPollingProfile.Normal] = TimeSpan.FromSeconds(_settings.NormalSensorIntervalSeconds),
            [SensorPollingProfile.Hourly] = TimeSpan.FromSeconds(_settings.HourlySensorIntervalSeconds),
            [SensorPollingProfile.Startup] = Timeout.InfiniteTimeSpan
        };

        var now = DateTimeOffset.UtcNow;
        var nextDue = new Dictionary<SensorPollingProfile, DateTimeOffset>
        {
            [SensorPollingProfile.Fast] = now,
            [SensorPollingProfile.Normal] = now,
            [SensorPollingProfile.Hourly] = now,
            [SensorPollingProfile.Startup] = now
        };

        while (!cancellationToken.IsCancellationRequested)
        {
            now = DateTimeOffset.UtcNow;
            var dueProfiles = nextDue
                .Where(item => item.Value <= now)
                .Select(item => item.Key)
                .ToHashSet();

            if (dueProfiles.Count == 0)
            {
                var next = nextDue.Values.Min();
                var delay = next > now ? next - now : TimeSpan.FromSeconds(1);
                var pushed = await WaitForPushOrDelayAsync(delay, cancellationToken);
                if (pushed)
                {
                    var pushData = ReadSensorPayload(PushProfiles, pushOnly: true);
                    if (pushData is not null)
                    {
                        await _haWs!.PublishSensorStateAsync(new
                        {
                            serial_number = _settings.SerialNumber,
                            sensors = pushData
                        }, cancellationToken);
                    }
                }

                continue;
            }

            var sensorData = ReadSensorPayload(dueProfiles);

            if (sensorData is not null)
            {
                await _haWs!.PublishSensorStateAsync(new
                {
                    serial_number = _settings.SerialNumber,
                    sensors = sensorData
                }, cancellationToken);
            }

            foreach (var profile in dueProfiles)
            {
                if (intervals[profile] == Timeout.InfiniteTimeSpan)
                {
                    nextDue[profile] = DateTimeOffset.MaxValue;
                    continue;
                }

                nextDue[profile] = now + intervals[profile];
            }
        }
    }

    /// <summary>
    /// Tries a quick MQTT connect/disconnect to see if the broker is reachable.
    /// Returns true if the broker responds, false otherwise.
    /// </summary>
    private async Task<bool> TryMqttPingAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var pingClient = _factory.CreateMqttClient();
            var options = BuildOptions();
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            // A refused login is not a broker that came back: treating it as one left the
            // HA API failover for an MQTT connection that was refused again at once.
            var connectResult = await pingClient.ConnectAsync(options, timeoutCts.Token);
            if (connectResult is { ResultCode: not MqttClientConnectResultCode.Success })
            {
                return false;
            }

            await pingClient.DisconnectAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private MqttClientOptions BuildOptions()
    {
        var builder = _factory.CreateClientOptionsBuilder()
            .WithClientId(_settings.GetMqttClientId(_role.Token()))
            .WithTcpServer(_settings.MqttHost, _settings.MqttPort)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithTimeout(TimeSpan.FromSeconds(10));

        if (!string.IsNullOrWhiteSpace(_settings.MqttUsername))
        {
            builder.WithCredentials(_settings.MqttUsername, _settings.GetMqttPassword());
        }

        if (_settings.MqttUseTls)
        {
            builder.WithTlsOptions(tls => tls.UseTls());
        }

        var options = builder.Build();

        // Nothing meant for this app comes near this; the broker (MQTT 5) drops a bigger one
        // instead of sending it, and HandleMessageAsync ignores one that arrives anyway.
        options.MaximumPacketSize = MaxIncomingPayload;

        if (_role == CompanionRuntimeRole.Service)
        {
            options.WillTopic = ServiceStateTopic;
            options.WillPayload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(BuildServiceStatus(online: false), JsonOptions));
            options.WillQualityOfServiceLevel = MqttQualityOfServiceLevel.AtMostOnce;
            options.WillRetain = true;
        }
        else
        {
            // Tray app: Last Will marks the device offline if the connection drops
            // (crash, shutdown, network loss) so HA shows the entities as unavailable.
            options.WillTopic = AvailabilityTopic;
            options.WillPayload = Encoding.UTF8.GetBytes("offline");
            options.WillQualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce;
            options.WillRetain = true;
        }

        return options;
    }

    private async Task SubscribeAsync(CancellationToken cancellationToken)
    {
        if (_client is not { IsConnected: true })
        {
            return;
        }

        var builder = _factory.CreateSubscribeOptionsBuilder();
        var hasSubscriptions = false;

        if (_role == CompanionRuntimeRole.Service)
        {
            // Always subscribed: silent update installs arrive here even when
            // the user disabled every service command.
            builder.WithTopicFilter(ServiceCommandTopic, MqttQualityOfServiceLevel.AtMostOnce);
            // And the Install button itself, for when nobody is logged in (see below).
            builder.WithTopicFilter(UpdateInstallTopic, MqttQualityOfServiceLevel.AtMostOnce);
            await _client.SubscribeAsync(builder.Build(), cancellationToken);
            return;
        }

        // The HA update entity's Install button publishes here.
        builder.WithTopicFilter(UpdateInstallTopic, MqttQualityOfServiceLevel.AtMostOnce);
        // What the integration can do (retained, so it arrives right after subscribing).
        builder.WithTopicFilter(IntegrationInfoTopic, MqttQualityOfServiceLevel.AtMostOnce);
        hasSubscriptions = true;

        if (_settings.MqttNotificationsEnabled)
        {
            builder.WithTopicFilter($"hass.agent/notifications/{TopicId}", MqttQualityOfServiceLevel.AtMostOnce);
            hasSubscriptions = true;
        }

        if (_settings.MqttMediaPlayerEnabled)
        {
            builder.WithTopicFilter($"hass.agent/media_player/{TopicId}/cmd", MqttQualityOfServiceLevel.AtMostOnce);
            hasSubscriptions = true;
        }

        if (_settings.MqttButtonsEnabled)
        {
            builder.WithTopicFilter($"hass.agent/buttons/{TopicId}/cmd", MqttQualityOfServiceLevel.AtMostOnce);
            hasSubscriptions = true;
        }

        if (!hasSubscriptions)
        {
            _log.Info("No MQTT subscriptions enabled for tray app role.");
            return;
        }

        await _client.SubscribeAsync(builder.Build(), cancellationToken);
    }

    private async Task HandleMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var topic = args.ApplicationMessage.Topic;
        if (!MqttTopicGate.IsForRole(_role, topic, ServiceCommandTopic, UpdateInstallTopic))
        {
            _log.Warning($"MQTT message on {topic} ignored: not a topic of the {_role.Token()}.");
            return;
        }

        if (MqttTopicGate.IsReplay(topic, args.ApplicationMessage.Retain, IntegrationInfoTopic))
        {
            _log.Warning($"MQTT message on {topic} ignored: it was retained by the broker.");
            return;
        }

        if (args.ApplicationMessage.Payload.Length > MaxIncomingPayload)
        {
            // Read whole and decoded for every topic, so a huge one from any client on the
            // broker would cost its size several times over in memory.
            _log.Warning($"MQTT message on {topic} ignored: {args.ApplicationMessage.Payload.Length} bytes is more than {MaxIncomingPayload}.");
            return;
        }

        var payload = ReadPayload(args.ApplicationMessage);
        _log.Debug($"MQTT ← {topic} ({payload.Length} B)");

        try
        {
            if (topic == $"hass.agent/notifications/{TopicId}")
            {
                var notification = JsonSerializer.Deserialize<NotificationPayload>(payload, JsonOptions);
                if (notification is not null && !string.IsNullOrWhiteSpace(notification.Message))
                {
                    _notificationSink.ShowNotification(notification);
                }

                return;
            }

            if (topic == $"hass.agent/media_player/{TopicId}/cmd")
            {
                var command = JsonSerializer.Deserialize<MediaCommand>(payload, JsonOptions);
                if (command is not null && _mediaSessionService is not null)
                {
                    await _mediaSessionService.HandleCommandAsync(command);
                }
            }

            if (topic == $"hass.agent/buttons/{TopicId}/cmd")
            {
                var command = JsonSerializer.Deserialize<SystemCommandMessage>(payload, JsonOptions);
                if (command is not null)
                {
                    await ExecuteButtonCommandAsync(command, serviceRole: _role == CompanionRuntimeRole.Service, transport: "MQTT");
                }
            }

            if (topic == UpdateInstallTopic)
            {
                if (string.Equals(payload.Trim().Trim('"'), "install", StringComparison.OrdinalIgnoreCase))
                {
                    OnUpdateInstallRequested();
                }

                return;
            }

            if (topic == IntegrationInfoTopic)
            {
                await HandleIntegrationInfoAsync(payload);
                return;
            }

            if (topic == ServiceCommandTopic)
            {
                var command = JsonSerializer.Deserialize<SystemCommandMessage>(payload, JsonOptions);
                if (command is not null)
                {
                    // Internal command, not user-configurable: the tray app asks the
                    // SYSTEM service to install an update without a UAC prompt.
                    if (GetSystemCommandName(command) == "install_update")
                    {
                        if (_role == CompanionRuntimeRole.Service)
                        {
                            _ = Task.Run(() => RunSilentUpdateInstallAsync());
                        }

                        return;
                    }

                    await ExecuteButtonCommandAsync(command, serviceRole: true, transport: "MQTT");
                }
            }
        }
        catch (JsonException ex)
        {
            _log.Warning($"Rejected malformed MQTT payload on {topic}: {ex.Message}");
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to process MQTT message on {topic}: {ex.Message}");
        }
    }

    internal async Task PublishDiscoveryAsync(bool offline = false)
    {
        if (_role == CompanionRuntimeRole.Service)
        {
            // What it offers goes out as ever; that it is here, not while a goodbye stands.
            await SendInTurnAsync(async _ =>
            {
                await PublishJsonAsync(ServiceStateTopic, BuildServiceStatus(!offline && !IsAway), retain: true);
                return true;
            });
            return;
        }

        var systemSensorsEnabled = !offline && _settings.MqttSystemSensorsEnabled;
        var buttonsEnabled = !offline && _settings.MqttButtonsEnabled;

        var apis = offline
            ? new ApiCapabilitiesResponse(false, false, false, false, false, [], [], [], [])
            : new ApiCapabilitiesResponse(
                _settings.MqttNotificationsEnabled,
                _settings.MqttMediaPlayerEnabled,
                buttonsEnabled,
                systemSensorsEnabled,
                true,
                buttonsEnabled ? BuildCommandDescriptors(_settings.TrayAppCommands) : [],
                systemSensorsEnabled ? BuildCustomSensorDescriptors(serviceRole: false) : [],
                systemSensorsEnabled ? BuildStandardSensorDescriptors(serviceRole: false) : [],
                buttonsEnabled ? BuildCustomCommandDescriptors(serviceRole: false) : [],
                BuildHotkeyDescriptors(),
                AudioDevicesFor(_settings, systemSensorsEnabled));

        await PublishJsonAsync(
            $"hass.agent/devices/{TopicId}",
            new MqttDiscoveryMessage(
                _settings.SerialNumber,
                new DeviceInfoResponse(
                    _settings.DeviceName,
                    _settings.Manufacturer,
                    _settings.Model,
                    _settings.SoftwareVersion),
                apis),
            retain: _settings.MqttRetainDiscovery);

        if (!offline)
        {
            await PublishUpdateEntityDiscoveryAsync();
        }
    }

    /// <summary>
    /// The update entity on MQTT: Home Assistant's own discovery builds it unless the
    /// integration says it builds one itself, in which case the discovery config is
    /// cleared (an empty retained payload removes the discovered entity), so the two
    /// never exist side by side.
    /// </summary>
    private async Task PublishUpdateEntityDiscoveryAsync()
    {
        if (_integrationOwnsUpdateEntity)
        {
            await PublishRawAsync(UpdateDiscoveryTopic, null, retain: true);
            return;
        }

        await PublishHomeAssistantUpdateDiscoveryAsync();
    }

    private async Task WaitForIntegrationInfoAsync(CancellationToken cancellationToken)
    {
        if (_role != CompanionRuntimeRole.App)
        {
            return;
        }

        // A retained message is delivered right after the subscription; an old
        // integration never sends one, and that costs one short wait per connect.
        _integrationInfoReceived = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(IntegrationInfoWait);
        try
        {
            await _integrationInfoReceived.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // Nothing arrived: the integration is older than 10.7.3, or not there.
        }
    }

    private async Task HandleIntegrationInfoAsync(string payload)
    {
        var owns = false;
        var version = "unknown";
        if (!string.IsNullOrWhiteSpace(payload))
        {
            using var document = JsonDocument.Parse(payload);
            owns = document.RootElement.TryGetProperty("update_entity", out var element) && element.ValueKind == JsonValueKind.True;
            if (document.RootElement.TryGetProperty("version", out var versionElement) && versionElement.ValueKind == JsonValueKind.String)
            {
                version = versionElement.GetString() ?? version;
            }
        }

        var changed = owns != _integrationOwnsUpdateEntity;
        if (changed)
        {
            _log.Info(owns
                ? $"Integration {version} builds the update entity itself; the MQTT discovery for it is cleared."
                : "Integration announcement withdrawn; the update entity comes from MQTT discovery again.");
        }

        _integrationOwnsUpdateEntity = owns;
        _integrationInfoReceived.TrySetResult(true);
        if (changed && _discoveryPublished && _client is { IsConnected: true })
        {
            // Arrived after this connection's discovery went out: the integration was
            // updated or removed meanwhile, or its retained message came late.
            await PublishUpdateEntityDiscoveryAsync();
        }
    }

    /// <summary>
    /// MQTT turned off: what this app keeps on the broker is taken off it, once whoever
    /// listens now has had the offline discovery. Left there, the retained messages went on
    /// saying for good that the PC is online, with the version and the update state of the
    /// day MQTT was turned off, and a Home Assistant started later found the PC by them. An
    /// empty retained message removes one; the integration and Home Assistant's own MQTT
    /// discovery ignore it, and an empty discovery config removes the update entity built
    /// from it. Each side clears its own: the tray app its device topics and the update
    /// state, the service its state, and the update state too when no tray app runs, as it
    /// is the service's to publish then. Turned on again, the next connection publishes
    /// everything anew. True only when it was on the broker and every one of the empty
    /// messages went out: a stop after that must announce nothing more there, or the
    /// service's offline state would be retained again. When one did not go out (the
    /// connection dropped meanwhile) the stop announces itself offline as it always did,
    /// and for a connection that is gone the broker publishes the Last Will.
    /// </summary>
    internal async Task<bool> LeaveBrokerAsync()
    {
        if (!OnBroker)
        {
            return false;
        }

        // What still comes in must not start a publish of its own between the empty messages
        // (the integration's announcement makes the update entity's discovery go out again).
        if (_client is { } client)
        {
            client.ApplicationMessageReceivedAsync -= HandleMessageAsync;
        }

        _log.Info("MQTT disabled, publishing offline discovery and clearing the retained messages.");
        await PublishDiscoveryAsync(offline: true);
        var cleared = await ClearRetainedAsync();
        if (!cleared)
        {
            _log.Warning("Not every retained message could be taken off the broker: the connection to it was lost meanwhile.");
        }

        return cleared;
    }

    private async Task<bool> ClearRetainedAsync()
    {
        string[] topics = _role == CompanionRuntimeRole.Service
            ? IsTrayAppRunning() ? [ServiceStateTopic] : [ServiceStateTopic, UpdateStateTopic]
            : [$"hass.agent/devices/{TopicId}", AvailabilityTopic, UpdateStateTopic, UpdateDiscoveryTopic];

        var cleared = true;
        foreach (var topic in topics)
        {
            // Every one is tried, whatever became of the one before.
            cleared &= await PublishRawAsync(topic, null, retain: true);
        }

        return cleared;
    }

    private async Task PublishLegacyTopicCleanupAsync()
    {
        var legacyTopicId = _settings.DeviceName;
        if (string.IsNullOrWhiteSpace(legacyTopicId) ||
            string.Equals(legacyTopicId, TopicId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await PublishRawAsync($"hass.agent/devices/{legacyTopicId}", null, retain: true);
        await PublishRawAsync($"hass.agent/system/{legacyTopicId}/state", null, retain: true);
        await PublishRawAsync($"hass.agent/update/{legacyTopicId}/state", null, retain: true);
    }

    private async Task PublishMediaStateAsync(MediaStateMessage state)
    {
        await PublishJsonAsync($"hass.agent/media_player/{TopicId}/state", state, retain: false);
    }

    /// <summary>Publishes the device availability (online/offline) for HA's unavailable handling.</summary>
    private async Task PublishAvailabilityAsync(bool online)
    {
        if (_role != CompanionRuntimeRole.App)
        {
            return;
        }

        if (online)
        {
            // A new connection or an announcement, a moment after a goodbye: "here" waits.
            await PublishPresenceAsync(online: true);
            return;
        }

        if (_isOnWebSocket && _haWs is not null)
        {
            // Use None: a graceful offline must still send after the worker token is cancelled.
            await _haWs.PublishAvailabilityAsync(online, CancellationToken.None);
            return;
        }

        await PublishRawAsync(AvailabilityTopic, Encoding.UTF8.GetBytes(online ? "online" : "offline"), retain: true);
    }

    private async Task PublishUpdateLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            // The tray app owns the update entity while it runs; the service only stands in
            // for it, so that a PC nobody is logged in to still learns about a new release.
            // A failed check of the service's is not retried while the tray app checks for
            // itself: the usual wait applies, and no retry is used up by a skipped check.
            var deferToTrayApp = _role == CompanionRuntimeRole.Service && IsTrayAppRunning();
            var retry = !deferToTrayApp && !string.IsNullOrWhiteSpace(_lastUpdateState?.Error) && _updateRetries < MaxUpdateRetries;
            await Task.Delay(retry ? UpdateRetryInterval : UpdateCheckInterval, cancellationToken);
            if (_role == CompanionRuntimeRole.Service && IsTrayAppRunning())
            {
                continue;
            }

            if (retry)
            {
                await PublishUpdateRetryAsync(cancellationToken);
                continue;
            }

            await PublishUpdateStateAsync(forceCheck: true, cancellationToken);
        }
    }

    /// <summary>
    /// Keeps an update check's result, with what it was checked with, unless a check that started
    /// later has already given its own. A success also ends the one-minute retries.
    /// </summary>
    internal bool TryKeepUpdateResult(AppUpdateState result, UpdateCheckOrigin origin, DateTimeOffset checkedAt)
    {
        lock (_updateResultGate)
        {
            if (origin.StartedAt <= _acceptedCheckStart)
            {
                _log.Debug("Update check result not kept: a check started later already answered.");
                return false;
            }

            _acceptedCheckStart = origin.StartedAt;
            _lastUpdateState = result;
            _lastUpdateBeta = origin.Beta;
            _lastUpdateProxy = origin.Proxy;
            _lastUpdateCheck = checkedAt;
            if (string.IsNullOrWhiteSpace(result.Error))
            {
                _updateRetries = 0;
            }

            return true;
        }
    }

    /// <summary>
    /// The one-minute retry after a failed check. Decided in its turn, not before the wait for
    /// it: a check with the settings now that succeeded meanwhile (the About page's button, a
    /// reconnect) ends the failures, so nothing is looked up, no retry is used up, and the
    /// success goes out again. A success for other settings ends nothing.
    /// </summary>
    internal Task PublishUpdateRetryAsync(CancellationToken cancellationToken) =>
        PublishUpdateStateAsync(forceCheck: true, cancellationToken, isRetry: true);

    private async Task PublishUpdateStateAsync(bool forceCheck = false, CancellationToken cancellationToken = default, bool isRetry = false)
    {
        await _updatePublishLock.WaitAsync(cancellationToken);
        try
        {
            if (isRetry)
            {
                if (KeptUpdateStateForSettingsNow() is { } succeeded && string.IsNullOrWhiteSpace(succeeded.Error))
                {
                    forceCheck = false;
                }
                else
                {
                    _updateRetries++;
                }
            }

            // The switch as the file has it: another user's app may have changed it. The MQTT
            // discovery of the update entity carries the install command only while the switch
            // allows it, so it goes out again with the state. Before the state is chosen: the
            // settings may be saved anew while the discovery is on its way.
            if (RefreshRemoteInstallSwitch()
                && RepublishesUpdateDiscovery(_role, _isOnWebSocket && _haWs is not null, _discoveryPublished, OnBroker))
            {
                await PublishUpdateEntityDiscoveryAsync();
            }

            if (await CurrentUpdateStateAsync(forceCheck, cancellationToken) is not { } kept)
            {
                return;
            }

            // The connection this is for may be over by now, and its retained state taken off the
            // broker (MQTT turned off): it is not put back.
            cancellationToken.ThrowIfCancellationRequested();

            var state = ForHomeAssistant(kept, _settings);
            if (_isOnWebSocket && _haWs is not null)
            {
                await _haWs.PublishUpdateStateAsync(new
                {
                    serial_number = _settings.SerialNumber,
                    state
                }, cancellationToken);
                return;
            }

            await PublishJsonAsync(UpdateStateTopic, state, retain: true);
        }
        finally
        {
            _updatePublishLock.Release();
        }
    }

    /// <summary>
    /// In the publisher's turn: the kept result when it was checked with the channel and proxy
    /// saved now and is fresh enough, otherwise a check with them. A check during which they were
    /// changed again is followed by another; null when they keep changing (the next publish
    /// catches up).
    /// </summary>
    private async Task<AppUpdateState?> CurrentUpdateStateAsync(bool forceCheck, CancellationToken cancellationToken)
    {
        const int MaxChecks = 3;
        for (var checks = 0; ; checks++)
        {
            var now = DateTimeOffset.UtcNow;
            UpdateCheckOrigin origin;
            UpdateProxy proxy;
            // Only hit the GitHub API when forced (the 6-hour loop), for other settings, or once
            // the throttle window has elapsed; otherwise the cached result goes out again. This
            // keeps frequent reconnects from exhausting the unauthenticated GitHub rate limit (403).
            lock (SettingsStore.Gate)
            {
                origin = _settings.UpdateCheckOrigin();
                proxy = UpdateProxy.From(_settings);
                lock (_updateResultGate)
                {
                    if (!forceCheck
                        && _lastUpdateState is not null
                        && _lastUpdateBeta == origin.Beta
                        && _lastUpdateProxy == origin.Proxy
                        && now - _lastUpdateCheck < UpdateCheckThrottle)
                    {
                        return _lastUpdateState;
                    }
                }
            }

            if (checks == MaxChecks)
            {
                _log.Debug("Update state not sent: the channel or the proxy kept changing during the checks.");
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var result = await AppUpdateService.CheckAsync(_settings.SoftwareVersion, origin.Beta, proxy, cancellationToken);
            // A check cut short by the app stopping comes back as a failure: not a result.
            cancellationToken.ThrowIfCancellationRequested();
            // Stamped when it ended (the throttle counts from the answer); ordered by its start.
            TryKeepUpdateResult(result, origin, DateTimeOffset.UtcNow);
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                // The state still goes out, with the error in it; only the check failed.
                var again = _updateRetries < MaxUpdateRetries ? "; trying again in a minute" : string.Empty;
                _log.Warning($"Update check failed: {AppUpdateService.Explain(result.Error)}{again}");
            }

            // Round again: the kept result goes out if the settings are still the ones it was
            // checked with; otherwise it is checked again with the ones saved now.
            forceCheck = false;
        }
    }

    /// <summary>
    /// The update check result kept, when it was checked with the channel and proxy saved now;
    /// otherwise null, and it must not go to Home Assistant.
    /// </summary>
    internal AppUpdateState? KeptUpdateStateForSettingsNow()
    {
        lock (SettingsStore.Gate)
        {
            var beta = _settings.BetaUpdatesEnabled;
            var proxy = _settings.UpdateProxyKey();
            lock (_updateResultGate)
            {
                return _lastUpdateState is not null && _lastUpdateBeta == beta && _lastUpdateProxy == proxy
                    ? _lastUpdateState
                    : null;
            }
        }
    }

    /// <summary>
    /// Whether the MQTT discovery of the update entity goes out again after the switch
    /// changed. It is the tray app's to publish, and only its: the tray app hears from the
    /// integration whether the integration builds the entity itself (then the discovery is
    /// cleared instead), while the service is not told and never publishes it; from the
    /// service it would put a second update entity next to the integration's. Nor on the HA
    /// API, where there is no broker, nor before this connection's discovery went out.
    /// </summary>
    internal static bool RepublishesUpdateDiscovery(CompanionRuntimeRole role, bool onWebSocket, bool discoveryPublished, bool mqttConnected) =>
        role == CompanionRuntimeRole.App && !onWebSocket && discoveryPublished && mqttConnected;

    /// <summary>
    /// The update state as Home Assistant gets it: what the check found, and whether an
    /// install may be asked for from there (the About page's "updates only at this PC").
    /// </summary>
    internal static AppUpdateState ForHomeAssistant(AppUpdateState state, CompanionSettings settings) =>
        state with { RemoteInstall = !settings.RemoteUpdateInstallBlocked };

    private async Task PublishHomeAssistantUpdateDiscoveryAsync()
    {
        await PublishJsonAsync(
            UpdateDiscoveryTopic,
            UpdateDiscoveryFor(_settings, UpdateStateTopic, UpdateInstallTopic),
            retain: _settings.MqttRetainDiscovery);
    }

    /// <summary>
    /// Home Assistant's own MQTT discovery of the update entity (used when the integration
    /// does not build it). With updates only at the PC it carries no command topic, so the
    /// entity shows the new version and has no Install button.
    /// </summary>
    internal static MqttUpdateDiscoveryConfig UpdateDiscoveryFor(CompanionSettings settings, string stateTopic, string installTopic)
    {
        var remoteInstall = !settings.RemoteUpdateInstallBlocked;
        return new MqttUpdateDiscoveryConfig(
            Name: $"{AppIdentity.DisplayName} Update",
            UniqueId: $"{SanitizeDiscoveryId(settings.SerialNumber)}_hass_agent_net10_update",
            Device: new MqttDiscoveryDevice(
                Identifiers: [settings.SerialNumber],
                Name: settings.DeviceName,
                Manufacturer: settings.Manufacturer,
                Model: settings.Model,
                SoftwareVersion: settings.SoftwareVersion),
            StateTopic: stateTopic,
            ValueTemplate: "{{ value_json.installed_version }}",
            LatestVersionTopic: stateTopic,
            LatestVersionTemplate: "{{ value_json.latest_version }}",
            TitleTopic: stateTopic,
            TitleTemplate: "{{ value_json.title }}",
            ReleaseUrlTopic: stateTopic,
            ReleaseUrlTemplate: "{{ value_json.release_url }}",
            JsonAttributesTopic: stateTopic,
            CommandTopic: remoteInstall ? installTopic : null,
            PayloadInstall: remoteInstall ? "install" : null);
    }

    /// <summary>
    /// Requests an immediate (debounced) sensor publish. Called by interactive state
    /// sources (monitor power, session lock, AC/battery) so changes reach HA at once.
    /// </summary>
    public void TriggerPushUpdate()
    {
        if (_role != CompanionRuntimeRole.App)
        {
            return;
        }

        lock (_pushDebounceLock)
        {
            _pushDebounceTimer ??= new System.Threading.Timer(_ =>
            {
                try
                {
                    _pushSignal.Release();
                }
                catch (SemaphoreFullException)
                {
                    // A push is already pending; the loop will pick it up.
                }
            });
            _pushDebounceTimer.Change(PushDebounce, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Waits for either the poll delay or a push signal. Returns true if a push woke us.</summary>
    private async Task<bool> WaitForPushOrDelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var signalTask = _pushSignal.WaitAsync(cts.Token);
        var delayTask = Task.Delay(delay, cts.Token);
        var completed = await Task.WhenAny(signalTask, delayTask);

        cts.Cancel(); // cancel the loser so it doesn't linger / consume a permit later
        try
        {
            await Task.WhenAll(signalTask, delayTask);
        }
        catch
        {
            // Expected cancellation of the losing task.
        }

        return completed == signalTask && signalTask.IsCompletedSuccessfully;
    }

    // Reads and publishes the sensor state. A read failure (e.g. a transient COM/WMI
    // hiccup) must not kill the loop, so it is caught and logged with a full stack.
    internal async Task PublishSensorsAsync(IReadOnlySet<SensorPollingProfile> profiles, CancellationToken cancellationToken, bool pushOnly = false)
    {
        if (_systemMetricsService is null)
        {
            return;
        }

        JsonObject? message;
        try
        {
            message = ReadSensorPayload(profiles, pushOnly);
        }
        catch (Exception ex)
        {
            _log.Warning($"Sensor read failed, skipping this cycle: {ex}");
            return;
        }

        // A read that was stuck may come back when its connection is long over, and the next one
        // has sent newer values: what it read is not sent on that one.
        cancellationToken.ThrowIfCancellationRequested();

        if (message is not null)
        {
            await PublishJsonAsync($"hass.agent/sensors/{TopicId}/state", message, retain: false);
        }
    }

    /// <summary>The sensor values of this role, without the built-in sensors switched off for it.</summary>
    // pushOnly: a read for a push event takes the push-driven sensors alone.
    private JsonObject? ReadSensorPayload(IReadOnlySet<SensorPollingProfile> profiles, bool pushOnly = false)
    {
        var serviceRole = _role == CompanionRuntimeRole.Service;
        var message = _systemMetricsService?.Read(_settings.CustomSensors, serviceRole, profiles, _settings.BuiltInSensors, pushOnly);
        return message is null
            ? null
            : SensorPayloadFilter.WithoutDisabled(message, JsonOptions, _settings.BuiltInSensors, serviceRole);
    }

    // The sensor loops that have not ended yet: one, unless a read is stuck.
    private Task _sensorLoops = Task.CompletedTask;

    /// <summary>
    /// Runs the sensor loop of a connection. When the last connection's is still stuck in a
    /// read, this one starts after it: the connection is up meanwhile, but two reads at once
    /// would write over each other's values in the metrics service they share.
    /// </summary>
    internal Task RunSensorLoop(Func<CancellationToken, Task> loop, CancellationToken cancellationToken)
    {
        var before = _sensorLoops;
        var running = Task.Run(async () =>
        {
            await before.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            cancellationToken.ThrowIfCancellationRequested();
            await loop(cancellationToken);
        }, cancellationToken);

        // With the one before it, not in its place: should this connection end while it still
        // waits, the next one has the stuck read to wait for too.
        _sensorLoops = before.IsCompleted ? running : Task.WhenAll(before, running);
        return running;
    }

    private async Task PublishSystemSensorsLoopAsync(CancellationToken cancellationToken)
    {
        var intervals = new Dictionary<SensorPollingProfile, TimeSpan>
        {
            [SensorPollingProfile.Fast] = TimeSpan.FromSeconds(_settings.FastSensorIntervalSeconds),
            [SensorPollingProfile.Normal] = TimeSpan.FromSeconds(_settings.NormalSensorIntervalSeconds),
            [SensorPollingProfile.Hourly] = TimeSpan.FromSeconds(_settings.HourlySensorIntervalSeconds),
            [SensorPollingProfile.Startup] = Timeout.InfiniteTimeSpan
        };

        var now = DateTimeOffset.UtcNow;
        var nextDue = new Dictionary<SensorPollingProfile, DateTimeOffset>
        {
            [SensorPollingProfile.Fast] = now,
            [SensorPollingProfile.Normal] = now,
            [SensorPollingProfile.Hourly] = now,
            [SensorPollingProfile.Startup] = now
        };

        while (!cancellationToken.IsCancellationRequested)
        {
            now = DateTimeOffset.UtcNow;
            var dueProfiles = nextDue
                .Where(item => item.Value <= now)
                .Select(item => item.Key)
                .ToHashSet();

            if (dueProfiles.Count == 0)
            {
                var next = nextDue.Values.Min();
                var delay = next > now ? next - now : TimeSpan.FromSeconds(1);
                var pushed = await WaitForPushOrDelayAsync(delay, cancellationToken);
                if (pushed)
                {
                    // Interactive state changed — publish the push profiles immediately.
                    await PublishSensorsAsync(PushProfiles, cancellationToken, pushOnly: true);
                }

                continue;
            }

            await PublishSensorsAsync(dueProfiles, cancellationToken);

            foreach (var profile in dueProfiles)
            {
                if (intervals[profile] == Timeout.InfiniteTimeSpan)
                {
                    nextDue[profile] = DateTimeOffset.MaxValue;
                    continue;
                }

                nextDue[profile] = now + intervals[profile];
            }
        }
    }

    /// <summary>
    /// Builds the service's own status. "online" says whether the service is running;
    /// the descriptors say what it handles when it does, and are reported either way —
    /// an offline service that reported nothing would make Home Assistant delete its
    /// entities instead of showing them as unavailable. A capability the user actually
    /// turned off still reports as empty, so those entities do go away.
    /// </summary>
    private MqttServiceStatusMessage BuildServiceStatus(bool online)
    {
        var systemSensorsEnabled = _settings.MqttServiceSystemSensorsEnabled;

        return new MqttServiceStatusMessage(
            online,
            _role.Token(),
            BuildCommandDescriptors(_settings.ServiceCommands),
            systemSensorsEnabled,
            systemSensorsEnabled ? BuildCustomSensorDescriptors(serviceRole: true) : [],
            systemSensorsEnabled ? BuildStandardSensorDescriptors(serviceRole: true) : [],
            DateTimeOffset.UtcNow,
            BuildCustomCommandDescriptors(serviceRole: true));
    }

    private static IReadOnlyList<SystemCommandDescriptor> BuildCommandDescriptors(IEnumerable<string> commands)
    {
        return commands
            .Select(command => SystemCommandCatalog.TryNormalizeName(command, out var normalized) ? normalized : string.Empty)
            .Where(command => !string.IsNullOrEmpty(command))
            .Select(command => new SystemCommandDescriptor(
                command,
                Localization.Strings.GetHa($"Cmd.{command}"),
                command is "shutdown" or "restart" ? Localization.Strings.GetHa($"Cmd.{command}_comment") : null))
            .ToList();
    }

    private IReadOnlyList<BuiltInSensorDescriptor> BuildStandardSensorDescriptors(bool serviceRole)
    {
        var descriptors = _settings.BuiltInSensors
            .Where(sensor => serviceRole ? sensor.Service : sensor.TrayApp)
            .Select(sensor => BuiltInSensorCatalog.Find(sensor.Key))
            .Where(sensor => sensor is not null)
            .Select(sensor => new BuiltInSensorDescriptor(
                sensor!.Key,
                Localization.Strings.GetHa($"Sensor.{sensor.Key}"),
                SensorPollingProfiles.ToKey(BuiltInSensorCatalog.EffectiveProfile(sensor.Key, _settings.BuiltInSensors)),
                sensor.HasMultipleValues,
                sensor.DefaultAttributePath,
                sensor.AttributePaths,
                sensor.DeviceClass,
                sensor.Options))
            .ToList();

        // A renamed sensor is advertised under its key of before as well, with the same name:
        // an integration from before keeps its entity by it, a newer one folds it into the new.
        return descriptors.Concat(descriptors
            .Select(descriptor => (Descriptor: descriptor, Former: BuiltInSensorCatalog.FormerKey(descriptor.Key)))
            .Where(pair => pair.Former is not null)
            .Select(pair => pair.Descriptor with
            {
                Key = pair.Former!,
                DefaultAttributePath = pair.Descriptor.DefaultAttributePath is { } path ? pair.Former + path[pair.Descriptor.Key.Length..] : null,
                AttributePaths = pair.Descriptor.AttributePaths?.Select(path => pair.Former + path[pair.Descriptor.Key.Length..]).ToList(),
            }))
            .ToList();
    }

    /// <summary>
    /// What Home Assistant gets as a custom sensor's parameter. It only notices a change by
    /// it, and the discovery message is retained on the broker, where every client may read
    /// it: a command or script someone wrote (with a token or password typed into it, maybe)
    /// goes out as a short hash of it instead, which changes when it does.
    /// </summary>
    internal static string PublishedParameter(CustomSensorDefinition sensor) =>
        ServicePolicy.RunsSomething(sensor.Type)
            ? "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sensor.Parameter ?? string.Empty)))[..16]
            : sensor.Parameter;

    private IReadOnlyList<CustomSensorDescriptor> BuildCustomSensorDescriptors(bool serviceRole)
    {
        return _settings.CustomSensors
            .Where(sensor => sensor.Enabled && (serviceRole ? sensor.Service : sensor.TrayApp))
            .Select(sensor =>
            {
                // A user-set unit (e.g. °C on a command sensor) wins; disk_free keeps its
                // built-in GiB. Any sensor that carries a unit is a numeric measurement.
                var unit = !string.IsNullOrWhiteSpace(sensor.Unit)
                    ? sensor.Unit.Trim()
                    : (sensor.IsDiskFree ? "GiB" : null);

                return new CustomSensorDescriptor(
                sensor.Id,
                sensor.Type,
                sensor.Name,
                PublishedParameter(sensor),
                SensorPollingProfiles.NormalizeKey(sensor.PollingProfile, SensorPollingProfile.Normal),
                unit,
                // A class from the unit: a °C sensor then shows as °F where that is the custom.
                CustomSensorUnits.DeviceClassFor(unit),
                unit is not null ? "measurement" : null,
                sensor.Type switch
                {
                    CustomSensorTypes.ProcessRunning => "mdi:application-cog",
                    CustomSensorTypes.ServiceStatus => "mdi:cog-sync",
                    CustomSensorTypes.DiskFree => "mdi:harddisk",
                    CustomSensorTypes.BuiltInAttribute => "mdi:table-column-plus-after",
                    CustomSensorTypes.Command => "mdi:console",
                    CustomSensorTypes.CommandPowerShell => "mdi:powershell",
                    CustomSensorTypes.CommandPwsh => "mdi:powershell",
                    CustomSensorTypes.LibreHardwareMonitor => "mdi:chip",
                    _ => "mdi:gauge"
                });
            })
            .ToList();
    }

    private bool ShouldPublishSystemSensors()
    {
        return _role == CompanionRuntimeRole.Service
            ? _settings.MqttServiceSystemSensorsEnabled
            : _settings.MqttSystemSensorsEnabled;
    }

    /// <summary>
    /// Decides what an incoming button command means and runs it: a user-defined custom
    /// command, an enabled built-in system command, or neither. Every transport routes
    /// through here — MQTT and the HA API WebSocket each used to carry their own copy of
    /// this decision, and the WebSocket one silently never ran custom commands (#26).
    /// </summary>
    private async Task ExecuteButtonCommandAsync(SystemCommandMessage command, bool serviceRole, string transport)
    {
        var scope = serviceRole ? "system service" : "tray app";
        try
        {
            var commandName = GetSystemCommandName(command);
            if (commandName is null)
            {
                _log.Warning($"Received empty {scope} command over {transport}.");
                return;
            }

            // Internal, like install_update: the "Check for updates" button next to the
            // update entity in Home Assistant. Not on the command list, so nothing to enable.
            if (commandName == "update_check")
            {
                _log.Info($"Update check requested from Home Assistant over {transport}.");
                await PublishUpdateStateAsync(
                    forceCheck: AppUpdateService.IsRequestedCheckDue(_lastUpdateCheck, DateTimeOffset.UtcNow),
                    _cts?.Token ?? CancellationToken.None);
                return;
            }

            // The "Display" light of the integration. Not on the command list: it belongs to
            // the display brightness sensor, and is only honoured while that sensor is on.
            if (commandName is "set_brightness" or "display_on" or "display_off")
            {
                await HandleDisplayCommandAsync(commandName, command.Value, serviceRole, transport);
                return;
            }

            // The audio selects of the integration. Like the display commands: they belong to
            // a sensor, and are only honoured while that sensor is on.
            if (commandName is "set_audio_output" or "set_audio_input")
            {
                HandleAudioDeviceCommand(commandName, command.Text, serviceRole, transport);
                return;
            }

            if (commandName == "set_app_volume")
            {
                HandleAppVolumeCommand(command, serviceRole, transport);
                return;
            }

            // The volume and mute entities of the audio devices chosen for Home Assistant.
            if (commandName is "set_device_volume" or "set_device_mute")
            {
                HandleDeviceLevelCommand(commandName, command, serviceRole, transport);
                return;
            }

            var customCommand = FindCustomCommand(commandName, serviceRole);
            if (customCommand is not null)
            {
                await _systemCommandService.RunCustomCommandAsync(customCommand);
                return;
            }

            var enabled = serviceRole
                ? _settings.IsServiceCommandEnabled(commandName)
                : _settings.IsTrayAppCommandEnabled(commandName);
            if (!enabled)
            {
                _log.Warning($"Unsupported {scope} command received over {transport}: {commandName}");
                return;
            }

            // Not a command of the system: the tray app answers it with a picture.
            if (commandName == SystemCommandCatalog.Screenshot)
            {
                await SendScreenshotAsync(transport);
                return;
            }

            await _systemCommandService.HandleCommandAsync(command, transport);
        }
        catch (Exception ex)
        {
            // The WebSocket transport invokes this without an outer handler.
            _log.Warning($"Failed to run {scope} command from {transport}: {ex.Message}");
        }
    }

    // One screenshot at a time, and no more often than this: a button held down or an
    // automation in a loop does not turn the PC into a camera.
    private static readonly TimeSpan ScreenshotInterval = TimeSpan.FromSeconds(1);
    private int _screenshotRunning;
    private long _lastScreenshotTicks;

    /// <summary>
    /// Takes a screenshot and sends it to Home Assistant on the transport in use. Only ever
    /// called for the Screenshot command, which is off until it is ticked on this PC.
    /// </summary>
    private async Task SendScreenshotAsync(string transport)
    {
        if (_role != CompanionRuntimeRole.App)
        {
            _log.Warning($"Screenshot asked for over {transport}, but only the tray app has a screen to take it of.");
            return;
        }

        if (Interlocked.CompareExchange(ref _screenshotRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var now = Environment.TickCount64;
            var last = Interlocked.Read(ref _lastScreenshotTicks);
            if (last != 0 && now - last < ScreenshotInterval.TotalMilliseconds)
            {
                return;
            }

            Interlocked.Exchange(ref _lastScreenshotTicks, now);

            // What it was asked on: this run of the connection, and over the HA API this very
            // connection. Saving the settings ends the run and starts another, maybe to another
            // Home Assistant or broker; a picture taken meanwhile is not sent there.
            var run = _cts;
            var haWs = _isOnWebSocket ? _haWs : null;
            var overWebSocket = haWs is not null;
            var limit = PayloadLimit(overWebSocket ? null : _brokerMaximumPacketSize);
            Screenshot? shot;
            try
            {
                // Off the message loop: a large desktop takes a moment to scale and pack.
                shot = await Task.Run(() => ScreenCapture.Take(
                    _settings.ScreenshotMonitor,
                    _settings.ScreenshotMaxWidth,
                    _settings.ScreenshotQuality,
                    limit));
            }
            catch (Exception ex)
            {
                // The lock screen and the secure desktop of a UAC prompt cannot be read.
                _log.Warning($"Screenshot not taken: {ex.Message}");
                return;
            }

            if (shot is null)
            {
                _log.Warning($"Screenshot not sent: it does not fit in {limit / 1024} KB even at its smallest.");
                return;
            }

            if (!ScreenshotStillHasItsConnection(run, _cts, haWs, _haWs))
            {
                _log.Info("Screenshot not sent: the connection it was asked on has ended meanwhile.");
                return;
            }

            if (overWebSocket)
            {
                if (!await haWs!.PublishScreenshotAsync(shot.Jpeg, run!.Token))
                {
                    _log.Warning("Screenshot not sent: over the HA API it needs the integration 10.13.1 or newer.");
                    return;
                }
            }
            else
            {
                await PublishRawAsync($"hass.agent/screenshot/{TopicId}/image", shot.Jpeg, retain: false);
            }

            _log.Info($"Screenshot sent to Home Assistant over {transport}: {shot.Width}x{shot.Height}, {shot.Jpeg.Length / 1024} KB, quality {shot.Quality}.");
        }
        finally
        {
            Interlocked.Exchange(ref _screenshotRunning, 0);
        }
    }

    /// <summary>
    /// Whether a screenshot that is ready may still go out: the run of the connection it was
    /// asked on is the one that is on now, and over the HA API so is that very connection.
    /// Saving the settings ends the run and starts another, with what is set then: another
    /// Home Assistant or broker, maybe. A connection that dropped and came back within the
    /// same run went to the same Home Assistant with the same settings, where the picture
    /// was asked for: that one is not a reason to drop it.
    /// </summary>
    internal static bool ScreenshotStillHasItsConnection(
        CancellationTokenSource? askedOnRun, CancellationTokenSource? runNow, object? askedOnHaApi, object? haApiNow) =>
        askedOnRun is not null
        && !askedOnRun.IsCancellationRequested
        && ReferenceEquals(askedOnRun, runNow)
        && (askedOnHaApi is null || ReferenceEquals(askedOnHaApi, haApiNow));

    // The volume and the mute of an audio device chosen for Home Assistant.
    private void HandleDeviceLevelCommand(string commandName, SystemCommandMessage command, bool serviceRole, string transport)
    {
        var device = DeviceOfCommand(_settings, serviceRole, command.Text);
        if (device is null)
        {
            _log.Warning($"{commandName} received over {transport} for an audio device that is not chosen for Home Assistant in the tray app, or while the tray app's system sensors are off.");
            return;
        }

        var done = commandName == "set_device_volume"
            ? command.Value is { } volume && _systemCommandService.SetDeviceVolume(device.Id, volume)
            : command.Muted is { } muted && _systemCommandService.SetDeviceMuted(device.Id, muted);
        if (!done)
        {
            _log.Warning($"{commandName}: '{device.Name}' is not connected, or the command carried no value.");
        }

        TriggerPushUpdate();
    }

    // The hass_agent.set_app_volume service: belongs to the audio sessions sensor.
    private void HandleAppVolumeCommand(SystemCommandMessage command, bool serviceRole, string transport)
    {
        var enabled = !serviceRole && _settings.BuiltInSensors.Any(sensor =>
            string.Equals(sensor.Key, "audio_sessions", StringComparison.OrdinalIgnoreCase) && sensor.TrayApp);
        if (!enabled)
        {
            _log.Warning($"set_app_volume received over {transport}, but the audio sessions sensor is not enabled in the tray app.");
            return;
        }

        var app = command.Text?.Trim();
        if (string.IsNullOrEmpty(app) || (command.Value is null && command.Muted is null))
        {
            return;
        }

        if (!_systemCommandService.SetAppVolume(app, command.Value, command.Muted))
        {
            _log.Warning($"set_app_volume: '{app}' has no audio session on the default playback device.");
        }

        TriggerPushUpdate();
    }

    private void HandleAudioDeviceCommand(string commandName, string? deviceName, bool serviceRole, string transport)
    {
        var output = commandName == "set_audio_output";
        var sensorKey = output ? "audio_output_device" : "audio_input_device";
        var enabled = !serviceRole && _settings.BuiltInSensors.Any(sensor =>
            string.Equals(sensor.Key, sensorKey, StringComparison.OrdinalIgnoreCase) && sensor.TrayApp);
        if (!enabled)
        {
            _log.Warning($"Audio command '{commandName}' received over {transport}, but the {sensorKey} sensor is not enabled in the tray app.");
            return;
        }

        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return;
        }

        var changed = output
            ? _systemCommandService.SetAudioOutput(deviceName.Trim())
            : _systemCommandService.SetAudioInput(deviceName.Trim());
        if (!changed)
        {
            _log.Warning($"Audio command '{commandName}': there is no active device named '{deviceName}'.");
        }

        TriggerPushUpdate();
    }

    private async Task HandleDisplayCommandAsync(string commandName, int? value, bool serviceRole, string transport)
    {
        var enabled = !serviceRole && _settings.BuiltInSensors.Any(sensor =>
            string.Equals(sensor.Key, "display_brightness", StringComparison.OrdinalIgnoreCase) && sensor.TrayApp);
        if (!enabled)
        {
            _log.Warning($"Display command '{commandName}' received over {transport}, but the display brightness sensor is not enabled in the tray app.");
            return;
        }

        if (commandName == "display_off")
        {
            // The light's own "off": it does not depend on the Monitor off button being enabled.
            await _systemCommandService.HandleCommandAsync(new SystemCommandMessage("monitor_off", Force: false, Time: 0, Comment: null, RestartCancel: false), transport);
            TriggerPushUpdate();
            return;
        }

        if (commandName == "display_on")
        {
            SystemCommandService.WakeMonitor();
        }

        if (value is { } percent)
        {
            QueueBrightness(percent);
            return;
        }

        TriggerPushUpdate();
    }

    // Setting the brightness can take a while (DDC/CI talks to the monitor over a slow bus),
    // and a slider sends a burst of values. The message loop only leaves the newest value
    // here; one worker applies it, so nothing queues up behind the display.
    private int _brightnessRequest = -1;
    private int _brightnessWorkerRunning;

    private void QueueBrightness(int percent)
    {
        Interlocked.Exchange(ref _brightnessRequest, Math.Clamp(percent, 0, 100));
        if (Interlocked.CompareExchange(ref _brightnessWorkerRunning, 1, 0) == 0)
        {
            _ = Task.Run(ApplyBrightnessRequests);
        }
    }

    private void ApplyBrightnessRequests()
    {
        try
        {
            while (true)
            {
                var percent = Interlocked.Exchange(ref _brightnessRequest, -1);
                if (percent < 0)
                {
                    break;
                }

                if (!DisplayBrightness.Set(percent))
                {
                    _log.Info("Brightness was asked for, but no display here can be adjusted (neither a built-in panel nor a DDC/CI monitor).");
                }
            }

            // The new value should be in Home Assistant right away, not at the next poll.
            TriggerPushUpdate();
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to set the display brightness: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _brightnessWorkerRunning, 0);

            // A value that arrived after the loop saw none, and before the flag was cleared.
            if (Volatile.Read(ref _brightnessRequest) >= 0
                && Interlocked.CompareExchange(ref _brightnessWorkerRunning, 1, 0) == 0)
            {
                _ = Task.Run(ApplyBrightnessRequests);
            }
        }
    }

    private static string? GetSystemCommandName(SystemCommandMessage message)
    {
        return message.RestartCancel
            ? "restart_cancel"
            : message.Command?.Trim().ToLowerInvariant();
    }

    // The audio devices chosen for a volume and a mute entity of their own. Their values go with
    // the tray app's sensors, so they are told of only while those are on.
    internal static IReadOnlyList<Media.AudioDeviceDescriptor> AudioDevicesFor(CompanionSettings settings, bool systemSensorsEnabled)
    {
        return systemSensorsEnabled
            ? settings.AudioLevelDevices
                .Select(device => new Media.AudioDeviceDescriptor(device.Id, device.Name, device.Kind))
                .ToList()
            : [];
    }

    // The device a set_device_volume or set_device_mute command is for. Only the tray app sets
    // one, and only a device that is chosen in the settings: the id in the command picks one of
    // those, it does not name a device of the PC. Like the other commands that belong to a
    // sensor, it is honoured only while the tray app's sensors are on: with them off Home
    // Assistant is told of no device, and has no entity to set one with.
    internal static Media.AudioLevelDevice? DeviceOfCommand(CompanionSettings settings, bool serviceRole, string? id)
    {
        return serviceRole || !settings.MqttSystemSensorsEnabled
            ? null
            : Media.AudioLevelDevices.Chosen(settings.AudioLevelDevices, id);
    }

    private IReadOnlyList<HotkeyDescriptor> BuildHotkeyDescriptors()
    {
        return _settings.Hotkeys
            .Where(hotkey => hotkey.Enabled)
            .Select(hotkey => new HotkeyDescriptor(hotkey.Id, hotkey.Name, hotkey.Keys))
            .ToList();
    }

    /// <summary>A registered hotkey was pressed: an event for Home Assistant, on the active transport.</summary>
    public async Task PublishHotkeyAsync(HotkeyDefinition hotkey)
    {
        _log.Info($"Hotkey pressed: {hotkey.Name} ({hotkey.Keys})");
        try
        {
            if (_isOnWebSocket && _haWs is not null)
            {
                await _haWs.PublishHotkeyAsync(hotkey, _cts?.Token ?? CancellationToken.None);
                return;
            }

            await PublishJsonAsync(
                $"hass.agent/hotkeys/{TopicId}/pressed",
                new HotkeyMessage(_settings.DeviceName, hotkey.Id, hotkey.Name, hotkey.Keys, DateTimeOffset.UtcNow),
                retain: false);
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to send the hotkey '{hotkey.Name}' to Home Assistant: {ex.Message}");
        }
    }

    private IReadOnlyList<CustomCommandDescriptor> BuildCustomCommandDescriptors(bool serviceRole)
    {
        return _settings.CustomCommands
            .Where(command => command.Enabled && (serviceRole ? command.Service : command.TrayApp))
            .Select(command => new CustomCommandDescriptor(command.Id, command.Name))
            .ToList();
    }

    private CustomCommandDefinition? FindCustomCommand(string id, bool serviceRole)
    {
        return _settings.CustomCommands.FirstOrDefault(command =>
            command.Enabled &&
            (serviceRole ? command.Service : command.TrayApp) &&
            string.Equals(command.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    private async Task PublishJsonAsync(string topic, object payload, bool retain)
    {
        if (_outbox is not null)
        {
            await _outbox(topic, JsonSerializer.Serialize(payload, JsonOptions), retain);
            return;
        }

        var client = _client;
        if (client is not { IsConnected: true })
        {
            return;
        }

        var json = JsonSerializer.Serialize(payload, JsonOptions);
        var message = _factory.CreateApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(json)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .WithRetainFlag(retain)
            .Build();

        if (await TryPublishAsync(client, message, topic))
        {
            _log.Debug($"MQTT → {topic} ({json.Length} B)");
        }
    }

    /// <summary>
    /// The broker's Maximum Packet Size from its MQTT 5 CONNACK, or null when it set none.
    /// MQTTnet reports a CONNACK without the property as 0 (its packet field is a plain uint),
    /// and MQTT 5 does not allow 0 as a value (3.2.2.3.6): 0 is "no limit". Taken as a limit,
    /// it left no room for any picture with every broker that sets none.
    /// </summary>
    internal static uint? BrokerPacketLimit(uint? fromConnAck) => fromConnAck is null or 0 ? null : fromConnAck;

    /// <summary>
    /// How large a picture may be to be sent: the app's own limit, or the broker's when that
    /// is lower (MQTT 5 CONNACK), less the room for the topic and the packet header.
    /// </summary>
    internal static long PayloadLimit(uint? brokerMaximumPacketSize)
    {
        var limit = (long)MaxThumbnailBytes;
        if (brokerMaximumPacketSize is { } brokerLimit)
        {
            // A limit smaller than the header room leaves no room at all.
            limit = Math.Min(limit, Math.Max(0L, (long)brokerLimit - ThumbnailPacketOverhead));
        }

        return limit;
    }

    /// <summary>
    /// A thumbnail over the limit is dropped here rather than sent: the broker would close
    /// the connection for it, the reconnect would send the same picture again, and every
    /// entity would flap with the Last Will for as long as the track plays.
    /// </summary>
    private bool ThumbnailFits(byte[]? thumbnail, uint? brokerMaximumPacketSize)
    {
        if (thumbnail is null)
        {
            return true;
        }

        var limit = PayloadLimit(brokerMaximumPacketSize);
        if (thumbnail.Length <= limit)
        {
            return true;
        }

        var whose = brokerMaximumPacketSize is { } broker && limit < MaxThumbnailBytes
            ? $"the {limit} bytes the MQTT broker's packet limit of {broker} bytes leaves"
            : $"the {limit / 1024} KB limit";
        _log.Warning($"Media thumbnail skipped: {thumbnail.Length / 1024} KB is over {whose}.");
        return false;
    }

    /// <summary>Publishes the bytes as they are; false when the message did not go out.</summary>
    private async Task<bool> PublishRawAsync(string topic, byte[]? payload, bool retain)
    {
        if (_outbox is not null)
        {
            var text = payload is null ? null : System.Text.Encoding.UTF8.GetString(payload);
            if (OutboxDrops?.Invoke(topic, text) == true)
            {
                return false;
            }

            await _outbox(topic, text, retain);
            return true;
        }

        var client = _client;
        if (client is not { IsConnected: true })
        {
            return false;
        }

        var message = _factory.CreateApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload ?? [])
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce)
            .WithRetainFlag(retain)
            .Build();

        return await TryPublishAsync(client, message, topic);
    }

    /// <summary>
    /// Publishes with a caller-side timeout. MQTTnet's PublishAsync can get stuck in a
    /// way its own cancellation token does not unblock, which would freeze every
    /// publisher (sensors, media) on the shared client. Task.WhenAny guarantees we
    /// return after the timeout regardless; a stuck publish is orphaned and the run
    /// loop is told to reconnect via _forceReconnect.
    /// </summary>
    internal async Task<bool> TryPublishAsync(IMqttClient client, MqttApplicationMessage message, string topic)
    {
        if (!await _publishLock.WaitAsync(PublishTimeout))
        {
            _log.Warning($"MQTT publish lock stuck >{PublishTimeout.TotalSeconds:0}s before {topic}; forcing reconnect.");
            ForceReconnect(client);
            return false;
        }

        try
        {
            Task publishTask;
            try
            {
                publishTask = client.PublishAsync(message, CancellationToken.None);
            }
            catch (Exception ex)
            {
                NoteSent(message, "threw");
                _log.Warning($"MQTT publish to {topic} threw ({ex.GetType().Name}); forcing reconnect.");
                ForceReconnect(client);
                return false;
            }

            var winner = await Task.WhenAny(publishTask, Task.Delay(PublishTimeout));
            if (winner != publishTask)
            {
                // Stuck publish — leave it orphaned (observe its exception later) and reconnect.
                _ = publishTask.ContinueWith(static t => { _ = t.Exception; }, TaskScheduler.Default);
                NoteSent(message, "stuck");
                _log.Warning($"MQTT publish to {topic} stuck >{PublishTimeout.TotalSeconds:0}s; forcing reconnect.");
                _packetCheck?.Dump("publish-stuck");
                ForceReconnect(client);
                return false;
            }

            try
            {
                await publishTask;
                NoteSent(message, "ok");
                return true;
            }
            catch (Exception ex)
            {
                NoteSent(message, "failed");
                _log.Warning($"MQTT publish to {topic} failed ({ex.GetType().Name}: {ex.Message}); forcing reconnect.");
                _packetCheck?.Dump("publish-failed");
                ForceReconnect(client);
                return false;
            }
        }
        finally
        {
            _publishLock.Release();
        }
    }

    /// <summary>For the tests: the client in use, and whether the loop was told to connect again.</summary>
    internal IMqttClient? ClientInUse { set => _client = value; }

    internal bool ReconnectForced => _forceReconnect;

    /// <summary>
    /// The connection loop is to connect again, when the client that failed is the one in use:
    /// a publish left behind on an earlier one says nothing about the connection there is now.
    /// </summary>
    private void ForceReconnect(IMqttClient client)
    {
        if (ReferenceEquals(client, _client))
        {
            _forceReconnect = true;
        }
    }

    /// <summary>Keeps the last few publishes (time, topic, size, outcome) for the disconnect log.</summary>
    private void NoteSent(MqttApplicationMessage message, string outcome)
    {
        var topic = message.Topic.Replace(TopicId, "{id}", StringComparison.Ordinal);
        var entry = $"{DateTime.Now:HH:mm:ss.fff} {topic} {message.Payload.Length} B {outcome}";
        lock (_recentPublishes)
        {
            _recentPublishes.Enqueue(entry);
            while (_recentPublishes.Count > 10)
            {
                _recentPublishes.Dequeue();
            }
        }
    }

    private static string ReadPayload(MqttApplicationMessage message)
    {
        return Encoding.UTF8.GetString(message.Payload.ToArray());
    }

    private static string SanitizeDiscoveryId(string value)
    {
        var id = new string(value
            .Trim()
            .ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '_')
            .ToArray());

        return string.IsNullOrWhiteSpace(id) ? "hass_agent_net10" : id;
    }

    private string TopicId => _settings.SerialNumber;

    private string ServiceStateTopic => $"hass.agent/system/{TopicId}/state";

    private string ServiceCommandTopic => $"hass.agent/system/{TopicId}/cmd";

    private string UpdateStateTopic => $"hass.agent/update/{TopicId}/state";

    private string UpdateInstallTopic => $"hass.agent/update/{TopicId}/install";
    private string IntegrationInfoTopic => $"hass.agent/integration/{TopicId}";
    private string UpdateDiscoveryTopic => $"homeassistant/update/{SanitizeDiscoveryId(_settings.SerialNumber)}/hass_agent_net10/config";

    private string PersistentNotificationTopic => $"hass.agent/persistent_notification/{TopicId}";

    private string AvailabilityTopic => $"hass.agent/devices/{TopicId}/availability";
}

internal sealed record MqttDiscoveryMessage(
    [property: JsonPropertyName("serial_number")] string SerialNumber,
    [property: JsonPropertyName("device")] DeviceInfoResponse Device,
    [property: JsonPropertyName("apis")] ApiCapabilitiesResponse Apis);

internal sealed record HotkeyMessage(
    [property: JsonPropertyName("device_name")] string DeviceName,
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("hotkey")] string Hotkey,
    [property: JsonPropertyName("keys")] string Keys,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt);

internal sealed record NotificationActionMessage(
    [property: JsonPropertyName("device_name")] string DeviceName,
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("input")] IReadOnlyDictionary<string, string>? Input);

internal sealed record MqttServiceStatusMessage(
    [property: JsonPropertyName("online")] bool Online,
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("commands")] IReadOnlyList<SystemCommandDescriptor> Commands,
    [property: JsonPropertyName("system_sensors")] bool SystemSensors,
    [property: JsonPropertyName("custom_sensors")] IReadOnlyList<CustomSensorDescriptor> CustomSensors,
    [property: JsonPropertyName("standard_sensors")] IReadOnlyList<BuiltInSensorDescriptor> StandardSensors,
    [property: JsonPropertyName("published_at")] DateTimeOffset PublishedAt,
    [property: JsonPropertyName("custom_commands")] IReadOnlyList<CustomCommandDescriptor>? CustomCommands = null);

internal sealed record MqttUpdateDiscoveryConfig(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("unique_id")] string UniqueId,
    [property: JsonPropertyName("device")] MqttDiscoveryDevice Device,
    [property: JsonPropertyName("state_topic")] string StateTopic,
    [property: JsonPropertyName("value_template")] string ValueTemplate,
    [property: JsonPropertyName("latest_version_topic")] string LatestVersionTopic,
    [property: JsonPropertyName("latest_version_template")] string LatestVersionTemplate,
    [property: JsonPropertyName("title_topic")] string TitleTopic,
    [property: JsonPropertyName("title_template")] string TitleTemplate,
    [property: JsonPropertyName("release_url_topic")] string ReleaseUrlTopic,
    [property: JsonPropertyName("release_url_template")] string ReleaseUrlTemplate,
    [property: JsonPropertyName("json_attributes_topic")] string JsonAttributesTopic,
    // Both left out (null) when updates are installed only at the PC: without a command
    // topic Home Assistant's discovered update entity has no Install button.
    [property: JsonPropertyName("command_topic")] string? CommandTopic,
    [property: JsonPropertyName("payload_install")] string? PayloadInstall);

internal sealed record PersistentNotificationMessage(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("message")] string Message);

internal sealed record MqttDiscoveryDevice(
    [property: JsonPropertyName("identifiers")] IReadOnlyList<string> Identifiers,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("manufacturer")] string Manufacturer,
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("sw_version")] string SoftwareVersion);
