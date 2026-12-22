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
            [(Right, new Size(400, 200), 16), (Left, new Size(400, 150), 24), (Right, new Size(400, 100), 16)],
            Two);

        Assert.Equal([new Point(4064, 1224), new Point(1496, 874), new Point(4064, 1112)], places);
    }

    [Fact]
    public void A_pile_as_high_as_its_monitor_goes_on_in_a_new_column()
    {
        // Three fit in the 1040 pixels above each other, the wider one makes its column wider,
        // and the fourth starts the next one. The other monitor's pile is its own.
        var places = NotificationMonitors.Arrange(
            [(Left, new Size(400, 300), 16), (Left, new Size(500, 300), 16), (Left, new Size(400, 300), 16), (Left, new Size(400, 300), 16), (Right, new Size(400, 300), 16)],
            Two);
        Assert.Equal([new Point(1504, 724), new Point(1404, 412), new Point(1504, 100), new Point(992, 724), new Point(4064, 1124)], places);

        // More than the monitor holds: on it all the same.
        places = NotificationMonitors.Arrange(Enumerable.Repeat((Left, new Size(900, 900), 16), 4).ToList(), Two);
        Assert.Equal([new Point(1004, 124), new Point(92, 124), new Point(0, 124), new Point(0, 124)], places);
        // And one that is higher than the monitor begins at its top.
        Assert.Equal([new Point(1504, 0)], NotificationMonitors.Arrange([(Left, new Size(400, 1200), 16)], Two));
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
            [(Left, new Size(400, 200), 16), (@"\\.\DISPLAY7", new Size(400, 100), 16)],
            Two);

        Assert.Equal([new Point(1504, 824), new Point(1504, 712)], places);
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
