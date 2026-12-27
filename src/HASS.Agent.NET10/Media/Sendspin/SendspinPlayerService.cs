using System.Net.Sockets;
using Microsoft.Win32;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Runtime;
using Microsoft.Extensions.Logging;
using Sendspin.SDK.Audio;
using Sendspin.SDK.Client;
using Sendspin.SDK.Connection;
using Sendspin.SDK.Connection.Noise;
using Sendspin.SDK.Models;
using Sendspin.SDK.Protocol.Messages;
using Sendspin.SDK.Synchronization;

namespace HASS.Agent.Companion.Media.Sendspin;

internal enum SendspinState
{
    Off,
    Starting,

    /// <summary>Listening and advertised on the network; no Music Assistant has connected yet.</summary>
    WaitingForServer,

    /// <summary>Connecting to the address in the settings.</summary>
    Connecting,

    /// <summary>A Music Assistant is connected but the player is not paired with it yet.</summary>
    NeedsPairing,
    Connected,
    Playing,

    /// <summary>Music Assistant plays to the player, but there is no output device to hear it on.</summary>
    NoOutputDevice,

    /// <summary>The port is taken: most likely the player of another Windows user's app, or another Sendspin player.</summary>
    PortInUse,

    /// <summary>The Music Assistant is older than the encrypted Sendspin protocol (before 2.10.7).</summary>
    ServerTooOld,

    /// <summary>The address to connect to is not one.</summary>
    InvalidAddress,

    /// <summary>This app is not in the session at the PC's own screen; the one that is plays.</summary>
    NotAtConsole,

    /// <summary>The player has no keys yet, and this Windows account may not write them (a kiosk user).</summary>
    ReadOnly,
    Failed
}

internal sealed record SendspinStatus(
    SendspinState State,
    string? ServerName = null,
    string? Title = null,
    string? Artist = null,
    string? Device = null,
    string? Detail = null);

/// <summary>
/// The PC as a Sendspin player of Music Assistant, in the tray app. Music Assistant finds it on
/// the network (mDNS, port 8928) and connects to it, or it connects to the address in the
/// settings; either way it pairs with a token the user takes to Music Assistant, and plays what
/// the server sends in sync with the rest of its group.
///
/// The PC is the player, not a Windows user: one identity for the PC, and only the app in the
/// session at the PC's own screen (the console) plays. Another user's session, or one over Remote
/// Desktop, stays quiet, so there are never two players of one PC, and the sound comes out of the
/// PC's speakers. A switch of users moves the player to the new console session.
///
/// How the player says goodbye matters to Music Assistant: after "restart" it keeps the player
/// warm and takes it back when it connects again (or connects to it again itself), and the group
/// plays on; after "shutdown" the player is gone at once, and a group it led stops. So a stop that
/// the player comes back from (a user switch, a change of its settings) says restart, and only
/// turning it off or closing the app says shutdown.
///
/// The SDK does the protocol, the clock sync and the decoding; this class starts and stops it by
/// the settings, keeps a status for the settings window and turns the player down while an
/// announcement of the app plays.
/// </summary>
internal sealed class SendspinPlayerService : IAsyncDisposable
{
    public const int ListenPort = 8928;
    public const int DefaultServerPort = 8927;
    public const string SendspinPath = "/sendspin";

    // What the player says it can hold; the buffer is given the same, the SDK derives
    // the byte figure it announces from it.
    private const int BufferCapacityMs = 30_000;

    private static readonly TimeSpan PortRetryInterval = TimeSpan.FromSeconds(30);

    private readonly CompanionSettings _settings;
    private readonly FileLog _log;
    private readonly string? _settingsFile;
    private readonly SemaphoreSlim _transition = new(1, 1);
    private readonly object _statusGate = new();

    private Session? _session;
    private Config? _running;
    private SendspinStatus _status = new(SendspinState.Off);
    private float _duck = 1f;
    private bool _disposed;

