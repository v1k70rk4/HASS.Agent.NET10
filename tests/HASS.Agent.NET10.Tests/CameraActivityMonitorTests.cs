using System.Runtime.InteropServices;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// The camera monitor on the thread the tray app has: a window's (STA). Windows' monitor belongs to
/// the background threads, and called from the window's thread it answers with an exception.
/// </summary>
public sealed class CameraActivityMonitorTests
{
    [Fact]
    public void What_comes_after_a_step_that_failed_is_done_too()
    {
        var done = new List<string>();
        var failures = CameraActivityMonitor.RunEach(
            () => throw new COMException("stop"),
            () => throw new InvalidCastException("release"),
            () => done.Add("shutdown"));

        Assert.Equal(["stop", "release"], failures.Select(failure => failure.Message));
        Assert.Equal(["shutdown"], done);
    }

    [Fact]
    public void No_monitor_is_started_while_an_earlier_one_hangs_in_its_stop()
    {
        using var log = new FileLog(Path.Combine(Path.GetTempPath(), "hass-agent-tests.log"));
        using var monitor = new CameraActivityMonitor(log);
        var hanging = new TaskCompletionSource();
        CameraActivityMonitor.HangingStop = hanging.Task;
        try
        {
            Assert.Null(monitor.GetStreamingProcessIds());
        }
        finally
        {
            hanging.SetResult();
        }

        // Not given up for good: once the stop has ended, the same monitor starts.
        Assert.SkipUnless(monitor.GetStreamingProcessIds() is not null, "This PC has no camera activity monitor.");
    }

    [Fact]
    public void The_monitor_can_be_let_go_on_the_thread_of_a_window()
    {
        using var log = new FileLog(Path.Combine(Path.GetTempPath(), "hass-agent-tests.log"));
        IReadOnlyList<int>? streaming = null;
        IReadOnlyList<int>? afterwards = [];
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var monitor = new CameraActivityMonitor(log);
                streaming = monitor.GetStreamingProcessIds();
                // As the app does when it leaves. Uncaught there, this ended the app with a crash.
                monitor.Dispose();
                monitor.Dispose();
                afterwards = monitor.GetStreamingProcessIds();
            }
            catch (Exception ex)
            {
                // Uncaught here, it would end the run.
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(failure);
        Assert.Null(afterwards);
        // Without Media Foundation (a server edition of Windows) there was no monitor to let go.
        Assert.SkipUnless(streaming is not null, "This PC has no camera activity monitor.");
    }
}
