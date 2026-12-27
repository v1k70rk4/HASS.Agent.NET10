using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Tests;

public sealed class GamepadPollerTests
{
    [Fact]
    public void Disconnected_slots_are_probed_once_per_second_not_at_the_input_poll_rate()
    {
        long now = 0;
        int reads = 0;
        var poller = new GamepadPoller(_ => { reads++; return null; }, () => now);
        Assert.Equal((false, false), poller.Poll());
        Assert.Equal(4, reads);
        for (now = 50; now < 1000; now += 50) poller.Poll();
        Assert.Equal(4, reads);
        poller.Poll();
        Assert.Equal(8, reads);
    }

    [Fact]
    public void Connected_controller_is_read_each_time_and_other_slots_are_not()
    {
        long now = 0;
        var reads = new int[4];
        var poller = new GamepadPoller(i =>
        {
            reads[i]++;
            return i == 2 ? new GamepadState(1, 0, 0, 0, 0, 0, 0) : null;
        }, () => now);
        Assert.Equal((true, true), poller.Poll());
        now = 50;
        Assert.Equal((true, true), poller.Poll());
        Assert.Equal([1, 1, 2, 1], reads);
    }

    [Fact]
    public void Newly_connected_controller_is_found_at_the_next_probe_and_disconnect_is_immediate()
    {
        long now = 0;
        bool pluggedIn = false;
        var poller = new GamepadPoller(i => pluggedIn && i == 3
            ? new GamepadState(0, 0, 0, 0, 0, 0, 0) : null, () => now);
        Assert.Equal((false, false), poller.Poll());
        pluggedIn = true;
        now = 999;
        Assert.Equal((false, false), poller.Poll());
        now = 1000;
        Assert.Equal((true, false), poller.Poll());
        pluggedIn = false;
        now = 1050;
        Assert.Equal((false, false), poller.Poll());
    }

    [Fact]
    public void Any_of_four_controllers_can_supply_activity_without_hiding_the_others()
    {
        long now = 0;
        var states = new GamepadState?[4];
        states[0] = new GamepadState(0, 0, 0, 1371, -135, 2216, 721);
        states[3] = new GamepadState(0, 0, 0, 9000, 0, 0, 0);
        var poller = new GamepadPoller(i => states[i], () => now);
        Assert.Equal((true, true), poller.Poll());
        states[3] = default(GamepadState);
        now = 50;
        Assert.Equal((true, false), poller.Poll());
        states[0] = new GamepadState(0, 31, 0, 0, 0, 0, 0);
        now = 100;
        Assert.Equal((true, true), poller.Poll());
    }
}
