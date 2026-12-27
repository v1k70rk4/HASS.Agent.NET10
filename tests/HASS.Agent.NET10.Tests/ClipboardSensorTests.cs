using System.Diagnostics;
using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// Whether there is text on the clipboard is asked every few seconds, for as long as the app
/// runs: the question must leave nothing behind.
/// </summary>
public sealed class ClipboardSensorTests
{
    [Fact]
    public void Asking_again_and_again_leaves_no_handles_behind()
    {
        const int Times = 2000;
        using var process = Process.GetCurrentProcess();
        SystemMetricsService.ReadClipboardTextAvailable();
        process.Refresh();
        var before = process.HandleCount;

        for (var i = 0; i < Times; i++)
        {
            SystemMetricsService.ReadClipboardTextAvailable();
        }

        // The other tests run meanwhile and open handles of their own, hence the room.
        process.Refresh();
        Assert.InRange(process.HandleCount - before, int.MinValue, Times / 2);
    }

    [Fact]
    public void The_answer_is_the_one_Windows_Forms_gives()
    {
        // The clipboard is the user's, so it is only looked at. Again when the two differ:
        // something may have been copied in between.
        for (var attempt = 1; ; attempt++)
        {
            bool? expected = null;
            Exception? failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    expected = Clipboard.ContainsText();
                }
                catch (Exception ex)
                {
                    // Another program had the clipboard open. Uncaught here, it would end the run.
                    failure = ex;
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();

            var actual = SystemMetricsService.ReadClipboardTextAvailable();
            if ((failure is null && actual == expected) || attempt == 5)
            {
                Assert.Null(failure);
                Assert.Equal(expected, actual);
                return;
            }
        }
    }
}
