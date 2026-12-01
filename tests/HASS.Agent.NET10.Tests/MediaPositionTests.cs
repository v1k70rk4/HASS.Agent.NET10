using HASS.Agent.Companion.Media;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// Windows gives a media session's position as it was when the app last reported it, and a
/// browser reports only on play, pause and seek. Sent as it is every two seconds, Home
/// Assistant's progress bar jumped back to that old point each time. What goes out now is
/// where the playback is at the moment of sending.
/// </summary>
public sealed class MediaPositionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 20, 0, 0, TimeSpan.Zero);

    [Fact]
    public void While_it_plays_the_time_since_the_app_s_report_is_added()
    {
        // Reported 30 s into the track, 95.5 s ago: it is at 125.5 s now, not at 30.
        Assert.Equal(125.5, MediaSessionService.PositionNow(30, 240, Now.AddSeconds(-95.5), Now, playing: true, playbackRate: 1));
    }

    [Fact]
    public void An_app_that_gives_no_speed_plays_at_normal_speed()
    {
        Assert.Equal(40, MediaSessionService.PositionNow(30, 240, Now.AddSeconds(-10), Now, playing: true, playbackRate: null));
        Assert.Equal(40, MediaSessionService.PositionNow(30, 240, Now.AddSeconds(-10), Now, playing: true, playbackRate: 0));
    }

    [Fact]
    public void A_faster_or_slower_playback_moves_by_its_own_speed()
    {
        Assert.Equal(50, MediaSessionService.PositionNow(30, 240, Now.AddSeconds(-10), Now, playing: true, playbackRate: 2));
        Assert.Equal(35, MediaSessionService.PositionNow(30, 240, Now.AddSeconds(-10), Now, playing: true, playbackRate: 0.5));
    }

    [Fact]
    public void A_paused_session_stays_where_the_app_said()
    {
        Assert.Equal(30, MediaSessionService.PositionNow(30, 240, Now.AddMinutes(-10), Now, playing: false, playbackRate: 1));
    }

    [Fact]
    public void The_position_never_passes_the_end_of_the_track()
    {
        Assert.Equal(240, MediaSessionService.PositionNow(230, 240, Now.AddSeconds(-60), Now, playing: true, playbackRate: 1));
    }

    [Fact]
    public void A_track_at_its_end_stays_there()
    {
        Assert.Equal(240, MediaSessionService.PositionNow(240, 240, Now.AddSeconds(-60), Now, playing: true, playbackRate: 1));
    }

    [Fact]
    public void A_timeline_that_does_not_start_at_zero_ends_at_its_end_not_at_its_length()
    {
        // From 100 s to 200 s, reported at 120 s: the length is 100 s, and stopping at the
        // length would move the position back from 120 to 100.
        Assert.Equal(130, MediaSessionService.PositionNow(120, 200, Now.AddSeconds(-10), Now, playing: true, playbackRate: 1));
        Assert.Equal(200, MediaSessionService.PositionNow(120, 200, Now.AddSeconds(-95), Now, playing: true, playbackRate: 1));
    }

    [Fact]
    public void A_position_that_is_past_the_end_already_is_not_moved_back()
    {
        Assert.Equal(260, MediaSessionService.PositionNow(250, 240, Now.AddSeconds(-10), Now, playing: true, playbackRate: 1));
    }

    [Fact]
    public void A_stream_with_no_length_is_not_cut_off()
    {
        Assert.Equal(90, MediaSessionService.PositionNow(30, 0, Now.AddSeconds(-60), Now, playing: true, playbackRate: 1));
    }

    [Fact]
    public void An_app_that_never_said_when_it_reported_keeps_its_position()
    {
        // Windows' "no time": the start of its calendar, 1601. Counting from there would put
        // every track at its end.
        var never = new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.Equal(30, MediaSessionService.PositionNow(30, 240, never, Now, playing: true, playbackRate: 1));
    }

    [Fact]
    public void A_report_from_the_future_keeps_its_position()
    {
        Assert.Equal(30, MediaSessionService.PositionNow(30, 240, Now.AddSeconds(5), Now, playing: true, playbackRate: 1));
    }
}
