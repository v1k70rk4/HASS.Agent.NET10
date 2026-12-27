namespace HASS.Agent.Companion.SystemStatus;

/// <summary>Only timestamps and the last pointer position; never keys, text or input history.</summary>
internal sealed class IdleActivityTracker
{
    private readonly Func<long> _ticks;
    private long _lastActivity;
    private long _lastControllerPoll;
    private volatile bool _controllerConnected;
    private int _mouseX;
    private int _mouseY;
    private bool _mousePositionKnown;

    internal IdleActivityTracker(Func<long> ticks, int? mouseX = null, int? mouseY = null)
    {
        _ticks = ticks;
        _lastActivity = ticks();
        _mousePositionKnown = mouseX.HasValue && mouseY.HasValue;
        _mouseX = mouseX.GetValueOrDefault();
        _mouseY = mouseY.GetValueOrDefault();
    }

    // Windows may silently remove low-level hooks when their message thread stalls.
    internal bool ObservationMayHaveStalled =>
        _controllerConnected && _ticks() - Interlocked.Read(ref _lastControllerPoll) > 1000;

    internal void RestartObservation() => RecordActivity();

    internal void KeyboardInput() => RecordActivity();

    internal void MouseInput(bool movement, int x, int y)
    {
        // Some launchers inhibit the screensaver by sending a zero-distance mouse move.
        // Keep meaningful injected input (remote access/accessibility) as activity too.
        if (!movement || !_mousePositionKnown || x != _mouseX || y != _mouseY)
            RecordActivity();
        _mouseX = x;
        _mouseY = y;
        _mousePositionKnown = true;
    }

    internal void ControllerPoll(bool connected, bool active)
    {
        if (connected && active) RecordActivity();
        _controllerConnected = connected;
        Interlocked.Exchange(ref _lastControllerPoll, _ticks());
    }

    internal long? ReadSeconds(long? windowsIdleSeconds, bool hooksReady)
    {
        var now = _ticks();
        // Preserve Windows' native value on PCs without an XInput controller, or when the
        // observation thread is stalled/unavailable rather than inventing an idle value.
        if (!hooksReady || !_controllerConnected ||
            now - Interlocked.Read(ref _lastControllerPoll) > 2000)
            return windowsIdleSeconds;
        return Math.Max(0, (now - Interlocked.Read(ref _lastActivity)) / 1000);
    }

    private void RecordActivity() => Interlocked.Exchange(ref _lastActivity, _ticks());
}