    /// <param name="settingsFile">
    /// The settings file, read again for the player's settings when the console session changes:
    /// they may have been changed meanwhile by the app of another Windows user (a kiosk PC is set
    /// up from an administrator's session, and the kiosk user's app plays). Null: never read again.
    /// </param>
    public SendspinPlayerService(CompanionSettings settings, FileLog log, string? settingsFile = null)
    {
        _settings = settings;
        _log = log;
        _settingsFile = settingsFile;
        if (settingsFile is not null)
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }
    }

    /// <summary>Whether this app runs in the session at the PC's own screen. Replaced by the tests.</summary>
    internal static Func<bool> IsAtConsole { get; set; } = () =>
        // No console session at all (0xFFFFFFFF, while one is switching) is no match either.
        System.Diagnostics.Process.GetCurrentProcess().SessionId == (int)WTSGetActiveConsoleSessionId();

    public SendspinStatus Status
    {
        get
        {
            lock (_statusGate)
            {
                return _status;
            }
        }
    }

    /// <summary>Raised on any thread when <see cref="Status"/> changes.</summary>
    public event EventHandler? StatusChanged;

    /// <summary>Starts, stops or restarts the player for the settings as they are now.</summary>
    public async Task ApplySettingsAsync()
    {
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            var wanted = Config.From(_settings, IsAtConsole());

            // A player that could not start (the port taken, no keys this account may write, a
            // failure, not the session at the screen) is tried again on a save of the same
            // settings: whatever was in the way may be gone by now.
            // ServerTooOld waits five minutes between its tries: a save tries at once, for a
            // server updated meanwhile. NeedsPairing is not stuck: the server is connected and
            // waits for the token (a restart would break the pairing off), or is dialed again
            // in 15 s by the connect loop.
            var stuck = Status.State is SendspinState.PortInUse or SendspinState.ReadOnly or SendspinState.Failed
                or SendspinState.NotAtConsole or SendspinState.ServerTooOld;
            if (wanted == _running && !stuck)
            {
                return;
            }

            if (!stuck && _running is not null && _session is not null && wanted.Enabled && wanted with { Device = _running.Device } == _running)
            {
                // Only the output device changed: the output is built again, the connection stays.
                _running = wanted;
                await _session.SwitchDeviceAsync().ConfigureAwait(false);
                return;
            }

            await StopSessionAsync(wanted.Enabled ? GoodbyeReasons.Restart : GoodbyeReasons.Shutdown).ConfigureAwait(false);
            _running = wanted;
            if (!wanted.Enabled)
            {
                SetStatus(new SendspinStatus(SendspinState.Off));
                return;
            }

            if (!wanted.AtConsole)
            {
                if (Status.State != SendspinState.NotAtConsole)
                {
                    _log.Info("Sendspin: not the session at the PC's screen; the player is left to the one that is.");
                }

                SetStatus(new SendspinStatus(SendspinState.NotAtConsole));
                RecheckConsoleLater();
                return;
            }

            await StartSessionAsync(wanted).ConfigureAwait(false);
        }
        finally
        {
            _transition.Release();
        }
    }

    /// <summary>
    /// The pairing token to enter in Music Assistant: the player's public key and its Pairing
    /// PSK in one string. Made on first use and the same afterwards, also while the player is off.
    /// </summary>
    public string GetPairingToken() => WithPairing(p => p.EnsurePairingPsk());

    /// <summary>A new pairing token; the old one no longer pairs. Pairings already made stay.</summary>
    public string RotatePairingToken() => WithPairing(p => p.RotatePairingPsk());

    // The token comes from the running player, which holds the store; while it is off, from a
    // client that is never connected, over the same identity and store.
    private string WithPairing(Func<IPairingTokenSource, string> operation)
    {
        // One token operation at a time across the apps of this PC: two users pressing the
        // button at once would mint two tokens, both of them valid. A lock of its own, as the
        // operation writes the store under the folder's lock.
        using (SendspinStorage.Lock("token.lock"))
        {
            var session = _session;
            if (session?.TokenSource is { } running)
            {
                return operation(running);
            }

            var client = SendspinClientService.CreateForDial(
                Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
                new SendspinClientOptions { Identity = Identity(), PairingRecordStore = PairingStore() });
            try
            {
                return operation(new ClientTokenSource(client));
            }
            finally
            {
                // Called from the settings window: disposed on the thread pool, so that nothing in the
                // SDK's disposal can wait for the UI thread that is waiting here.
                Task.Run(() => client.DisposeAsync().AsTask()).GetAwaiter().GetResult();
            }
        }
    }

    private interface IPairingTokenSource
    {
        string EnsurePairingPsk();

        string RotatePairingPsk();
    }

    private sealed class ClientTokenSource(SendspinClientService client) : IPairingTokenSource
    {
        public string EnsurePairingPsk() => client.EnsurePairingPsk();

        public string RotatePairingPsk() => client.RotatePairingPsk();
    }

    private sealed class HostTokenSource(SendspinHostService host) : IPairingTokenSource
    {
        public string EnsurePairingPsk() => host.EnsurePairingPsk();

        public string RotatePairingPsk() => host.RotatePairingPsk();
    }

    /// <summary>
    /// An announcement of the app (a play_media with announce) plays or has ended. The player is
    /// silenced for it when the settings pause what is playing, turned down otherwise: the group
    /// keeps playing, there is nothing of the PC's to pause.
    /// </summary>
    public void SetAnnouncementActive(bool active)
    {
        _duck = !active ? 1f : _settings.AnnouncementPausesMedia ? 0f : 0.25f;
        var session = _session;
        if (session is not null)
        {
            session.SetDuck(_duck);
            // The only trace of it: the announcement's own lines say nothing about the player.
            _log.Debug(active ? $"Sendspin: turned down to {_duck:P0} for the announcement." : "Sendspin: back up after the announcement.");
        }
    }

    public ValueTask DisposeAsync() => DisposeAsync(comingBack: false);

    /// <param name="comingBack">
    /// The app exits to be started again (an update, a deploy): the player says restart, and
    /// Music Assistant keeps its place in its group for it. Otherwise it says shutdown, and a
    /// group it was in lets it go.
    /// </param>
    public async ValueTask DisposeAsync(bool comingBack)
    {
        if (_settingsFile is not null)
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
        }

        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            _disposed = true;
            await StopSessionAsync(comingBack ? GoodbyeReasons.Restart : GoodbyeReasons.Shutdown).ConfigureAwait(false);
        }
        finally
        {
            _transition.Release();
        }
    }

    /// <summary>The address to connect to, from what the user typed: a host, host:port, or a full ws:// address.</summary>
    internal static Uri? ParseServerAddress(string? text)
    {
        var value = text?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "ws://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("ws" or "wss") || string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        var builder = new UriBuilder(uri);
        if (uri.IsDefaultPort && !HasExplicitPort(value))
        {
            builder.Port = DefaultServerPort;
        }

        if (builder.Path is "" or "/")
        {
            builder.Path = SendspinPath;
        }

        return builder.Uri;
    }

    /// <summary>
    /// What a change of the connection means to the status, or null when it means nothing new.
    /// A handshake that failed for good after a reconnect (the server replaced by an older one,
    /// a pairing gone) comes as a Disconnected with the exception: the SDK stops trying, and
    /// says so only here.
    /// </summary>
    internal static SendspinState? StateForConnectionChange(ConnectionStateChangedEventArgs e, SendspinState current, bool paired) => e.NewState switch
    {
        ConnectionState.Connected => paired ? SendspinState.Connected : SendspinState.NeedsPairing,
        ConnectionState.Connecting or ConnectionState.Handshaking or ConnectionState.Reconnecting => SendspinState.Connecting,
        ConnectionState.Disconnected when e.Exception is SendspinHandshakeException handshake => StateForHandshakeFailure(handshake.Kind),
        // Music Assistant withdrew the pairing (server/unpair): the SDK removed the record and
        // closed itself, with no exception, and does not dial again.
        ConnectionState.Disconnected when e.Reason == GoodbyeReasons.Unpaired => SendspinState.NeedsPairing,
        ConnectionState.Disconnected when current is not (SendspinState.ServerTooOld or SendspinState.NeedsPairing or SendspinState.Failed) => SendspinState.Connecting,
        _ => null
    };

    /// <summary>How long the player waits before it dials again after a handshake that failed for good.</summary>
    internal static TimeSpan RedialAfter(HandshakeFailureKind kind) => kind switch
    {
        HandshakeFailureKind.LegacyServer => TimeSpan.FromMinutes(5),
        HandshakeFailureKind.PairingRequired or HandshakeFailureKind.PairingStateDiverged => TimeSpan.FromSeconds(15),
        _ => TimeSpan.FromSeconds(30)
    };

    /// <summary>
    /// Whether a change of the connection is the SDK giving up its own reconnects: a handshake
    /// that failed for good (a pairing gone, the server replaced by an older one). The player
    /// then dials again itself, as at its start, so that a pairing made later in Music Assistant
    /// is taken without a restart. A connection closed by the network is not one: the SDK keeps
    /// trying those.
    /// </summary>
    internal static bool SdkGaveUp(ConnectionStateChangedEventArgs e) => RedialDelay(e) is not null;

    /// <summary>
    /// How long the player waits before it dials again after the SDK gave up, or null when the
    /// SDK did not: a handshake that failed for good, or a pairing Music Assistant withdrew
    /// (server/unpair: the SDK closes with 'unpaired' and no exception, a close of its own that
    /// it does not redial). After the latter the dial is refused until the PC is paired again,
    /// and the loop tries every 15 s, so a new pairing is taken by itself.
    /// </summary>
    internal static TimeSpan? RedialDelay(ConnectionStateChangedEventArgs e) => e switch
    {
        { NewState: not ConnectionState.Disconnected } => null,
        { Exception: SendspinHandshakeException { Kind: not HandshakeFailureKind.ConnectionClosed } handshake } => RedialAfter(handshake.Kind),
        { Reason: GoodbyeReasons.Unpaired } => RedialAfter(HandshakeFailureKind.PairingRequired),
        _ => null
    };

    /// <summary>What a handshake that failed for good means to the status; the SDK stops trying after each but ConnectionClosed.</summary>
    internal static SendspinState StateForHandshakeFailure(HandshakeFailureKind kind) => kind switch
    {
        HandshakeFailureKind.LegacyServer => SendspinState.ServerTooOld,
        HandshakeFailureKind.PairingRequired or HandshakeFailureKind.PairingStateDiverged => SendspinState.NeedsPairing,
        HandshakeFailureKind.ConnectionClosed => SendspinState.Connecting,
        _ => SendspinState.Failed
    };

    /// <summary>Whether the authority of the address names a port ("host:8927", "[fd00::1]:8927"), as against the colons of an IPv6 address.</summary>
    internal static bool HasExplicitPort(string value)
    {
        var start = value.IndexOf("://", StringComparison.Ordinal) + 3;
        var end = value.IndexOfAny(['/', '?', '#'], start);
        var authority = end < 0 ? value[start..] : value[start..end];
        var colon = authority.LastIndexOf(':');
        var bracket = authority.LastIndexOf(']');
        return colon > bracket
            && colon < authority.Length - 1
            && authority[(colon + 1)..].All(char.IsDigit)
            && (bracket >= 0 || authority.IndexOf(':') == colon);
    }

    private static ProtectedPairingRecordStore PairingStore() => new(SendspinStorage.PairingFile);

    // Under the folder's lock: the SDK loads the identity, and makes and saves one when there
    // is none. Two apps of this PC (two users' sessions) starting at once would otherwise each
    // make one, and the PC would be two players.
    private static SendspinIdentity Identity()
    {
        using (SendspinStorage.Lock())
        {
            return SendspinIdentity.FromStore(new ProtectedSendspinIdentityStore(SendspinStorage.IdentityFile));
        }
    }

    // Caller holds _transition.
    private async Task StartSessionAsync(Config config)
    {
        SetStatus(new SendspinStatus(SendspinState.Starting));
        Session? started = null;
        try
        {
            started = new Session(this, config);
            _session = started;
            await started.StartAsync().ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            // The player's keys are made on its first start, next to the settings, which this
            // account may only read: it is set up from an account that may change the settings.
            _log.Warning($"Sendspin: this account may not write the player's keys: {ex.Message}");
            SetStatus(new SendspinStatus(SendspinState.ReadOnly));
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Sendspin: unable to start the player.");
            SetStatus(new SendspinStatus(SendspinState.Failed, Detail: ex.Message));
        }

        if (started is not null && Status.State is SendspinState.PortInUse or SendspinState.ReadOnly)
        {
            RetryWhileBlocked(started, Status.State);
        }
    }

    // Which session is at the screen is asked of Windows, and while users switch the answer can
    // be "none" for a moment: an app that asked just then would wait for an event that is not
    // coming. So it asks again now and then, which costs nothing.
    private void RecheckConsoleLater() => _ = Task.Run(async () =>
    {
        await Task.Delay(PortRetryInterval).ConfigureAwait(false);
        if (_disposed || Status.State != SendspinState.NotAtConsole)
        {
            return;
        }

        try
        {
            await ApplySettingsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"Sendspin: asking again for the session at the screen failed: {ex.Message}");
        }
    });

    // Tried again by itself, as nobody may press Save: the port is freed when the other player
    // stops, and a kiosk user's app gets its keys when the player is set up from an account
    // that may change the settings (from another session, which this one hears nothing of).
    private void RetryWhileBlocked(Session session, SendspinState blocked) => _ = Task.Run(async () =>
    {
        await Task.Delay(PortRetryInterval).ConfigureAwait(false);
        await _transition.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed || _session != session || _running is null || Status.State != blocked)
            {
                return;
            }

            // The settings as saved by now: a kiosk player is set up from another session
            // while this app waits for its keys, with an address this app has not seen.
            ReloadPlayerSettings();
            var config = Config.From(_settings, IsAtConsole());
            await StopSessionAsync(GoodbyeReasons.Restart).ConfigureAwait(false);
            _running = config;
            if (!config.Enabled)
            {
                SetStatus(new SendspinStatus(SendspinState.Off));
                return;
            }

            if (!config.AtConsole)
            {
                SetStatus(new SendspinStatus(SendspinState.NotAtConsole));
                RecheckConsoleLater();
                return;
            }

            await StartSessionAsync(config).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The settings file unreadable for the moment, or the start failed: tried again
            // later all the same, as long as this player is still the one blocked.
            _log.Warning($"Sendspin: trying the player again failed: {ex.Message}");
            if (!_disposed && _session == session && Status.State == blocked)
            {
                RetryWhileBlocked(session, blocked);
            }
        }
        finally
        {
            _transition.Release();
        }
    });

    // Caller holds _transition. The goodbye is what Music Assistant hears (see the class notes).
    private async Task StopSessionAsync(string goodbye)
    {
        var session = _session;
        _session = null;
        _running = null;
        if (session is null)
        {
            return;
        }

        try
        {
            await session.DisposeAsync(goodbye).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warning($"Sendspin: the player did not stop cleanly: {ex.Message}");
        }
    }

    private void SetStatus(SendspinStatus status)
    {
        lock (_statusGate)
        {
            if (_status == status)
            {
                return;
            }

            _status = status;
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    // A user signed in or out, or the screen went to another user's session: the player belongs
    // to the console session. Its settings are read again first; another user's app may have
    // changed them. On a thread of its own: SystemEvents calls in on its window's thread.
    private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
        {
            // A locked screen is still this user's screen: the music goes on.
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                ReloadPlayerSettings();
            }
            catch (Exception ex)
            {
                // The settings as they are in memory, then: the handover itself must happen,
                // or the session that left the screen keeps playing.
                _log.Warning($"Sendspin: unable to read the settings again for the session change: {ex.Message}");
            }

            try
            {
                await ApplySettingsAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warning($"Sendspin: unable to follow the session change: {ex.Message}");
            }
        });
    }

    // Only the player's own settings: the rest of this app's settings are not taken over here.
    private void ReloadPlayerSettings()
    {
        if (_settingsFile is null || !File.Exists(_settingsFile))
        {
            return;
        }

        // Under the gate a save from the settings window takes: a read from before the save
        // must not put the old address back over the one just saved.
        lock (SettingsStore.Gate)
        {
            var saved = SettingsStore.Import(_settingsFile);
            _settings.SendspinEnabled = saved.SendspinEnabled;
            _settings.SendspinPlayerName = saved.SendspinPlayerName;
            _settings.SendspinOutputDevice = saved.SendspinOutputDevice;
            _settings.SendspinConnectToServer = saved.SendspinConnectToServer;
            _settings.SendspinServerAddress = saved.SendspinServerAddress;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    /// <summary>What the running player was started with; a change restarts it (the device alone does not).</summary>
    private sealed record Config(bool Enabled, string Name, bool ConnectToServer, string ServerAddress, string Device, bool AtConsole)
    {
        public static Config From(CompanionSettings settings, bool atConsole) => new(
            settings.SendspinEnabled,
            settings.EffectiveSendspinPlayerName,
            settings.SendspinConnectToServer,
            settings.SendspinConnectToServer ? settings.SendspinServerAddress : string.Empty,
            settings.SendspinOutputDevice,
            atConsole);
    }

    /// <summary>One run of the player: the SDK's objects for the settings it was started with.</summary>
    private sealed class Session : IAsyncDisposable
    {
        private readonly SendspinPlayerService _owner;
        private readonly Config _config;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ConnectionFailures _failures;
        private readonly ProtectedPairingRecordStore _pairing = PairingStore();
        private readonly CancellationTokenSource _cts = new();

        private SendspinHostService? _host;
        private SendspinClientService? _client;
        private SendspinWasapiOutput? _output;
        private Task? _connectLoop;
        private Uri? _dialed;
        private readonly object _loopGate = new();

        private SendspinState _link = SendspinState.Starting;
        private string? _serverName;
        private GroupState? _group;
        private string? _detail;

        // The format of the stream as the server last announced it, for the log.
        private volatile AudioFormat? _streamFormat;

        public Session(SendspinPlayerService owner, Config config)
        {
            _owner = owner;
            _config = config;
            // A server Music Assistant connected from, or the one the player dialled and is on.
            _failures = new ConnectionFailures(
                owner._log,
                () => _host?.ConnectedServers.Count > 0 || (_client is not null && _link == SendspinState.Connected));
            _loggerFactory = LoggerFactory.Create(builder => builder
                .SetMinimumLevel(LogLevel.Trace)
                .AddProvider(new FileLogLoggerProvider(owner._log, _failures)));
        }

        private FileLog Log => _owner._log;

        public async Task StartAsync()
        {
            var clock = new KalmanClockSynchronizer();
            var pipeline = new AudioPipeline(
                _loggerFactory.CreateLogger<AudioPipeline>(),
                new AudioDecoderFactory(_loggerFactory),
                clock,
                bufferFactory: (format, sync) => new TimedAudioBuffer(format, sync, BufferCapacityMs, null, _loggerFactory.CreateLogger<TimedAudioBuffer>()),
                playerFactory: CreateOutput,
                sourceFactory: (buffer, now) => new SyncCorrectedSampleSource(buffer, now, null, _loggerFactory.CreateLogger<SyncCorrectedSampleSource>()));

            var options = new SendspinClientOptions
            {
                Identity = Identity(),
                PairingRecordStore = _pairing,
                ClockSynchronizer = clock,
                AudioPipeline = pipeline,
                OutputDelayStore = new SendspinOutputDelayStore(SendspinStorage.OutputDelayFile),
                Capabilities = new ClientCapabilities
                {
                    ClientName = _config.Name,
                    ProductName = AppIdentity.DisplayName,
                    SoftwareVersion = _owner._settings.SoftwareVersion,
                    // No artwork or colours: nothing on the PC shows them, and the artwork
                    // would be sent for every track for nothing.
                    Roles = [ClientRoles.Player, ClientRoles.Controller, ClientRoles.Metadata],
                    AudioBufferCapacityMs = BufferCapacityMs,
                },
            };

            if (_config.ConnectToServer)
            {
                var uri = ParseServerAddress(_config.ServerAddress);
                if (uri is null)
                {
                    await pipeline.DisposeAsync().ConfigureAwait(false);
                    _owner.SetStatus(new SendspinStatus(SendspinState.InvalidAddress, Detail: _config.ServerAddress));
                    Log.Warning($"Sendspin: \"{_config.ServerAddress}\" is not an address to connect to.");
                    return;
                }

                _client = SendspinClientService.CreateForDial(_loggerFactory, options, new ConnectionOptions { AutoReconnect = true });
                _client.ConnectionStateChanged += OnConnectionStateChanged;
                _client.GroupStateChanged += OnGroupStateChanged;
                _client.PairingCompleted += OnPairingCompleted;
                _client.StreamStartReceived += OnStreamStart;
                Update(SendspinState.Connecting);
                _dialed = uri;
                lock (_loopGate)
                {
                    _connectLoop = Task.Run(() => ConnectLoopAsync(uri, TimeSpan.Zero, _cts.Token));
                }

                Log.Info($"Sendspin: player \"{_config.Name}\" connects to {uri}.");
                return;
            }

            _host = new SendspinHostService(
                _loggerFactory,
                options,
                new ListenerOptions { Port = ListenPort, Path = SendspinPath },
                lastPlayedServerStore: new SendspinLastPlayedServerStore(SendspinStorage.LastPlayedFile));
            _host.ServerConnected += OnServerConnected;
            _host.ServerDisconnected += OnServerDisconnected;
            _host.GroupStateChanged += OnGroupStateChanged;
            _host.PairingCompleted += OnPairingCompleted;
            _host.StreamStartReceived += OnStreamStart;
            try
            {
                await _host.StartAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsPortInUse(ex))
            {
                Log.Warning($"Sendspin: port {ListenPort} is in use, the player is not started: {ex.Message}");
                Update(SendspinState.PortInUse);
                return;
            }

            Update(SendspinState.WaitingForServer);
            Log.Info($"Sendspin: player \"{_config.Name}\" waits for Music Assistant on port {ListenPort}.");
        }

        public IPairingTokenSource? TokenSource =>
            _host is not null ? new HostTokenSource(_host) : _client is not null ? new ClientTokenSource(_client) : null;

        public Task SwitchDeviceAsync() => _output?.SwitchDeviceAsync(null, CancellationToken.None) ?? Task.CompletedTask;

        public void SetDuck(float duck)
        {
            if (_output is not null)
            {
                _output.Duck = duck;
            }
        }

        public ValueTask DisposeAsync() => DisposeAsync(GoodbyeReasons.Shutdown);

        /// <param name="goodbye">What the server is told: restart when the player comes back, shutdown otherwise.</param>
        public async ValueTask DisposeAsync(string goodbye)
        {
            _cts.Cancel();
            Task? loop;
            lock (_loopGate)
            {
                loop = _connectLoop;
            }

            if (loop is not null)
            {
                try { await loop.ConfigureAwait(false); } catch { }
            }

            if (_host is not null)
            {
                _host.ServerConnected -= OnServerConnected;
                _host.ServerDisconnected -= OnServerDisconnected;
                _host.GroupStateChanged -= OnGroupStateChanged;
                _host.PairingCompleted -= OnPairingCompleted;
                _host.StreamStartReceived -= OnStreamStart;
                // Before the dispose, which says "shutdown" to whatever is still connected: after
                // restart the server connects to the PC again by itself once the listener is back.
                try { await _host.DisconnectAllAsync(goodbye).ConfigureAwait(false); } catch { }
                await _host.DisposeAsync().ConfigureAwait(false);
            }

            if (_client is not null)
            {
                _client.ConnectionStateChanged -= OnConnectionStateChanged;
                _client.GroupStateChanged -= OnGroupStateChanged;
                _client.PairingCompleted -= OnPairingCompleted;
                _client.StreamStartReceived -= OnStreamStart;
                try { await _client.DisconnectAsync(goodbye).ConfigureAwait(false); } catch { }
                await _client.DisposeAsync().ConfigureAwait(false);
            }

            if (_output is not null)
            {
                _output.DeviceChanged -= OnDeviceChanged;
            }

            _loggerFactory.Dispose();
            _failures.Dispose();
            _cts.Dispose();
        }

        private SendspinWasapiOutput CreateOutput()
        {
            if (_output is not null)
            {
                _output.DeviceChanged -= OnDeviceChanged;
            }

            var output = new SendspinWasapiOutput(Log, () => string.IsNullOrWhiteSpace(_owner._settings.SendspinOutputDevice) ? null : _owner._settings.SendspinOutputDevice, () => _streamFormat)
            {
                Duck = _owner._duck
            };
            output.DeviceChanged += OnDeviceChanged;
            _output = output;
            return output;
        }

        private async Task ConnectLoopAsync(Uri uri, TimeSpan firstWait, CancellationToken token)
        {
            if (firstWait > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(firstWait, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }

            while (!token.IsCancellationRequested)
            {
                TimeSpan wait;
                try
                {
                    // With auto-reconnect on, an unreachable server does not throw: the SDK
                    // keeps trying itself and this returns.
                    await _client!.ConnectAsync(uri, token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (SendspinHandshakeException ex) when (ex.Kind == HandshakeFailureKind.LegacyServer)
                {
                    Update(SendspinState.ServerTooOld);
                    Log.Warning($"Sendspin: {uri} is older than the encrypted Sendspin protocol; Music Assistant 2.10.7 or newer is needed.");
                    wait = RedialAfter(ex.Kind);
                }
                catch (SendspinHandshakeException ex) when (ex.Kind is HandshakeFailureKind.PairingRequired or HandshakeFailureKind.PairingStateDiverged)
                {
                    Update(SendspinState.NeedsPairing);
                    wait = RedialAfter(ex.Kind);
                }
                catch (SendspinHandshakeException ex)
                {
                    _detail = ex.Message;
                    Update(SendspinState.Failed);
                    Log.Warning($"Sendspin: {uri} refused the player ({ex.Kind}): {ex.Message}");
                    wait = RedialAfter(ex.Kind);
                }
                catch (TimeoutException)
                {
                    wait = TimeSpan.FromSeconds(10);
                }
                catch (Exception ex)
                {
                    _detail = ex.Message;
                    Update(SendspinState.Failed);
                    Log.Warning($"Sendspin: unable to connect to {uri}: {ex.Message}");
                    wait = TimeSpan.FromSeconds(30);
                }

                try
                {
                    await Task.Delay(wait, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        private void OnConnectionStateChanged(object? sender, ConnectionStateChangedEventArgs e)
        {
            if (e.NewState == ConnectionState.Connected)
            {
                _failures.Connected();
                _serverName = _client?.ServerName;
            }
            else
            {
                _group = null;
            }

            if (StateForConnectionChange(e, _link, _client?.TrustLevel == SendspinTrustLevel.Paired) is not { } state)
            {
                return;
            }

            if (e.Exception is SendspinHandshakeException handshake)
            {
                switch (state)
                {
                    case SendspinState.ServerTooOld:
                        Log.Warning("Sendspin: the server is older than the encrypted Sendspin protocol; Music Assistant 2.10.7 or newer is needed.");
                        break;
                    case SendspinState.Failed:
                        Log.Warning($"Sendspin: the server refused the player ({handshake.Kind}): {handshake.Message}");
                        _detail = handshake.Message;
                        break;
                }
            }

            Update(state);

            // A reconnect of the SDK's that failed for good (the pairing changed in Music
            // Assistant, the server replaced) ends its tries, after the loop of the start had
            // returned: the player dials again itself, so a new pairing is taken without a
            // restart or a save.
            if (e.NewState == ConnectionState.Disconnected && e.Reason == GoodbyeReasons.Unpaired)
            {
                Log.Warning("Sendspin: Music Assistant removed the pairing of this player; pair it again with the token from the Media player page.");
            }

            if (RedialDelay(e) is { } wait && _dialed is { } uri && !_cts.IsCancellationRequested)
            {
                lock (_loopGate)
                {
                    if (_connectLoop is null || _connectLoop.IsCompleted)
                    {
                        Log.Info($"Sendspin: dialing {uri} again in {wait.TotalSeconds:0} s.");
                        _connectLoop = Task.Run(() => ConnectLoopAsync(uri, wait, _cts.Token));
                    }
                }
            }
        }

        private void OnServerConnected(object? sender, ConnectedServerInfo info)
        {
            _failures.Connected();
            _serverName = info.ServerName;
            Update(_pairing.IsPairedWith(info.ServerId) ? SendspinState.Connected : SendspinState.NeedsPairing);
            Log.Info($"Sendspin: {info.ServerName} connected.");
        }

        private void OnServerDisconnected(object? sender, string serverId)
        {
            if (_host?.ConnectedServers.Count is null or 0)
            {
                _group = null;
                _serverName = null;
                Update(SendspinState.WaitingForServer);
            }
        }

        private void OnPairingCompleted(object? sender, string serverId)
        {
            Log.Info("Sendspin: paired with Music Assistant.");
            Update(SendspinState.Connected);
        }

        private void OnGroupStateChanged(object? sender, GroupState group)
        {
            _group = group;
            Publish();
        }

        private void OnDeviceChanged(object? sender, EventArgs e) => Publish();

        // Also raised for a stream/start that only tells of artwork: that one has no format.
        private void OnStreamStart(object? sender, StreamStartPayload start)
        {
            if (start.Format is not { } format)
            {
                return;
            }

            _streamFormat = format;
            _output?.StreamFormatAnnounced();
        }

        private void Update(SendspinState link)
        {
            _link = link;
            if (link is not SendspinState.Failed)
            {
                _detail = null;
            }

            Publish();
        }

        // The status the window shows: the link to the server, and once it is up, what plays.
        private void Publish()
        {
            if (_cts.IsCancellationRequested)
            {
                return;
            }

            // Read once: the SDK's threads and the device watcher change these meanwhile.
            var state = _link;
            var group = _group;
            var output = _output;
            var device = output?.CurrentDeviceName;
            string? title = null;
            string? artist = null;
            if (state == SendspinState.Connected && group?.PlaybackState == PlaybackState.Playing)
            {
                state = output is not null && device is null ? SendspinState.NoOutputDevice : SendspinState.Playing;
                title = group.Metadata?.Title;
                artist = group.Metadata?.Artist;
            }

            _owner.SetStatus(new SendspinStatus(state, _serverName, title, artist, device, _detail));
        }

        private static bool IsPortInUse(Exception ex) => ex switch
        {
            SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse or SocketError.AccessDenied } => true,
            { InnerException: { } inner } => IsPortInUse(inner),
            _ => false
        };
    }
}
