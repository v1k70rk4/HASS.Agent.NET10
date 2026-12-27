using System.Runtime.InteropServices;
using System.Windows.Forms;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Tests;

/// <summary>Opt-in: sends input on an isolated Windows test desktop, never on a normal test run.</summary>
public sealed class UserActivityInputTests
{
    [Fact]
    public async Task Windows_hooks_ignore_zero_moves_but_observe_meaningful_input_and_controller_activity()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("HASS_AGENT_INPUT_TESTS") == "1",
            "Set HASS_AGENT_INPUT_TESTS=1 only on an isolated Windows test desktop.");
        var ready = new TaskCompletionSource<(Control Control, UserActivityMonitor Monitor)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        Exception? threadFailure = null;
        int controllerActive = 0;
        var thread = new Thread(() =>
        {
            try
            {
                using var log = new FileLog(Path.Combine(Path.GetTempPath(), "hass-agent-input-tests.log"));
                using var control = new Control();
                control.CreateControl();
                _ = control.Handle;
                using var monitor = new UserActivityMonitor(log, readGamepad: i => i == 0
                    ? new GamepadState((ushort)Volatile.Read(ref controllerActive), 0, 0, 1371, -135, 2216, 721)
                    : null);
                ready.SetResult((control, monitor));
                Application.Run();
            }
            catch (Exception ex)
            {
                threadFailure = ex;
                ready.TrySetException(ex);
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        (Control Control, UserActivityMonitor Monitor) observer = default;
        try
        {
            observer = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            long Idle() => (long)observer.Control.Invoke(() => observer.Monitor.ReadIdleSeconds(-1) ?? -1);
            // -1 is a sentinel: fallback must not masquerade as a working observer.
            Assert.True(SpinWait.SpinUntil(() => Idle() >= 1, TimeSpan.FromSeconds(5)));

            for (int i = 0; i < 12; i++)
            {
                Send(new Input { Type = 0, Data = new InputUnion { Mouse = new MouseInput { Flags = 1 } } });
                Thread.Sleep(100);
            }
            Assert.True(Idle() >= 2);

            // A nonprinting key is meaningful injected input (remote/accessibility input).
            Send(new Input { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = 0x87 } } });
            Send(new Input { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { VirtualKey = 0x87, Flags = 2 } } });
            Assert.True(SpinWait.SpinUntil(() => Idle() == 0, TimeSpan.FromSeconds(2)));

            Assert.True(GetCursorPos(out var cursor));
            try
            {
                Assert.True(SpinWait.SpinUntil(() => Idle() >= 1, TimeSpan.FromSeconds(5)));
                Send(new Input { Type = 0, Data = new InputUnion { Mouse = new MouseInput { X = cursor.X <= 0 ? 20 : -20, Flags = 1 } } });
                Assert.True(GetCursorPos(out var moved));
                Assert.NotEqual(cursor.X, moved.X); // Prove the fixture actually moved the pointer.
                Assert.True(SpinWait.SpinUntil(() => Idle() == 0, TimeSpan.FromSeconds(2)));
            }
            finally { SetCursorPos(cursor.X, cursor.Y); }

            Assert.True(SpinWait.SpinUntil(() => Idle() >= 1, TimeSpan.FromSeconds(5)));
            Volatile.Write(ref controllerActive, 1);
            Assert.True(SpinWait.SpinUntil(() => Idle() == 0, TimeSpan.FromSeconds(2)));
            Thread.Sleep(1200);
            Assert.Equal(0, Idle());
            Volatile.Write(ref controllerActive, 0);
            Assert.True(SpinWait.SpinUntil(() => Idle() >= 1, TimeSpan.FromSeconds(5)));

            observer.Control.Invoke(() => observer.Monitor.Dispose());
            Assert.Equal(-1, Idle());
        }
        finally
        {
            if (observer.Control is not null)
                observer.Control.BeginInvoke((Action)Application.ExitThread);
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        }
        Assert.Null(threadFailure);
    }

    private static void Send(Input input) =>
        Assert.Equal(1U, SendInput(1, [input], Marshal.SizeOf<Input>()));

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public UIntPtr ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput
    {
        public ushort VirtualKey, ScanCode;
        public uint Flags, Time;
        public UIntPtr ExtraInfo;
    }
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);
}
