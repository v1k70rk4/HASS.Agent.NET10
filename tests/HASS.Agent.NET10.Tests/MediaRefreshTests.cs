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

        await AssertNoWakeAsync(refresh);
    }

    private static async Task AssertNoWakeAsync(MediaRefresh refresh)
    {
        // Let a stray wake finish its 50 ms settle delay before cancelling.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromMilliseconds(250));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh.WaitAsync(stop.Token));
    }

    [Fact]
    public async Task Progress_alone_wakes_at_most_once_every_two_seconds()
    {
        using var refresh = new MediaRefresh();
        var token = TestContext.Current.CancellationToken;
        refresh.Timeline(1000);
        Assert.Equal(MediaChange.State, await refresh.WaitAsync(token));
        refresh.Timeline(1500);
        refresh.Timeline(2999);
        await AssertNoWakeAsync(refresh);
        refresh.Timeline(3000);
        Assert.Equal(MediaChange.State, await refresh.WaitAsync(token));
    }

    [Fact]
    public async Task A_full_read_also_covers_progress_queued_during_the_read()
    {
        using var refresh = new MediaRefresh();
        refresh.Timeline(1000);
        refresh.Published(1100);
        refresh.Timeline(3099);
        await AssertNoWakeAsync(refresh);
        refresh.Timeline(3100);
        Assert.Equal(MediaChange.State, await refresh.WaitAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Progress_never_delays_volume_playback_or_track_changes()
    {
        using var refresh = new MediaRefresh();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(1));
        refresh.Timeline(1000);
        refresh.Signal(MediaChange.State);
        refresh.Published(1100);
        Assert.Equal(MediaChange.State, await refresh.WaitAsync(stop.Token));
        refresh.Timeline(1200);
        refresh.Signal(MediaChange.Track);
        Assert.Equal(MediaChange.Track, await refresh.WaitAsync(stop.Token));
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
