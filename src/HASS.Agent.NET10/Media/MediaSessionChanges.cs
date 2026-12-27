using HASS.Agent.Companion.Logging;
using Windows.Media.Control;
using Manager = Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager;
using Session = Windows.Media.Control.GlobalSystemMediaTransportControlsSession;

namespace HASS.Agent.Companion.Media;

// A change can also change which session is playing, and with it the cover.
internal enum MediaChange { Progress, State, Track, Sessions }

internal sealed class MediaRefresh : IDisposable
{
    private const int RefreshIntervalMs = 2000;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private MediaChange? _pending;
    private bool _disposed;
    private long? _lastPosition;

    public void Signal(MediaChange change)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_pending is null) _wake.Release();
            if (_pending is null || change > _pending) _pending = change;
        }
    }

    // Some players send progress continuously. Do not throttle play, pause or a new track.
    public void Timeline(long now)
    {
        lock (_gate)
        {
            if (_lastPosition is long last && now - last < RefreshIntervalMs) return;
            _lastPosition = now;
            Signal(MediaChange.Progress);
        }
    }

    // Every published state includes the position, including the two-second fallback.
    // The monitor is the only waiter. Drop a progress wake queued during its read,
    // but keep any volume, playback or track change that arrived with it.
    public void Published(long now)
    {
        lock (_gate)
        {
            _lastPosition = now;
            if (_pending == MediaChange.Progress && _wake.Wait(0)) _pending = null;
        }
    }

    public async Task<MediaChange> WaitAsync(CancellationToken token)
    {
        if (!await _wake.WaitAsync(RefreshIntervalMs, token))
        {
            return MediaChange.Track;
        }

        // A single action often changes the title, playback state and position together.
        await Task.Delay(50, token);
        lock (_gate)
        {
            var change = _pending!.Value;
            _pending = null;
            return change == MediaChange.Progress ? MediaChange.State : change;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _wake.Dispose();
        }
    }
}

// Only the monitor manages subscriptions and publishes. Windows callbacks can arrive on
// an audio thread or after a session has closed, and only wake that monitor.
internal sealed class MediaSessionChanges : IDisposable
{
    private readonly Manager _manager;
    private readonly AudioEndpointService _audio;
    private readonly FileLog _log;
    private readonly MediaRefresh _refresh = new();
    private readonly List<Session> _sessions = [];
    private bool _retry;

    public MediaSessionChanges(Manager manager, AudioEndpointService audio, FileLog log)
    {
        _manager = manager;
        _audio = audio;
        _log = log;
        _audio.StateChanged += OnVolume;
        TrySubscription(() => _manager.SessionsChanged += OnSessions);
        TrySubscription(() => _manager.CurrentSessionChanged += OnCurrent);
    }

    public Task<MediaChange> WaitAsync(CancellationToken token) => _refresh.WaitAsync(token);

    public void Published() => _refresh.Published(Environment.TickCount64);

    public void WatchSessions(MediaChange change)
    {
        if (change != MediaChange.Sessions && !_retry) return;

        Unwatch();
        // GetCurrentSession picks the first playing session. A player that was paused can
        // become that one without Windows changing its own current session.
        _retry = !TrySubscription(() =>
        {
            foreach (var session in _manager.GetSessions())
            {
                _sessions.Add(session);
                session.PlaybackInfoChanged += OnPlayback;
                session.MediaPropertiesChanged += OnMedia;
                session.TimelinePropertiesChanged += OnTimeline;
            }
        });
    }

    private void OnVolume(object? sender, EventArgs e) => _refresh.Signal(MediaChange.State);
    private void OnSessions(Manager sender, SessionsChangedEventArgs e) => _refresh.Signal(MediaChange.Sessions);
    private void OnCurrent(Manager sender, CurrentSessionChangedEventArgs e) => _refresh.Signal(MediaChange.Track);
    private void OnPlayback(Session sender, PlaybackInfoChangedEventArgs e) => _refresh.Signal(MediaChange.Track);
    private void OnMedia(Session sender, MediaPropertiesChangedEventArgs e) => _refresh.Signal(MediaChange.Track);
    private void OnTimeline(Session sender, TimelinePropertiesChangedEventArgs e) => _refresh.Timeline(Environment.TickCount64);

    private bool TrySubscription(Action change)
    {
        try
        {
            change();
            return true;
        }
        catch (Exception ex)
        {
            // A session disappearing during registration must not take polling down with it.
            _log.Debug($"Media notification subscription: {ExceptionPlace.Describe(ex)}");
            return false;
        }
    }

    private void Unwatch()
    {
        foreach (var session in _sessions)
        {
            TrySubscription(() => session.PlaybackInfoChanged -= OnPlayback);
            TrySubscription(() => session.MediaPropertiesChanged -= OnMedia);
            TrySubscription(() => session.TimelinePropertiesChanged -= OnTimeline);
        }
        _sessions.Clear();
    }

    public void Dispose()
    {
        _refresh.Dispose();
        _audio.StateChanged -= OnVolume;
        TrySubscription(() => _manager.SessionsChanged -= OnSessions);
        TrySubscription(() => _manager.CurrentSessionChanged -= OnCurrent);
        Unwatch();
    }
}
