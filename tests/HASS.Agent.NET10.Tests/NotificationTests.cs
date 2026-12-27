using System.Text.Json;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Http;
using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Tests;

public class NotificationPayloadTests
{
    // The options the MQTT and HA API transports read notifications with.
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private static NotificationPayload Parse(string json) =>
        JsonSerializer.Deserialize<NotificationPayload>(json, Options)!;

    [Fact]
    public void Full_notification_from_the_integration_is_read()
    {
        var notification = Parse("""
            {"message":"Somebody is at the door","title":"Doorbell",
             "data":{"image":"http://ha.local:8123/api/camera_proxy/camera.door?authSig=x",
                     "image_path":"/api/camera_proxy/camera.door?authSig=x",
                     "image_alt":"https://ha.example.com/api/camera_proxy/camera.door?authSig=x",
                     "style":"window","duration":30,
                     "inputs":[{"id":"answer","title":"Say something"}],
                     "actions":[{"action":"open","title":"Open"}]}}
            """);

        Assert.Equal("Somebody is at the door", notification.Message);
        Assert.Equal("Doorbell", notification.Title);
        Assert.Equal("/api/camera_proxy/camera.door?authSig=x", notification.Data?.ImagePath);
        Assert.Equal("https://ha.example.com/api/camera_proxy/camera.door?authSig=x", notification.Data?.ImageAlt);
        Assert.Equal(30_000, notification.TimeoutMilliseconds);
        Assert.Equal("answer", Assert.Single(notification.Inputs).Id);
        Assert.Equal("open", Assert.Single(notification.Actions).Action);
    }

    [Fact]
    public void At_most_five_buttons_and_none_without_an_action()
    {
        var actions = string.Join(",", Enumerable.Range(1, 7).Select(n => $"{{\"action\":\"a{n}\",\"title\":\"A{n}\"}}"));
        var notification = Parse("""{"message":"m","data":{"actions":[{"action":"","title":"Empty"},""" + actions + "]}}");

        Assert.Equal(["a1", "a2", "a3", "a4", "a5"], notification.Actions.Select(action => action.Action));
        Assert.True(notification.HasActions);
    }

    [Fact]
    public void Missing_or_repeated_input_ids_get_generated_ones_that_do_not_clash()
    {
        var notification = Parse("""
            {"message":"m","data":{"inputs":[
              {"title":"No id"},
              {"id":"input1","title":"Taken by the user"},
              {"id":"answer","title":"First"},
              {"id":"answer","title":"Repeated"}]}}
            """);

        var ids = notification.Inputs.Select(input => input.Id).ToList();
        Assert.Equal(4, ids.Count);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.Equal("input1", ids[0]);
        Assert.Equal("answer", ids[2]);
    }

    [Fact]
    public void At_most_five_text_fields()
    {
        var inputs = string.Join(",", Enumerable.Range(1, 8).Select(n => $"{{\"id\":\"f{n}\"}}"));
        var notification = Parse("""{"message":"m","data":{"inputs":[""" + inputs + "]}}");

        Assert.Equal(NotificationPayload.MaxInputs, notification.Inputs.Count);
    }

    [Theory]
    [InlineData(0, 10_000)]   // not given: the default
    [InlineData(-5, 10_000)]
    [InlineData(1, 1_000)]
    [InlineData(300, 60_000)] // capped at a minute
    public void Duration_is_kept_within_a_second_and_a_minute(int seconds, int expected)
    {
        var notification = Parse("""{"message":"m","data":{"duration":""" + seconds + "}}");

        Assert.Equal(expected, notification.TimeoutMilliseconds);
    }

    [Fact]
    public void Plain_message_has_no_buttons_or_fields()
    {
        var notification = Parse("""{"message":"The washing machine is done."}""");

        Assert.False(notification.HasActions);
        Assert.Empty(notification.Inputs);
        Assert.Equal(10_000, notification.TimeoutMilliseconds);
    }
}

public class NotificationStyleTests
{
    [Theory]
    [InlineData("toast", "toast")]
    [InlineData("window", "window")]
    [InlineData(" Window ", "window")]
    [InlineData("TOAST", "toast")]
    [InlineData("balloon", "toast")]
    [InlineData(null, "toast")]
    public void Style_is_one_of_the_two(string? value, string expected)
    {
        Assert.Equal(expected, NotificationStyles.Normalize(value));
    }

    [Fact]
    public void Unknown_style_of_a_notification_falls_back_to_the_setting()
    {
        Assert.Equal("window", NotificationStyles.Normalize("whatever", fallback: NotificationStyles.Window));
    }
}

public class NotificationMonitorTests
{
    private const string Left = @"\\.\DISPLAY1";
    private const string Right = @"\\.\DISPLAY2";

    // Where the window stood before it had a position to choose.
    private const string Corner = NotificationPositions.BottomRight;

    // The primary one with a taskbar, and a second one to its right.
    private static readonly (string Name, Rectangle Area, bool Primary)[] Two =
    [
        (Right, new Rectangle(1920, 0, 2560, 1440), false),
        (Left, new Rectangle(0, 0, 1920, 1040), true),
    ];

