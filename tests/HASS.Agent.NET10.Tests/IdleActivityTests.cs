using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Tests;

public sealed class IdleActivityTests
{
    [Fact]
    public void Neutral_controller_reports_and_zero_distance_mouse_moves_do_not_reset_idle()
    {
        long now = 1000;
        var tracker = new IdleActivityTracker(() => now, 50, 60);
        // The Windows counter remains zero throughout, as with Epic's launcher open.
        for (int i = 0; i < 42; i++)
        {
            now += 1000;
            tracker.MouseInput(true, 50, 60);
            tracker.ControllerPoll(true, GamepadActivity.IsActive(0, 0, 0, 1371, -135, 2216, 721));
        }
        Assert.Equal(42L, tracker.ReadSeconds(0, true));
    }

    [Theory]
    [InlineData("keyboard")]
    [InlineData("mouse")]
    [InlineData("button_or_wheel")]
    [InlineData("controller")]
    public void Real_input_resets_the_counter(string input)
    {
        long now = 0;
        var tracker = new IdleActivityTracker(() => now, 10, 20);
        now = 45000;
        switch (input)
        {
            case "keyboard": tracker.KeyboardInput(); break;
            case "mouse": tracker.MouseInput(true, -10, 20); break;
            case "button_or_wheel": tracker.MouseInput(false, 10, 20); break;
            case "controller": tracker.ControllerPoll(true, true); break;
        }
        tracker.ControllerPoll(true, false);
        now += 1000;
        Assert.Equal(1L, tracker.ReadSeconds(0, true));
    }

    [Fact]
    public void Held_controller_input_stays_active_and_release_starts_idle()
    {
        long now = 0;
        var tracker = new IdleActivityTracker(() => now);
        for (int i = 0; i < 5; i++)
        {
            now += 10000;
            tracker.ControllerPoll(true, true);
            Assert.Equal(0L, tracker.ReadSeconds(0, true));
        }
        now += 1500;
        tracker.ControllerPoll(true, false);
        Assert.Equal(1L, tracker.ReadSeconds(0, true));
    }

    [Fact]
    public void A_mouse_move_after_initial_cursor_query_failure_counts()
    {
        long now = 0;
        var tracker = new IdleActivityTracker(() => now);
        now = 45000;
        tracker.MouseInput(true, 0, 0);
        tracker.ControllerPoll(true, false);
        Assert.Equal(0L, tracker.ReadSeconds(0, true));
    }

    [Fact]
    public void Disconnect_preserves_native_idle_and_reconnect_counts_real_input()
    {
        long now = 0;
        var tracker = new IdleActivityTracker(() => now);
        tracker.ControllerPoll(true, false);
        now = 1000;
        tracker.ControllerPoll(false, false);
        Assert.Equal(71L, tracker.ReadSeconds(71, true));
        now = 100000;
        tracker.ControllerPoll(true, true);
        Assert.Equal(0L, tracker.ReadSeconds(0, true));
    }

    [Fact]
    public void Missing_hooks_missing_controller_and_stalled_message_loop_use_native_idle()
    {
        long now = 0;
        var tracker = new IdleActivityTracker(() => now);
        Assert.Equal(20L, tracker.ReadSeconds(20, true));
        tracker.ControllerPoll(true, false);
        Assert.Equal(30L, tracker.ReadSeconds(30, false));
        now = 2001;
        Assert.Equal(40L, tracker.ReadSeconds(40, true));
        tracker.ControllerPoll(true, false);
        Assert.Equal(2L, tracker.ReadSeconds(0, true));
    }

    [Fact]
    public void A_stalled_observer_requires_fresh_hooks_and_a_new_idle_window()
    {
        long now = 0;
        var tracker = new IdleActivityTracker(() => now);
        tracker.ControllerPoll(true, false);
        now = 1000;
        Assert.False(tracker.ObservationMayHaveStalled);
        now++;
        Assert.True(tracker.ObservationMayHaveStalled);
        tracker.RestartObservation();
        tracker.ControllerPoll(true, false);
        Assert.False(tracker.ObservationMayHaveStalled);
        Assert.Equal(0L, tracker.ReadSeconds(0, true));
    }

    [Fact]
    public void Unavailable_native_counter_is_not_invented_when_observation_is_unavailable()
    {
        var tracker = new IdleActivityTracker(() => 0);
        Assert.Null(tracker.ReadSeconds(null, true));
    }

    [Fact]
    public void Counter_uses_monotonic_64_bit_time_past_the_windows_32_bit_wrap()
    {
        long now = uint.MaxValue - 500L;
        var tracker = new IdleActivityTracker(() => now);
        now += 32000;
        tracker.ControllerPoll(true, false);
        Assert.Equal(32L, tracker.ReadSeconds(0, true));
    }

    [Theory]
    [InlineData(0, 0, 0, 1371, -135, 2216, 721, false)]
    [InlineData(1, 0, 0, 0, 0, 0, 0, true)]
    [InlineData(4096, 0, 0, 0, 0, 0, 0, true)]
    [InlineData(0, 30, 30, 7849, 0, 8689, 0, false)]
    [InlineData(0, 0, 0, 7000, 7000, 0, 0, true)]
    [InlineData(0, 31, 0, 0, 0, 0, 0, true)]
    [InlineData(0, 0, 31, 0, 0, 0, 0, true)]
    [InlineData(0, 0, 0, 7850, 0, 0, 0, true)]
    [InlineData(0, 0, 0, 0, -7850, 0, 0, true)]
    [InlineData(0, 0, 0, 0, 0, 8690, 0, true)]
    [InlineData(0, 0, 0, 0, 0, 0, -8690, true)]
    [InlineData(0, 0, 0, -32768, -32768, 0, 0, true)]
    [InlineData(0, 0, 0, 0, 0, 0, 0, false)]
    public void Gamepad_buttons_triggers_and_circular_deadzones(
        int buttons, int leftTrigger, int rightTrigger,
        int leftX, int leftY, int rightX, int rightY, bool active)
    {
        Assert.Equal(active, GamepadActivity.IsActive((ushort)buttons, (byte)leftTrigger,
            (byte)rightTrigger, (short)leftX, (short)leftY, (short)rightX, (short)rightY));
    }
}
