using HASS.Agent.Companion.Media;

namespace HASS.Agent.Companion.Tests;

public sealed class MediaRefreshTests
{
    [Fact]
    public async Task A_burst_keeps_the_session_change_and_leaves_no_second_wake()
    {
        using var refresh = new MediaRefresh();
        refresh.Signal(MediaChange.State);
        refresh.Signal(MediaChange.Sessions);
        refresh.Signal(MediaChange.Track);
        refresh.Signal(MediaChange.State);
        Assert.Equal(MediaChange.Sessions, await refresh.WaitAsync(TestContext.Current.CancellationToken));

        using var stop = new CancellationTokenSource();
        var next = refresh.WaitAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Fact]
    public async Task Continuous_progress_does_not_mask_a_track_change()
    {
        using var refresh = new MediaRefresh();
        var token = TestContext.Current.CancellationToken;
        refresh.Timeline(1000);
        Assert.Equal(MediaChange.State, await refresh.WaitAsync(token));
        refresh.Timeline(1010);
        refresh.Signal(MediaChange.Track);
        Assert.Equal(MediaChange.Track, await refresh.WaitAsync(token));
        refresh.Timeline(1500);
        Assert.Equal(MediaChange.State, await refresh.WaitAsync(token));
    }

    [Fact]
    public async Task A_player_that_sends_nothing_still_gets_a_full_read()
    {
        using var refresh = new MediaRefresh();
        Assert.Equal(MediaChange.Track, await refresh.WaitAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_callback_after_stop_cannot_wake_the_next_connection()
    {
        using var old = new MediaRefresh();
        using var stop = new CancellationTokenSource();
        var waiting = old.WaitAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        old.Dispose();
        old.Signal(MediaChange.Sessions);
        old.Timeline(1000);
    }
}