    // A TV, a monitor, and two of one model.
    private static readonly ConnectedMonitor Tv = new(@"\\?\DISPLAY#SAM0FEF#5&1&0&UID1#{e6f0}", "SAMSUNG", @"\\.\DISPLAY1");
    private static readonly ConnectedMonitor Lg = new(@"\\?\DISPLAY#GSM5AB7#5&1&0&UID2#{e6f0}", "LG IPS FULLHD", @"\\.\DISPLAY2");
    private static readonly ConnectedMonitor DellOne = new(@"\\?\DISPLAY#DELA0EC#5&1&0&UID3#{e6f0}", "DELL U2720Q", @"\\.\DISPLAY3");
    private static readonly ConnectedMonitor DellTwo = new(@"\\?\DISPLAY#DELA0EC#5&1&0&UID4#{e6f0}", "DELL U2720Q", @"\\.\DISPLAY4");
    private static readonly ConnectedMonitor[] Four = [Tv, Lg, DellOne, DellTwo];

    private static NotificationMonitorChoice Chosen(ConnectedMonitor monitor) => new(monitor.Id, monitor.Name);

    private static string ScreenFor(string? asked, NotificationMonitorChoice? setting, params ConnectedMonitor[] monitors) =>
        NotificationMonitors.ScreenFor(asked, setting, monitors, primary: "primary screen", pointer: () => "pointer screen");

    [Fact]
    public void The_setting_decides_when_the_notification_names_no_monitor()
    {
        Assert.Equal("primary screen", ScreenFor(null, null, Four));
        Assert.Equal("pointer screen", ScreenFor(null, new NotificationMonitorChoice("pointer", string.Empty), Four));
        Assert.Equal(DellTwo.Screen, ScreenFor(null, Chosen(DellTwo), Four));
        // Not connected: the primary one.
        Assert.Equal("primary screen", ScreenFor(null, Chosen(Lg), Tv, DellOne));
        Assert.Equal("primary screen", ScreenFor(null, Chosen(Lg)));
    }

    [Theory]
    [InlineData("primary", "primary screen")]
    [InlineData(" Pointer ", "pointer screen")]
    [InlineData("lg ips fullhd", @"\\.\DISPLAY2")]
    [InlineData("DISPLAY3", @"\\.\DISPLAY3")]
    [InlineData(@"\\.\display4", @"\\.\DISPLAY4")]
    [InlineData("DELL U2720Q (DISPLAY4)", @"\\.\DISPLAY4")]
    [InlineData("2", @"\\.\DISPLAY2")]
    // Two of the name: the first of them.
    [InlineData("DELL U2720Q", @"\\.\DISPLAY3")]
    // No monitor of that name: the setting, which is the TV here.
    [InlineData("the one in the kitchen", @"\\.\DISPLAY1")]
    [InlineData("7", @"\\.\DISPLAY1")]
    [InlineData("", @"\\.\DISPLAY1")]
    public void A_notification_can_name_its_monitor(string asked, string expected)
    {
        Assert.Equal(expected, ScreenFor(asked, Chosen(Tv), Four));
    }

    [Fact]
    public void A_chosen_monitor_is_found_by_its_id_and_after_a_change_of_its_socket_by_its_model()
    {
        // Of two of one model it is the one with the id.
        Assert.Same(DellTwo, NotificationMonitors.Find(Chosen(DellTwo), Four));

        // The LG's cable is in another socket now: its id is new, and it is the only one of its model.
        var moved = Lg with { Id = @"\\?\DISPLAY#GSM5AB7#5&1&0&UID9#{e6f0}", Screen = @"\\.\DISPLAY5" };
        Assert.Same(moved, NotificationMonitors.Find(Chosen(Lg), [Tv, moved]));

        // A third one of the two's model, gone: there is no telling which of the two it would be.
        var third = new NotificationMonitorChoice(@"\\?\DISPLAY#DELA0EC#5&1&0&UID8#{e6f0}", "DELL U2720Q");
        Assert.Null(NotificationMonitors.Find(third, Four));
        // A monitor Windows tells nothing of may be another LG: the moved one is not taken for it.
        Assert.Null(NotificationMonitors.Find(Chosen(Lg), [Tv, moved, new ConnectedMonitor(string.Empty, string.Empty, string.Empty)]));
        // An id that says no model finds none by it.
        Assert.Null(NotificationMonitors.Find(new NotificationMonitorChoice("something", "LG IPS FULLHD"), Four));
    }

    private static (string[] Labels, int Chosen, NotificationMonitorChoice? Saved) Rows(NotificationMonitorChoice? choice, params ConnectedMonitor[] monitors)
    {
        var (rows, chosen) = HASS.Agent.Companion.Tray.MainForm.NotificationMonitorRows(monitors, choice, "Primary", "Pointer", "(not connected)");
        return (rows.Select(row => row.Label).ToArray(), chosen, rows[chosen].Saved(picked: false));
    }

