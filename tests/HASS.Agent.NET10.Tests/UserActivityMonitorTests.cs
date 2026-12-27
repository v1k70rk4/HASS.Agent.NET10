using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Tests;

public sealed class UserActivityMonitorTests
{
    [Fact]
    public void Tray_monitor_can_be_disposed_twice_and_then_returns_the_native_counter()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var log = new FileLog(Path.Combine(Path.GetTempPath(), "hass-agent-idle-tests.log"));
                var monitor = new UserActivityMonitor(log);
                monitor.Dispose();
                monitor.Dispose();
                Assert.Equal(123L, monitor.ReadIdleSeconds(123));
                Assert.Null(monitor.ReadIdleSeconds(null));
            }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(failure);
    }
}
