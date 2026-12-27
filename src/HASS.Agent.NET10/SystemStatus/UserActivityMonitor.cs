using System.Runtime.InteropServices;
using HASS.Agent.Companion.Logging;

namespace HASS.Agent.Companion.SystemStatus;

/// <summary>
/// Observes actual input in the tray session when a controller makes GetLastInputInfo
/// unreliable. Does not register raw gamepad input, alter devices or consume input.
/// Construct and dispose on the tray's message-loop thread.
/// </summary>
internal sealed class UserActivityMonitor : IDisposable
{
    private const int MouseMove = 0x0200;
    private readonly IdleActivityTracker _activity;
    private readonly GamepadPoller _gamepads;
    private readonly FileLog _log;
    private readonly Func<bool> _enabled;
    private bool _hooksAttempted;
    private readonly HookCallback _mouseCallback;
    private readonly HookCallback _keyboardCallback;
    private readonly System.Windows.Forms.Timer _timer;
    private IntPtr _mouseHook;
    private IntPtr _keyboardHook;
    private bool _xInputAvailable = true;
    private volatile bool _disposed;

    internal UserActivityMonitor(FileLog log, Func<bool>? enabled = null,
        Func<uint, GamepadState?>? readGamepad = null)
    {
        _log = log;
        _enabled = enabled ?? (() => true);
        _gamepads = new GamepadPoller(readGamepad ?? ReadGamepad, () => Environment.TickCount64);
        var cursorKnown = GetCursorPos(out var point);
        _activity = new IdleActivityTracker(() => Environment.TickCount64,
            cursorKnown ? point.X : null, cursorKnown ? point.Y : null);
        // Root delegates for the entire native hook lifetime.
        _mouseCallback = ObserveMouse;
        _keyboardCallback = ObserveKeyboard;
        // Poll XInput directly: registering raw joystick input can itself keep Windows' idle
        // timer at zero. No controller handles, remapping, exclusive access or input suppression.
        _timer = new System.Windows.Forms.Timer { Interval = 50 };
        _timer.Tick += (_, _) => PollControllers();
        PollControllers();
        _timer.Start();
    }

    internal long? ReadIdleSeconds(long? windowsIdleSeconds) =>
        _activity.ReadSeconds(windowsIdleSeconds,
            !_disposed && _mouseHook != IntPtr.Zero && _keyboardHook != IntPtr.Zero);

    private IntPtr ObserveMouse(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0)
        {
            var point = Marshal.PtrToStructure<Point>(data);
            _activity.MouseInput(message.ToInt32() == MouseMove, point.X, point.Y);
        }
        return CallNextHookEx(_mouseHook, code, message, data);
    }

    private IntPtr ObserveKeyboard(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0) _activity.KeyboardInput(); // Do not read keyboard event contents.
        return CallNextHookEx(_keyboardHook, code, message, data);
    }

    private void PollControllers()
    {
        bool connected = false, active = false;
        if (_activity.ObservationMayHaveStalled)
        {
            RemoveHooks();
            _hooksAttempted = false;
        }
        if (!_enabled())
        {
            RemoveHooks();
            _hooksAttempted = false;
            _activity.ControllerPoll(false, false);
            return;
        }
        if (_xInputAvailable)
        {
            try
            {
                (connected, active) = _gamepads.Poll();
            }
            catch (DllNotFoundException) { _xInputAvailable = false; }
            catch (EntryPointNotFoundException) { _xInputAvailable = false; }
        }
        if (!connected)
        {
            RemoveHooks();
            _hooksAttempted = false;
        }
        else if (!_hooksAttempted)
        {
            _hooksAttempted = true;
            _activity.RestartObservation();
            _mouseHook = SetWindowsHookEx(14, _mouseCallback, GetModuleHandle(null), 0);
            _keyboardHook = SetWindowsHookEx(13, _keyboardCallback, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero || _keyboardHook == IntPtr.Zero)
            {
                RemoveHooks();
                _log.Warning("Input observation unavailable; idle time will use Windows' native counter.");
            }
        }
        _activity.ControllerPoll(connected, active);
    }

    private static GamepadState? ReadGamepad(uint index)
    {
        if (XInputGetState(index, out var state) != 0) return null;
        var p = state.Gamepad;
        return new GamepadState(p.Buttons, p.LeftTrigger, p.RightTrigger,
            p.LeftX, p.LeftY, p.RightX, p.RightY);
    }

    private void RemoveHooks()
    {
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        if (_keyboardHook != IntPtr.Zero) UnhookWindowsHookEx(_keyboardHook);
        _mouseHook = _keyboardHook = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Dispose();
        RemoveHooks();
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Gamepad { public ushort Buttons; public byte LeftTrigger; public byte RightTrigger; public short LeftX; public short LeftY; public short RightX; public short RightY; }
    [StructLayout(LayoutKind.Sequential)] private struct ControllerState { public uint Packet; public Gamepad Gamepad; }
    private delegate IntPtr HookCallback(int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookCallback callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point point);
    [DllImport("xinput1_4.dll")] private static extern uint XInputGetState(uint index, out ControllerState state);
}