    [Fact]
    public void The_window_lists_the_monitors_and_keeps_the_choice()
    {
        var panel = new ConnectedMonitor(@"\\?\DISPLAY#BOE0A1#4&1&0&UID5#{e6f0}", string.Empty, @"\\.\DISPLAY1");
        var (labels, chosen, saved) = Rows(null, panel, DellOne, DellTwo);
        Assert.Equal(["Primary", "Pointer", "DISPLAY1", "DELL U2720Q (DISPLAY3)", "DELL U2720Q (DISPLAY4)"], labels);
        Assert.Equal(0, chosen);
        Assert.Null(saved);

        (_, chosen, saved) = Rows(new NotificationMonitorChoice("pointer", string.Empty), Four);
        Assert.Equal(1, chosen);
        Assert.Equal("pointer", saved?.Id);

        (_, chosen, saved) = Rows(Chosen(DellTwo), Four);
        Assert.Equal(5, chosen);
        Assert.Equal(Chosen(DellTwo), saved);

        // Found by its model in another socket: shown as that monitor, and saved as it was read,
        // so that a save of something else in the window writes no new choice.
        var moved = Lg with { Id = @"\\?\DISPLAY#GSM5AB7#5&1&0&UID9#{e6f0}", Screen = @"\\.\DISPLAY5" };
        (labels, chosen, saved) = Rows(Chosen(Lg), Tv, moved);
        Assert.Equal(["Primary", "Pointer", "SAMSUNG (DISPLAY1)", "LG IPS FULLHD (DISPLAY5)"], labels);
        Assert.Equal(3, chosen);
        Assert.Equal(Chosen(Lg), saved);

        // Picked by the user, it is the monitor that is there.
        var (rows, row) = HASS.Agent.Companion.Tray.MainForm.NotificationMonitorRows([Tv, moved], Chosen(Lg), "Primary", "Pointer", "(not connected)");
        Assert.Equal(Chosen(moved), rows[row].Saved(picked: true));
        // Every other row is the same either way.
        Assert.All(rows.Where((_, index) => index != row), other => Assert.Equal(other.Saved(picked: false), other.Saved(picked: true)));

        // One that Windows did not tell everything of cannot be chosen.
        (labels, _, _) = Rows(null, Tv, Lg with { Id = string.Empty }, DellOne with { Screen = string.Empty });
        Assert.Equal(["Primary", "Pointer", "SAMSUNG (DISPLAY1)"], labels);

        // Not connected: it stays chosen, and the list says so.
        (labels, chosen, saved) = Rows(Chosen(Lg), Tv);
        Assert.Equal(["Primary", "Pointer", "SAMSUNG (DISPLAY1)", "LG IPS FULLHD (not connected)"], labels);
        Assert.Equal(3, chosen);
        Assert.Equal(Chosen(Lg), saved);
    }

    [Fact]
    public void Monitors_Windows_did_not_tell_everything_of_are_asked_for_again()
    {
        var incomplete = new[] { Tv, Lg with { Id = string.Empty, Name = string.Empty } };
        IReadOnlyList<ConnectedMonitor> Answers(out int asked, params ConnectedMonitor[]?[] answers)
        {
            var count = 0;
            var result = ConnectedMonitors.Read(() => answers[Math.Min(count++, answers.Length - 1)]);
            asked = count;
            return result;
        }

        // The LG was just coming: known at the second question, and no third one is asked.
        Assert.Equal([Tv, Lg], Answers(out var asked, incomplete, [Tv, Lg]));
        Assert.Equal(2, asked);
        // It stays so: what there is, after a few questions.
        Assert.Equal(incomplete, Answers(out asked, incomplete));
        Assert.Equal(3, asked);
        // No answer at the end does not take away the one before.
        Assert.Equal(incomplete, Answers(out _, incomplete, null));
        Assert.Empty(Answers(out _, [null]));
    }

