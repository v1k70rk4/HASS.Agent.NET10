namespace HASS.Agent.Companion.SystemStatus;

internal readonly record struct GamepadState(ushort Buttons, byte LeftTrigger, byte RightTrigger,
    short LeftX, short LeftY, short RightX, short RightY);

/// <summary>Poll connected slots frequently, but probe absent controllers only once a second.</summary>
internal sealed class GamepadPoller(Func<uint, GamepadState?> read, Func<long> ticks)
{
    private readonly bool[] _connected = new bool[4];
    private long _nextProbe;

    internal (bool Connected, bool Active) Poll()
    {
        var now = ticks();
        var probe = now >= _nextProbe;
        if (probe) _nextProbe = now + 1000;
        bool connected = false, active = false;
        for (uint i = 0; i < _connected.Length; i++)
        {
            if (!probe && !_connected[i]) continue;
            var state = read(i);
            _connected[i] = state.HasValue;
            connected |= state.HasValue;
            if (state is { } p)
                active |= GamepadActivity.IsActive(p.Buttons, p.LeftTrigger, p.RightTrigger,
                    p.LeftX, p.LeftY, p.RightX, p.RightY);
        }
        return (connected, active);
    }
}