    [Fact]
    public void The_monitors_of_this_pc_are_the_screens_it_has()
    {
        // A session without a screen (a build server) has none to tell of.
        var monitors = ConnectedMonitors.Read();
        Assert.SkipUnless(monitors.Count > 0, "Windows tells of no monitor in this session.");

        var screens = Screen.AllScreens.Select(screen => screen.DeviceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.All(monitors, monitor =>
        {
            Assert.Contains(monitor.Screen, screens);
            Assert.StartsWith(@"\\?\", monitor.Id);
        });
        Assert.Equal(monitors.Count, monitors.Select(monitor => monitor.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Every_window_stands_in_the_corner_of_its_own_monitor()
    {
        // The second window on the right monitor stands above the first one there, and the one
        // on the left monitor at the bottom of that: each monitor has a pile of its own.
        var places = NotificationMonitors.Arrange(
            [(Right, new Size(400, 200), 16, Corner), (Left, new Size(400, 150), 24, Corner), (Right, new Size(400, 100), 16, Corner)],
            Two);

        Assert.Equal([new Point(4064, 1224), new Point(1496, 874), new Point(4064, 1112)], places);
    }

    [Fact]
    public void A_pile_as_high_as_its_monitor_goes_on_in_a_new_column()
    {
        // Three fit in the 1040 pixels above each other, the wider one makes its column wider,
        // and the fourth starts the next one. The other monitor's pile is its own.
        var places = NotificationMonitors.Arrange(
            [(Left, new Size(400, 300), 16, Corner), (Left, new Size(500, 300), 16, Corner), (Left, new Size(400, 300), 16, Corner), (Left, new Size(400, 300), 16, Corner), (Right, new Size(400, 300), 16, Corner)],
            Two);
        Assert.Equal([new Point(1504, 724), new Point(1404, 412), new Point(1504, 100), new Point(992, 724), new Point(4064, 1124)], places);

        // More than the monitor holds: on it all the same.
        places = NotificationMonitors.Arrange(Enumerable.Repeat((Left, new Size(900, 900), 16, Corner), 4).ToList(), Two);
        Assert.Equal([new Point(1004, 124), new Point(92, 124), new Point(0, 124), new Point(0, 124)], places);
        // And one that is higher than the monitor begins at its top.
        Assert.Equal([new Point(1504, 0)], NotificationMonitors.Arrange([(Left, new Size(400, 1200), 16, Corner)], Two));
    }

    [Fact]
    public void An_open_window_follows_its_monitor_not_the_name_of_its_screen()
    {
        // The LG went and came back, and Windows gave the names the other way round.
        ConnectedMonitor[] renamed = [Tv with { Screen = Lg.Screen }, Lg with { Screen = Tv.Screen }];
        Assert.Equal(Tv.Screen, NotificationMonitors.ScreenNow(Lg.Id, Lg.Screen, renamed));
        // Gone: no screen, which Arrange takes for the primary one, also when its name is another's now.
        Assert.Equal(string.Empty, NotificationMonitors.ScreenNow(Lg.Id, Lg.Screen, [Tv with { Screen = Lg.Screen }]));
        // Its id was not known, or Windows tells nothing: the screen it was opened on.
        Assert.Equal(Lg.Screen, NotificationMonitors.ScreenNow(null, Lg.Screen, renamed));
        Assert.Equal(Lg.Screen, NotificationMonitors.ScreenNow(Lg.Id, Lg.Screen, []));
    }

    [Fact]
    public void A_window_whose_monitor_is_gone_moves_to_the_primary_one()
    {
        // On top of the window that is there already, not over it.
        var places = NotificationMonitors.Arrange(
            [(Left, new Size(400, 200), 16, Corner), (@"\\.\DISPLAY7", new Size(400, 100), 16, Corner)],
            Two);

        Assert.Equal([new Point(1504, 824), new Point(1504, 712)], places);
    }

    [Fact]
    public void Every_position_of_a_monitor_is_a_place_of_its_own()
    {
        // One window at each position of the left monitor (1920 x 1040), and one on the right
        // one, which begins at 1920: 16 from the edges, or in the middle.
        var size = new Size(400, 200);
        var places = NotificationMonitors.Arrange(
            [
                (Left, size, 16, NotificationPositions.BottomRight), (Left, size, 16, NotificationPositions.BottomLeft),
                (Left, size, 16, NotificationPositions.TopRight), (Left, size, 16, NotificationPositions.TopLeft),
                (Left, size, 16, NotificationPositions.Center),
                (Right, size, 16, NotificationPositions.TopLeft), (Right, size, 16, NotificationPositions.Center),
                // A position nobody knows is the corner the window always had.
                (Right, size, 16, "somewhere")
            ],
            Two);

        Assert.Equal(
            [
                new Point(1504, 824), new Point(16, 824), new Point(1504, 16), new Point(16, 16), new Point(760, 420),
                new Point(1936, 16), new Point(3000, 620), new Point(4064, 1224)
            ],
            places);
    }

    [Fact]
    public void A_pile_grows_away_from_its_edge_and_goes_on_in_a_new_column()
    {
        var four = Enumerable.Repeat(new Size(400, 300), 4).ToList();
        IReadOnlyList<Point> At(string position) =>
            NotificationMonitors.Arrange(four.Select(size => (Left, size, 16, position)).ToList(), Two);

        // Three fit in the 1040 pixels; the fourth starts a column further from the side edge.
        Assert.Equal([new Point(16, 16), new Point(16, 328), new Point(16, 640), new Point(428, 16)], At(NotificationPositions.TopLeft));
        Assert.Equal([new Point(1504, 16), new Point(1504, 328), new Point(1504, 640), new Point(1092, 16)], At(NotificationPositions.TopRight));
        Assert.Equal([new Point(16, 724), new Point(16, 412), new Point(16, 100), new Point(428, 724)], At(NotificationPositions.BottomLeft));
        // In the middle the first one is in the middle, the next hangs below it, and the column
        // after that stands to their right, beginning where the first one does.
        Assert.Equal([new Point(760, 370), new Point(760, 682), new Point(1172, 370), new Point(1172, 682)], At(NotificationPositions.Center));
    }

    [Fact]
    public void The_piles_of_two_positions_do_not_push_each_other()
    {
        var places = NotificationMonitors.Arrange(
            [(Left, new Size(400, 200), 16, Corner), (Left, new Size(400, 200), 16, NotificationPositions.TopLeft), (Left, new Size(400, 100), 16, Corner)],
            Two);

        Assert.Equal([new Point(1504, 824), new Point(16, 16), new Point(1504, 712)], places);
    }

    [Fact]
    public void A_column_in_the_middle_begins_where_the_one_before_it_ends()
    {
        // On the right monitor (2560 x 1440, from 1920): a normal window and one twice its size,
        // which does not fit below it. The wide one stands to the right of the narrow one with
        // the gap between them, not over it.
        var places = NotificationMonitors.Arrange(
            [(Right, new Size(420, 300), 16, NotificationPositions.Center), (Right, new Size(840, 600), 16, NotificationPositions.Center)],
            Two);
        Assert.Equal([new Point(2990, 570), new Point(3422, 570)], places);

        // And the other way round: the narrow one past the wide one.
        places = NotificationMonitors.Arrange(
            [(Right, new Size(840, 600), 16, NotificationPositions.Center), (Right, new Size(420, 500), 16, NotificationPositions.Center)],
            Two);
        Assert.Equal([new Point(2780, 420), new Point(3632, 420)], places);

        // With no room to its right the column is on the monitor all the same.
        places = NotificationMonitors.Arrange(
            [(Left, new Size(420, 300), 16, NotificationPositions.Center), (Left, new Size(840, 600), 16, NotificationPositions.Center)],
            Two);
        Assert.Equal([new Point(750, 370), new Point(1080, 370)], places);
    }

    [Fact]
    public void A_window_that_would_stand_on_another_piles_window_stands_beside_it()
    {
        // Three at the bottom right reach up to 100; the one at the top right would cover the
        // third of them, so it stands a column further in. The pile that came first keeps its place.
        var size = new Size(400, 300);
        var places = NotificationMonitors.Arrange(
            [(Left, size, 16, Corner), (Left, size, 16, Corner), (Left, size, 16, Corner), (Left, size, 16, NotificationPositions.TopRight)],
            Two);
        Assert.Equal([new Point(1504, 724), new Point(1504, 412), new Point(1504, 100), new Point(1092, 16)], places);

        places = NotificationMonitors.Arrange(
            [(Left, size, 16, NotificationPositions.TopRight), (Left, size, 16, Corner), (Left, size, 16, Corner), (Left, size, 16, Corner)],
            Two);
        Assert.Equal([new Point(1504, 16), new Point(1504, 724), new Point(1504, 412), new Point(1092, 724)], places);

        // The one in the middle and one from the left edge that reaches it: the later one goes beside.
        places = NotificationMonitors.Arrange(
            [(Left, new Size(900, 300), 16, NotificationPositions.TopLeft), (Left, new Size(400, 900), 16, NotificationPositions.Center)],
            Two);
        Assert.Equal([new Point(16, 16), new Point(928, 70)], places);
    }

    [Fact]
    public void A_column_beside_another_pile_is_clear_of_the_windows_own_pile_too()
    {
        // The third one would stand on the top right one, and the column beside that would be
        // on the first one, which is of its own pile: it goes on past that one as well.
        var places = NotificationMonitors.Arrange(
            [(Left, new Size(842, 300), 16, Corner), (Left, new Size(422, 300), 16, NotificationPositions.TopRight), (Left, new Size(842, 600), 16, Corner)],
            Two);

        Assert.Equal([new Point(1062, 724), new Point(1482, 16), new Point(208, 424)], places);
    }

    [Fact]
    public void From_the_middle_a_window_goes_left_when_the_right_has_no_room()
    {
        // The one at the top right reaches the middle, and to its right the monitor ends.
        var places = NotificationMonitors.Arrange(
            [(Left, new Size(842, 300), 16, NotificationPositions.TopRight), (Left, new Size(422, 600), 16, NotificationPositions.Center)],
            Two);
        Assert.Equal([new Point(1062, 16), new Point(628, 220)], places);

        // The next one does not fit below it, and the column to its right would be under the
        // top right one again: it goes on to the left as well, past the first.
        places = NotificationMonitors.Arrange(
            [(Left, new Size(842, 300), 16, NotificationPositions.TopRight), (Left, new Size(422, 600), 16, NotificationPositions.Center), (Left, new Size(422, 600), 16, NotificationPositions.Center)],
            Two);
        Assert.Equal([new Point(1062, 16), new Point(628, 220), new Point(194, 220)], places);
    }

    [Fact]
    public void With_no_room_beside_the_other_pile_the_window_stands_where_its_own_pile_has_it()
    {
        // Two windows more than half the monitor wide and high: there is no column beside either.
        var size = new Size(1000, 600);
        var places = NotificationMonitors.Arrange([(Left, size, 16, NotificationPositions.TopRight), (Left, size, 16, Corner)], Two);

        Assert.Equal([new Point(904, 16), new Point(904, 424)], places);

        // A wide one that has no whole column beside the other, but is clear of it at the edge of
        // the monitor: there, not over it.
        places = NotificationMonitors.Arrange([(Left, new Size(400, 300), 16, Corner), (Left, new Size(1500, 800), 16, NotificationPositions.TopRight)], Two);
        Assert.Equal([new Point(1504, 724), new Point(0, 16)], places);
    }

    [Theory]
    [InlineData(NotificationPositions.TopLeft)]
    [InlineData(NotificationPositions.BottomLeft)]
    [InlineData(NotificationPositions.TopRight)]
    [InlineData(NotificationPositions.Center)]
    public void A_window_bigger_than_its_monitor_begins_at_its_top_left_corner(string position)
    {
        Assert.Equal([new Point(1920, 0)], NotificationMonitors.Arrange([(Right, new Size(3000, 1600), 16, position)], Two));
    }

    [Theory]
    [InlineData("""{"message":"x","data":{"monitor":"pointer"}}""", "pointer")]
    [InlineData("""{"message":"x","data":{"style":"window"}}""", null)]
    [InlineData("""{"message":"x","data":{"monitor":null}}""", null)]
    [InlineData("""{"message":"x","data":{"monitor":2}}""", "2")]
    // Neither text nor number: the notification must still be read.
    [InlineData("""{"message":"x","data":{"monitor":["LG"]}}""", null)]
    public void The_monitor_of_a_notification_is_read(string json, string? expected)
    {
        var notification = JsonSerializer.Deserialize<NotificationPayload>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal("x", notification.Message);
        Assert.Equal(expected, notification.Data?.MonitorName);
    }

    [Fact]
    public void The_setting_is_the_primary_monitor_unless_one_is_chosen()
    {
        Assert.Null(new CompanionSettings().NotificationMonitor);
        // Edits by hand: no id is no choice, and "primary" is what no choice means.
        foreach (var none in new NotificationMonitorChoice[] { new(null!, "LG"), new(" ", "LG"), new("Primary", "LG") })
        {
            var edited = new CompanionSettings { NotificationMonitor = none };
            edited.Normalize();
            Assert.Null(edited.NotificationMonitor);
        }

        var pointer = new CompanionSettings { NotificationMonitor = new NotificationMonitorChoice(" Pointer ", null!) };
        pointer.Normalize();
        Assert.Equal(new NotificationMonitorChoice("pointer", string.Empty), pointer.NotificationMonitor);

        var chosen = new CompanionSettings { NotificationMonitor = new NotificationMonitorChoice($" {Lg.Id} ", " LG IPS FULLHD ") };
        chosen.Normalize();
        Assert.Equal(Chosen(Lg), chosen.NotificationMonitor);
    }
}

public class NotificationPlacementTests
{
    [Theory]
    [InlineData("bottom_right", "bottom_right")]
    [InlineData("bottom_left", "bottom_left")]
    [InlineData("top_right", "top_right")]
    [InlineData("Top Left", "top_left")]
    [InlineData(" top-left ", "top_left")]
    [InlineData("CENTER", "center")]
    [InlineData("centre", "center")]
    [InlineData("middle", "center")]
    [InlineData("left", null)]
    [InlineData("2", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_position_is_one_of_the_five_however_it_is_written(string? value, string? position)
    {
        Assert.Equal(position, NotificationPositions.Parse(value));
        Assert.Equal(position ?? "bottom_right", NotificationPositions.Normalize(value));
        Assert.Equal(position ?? "center", NotificationPositions.Normalize(value, fallback: NotificationPositions.Center));
    }

    [Theory]
    [InlineData("normal", "normal", 1.0)]
    [InlineData("Large", "large", 1.5)]
    [InlineData("extra_large", "extra_large", 2.0)]
    [InlineData("Extra Large", "extra_large", 2.0)]
    [InlineData("extra-large", "extra_large", 2.0)]
    [InlineData("XL", "extra_large", 2.0)]
    [InlineData("huge", null, 1.0)]
    [InlineData("2", null, 1.0)]
    [InlineData(null, null, 1.0)]
    public void A_size_is_one_of_the_three_and_tells_how_many_times_the_normal_one(string? value, string? size, double factor)
    {
        Assert.Equal(size, NotificationSizes.Parse(value));
        Assert.Equal(size ?? "normal", NotificationSizes.Normalize(value));
        Assert.Equal(size ?? "large", NotificationSizes.Normalize(value, fallback: NotificationSizes.Large));
        Assert.Equal(factor, NotificationSizes.Factor(value));
    }

    [Fact]
    public void A_size_that_has_no_room_is_followed_by_the_smaller_ones()
    {
        Assert.Equal(["extra_large", "large", "normal"], NotificationSizes.FromDownwards("extra_large"));
        Assert.Equal(["large", "normal"], NotificationSizes.FromDownwards("large"));
        Assert.Equal(["normal"], NotificationSizes.FromDownwards("normal"));
        Assert.Equal(["normal"], NotificationSizes.FromDownwards("huge"));

        Assert.Equal(1.5, NotificationSizes.NextSmaller(2.0));
        Assert.Equal(1.0, NotificationSizes.NextSmaller(1.5));
        Assert.Null(NotificationSizes.NextSmaller(1.0));

        // Room is the monitor without the gap the window keeps on both sides.
        var area = new Rectangle(1920, 0, 1920, 1040);
        Assert.True(NotificationSizes.Fits(new Size(1888, 1008), area, edge: 16));
        Assert.False(NotificationSizes.Fits(new Size(1889, 1008), area, edge: 16));
        Assert.False(NotificationSizes.Fits(new Size(1888, 1009), area, edge: 16));
    }

    [Theory]
    [InlineData("""{"message":"x","data":{"position":"top_left","size":"large"}}""", "top_left", "large")]
    [InlineData("""{"message":"x","data":{"style":"window"}}""", null, null)]
    [InlineData("""{"message":"x","data":{"position":null,"size":null}}""", null, null)]
    // Neither of them a text: the notification must still be read, and the setting decides.
    [InlineData("""{"message":"x","data":{"position":3,"size":2}}""", null, null)]
    [InlineData("""{"message":"x","data":{"position":["top"],"size":{"x":1}}}""", null, null)]
    public void The_position_and_the_size_of_a_notification_are_read(string json, string? position, string? size)
    {
        var notification = JsonSerializer.Deserialize<NotificationPayload>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        Assert.Equal("x", notification.Message);
        Assert.Equal(position, NotificationPositions.Parse(notification.Data?.PositionName));
        Assert.Equal(size, NotificationSizes.Parse(notification.Data?.SizeName));
    }

    [Fact]
    public void The_settings_are_the_corner_and_the_normal_size_unless_chosen()
    {
        var settings = new CompanionSettings();
        Assert.Equal("bottom_right", settings.NotificationPosition);
        Assert.Equal("normal", settings.NotificationSize);

        // Edits by hand.
        var edited = new CompanionSettings { NotificationPosition = " Top-Left ", NotificationSize = "Extra Large" };
        edited.Normalize();
        Assert.Equal("top_left", edited.NotificationPosition);
        Assert.Equal("extra_large", edited.NotificationSize);

        var wrong = new CompanionSettings { NotificationPosition = null!, NotificationSize = "huge" };
        wrong.Normalize();
        Assert.Equal("bottom_right", wrong.NotificationPosition);
        Assert.Equal("normal", wrong.NotificationSize);
    }

    private const string Doorbell =
        """{"title":"Doorbell","message":"Somebody is at the front door.","data":{"actions":[{"action":"open","title":"Open"},{"action":"ignore","title":"Ignore"}],"inputs":[{"id":"answer","title":"Answer"}]}}""";

    private static NotificationPayload Payload() =>
        JsonSerializer.Deserialize<NotificationPayload>(Doorbell, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static HASS.Agent.Companion.Tray.ActionNotificationForm Window(Screen screen, double zoom) =>
        new(Payload(), null, (_, _) => { }, screen, zoom: zoom);

    [Fact]
    public void A_bigger_window_is_bigger_in_everything_but_its_gap_from_the_edge()
    {
        Assert.SkipUnless(Screen.PrimaryScreen is not null, "This session has no screen.");
        OnAWindowThread(() =>
        {
            var screen = Screen.PrimaryScreen!;
            using var normal = Window(screen, 1.0);
            using var twice = Window(screen, 2.0);

            Assert.InRange(twice.ClientSize.Width, (2 * normal.ClientSize.Width) - 2, (2 * normal.ClientSize.Width) + 2);
            Assert.InRange(twice.ClientSize.Height, (int)(1.85 * normal.ClientSize.Height), (int)(2.15 * normal.ClientSize.Height));
            Assert.Equal(normal.Edge, twice.Edge);

            // The title, the text, the caption, the field and the buttons: the same ones, each with letters twice as big.
            Assert.Equal(normal.Controls.Count, twice.Controls.Count);
            Assert.True(normal.Controls.Count >= 7, $"Only {normal.Controls.Count} controls in the window.");
            for (var index = 0; index < normal.Controls.Count; index++)
            {
                Assert.Equal(2.0 * normal.Controls[index].Font.SizeInPoints, twice.Controls[index].Font.SizeInPoints, 0.2);
                Assert.InRange(twice.Controls[index].Width, (int)(1.8 * normal.Controls[index].Width), (int)(2.2 * normal.Controls[index].Width));
            }
        });
    }

    [Fact]
    public void A_window_that_has_no_room_in_its_size_opens_in_the_next_smaller_one()
    {
        Assert.SkipUnless(Screen.PrimaryScreen is not null, "This session has no screen.");
        OnAWindowThread(() =>
        {
            var screen = Screen.PrimaryScreen!;
            using var normal = Window(screen, 1.0);
            using var large = Window(screen, 1.5);
            using var extra = Window(screen, 2.0);
            Assert.True(normal.Width < large.Width && large.Width < extra.Width);

            Size Opened(Size room)
            {
                // Room for exactly this window with its gap on both sides.
                var area = new Rectangle(screen.WorkingArea.Location, new Size(room.Width + (2 * normal.Edge), room.Height + (2 * normal.Edge)));
                using var window = HASS.Agent.Companion.Tray.ActionNotificationForm.Create(
                    Payload(), null, (_, _) => { }, screen, null, null, NotificationSizes.ExtraLarge, NotificationPositions.TopLeft, area);
                Assert.Equal(NotificationPositions.TopLeft, window.Position);
                return window.Size;
            }

            Assert.Equal(extra.Size, Opened(extra.Size));
            Assert.Equal(large.Size, Opened(new Size(extra.Width - 1, extra.Height)));
            Assert.Equal(large.Size, Opened(large.Size));
            Assert.Equal(normal.Size, Opened(new Size(large.Width, large.Height - 1)));
            // No room even for the normal one: that one all the same.
            Assert.Equal(normal.Size, Opened(new Size(100, 100)));
        });
    }

    [Fact]
    public void An_open_window_shrinks_to_the_size_its_new_monitor_has_room_for_and_keeps_what_was_typed()
    {
        Assert.SkipUnless(Screen.PrimaryScreen is not null, "This session has no screen.");
        OnAWindowThread(() =>
        {
            var screen = Screen.PrimaryScreen!;
            using var normal = Window(screen, 1.0);
            using var large = Window(screen, 1.5);
            using var window = Window(screen, 2.0);
            var typed = window.Controls.OfType<TextBox>().Single();
            typed.Text = "Leave it at the door";
            var extra = window.Size;

            // On, but off every screen: what is drawn below is drawn with the fonts the window has.
            window.Location = new Point(-20000, -20000);
            window.Show();
            void Draw()
            {
                Application.DoEvents();
                using var picture = new Bitmap(window.Width, window.Height);
                window.DrawToBitmap(picture, new Rectangle(Point.Empty, window.Size));
            }

            static bool LetGo(Font font)
            {
                try
                {
                    _ = font.GetHeight();
                    return false;
                }
                catch (ArgumentException)
                {
                    return true;
                }
            }

            var made = window.Font;

            // Room for a window a little bigger than this one, with its gap on both sides.
            Rectangle RoomFor(Size size) => new(screen.WorkingArea.Location, new Size(size.Width + (2 * window.Edge) + 8, size.Height + (2 * window.Edge) + 8));
            void IsLike(Form other)
            {
                Assert.InRange(window.Width, other.Width - 2, other.Width + 2);
                Assert.InRange(window.Height, other.Height - 8, other.Height + 8);
                Assert.Equal(other.Controls.Count, window.Controls.Count);
                for (var index = 0; index < other.Controls.Count; index++)
                {
                    Assert.Equal(other.Controls[index].Font.SizeInPoints, window.Controls[index].Font.SizeInPoints, 0.3);
                    Assert.InRange(window.Controls[index].Left, other.Controls[index].Left - 3, other.Controls[index].Left + 3);
                    Assert.InRange(window.Controls[index].Width, other.Controls[index].Width - 3, other.Controls[index].Width + 3);
                }
            }

            // Room enough: nothing changes.
            Assert.False(window.FitInto(RoomFor(extra)));
            Assert.Equal(extra, window.Size);

            // Room for the large one only, then for the normal one only; never smaller than that.
            Assert.True(window.FitInto(RoomFor(large.Size)));
            IsLike(large);
            Draw();
            Assert.False(window.FitInto(RoomFor(large.Size)));
            var shrunk = window.Font;
            Assert.NotSame(made, shrunk);
            Assert.True(window.FitInto(RoomFor(normal.Size)));
            IsLike(normal);
            Draw();
            Assert.False(window.FitInto(new Rectangle(0, 0, 100, 100)));
            IsLike(normal);

            // The font the first shrinking made is let go once the second one replaced it; the
            // one the window was made with is not the shrinking's to let go, and the last one
            // goes with the window.
            Assert.True(LetGo(shrunk));
            Assert.False(LetGo(made));
            var last = window.Font;
            Assert.False(LetGo(last));

            Assert.Equal("Leave it at the door", window.Controls.OfType<TextBox>().Single().Text);
            Assert.Same(typed, window.Controls.OfType<TextBox>().Single());
            window.Dispose();
            Assert.True(LetGo(last));
        });
    }

    // Windows are made on a thread of their own kind, as the app makes them.
    private static void OnAWindowThread(Action test)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                test();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}

public class NotificationPictureAddressTests
{
    [Theory]
    [InlineData("192.168.1.10", true)]      // Home Assistant, a camera on the LAN
    [InlineData("10.0.0.5", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("fe80::1", true)]           // a .local name can resolve to one
    [InlineData("127.0.0.1", false)]        // this PC
    [InlineData("::1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("169.254.169.254", false)]  // link-local
    public void Pictures_are_not_fetched_from_this_pc(string address, bool allowed)
    {
        Assert.Equal(allowed, HASS.Agent.Companion.Tray.NotificationImageCache.IsAllowedTarget(System.Net.IPAddress.Parse(address)));
    }

    [Fact]
    public void This_pcs_own_lan_address_counts_as_this_pc()
    {
        var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .FirstOrDefault(address => address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(address) && !address.ToString().StartsWith("169.254."));
        if (own is null)
        {
            return;
        }

        Assert.False(HASS.Agent.Companion.Tray.NotificationImageCache.IsAllowedTarget(own));
        Assert.True(HASS.Agent.Companion.Tray.NotificationImageCache.IsAllowedTarget(own, allowThisPc: true));
    }

    [Fact]
    public void This_pcs_link_local_address_counts_as_this_pc_without_its_scope_too()
    {
        // The adapter has it as fe80::1%14; an address in a URL is usually written without the scope.
        var own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(unicast => unicast.Address)
            .FirstOrDefault(address => address.IsIPv6LinkLocal);
        if (own is null)
        {
            return;
        }

        var withoutScope = new System.Net.IPAddress(own.GetAddressBytes());

        Assert.False(HASS.Agent.Companion.Tray.NotificationImageCache.IsAllowedTarget(withoutScope));
        Assert.True(HASS.Agent.Companion.Tray.NotificationImageCache.IsAllowedTarget(withoutScope, allowThisPc: true));
    }

    [Theory]
    [InlineData("fe80::1%14", "fe80::1", true)]
    [InlineData("fe80::1%14", "fe80::1%3", true)]
    [InlineData("fe80::1%14", "fe80::2", false)]
    [InlineData("192.168.1.10", "192.168.1.10", true)]
    [InlineData("192.168.1.10", "192.168.1.11", false)]
    [InlineData("192.168.1.10", "::ffff:192.168.1.10", false)]   // told apart here; IsAllowedTarget maps it first
    public void An_address_is_the_same_address_whatever_its_scope(string own, string other, bool same)
    {
        Assert.Equal(same, HASS.Agent.Companion.Tray.NotificationImageCache.IsSameAddress(System.Net.IPAddress.Parse(own), System.Net.IPAddress.Parse(other)));
    }

    [Fact]
    public void Home_assistant_on_this_pc_is_allowed()
    {
        Assert.True(HASS.Agent.Companion.Tray.NotificationImageCache.IsAllowedTarget(System.Net.IPAddress.Loopback, allowThisPc: true));
    }
}
