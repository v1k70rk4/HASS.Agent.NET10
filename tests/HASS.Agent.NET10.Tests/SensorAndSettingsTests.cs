using System.Diagnostics;
using System.Security.Principal;
using HASS.Agent.Companion.Runtime;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Media;
using System.Text.Json;
using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Tests;

public class LibreHardwareMonitorTests
{
    [Theory]
    [InlineData("45,0 °C", 45.0, "°C")]       // a comma as the decimal separator
    [InlineData("3.3 V", 3.3, "V")]
    [InlineData("1200 RPM", 1200.0, "RPM")]
    [InlineData("-5.5 °C", -5.5, "°C")]
    public void Value_and_unit_are_split(string text, double number, string unit)
    {
        var (value, parsedUnit) = LibreHardwareMonitorClient.SplitValue(text);

        Assert.Equal(number, value!.Value, precision: 3);
        Assert.Equal(unit, parsedUnit);
    }

    [Theory]
    [InlineData("")]
    [InlineData("n/a")]
    public void Not_a_number(string text)
    {
        Assert.Null(LibreHardwareMonitorClient.SplitValue(text).Number);
    }

    [Theory]
    [InlineData("CPU / Core #1 = 45,0 °C | /intelcpu/0/temperature/0", "/intelcpu/0/temperature/0")]
    [InlineData("/gpu-nvidia/0/load/0", "/gpu-nvidia/0/load/0")]
    [InlineData("  /lpc/nct6798d/fan/1  ", "/lpc/nct6798d/fan/1")]
    public void Sensor_id_is_taken_from_the_editor_line(string parameter, string id)
    {
        Assert.Equal(id, LibreHardwareMonitorClient.ParseSensorId(parameter));
    }

    [Theory]
    [InlineData("", "http://localhost:8085/data.json")]
    [InlineData("http://pc:8085", "http://pc:8085/data.json")]
    [InlineData("http://pc:8085/", "http://pc:8085/data.json")]
    [InlineData("http://pc:8085/data.json", "http://pc:8085/data.json")]
    public void Data_address(string baseUrl, string expected)
    {
        Assert.Equal(expected, LibreHardwareMonitorClient.BuildDataUrl(baseUrl));
    }

    [Fact]
    public void Tree_of_the_remote_web_server_becomes_readings()
    {
        const string json = """
            {"Text":"Sensor","Children":[
              {"Text":"MY-PC","Children":[
                {"Text":"Intel Core i7","Children":[
                  {"Text":"Temperatures","Children":[
                    {"Text":"Core #1","Value":"45,0 °C","SensorId":"/intelcpu/0/temperature/0","Children":[]},
                    {"Text":"Core #2","Value":"47,5 °C","SensorId":"/intelcpu/0/temperature/1","Children":[]}]},
                  {"Text":"Load","Children":[
                    {"Text":"CPU Total","Value":"12,3 %","SensorId":"/intelcpu/0/load/0","Children":[]}]}]}]}]}
            """;

        var readings = LibreHardwareMonitorClient.Parse(json);

        Assert.Equal(3, readings.Count);
        var core = readings[0];
        Assert.Equal("/intelcpu/0/temperature/0", core.Id);
        Assert.Equal("Intel Core i7", core.Hardware);
        Assert.Equal("Core #1", core.Name);
        Assert.Equal(45.0, core.Value);
        Assert.Equal("°C", core.Unit);
        Assert.Equal("%", readings[2].Unit);
    }

    // One sensor of a network adapter, as LibreHardwareMonitor 0.9.6 sends it.
    private static LibreHardwareMonitorClient.Reading Speed(string value, string? rawValue, string name = "Download Speed", string? type = "Throughput")
    {
        var raw = rawValue is null ? string.Empty : $",\"RawValue\":\"{rawValue}\"";
        var kind = type is null ? string.Empty : $",\"Type\":\"{type}\"";
        var json = $$"""
            {"Text":"Sensor","Children":[
              {"Text":"MY-PC","Children":[
                {"Text":"Wi-Fi","Children":[
                  {"Text":"Throughput","Children":[
                    {"Text":"{{name}}","Value":"{{value}}","SensorId":"/nic/0/throughput/8"{{kind}}{{raw}},"Children":[]}]}]}]}]}
            """;
        return Assert.Single(LibreHardwareMonitorClient.Parse(json));
    }

    // The same Wi-Fi adapter, measured while idle, on a slow download and on a fast one:
    // LibreHardwareMonitor changes the unit it shows the speed in at 1 MB/s. Passing the
    // number shown on (3.8, 516, 43.3) would make the fast download the slowest of the three.
    [Theory]
    [InlineData("3,8 KB/s", "3936,0 B/s", "MB/s", 0.004)]
    [InlineData("516,0 KB/s", "528397,1 B/s", "MB/s", 0.528)]
    [InlineData("43,3 MB/s", "45441232,0 B/s", "MB/s", 45.441)]
    // A sensor made while the adapter was idle has the unit LibreHardwareMonitor showed then.
    [InlineData("3,8 KB/s", "3936,0 B/s", "KB/s", 3.936)]
    [InlineData("43,3 MB/s", "45441232,0 B/s", "KB/s", 45441.232)]
    [InlineData("43,3 MB/s", "45441232,0 B/s", "kB/s", 45441.232)]
    [InlineData("43,3 MB/s", "45441232,0 B/s", "B/s", 45441232.0)]
    [InlineData("43,3 MB/s", "45441232,0 B/s", "MiB/s", 43.336)]
    [InlineData("43,3 MB/s", "45441232,0 B/s", "Mbit/s", 363.53)]
    // No unit, or one that is no data rate: bytes per second, whatever is shown.
    [InlineData("43,3 MB/s", "45441232,0 B/s", "", 45441232.0)]
    [InlineData("3,8 KB/s", "3936,0 B/s", "RPM", 3936.0)]
    public void A_speed_is_reported_in_the_unit_of_the_sensor(string shown, string raw, string unit, double expected)
    {
        Assert.Equal(expected, LibreHardwareMonitorClient.ValueFor(Speed(shown, raw), unit));
    }

    // An older LibreHardwareMonitor sends neither the type nor the raw value: what it shows is
    // counted back, in the 1024s it was made with.
    [Theory]
    [InlineData("516,0 KB/s", 528384.0)]
    [InlineData("43,3 MB/s", 45403340.8)]
    [InlineData("1,5 GB/s", 1610612736.0)]
    public void A_speed_with_no_raw_value_is_counted_back_from_what_is_shown(string shown, double bytes)
    {
        Assert.Equal(bytes, Speed(shown, rawValue: null, type: null).BytesPerSecond!.Value, precision: 1);
        Assert.Equal(bytes, Speed(shown, rawValue: null).BytesPerSecond!.Value, precision: 1);
    }

    [Fact]
    public void A_new_sensor_of_a_speed_gets_a_unit_home_assistant_knows()
    {
        // "KB/s" is what the adapter shows while idle, and no data rate unit of Home Assistant.
        var idle = Speed("3,8 KB/s", "3936,0 B/s");

        Assert.Equal("KB/s", idle.Unit);
        Assert.Equal("MB/s", LibreHardwareMonitorClient.UnitFor(idle));
        Assert.Equal("data_rate", CustomSensorUnits.DeviceClassFor(LibreHardwareMonitorClient.UnitFor(idle)));
    }

    // An adapter with no value at the moment shows "-", with no unit beside it, and a raw
    // value of " B/s". Taken for no speed, a sensor made of it then would get no unit, and
    // report bytes per second once the adapter is back.
    [Fact]
    public void A_speed_with_no_value_at_the_moment_is_still_a_speed()
    {
        var away = Speed("-", " B/s");

        Assert.True(away.IsSpeed);
        Assert.Null(away.BytesPerSecond);
        Assert.Equal("MB/s", LibreHardwareMonitorClient.UnitFor(away));
        Assert.Null(LibreHardwareMonitorClient.ValueFor(away, "MB/s"));
        Assert.Null(LibreHardwareMonitorClient.ValueFor(away, ""));
    }

    // The raw value is not the better one everywhere: with LibreHardwareMonitor set to
    // Fahrenheit it stays in Celsius, and a °F sensor would report Celsius numbers.
    [Fact]
    public void Anything_but_a_speed_is_reported_as_it_is_shown()
    {
        var fahrenheit = Speed("129,2 °F", "54,0 °C", name: "CPU Package", type: "Temperature");

        Assert.False(fahrenheit.IsSpeed);
        Assert.Null(fahrenheit.BytesPerSecond);
        Assert.Equal("°F", LibreHardwareMonitorClient.UnitFor(fahrenheit));
        Assert.Equal(129.2, LibreHardwareMonitorClient.ValueFor(fahrenheit, "°F"));
    }

    // The link speed is in bits and its raw value says B/s for them.
    [Fact]
    public void The_link_speed_of_an_adapter_is_left_as_it_is_shown()
    {
        var link = Speed("1Gbps", "1000000000,0 B/s", name: "Connection Speed");

        Assert.False(link.IsSpeed);
        Assert.Null(link.BytesPerSecond);
        Assert.Equal(1.0, LibreHardwareMonitorClient.ValueFor(link, "Gbps"));
    }

    [Theory]
    [InlineData("NaN %", "", "NaN %")]
    [InlineData("NaN %", "%", null)]
    public void Text_is_passed_on_only_by_a_sensor_with_no_unit(string shown, string unit, string? expected)
    {
        Assert.Equal(expected, LibreHardwareMonitorClient.ValueFor(Speed(shown, rawValue: null, name: "Fan", type: "Load"), unit));
    }

    // Every unit that makes a sensor a data rate in Home Assistant has to be one a speed can be counted into.
    [Theory]
    [InlineData("bit/s")]
    [InlineData("kbit/s")]
    [InlineData("Mbit/s")]
    [InlineData("Gbit/s")]
    [InlineData("B/s")]
    [InlineData("kB/s")]
    [InlineData("MB/s")]
    [InlineData("GB/s")]
    [InlineData("KiB/s")]
    [InlineData("MiB/s")]
    [InlineData("GiB/s")]
    public void A_data_rate_unit_has_its_size_in_bytes(string unit)
    {
        Assert.Equal("data_rate", CustomSensorUnits.DeviceClassFor(unit));
        Assert.NotNull(CustomSensorUnits.BytesPerSecondIn(unit));
    }
}

public class GpuAdapterTests
{
    [Theory]
    [InlineData(0, 0x13893u, "0x00000000_0x00013893")]
    [InlineData(-1, 1u, "0xFFFFFFFF_0x00000001")]
    public void Adapter_luid_is_written_like_the_gpu_counters(int high, uint low, string expected)
    {
        // The counters name an adapter luid_0x{high}_0x{low}_phys_N.
        Assert.Equal(expected, GpuAdapterList.LuidKey(high, low));
    }

    private const string IntelLuid = "0x00000000_0x0000A001";
    private const string NvidiaLuid = "0x00000000_0x0000B002";

    // A laptop with an integrated GPU and a graphics card, DXGI listing them the other way round.
    private static IReadOnlyList<GpuAdapterIdentity> TwoGpus() => GpuAdapterList.Match(
        [("Intel(R) UHD Graphics", 128), ("NVIDIA GeForce RTX 4060 Laptop GPU", 8188)],
        [("NVIDIA GeForce RTX 4060 Laptop GPU", NvidiaLuid, 8000L), ("Intel(R) UHD Graphics", IntelLuid, null), ("Microsoft Basic Render Driver", "0x00000000_0x0000C003", null)],
        name => name);

    [Fact]
    public void Adapters_keep_the_registry_order_and_get_their_own_luid()
    {
        var adapters = TwoGpus();
        Assert.Equal(["Intel(R) UHD Graphics", "NVIDIA GeForce RTX 4060 Laptop GPU"], adapters.Select(adapter => adapter.Name));
        Assert.Equal([IntelLuid, NvidiaLuid], adapters.Select(adapter => adapter.Luid));
        Assert.Equal(8188, adapters[1].MemoryMb);  // the registry's size wins over DXGI's
    }

    [Fact]
    public void Two_cards_of_one_model_get_no_luid()
    {
        // Only the name links the two lists, so which card is which can't be told.
        var adapters = GpuAdapterList.Match(
            [("RTX 4090", 24564), ("RTX 4090", 24564)],
            [("RTX 4090", "0x00000000_0x00000002", 24000L), ("RTX 4090", "0x00000000_0x00000001", 24000L)],
            name => name);
        Assert.All(adapters, adapter => Assert.Null(adapter.Luid));
        Assert.Equal(24564, adapters[0].MemoryMb);  // the registry's size stays
    }

    [Fact]
    public void Dxgi_size_is_used_when_the_registry_has_none()
    {
        var adapters = GpuAdapterList.Match(
            [("Radeon RX 7800 XT", null)],
            [("Radeon RX 7800 XT", "0x00000000_0x00000003", 16368L)],
            name => name);
        Assert.Equal(16368, adapters[0].MemoryMb);
        Assert.Equal("0x00000000_0x00000003", adapters[0].Luid);
    }

    [Fact]
    public void Each_adapter_gets_its_own_load_and_memory()
    {
        var engines = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase)
        {
            [NvidiaLuid] = new() { ["3d"] = 87.44, ["videodecode"] = 4 },
            // the Intel GPU has no running process: no counter
        };
        var memory = new Dictionary<string, (long?, long?)>(StringComparer.OrdinalIgnoreCase)
        {
            [IntelLuid] = (0, 512),
            [NvidiaLuid] = (6100, 200),
        };

        var adapters = SystemMetricsService.BuildGpuAdapters(TwoGpus(), engines, memory);

        Assert.Equal(0, adapters[0].Usage);
        Assert.Empty(adapters[0].Engines!);
        Assert.Equal(512, adapters[0].MemorySharedMb);
        Assert.Equal(87.4, adapters[1].Usage);
        Assert.Equal(87.4, adapters[1].Engines!["3d"]);
        Assert.Equal(6100, adapters[1].MemoryDedicatedMb);
    }

    [Fact]
    public void An_adapter_without_a_luid_has_no_values()
    {
        var adapters = SystemMetricsService.BuildGpuAdapters(
            [new GpuAdapterIdentity("Virtual Display", null, null)],
            new Dictionary<string, Dictionary<string, double>>(),
            new Dictionary<string, (long?, long?)>());

        Assert.Null(adapters[0].Usage);
        Assert.Null(adapters[0].Engines);
    }
}

public class LanIpTests
{
    // Windows' own order on a laptop with VirtualBox: the host-only adapter comes first.
    private static readonly (NetworkAddressInfo, int, bool)[] Adapters =
    [
        (new NetworkAddressInfo("Ethernet", "VirtualBox Host-Only Ethernet Adapter", "192.168.56.1"), 7, false),
        (new NetworkAddressInfo("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", "172.25.16.1"), 41, false),
        (new NetworkAddressInfo("Wi-Fi", "Intel(R) Wi-Fi 7 BE201", "192.168.1.129"), 16, true),
    ];

    [Fact]
    public void The_routed_adapter_comes_first()
    {
        var ordered = SystemMetricsService.OrderNetworkAddresses(Adapters, routedInterfaceIndex: 16);
        Assert.Equal(["192.168.1.129", "192.168.56.1", "172.25.16.1"], ordered.Select(address => address.Address));
    }

    [Fact]
    public void Without_a_route_out_an_adapter_with_a_gateway_comes_first()
    {
        var ordered = SystemMetricsService.OrderNetworkAddresses(Adapters, routedInterfaceIndex: null);
        Assert.Equal("192.168.1.129", ordered[0].Address);
    }
}

public class UserSessionTests
{
    [Fact]
    public void The_console_user_comes_first()
    {
        // Signed in at the screen (session 1) and over Remote Desktop (session 3).
        Assert.Equal(1, SystemMetricsService.ChooseUserSession([(3, "active"), (1, "active")], consoleId: 1));
    }

    [Fact]
    public void Over_remote_desktop_only_the_active_session_is_taken()
    {
        // The console (1) shows the sign-in screen with nobody in it, so it is not in the list.
        Assert.Equal(1, SystemMetricsService.ChooseUserSession([(2, "disconnected"), (4, "active")], consoleId: 1));
    }

    [Fact]
    public void A_disconnected_session_is_the_last_resort()
    {
        Assert.Equal(0, SystemMetricsService.ChooseUserSession([(2, "disconnected")], consoleId: 1));
    }

    [Fact]
    public void A_reload_brings_another_app_s_saved_settings_into_the_instance_in_use()
    {
        // The app that takes the connection over at a user switch reads the file again: the
        // app that talked until then may have saved other connection settings.
        var folder = Directory.CreateTempSubdirectory("hass-agent-reload-").FullName;
        try
        {
            var paths = new AppPaths(folder, Path.Combine(folder, "settings.json"), Path.Combine(folder, "log.txt"), Path.Combine(folder, "device-id"), []);
            var log = new FileLog(paths.LogFile);
            SettingsStore.Save(paths, new CompanionSettings
            {
                MqttHost = "broker.new", MqttPort = 8883, MqttUseTls = true, LocalApiEnabled = true, Port = 5200, SendspinEnabled = true
            });

            var inUse = new CompanionSettings { MqttHost = "broker.old", MqttPort = 1883, LocalApiEnabled = false, Port = 5115 };
            Assert.Equal(SettingsReload.Changed, SettingsStore.ReloadInto(paths, inUse, log));

            Assert.Equal("broker.new", inUse.MqttHost);
            Assert.Equal(8883, inUse.MqttPort);
            Assert.True(inUse.MqttUseTls);
            Assert.True(inUse.LocalApiEnabled);
            Assert.Equal(5200, inUse.Port);
            Assert.True(inUse.SendspinEnabled);
            // Nothing new in the file: no reload to open the settings window again for.
            Assert.Equal(SettingsReload.Unchanged, SettingsStore.ReloadInto(paths, inUse, log));

            // A file that cannot be read is told apart from one with nothing new, and leaves the
            // instance as it is: the handover tries it again.
            using (new FileStream(paths.SettingsFile, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal(SettingsReload.Failed, SettingsStore.ReloadInto(paths, inUse, log));
            }

            Assert.Equal("broker.new", inUse.MqttHost);
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }

    [Fact]
    public void One_tray_app_of_the_pc_talks_to_home_assistant()
    {
        // The console's session stands for the PC when it runs a tray app, final.
        var election = SystemMetricsService.ElectAmong([(1, "active"), (5, "active")], consoleId: 1, sessionsWithApp: new HashSet<uint> { 1, 5 });
        Assert.Equal(new SessionElection(1, Provisional: false), election);
        Assert.True(SessionRole.Decide(election, current: 1, new HashSet<uint> { 1, 5 }).Talks);
        Assert.False(SessionRole.Decide(election, current: 5, new HashSet<uint> { 1, 5 }).Talks);

        // Nothing known about which apps run: the sessions alone decide, final.
        Assert.Equal(new SessionElection(1, Provisional: false), SystemMetricsService.ElectAmong([(1, "active"), (5, "active")], consoleId: 1, sessionsWithApp: new HashSet<uint>()));

        // The console's user has no app (may not use the settings): the one that has talks, provisionally.
        var fallback = SystemMetricsService.ElectAmong([(1, "active"), (5, "disconnected"), (6, "active")], consoleId: 1, sessionsWithApp: new HashSet<uint> { 5, 6 });
        Assert.Equal(new SessionElection(6, Provisional: true), fallback);

        // Windows could not list the sessions: the lowest session with an app talks; with no list of those either, every app does.
        Assert.True(SessionRole.Decide(null, current: 7, new HashSet<uint> { 7, 9 }).Talks);
        Assert.False(SessionRole.Decide(null, current: 9, new HashSet<uint> { 7, 9 }).Talks);
        Assert.True(SessionRole.Decide(null, current: 9, new HashSet<uint>()).Talks);
        Assert.True(SessionRole.Decide(null, current: 9, new HashSet<uint>()).Provisional);

        // Two apps that both see each other's session agree on one of them, whichever asks.
        var seen = new HashSet<uint> { 4, 11 };
        Assert.True(SessionRole.Decide(null, current: 4, seen).Talks);
        Assert.False(SessionRole.Decide(null, current: 11, seen).Talks);
        // An app that knows only its own session (the list always holds it) talks: it is alone as far as it can tell.
        Assert.True(SessionRole.Decide(null, current: 11, new HashSet<uint> { 11 }).Talks);
        Assert.Equal(-1, SystemMetricsService.ChooseUserSession([], consoleId: 1));
    }

    [Fact]
    public void A_provisional_claim_connects_only_with_the_turn_in_hand()
    {
        // Two apps that each see only themselves both claim the connection provisionally; the
        // PC's one turn decides, and an app that cannot tell whose turn it is waits.
        var provisional = new SessionVerdict(Talks: true, Provisional: true);
        Assert.True(SessionRole.MayConnect(provisional, turnTaken: true));
        Assert.False(SessionRole.MayConnect(provisional, turnTaken: false));
        // A final verdict (the sessions named this one) connects even when the turn cannot be told.
        var final = new SessionVerdict(Talks: true, Provisional: false);
        Assert.True(SessionRole.MayConnect(final, turnTaken: false));
        // Denied twice in a row (an app that hangs with the turn, or a hand on the name that is
        // no app's): the third time it connects all the same, rather than stay out for good.
        Assert.False(SessionRole.MayConnect(provisional, turnTaken: false, deniedBefore: 1));
        Assert.True(SessionRole.MayConnect(provisional, turnTaken: false, deniedBefore: 2));
    }

    [Fact]
    public void The_leave_of_a_restart_stays_under_what_the_new_instance_waits()
    {
        // The new instance waits on the mutex for the old one to leave; every bounded step of
        // the leave (the player's goodbye, the connection's stop) adds up to less than that.
        Assert.True(AppRestart.PlayerLeaveTimeout + AppRestart.ConnectionLeaveTimeout + AppRestart.RoleLeaveTimeout < AppRestart.WaitForTheOneBefore);
        // The rest of a bound already spent is zero, never a negative wait (which a wait refuses).
        Assert.Equal(TimeSpan.Zero, Program.Remaining(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(6)));
        Assert.Equal(TimeSpan.FromSeconds(2), Program.Remaining(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public void A_wait_for_the_turn_is_called_off_when_the_app_leaves()
    {
        // One app holds the turn; another, waiting for it, is told to leave: its wait ends at
        // once with no turn (not after the 15 s it would give the holder), so nothing of it
        // connects into the shutdown. The turn, let go later, is free for the next app.
        var folder = Directory.CreateTempSubdirectory("hass-agent-turn-").FullName;
        try
        {
            var log = new FileLog(Path.Combine(folder, "log.txt"));
            var names = $".test-{Guid.NewGuid():N}";
            using var holder = new HomeAssistantLink(folder, log, names);
            using var waiter = new HomeAssistantLink(folder, log, names);
            Assert.True(holder.Take(TestContext.Current.CancellationToken));

            using var leaving = new CancellationTokenSource();
            leaving.CancelAfter(200);
            var watch = Stopwatch.StartNew();
            Assert.False(waiter.Take(leaving.Token));
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"the wait took {watch.Elapsed}");
            // Already leaving: no wait at all.
            Assert.False(waiter.Take(leaving.Token));

            holder.LetGo();
            Assert.True(waiter.Take(TestContext.Current.CancellationToken));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }

    [Fact]
    public void The_handover_is_open_to_those_who_may_use_the_settings()
    {
        // The handover's named objects carry the settings folder's rule (who may use the app on
        // this PC); with no folder to read, every signed-in user may take part. An app marks its
        // session as one that runs the app, for the election; a session without the mark runs none.
        var folder = Directory.CreateTempSubdirectory("hass-agent-link-").FullName;
        try
        {
            Assert.NotEmpty(HomeAssistantLink.Participants(folder));
            var fallback = HomeAssistantLink.Participants(Path.Combine(folder, "missing"));
            Assert.Single(fallback);
            Assert.Equal(new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), fallback[0]);

            var log = new FileLog(Path.Combine(folder, "log.txt"));
            using (new SessionPresence(folder, log))
            {
                Assert.True(SessionPresence.Exists((uint)Process.GetCurrentProcess().SessionId));
            }

            Assert.False(SessionPresence.Exists(uint.MaxValue - 7));
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); } catch { }
        }
    }
}

public class SessionLockedTests
{
    [Theory]
    [InlineData(0, true)]    // WTS_SESSIONSTATE_LOCK
    [InlineData(1, false)]   // WTS_SESSIONSTATE_UNLOCK
    [InlineData(-1, null)]   // WTS_SESSIONSTATE_UNKNOWN
    public void Session_flags_say_whether_the_session_is_locked(int flags, bool? locked)
    {
        Assert.Equal(locked, SystemMetricsService.SessionLockedFromFlags(flags));
    }
}

public class NotificationRegistrationTests
{
    private const string Exe = @"C:\Program Files\HASS.Agent .NET10\HASS.Agent.NET10.exe";

    [Theory]
    [InlineData("\"C:\\Program Files\\HASS.Agent .NET10\\HASS.Agent.NET10.exe\" -ToastActivated", true)]
    [InlineData("\"c:\\program files\\hass.agent .net10\\hass.agent.net10.exe\"", true)]
    [InlineData("C:\\Program Files\\HASS.Agent .NET10\\HASS.Agent.NET10.exe", true)]
    [InlineData("\"D:\\Copy\\C:\\Program Files\\HASS.Agent .NET10\\HASS.Agent.NET10.exe\" -ToastActivated", false)]
    [InlineData("\"C:\\Program Files\\HASS.Agent .NET10\\HASS.Agent.NET10.exe.old\" -ToastActivated", false)]
    [InlineData("\"C:\\Program Files\\HASS.Agent .NET10\\HASS.Agent.NET10.exe", false)]
    public void Only_a_command_that_starts_this_exe_matches(string command, bool matches)
    {
        Assert.Equal(matches, HASS.Agent.Companion.Tray.ToastPresenter.CommandStarts(command, Exe));
    }
}

public class SettingsTests
{
    [Fact]
    public void Custom_notification_name_counts_only_when_ticked_and_not_empty()
    {
        Assert.Null(new CompanionSettings { CustomNotificationName = "Garage PC" }.EffectiveNotificationName);
        Assert.Null(new CompanionSettings { CustomNotificationNameEnabled = true, CustomNotificationName = "  " }.EffectiveNotificationName);
        Assert.Equal("Garage PC", new CompanionSettings { CustomNotificationNameEnabled = true, CustomNotificationName = " Garage PC " }.EffectiveNotificationName);

        var tooLong = new CompanionSettings { CustomNotificationNameEnabled = true, CustomNotificationName = new string('x', 100) };
        tooLong.Normalize();
        Assert.Equal(CompanionSettings.MaxNotificationNameLength, tooLong.CustomNotificationName.Length);
    }

    [Fact]
    public void Custom_sensor_ids_are_clean_and_unique()
    {
        var used = new HashSet<string>();

        Assert.Equal("cpu_temp", CompanionSettings.NormalizeCustomSensorId(" CPU_Temp! ", used));
        var repeated = CompanionSettings.NormalizeCustomSensorId("cpu_temp", used);
        Assert.NotEqual("cpu_temp", repeated);
        Assert.Matches("^[0-9a-f]{32}$", repeated);
        Assert.Matches("^[0-9a-f]{32}$", CompanionSettings.NormalizeCustomSensorId("!!!", used));
    }

    [Fact]
    public void Normalized_settings_always_have_a_serial_number()
    {
        var settings = new CompanionSettings { SerialNumber = " " };

        settings.Normalize();

        Assert.Matches("^[0-9a-f]{32}$", settings.SerialNumber);
    }

    [Fact]
    public void A_sensor_key_of_before_is_read_as_the_renamed_one()
    {
        var settings = new CompanionSettings
        {
            BuiltInSensors =
            [
                new BuiltInSensorSetting { Key = "system_drive_free_gb", Service = false, TrayApp = true, PollingProfile = "hourly" },
                new BuiltInSensorSetting { Key = "memory_available_mb", Service = false, TrayApp = false },
            ],
            CustomSensors =
            [
                new CustomSensorDefinition { Id = "a", Name = "Drive size", Type = CustomSensorTypes.BuiltInAttribute, Parameter = "system_drive_free_gb.total_gb", Service = true },
                new CustomSensorDefinition { Id = "b", Name = "Free", Type = CustomSensorTypes.BuiltInAttribute, Parameter = "memory_available_mb", Service = true },
            ]
        };

        settings.Normalize();

        var drive = Assert.Single(settings.BuiltInSensors, sensor => sensor.Key == "system_drive");
        Assert.True(drive.TrayApp);
        Assert.False(drive.Service);
        Assert.Equal("hourly", drive.PollingProfile);
        var memory = Assert.Single(settings.BuiltInSensors, sensor => sensor.Key == "memory_available");
        Assert.False(memory.TrayApp);
        Assert.DoesNotContain(settings.BuiltInSensors, sensor => sensor.Key is "system_drive_free_gb" or "memory_available_mb");
        Assert.Equal("system_drive.total_gb", settings.CustomSensors[0].Parameter);
        Assert.Equal("memory_available", settings.CustomSensors[1].Parameter);
    }

    [Fact]
    public void The_metrics_payload_carries_a_renamed_sensor_under_both_keys()
    {
        // The record has many fields; built with defaults, the two that matter set.
        var constructor = typeof(SystemMetricsMessage).GetConstructors().Single();
        var arguments = constructor.GetParameters()
            .Select(parameter => parameter.Name switch
            {
                "MemoryAvailableMb" => (object)6262L,
                "SystemDriveFreeGb" => 295.4,
                "Attributes" => new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
                _ => parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null
            })
            .ToArray();
        var message = (SystemMetricsMessage)constructor.Invoke(arguments);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(message));

        var root = json.RootElement;
        Assert.Equal(6262, root.GetProperty("memory_available").GetInt64());
        Assert.Equal(6262, root.GetProperty("memory_available_mb").GetInt64());
        Assert.Equal(295.4, root.GetProperty("system_drive").GetDouble());
        Assert.Equal(295.4, root.GetProperty("system_drive_free_gb").GetDouble());
    }

    [Fact]
    public void The_catalog_knows_the_keys_of_before_but_does_not_list_them()
    {
        Assert.Equal("system_drive", BuiltInSensorCatalog.CurrentKey("system_drive_free_gb"));
        Assert.Equal("cpu_usage", BuiltInSensorCatalog.CurrentKey("cpu_usage"));
        Assert.Equal("memory_available_mb", BuiltInSensorCatalog.FormerKey("memory_available"));
        Assert.Null(BuiltInSensorCatalog.FormerKey("cpu_usage"));
        Assert.Equal("system_drive", BuiltInSensorCatalog.Find("system_drive_free_gb")?.Key);
        Assert.All(BuiltInSensorCatalog.RenamedKeys, pair =>
        {
            Assert.DoesNotContain(pair.Key, BuiltInSensorCatalog.AllKeys);
            Assert.Contains(pair.Value, BuiltInSensorCatalog.AllKeys);
        });
    }

    [Fact]
    public void Local_api_is_off_by_default_and_has_no_key_while_off()
    {
        var settings = new CompanionSettings { ApiKey = "0123456789abcdef0123456789abcdef" };

        settings.Normalize();

        Assert.False(settings.LocalApiEnabled);
        Assert.Equal(string.Empty, settings.ApiKey);
    }

    [Theory]
    [InlineData("""{"deviceName":"PC","apiKey":"0123456789abcdef0123456789abcdef"}""", true, "0123456789abcdef0123456789abcdef")]  // before 10.9.3: always on
    [InlineData("""{"deviceName":"PC","apiKey":""}""", false, "")]                                                                   // before 10.9.3, no key yet: nothing to keep
    [InlineData("""{"deviceName":"PC","localApiEnabled":false,"apiKey":"0123456789abcdef0123456789abcdef"}""", false, "")]          // this version, turned off
    [InlineData("""{"deviceName":"PC","localApiEnabled":true,"apiKey":"0123456789abcdef0123456789abcdef"}""", true, "0123456789abcdef0123456789abcdef")]
    public void A_settings_file_from_before_the_switch_keeps_the_local_api_on(string json, bool expectedOn, string expectedKey)
    {
        var settings = JsonSerializer.Deserialize<CompanionSettings>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

        var kept = SettingsStore.KeepLocalApiOnFromOlderFile(json, settings);
        settings.Normalize();

        Assert.Equal(expectedOn && !json.Contains("localApiEnabled"), kept);
        Assert.Equal(expectedOn, settings.LocalApiEnabled);
        Assert.Equal(expectedKey, settings.ApiKey);
    }

    [Fact]
    public void Turning_the_local_api_on_makes_a_key_and_keeps_it()
    {
        var settings = new CompanionSettings { LocalApiEnabled = true };

        settings.Normalize();
        var key = settings.ApiKey;
        settings.Normalize();

        Assert.Matches("^[0-9a-f]{32}$", key);
        Assert.Equal(key, settings.ApiKey);
    }

    [Fact]
    public void Export_leaves_every_secret_out_and_import_makes_a_new_key()
    {
        var settings = new CompanionSettings
        {
            DeviceName = "PC-1", LocalApiEnabled = true, MqttUsername = "ha",
            LibreHardwareMonitorUser = "lhm"
        };
        settings.Normalize();
        settings.SetMqttPassword("secret-mqtt");
        settings.SetHaApiToken("secret-token");
        settings.SetLibreHardwareMonitorPassword("secret-lhm");
        var keyBefore = settings.ApiKey;

        var json = SettingsStore.ExportJson(settings);

        Assert.DoesNotContain("secret-", json);
        Assert.DoesNotContain(keyBefore, json);
        using (var document = JsonDocument.Parse(json))
        {
            foreach (var secret in SettingsStore.SecretsLeftOutOfExport)
            {
                Assert.False(document.RootElement.TryGetProperty(secret, out _), secret);
            }

            Assert.Equal("PC-1", document.RootElement.GetProperty("deviceName").GetString());
            Assert.Equal("ha", document.RootElement.GetProperty("mqttUsername").GetString());
            Assert.Equal("lhm", document.RootElement.GetProperty("libreHardwareMonitorUser").GetString());
        }

        var imported = JsonSerializer.Deserialize<CompanionSettings>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        imported.Normalize();
        Assert.True(imported.LocalApiEnabled);
        Assert.Matches("^[0-9a-f]{32}$", imported.ApiKey);
        Assert.NotEqual(keyBefore, imported.ApiKey);
        Assert.Equal(string.Empty, imported.GetLibreHardwareMonitorPassword());
    }

    [Theory]
    [InlineData(0, false, 1883)]
    [InlineData(70000, true, 8883)]
    [InlineData(1884, false, 1884)]
    public void Mqtt_port_falls_back_to_the_default_of_the_transport(int port, bool tls, int expected)
    {
        var settings = new CompanionSettings { MqttPort = port, MqttUseTls = tls };

        settings.Normalize();

        Assert.Equal(expected, settings.MqttPort);
    }

    [Fact]
    public void Local_api_never_binds_to_loopback_only()
    {
        var settings = new CompanionSettings { BindHost = "127.0.0.1" };

        settings.Normalize();

        Assert.Equal("0.0.0.0", settings.BindHost);
    }
}

public class MediaPlayerTests
{
    [Fact]
    public void Playmedia_announce_flag_is_read_and_defaults_to_off()
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        var announced = JsonSerializer.Deserialize<MediaCommand>("""{"command":"playmedia","data":"http://ha.local:8123/tts.mp3","announce":true}""", options);
        Assert.NotNull(announced);
        Assert.True(announced.Announce);
        Assert.Equal("http://ha.local:8123/tts.mp3", announced.Data?.ToString());

        // The integration before 10.9.2 sends no flag at all.
        var plain = JsonSerializer.Deserialize<MediaCommand>("""{"command":"playmedia","data":"http://ha.local:8123/song.mp3"}""", options);
        Assert.NotNull(plain);
        Assert.False(plain.Announce);
    }

    [Theory]
    [InlineData("http://ha.local:8123/api/tts_proxy/x.mp3", true)]
    [InlineData("https://example.org/a.mp3", true)]
    [InlineData("file:///C:/Windows/Media/chimes.wav", false)]
    [InlineData("/local/a.mp3", false)]
    [InlineData("  ", false)]
    [InlineData(null, false)]
    public void Only_http_addresses_are_played(string? address, bool played)
    {
        Assert.Equal(played, MediaSessionService.TryParseMediaUri(address, out var uri));
        Assert.Equal(played, uri is not null);
    }

    [Fact]
    public void Announcement_settings_have_sensible_defaults_and_a_volume_within_range()
    {
        var settings = new CompanionSettings();
        Assert.True(settings.MediaPlayerCoverArtEnabled);
        Assert.True(settings.AnnouncementVolumeEnabled);
        Assert.True(settings.AnnouncementPausesMedia);
        Assert.Equal(CompanionSettings.DefaultAnnouncementVolume, settings.AnnouncementVolume);

        foreach (var outOfRange in new[] { 0, -5, 101, 1000 })
        {
            var broken = new CompanionSettings { AnnouncementVolume = outOfRange };
            broken.Normalize();
            Assert.Equal(CompanionSettings.DefaultAnnouncementVolume, broken.AnnouncementVolume);
        }

        var kept = new CompanionSettings { AnnouncementVolume = 35 };
        kept.Normalize();
        Assert.Equal(35, kept.AnnouncementVolume);
    }

    [Fact]
    public void The_volume_device_is_the_windows_default_unless_a_name_is_set()
    {
        var settings = new CompanionSettings();
        Assert.Equal(string.Empty, settings.VolumeDevice);
        Assert.Equal(string.Empty, settings.VolumeDeviceId);

        // A null in the file (an edit by hand) is the default, as an empty text is.
        var edited = new CompanionSettings { VolumeDevice = null!, VolumeDeviceId = null! };
        edited.Normalize();
        Assert.Equal(string.Empty, edited.VolumeDevice);
        Assert.Equal(string.Empty, edited.VolumeDeviceId);

        // An id without a name is no choice: the window could not show whose it is.
        var idOnly = new CompanionSettings { VolumeDevice = "  ", VolumeDeviceId = "{0.0.0.00000000}.{aaaa}" };
        idOnly.Normalize();
        Assert.Equal(string.Empty, idOnly.VolumeDevice);
        Assert.Equal(string.Empty, idOnly.VolumeDeviceId);

        var chosen = new CompanionSettings { VolumeDevice = " Speakers (USB Audio) ", VolumeDeviceId = " {0.0.0.00000000}.{aaaa} " };
        chosen.Normalize();
        Assert.Equal("Speakers (USB Audio)", chosen.VolumeDevice);
        Assert.Equal("{0.0.0.00000000}.{aaaa}", chosen.VolumeDeviceId);

        // A name alone is a choice: the device is found by it.
        var nameOnly = new CompanionSettings { VolumeDevice = "Speakers (USB Audio)", VolumeDeviceId = null! };
        nameOnly.Normalize();
        Assert.Equal("Speakers (USB Audio)", nameOnly.VolumeDevice);
        Assert.Equal(string.Empty, nameOnly.VolumeDeviceId);
    }
}

public class SystemHealthTests
{
    [Fact]
    public void Attribute_paths_repeat_for_every_item_the_pc_has()
    {
        var paths = new[] { "gpu_usage.name", "gpu_usage.adapters[0].usage", "gpu_usage.adapters[0].engines.3d", "active_display.displays[0].name" };
        int? Count(string list) => list switch { "gpu_usage.adapters" => 2, _ => null };

        var expanded = BuiltInSensorCatalog.ExpandAttributePaths(paths, Count);

        Assert.Equal(
        [
            "gpu_usage.name",
            "gpu_usage.adapters[0].usage", "gpu_usage.adapters[1].usage",
            "gpu_usage.adapters[0].engines.3d", "gpu_usage.adapters[1].engines.3d",
            // A list never seen keeps its [0].
            "active_display.displays[0].name"
        ], expanded);
    }

    [Fact]
    public void Drives_are_joined_to_their_counters_and_zero_means_not_reported()
    {
        var disks = new[]
        {
            new PhysicalDiskRow("2", "Kingston DataTraveler 3.0", 7, 0),
            new PhysicalDiskRow("0", "WDC WD30EFRX-68EUZN0", 11, 3, HealthStatus: 1),
            new PhysicalDiskRow("1", "KINGSTON SFYRD2000G", 17, 4, HealthStatus: 0)
        };
        var counters = new[]
        {
            new ReliabilityRow("1", 43, 84, 0, 0),
            new ReliabilityRow("0", 32, 0, 35908, 0),
            new ReliabilityRow("2", 0, 0, 0, 0)
        };

        var drives = DriveHealth.Compose(disks, counters, systemDiskId: "1");

        // The system drive first, then by name.
        Assert.Equal(["KINGSTON SFYRD2000G", "Kingston DataTraveler 3.0", "WDC WD30EFRX-68EUZN0"], drives.Select(drive => drive.Name));
        var nvme = drives[0];
        Assert.True(nvme.System);
        Assert.Equal(("NVMe", "SSD", 43, 84), (nvme.Bus, nvme.Media, nvme.Temperature, nvme.TemperatureMax));
        Assert.Null(nvme.PowerOnHours);
        Assert.Equal(0, nvme.Wear);
        var sata = drives[2];
        Assert.Equal(("SATA", "HDD", 32, 35908L), (sata.Bus, sata.Media, sata.Temperature, sata.PowerOnHours));
        Assert.Null(sata.TemperatureMax);
        var usb = drives[1];
        Assert.Equal("USB", usb.Bus);
        Assert.Null(usb.Temperature);
        Assert.Null(usb.Wear);

        // Windows' verdict per drive, and the worst of them as the sensor's value.
        Assert.Equal(["healthy", "unknown", "warning"], drives.Select(drive => drive.Health));
        Assert.Equal("warning", DriveHealth.WorstHealth(drives));
        Assert.Equal("unknown", DriveHealth.WorstHealth([]));
        Assert.Equal("unhealthy", DriveHealth.WorstHealth([nvme with { Health = "unhealthy" }, sata]));
    }

    [Theory]
    [InlineData("drive_health.temperature", "°C")]
    [InlineData("drive_health.drives[1].temperature_max", "°C")]
    [InlineData("drive_health.drives[0].power_on_hours", "h")]
    [InlineData("drive_health.drives[0].name", "")]
    [InlineData("gpu_usage.adapters[0].memory_gb", "GB")]
    [InlineData("gpu_usage.memory_shared_mb", "MB")]
    [InlineData("gpu_usage.adapters[1].engines.3d", "%")]
    [InlineData("gpu_usage.npu_usage", "%")]
    [InlineData("memory_usage.used_gb", "GB")]
    [InlineData("active_display.displays[0].width", "px")]
    [InlineData("sleep_blocked.primary_blocker", "")]
    public void Attribute_sensors_made_from_the_list_get_their_unit(string path, string unit)
    {
        Assert.Equal(unit, BuiltInSensorCatalog.AttributeUnit(path));
    }

    [Fact]
    public void An_attribute_sensor_keeps_only_the_roles_that_read_its_sensor()
    {
        var settings = new CompanionSettings
        {
            CustomSensors =
            [
                // Drive health is the service's; the active window is the app's; GPU is both.
                new CustomSensorDefinition { Type = CustomSensorTypes.BuiltInAttribute, Parameter = "drive_health.drives[0].temperature", TrayApp = true, Service = true },
                new CustomSensorDefinition { Type = CustomSensorTypes.BuiltInAttribute, Parameter = "active_window", TrayApp = true, Service = true },
                new CustomSensorDefinition { Type = CustomSensorTypes.BuiltInAttribute, Parameter = "gpu_usage.adapters[1].usage", TrayApp = true, Service = true },
                new CustomSensorDefinition { Type = CustomSensorTypes.ProcessRunning, Parameter = "notepad", TrayApp = true, Service = true }
            ]
        };

        settings.Normalize();

        Assert.Equal([(false, true), (true, false), (true, true), (true, true)], settings.CustomSensors.Select(sensor => (sensor.TrayApp, sensor.Service)));
    }

    [Fact]
    public void Gigabytes_sit_next_to_megabytes()
    {
        Assert.Equal(7.5, SystemMetricsService.MbToGb(7680));
        Assert.Null(SystemMetricsService.MbToGb(null));

        var adapter = new GpuAdapterInfo("RTX 4060", 8188, 12.5, new Dictionary<string, double>(), 2048, 512);
        var json = JsonSerializer.Serialize(adapter);
        Assert.Contains("\"memory_gb\":8", json);
        Assert.Contains("\"memory_dedicated_gb\":2", json);
        Assert.Contains("\"memory_shared_gb\":0.5", json);
        Assert.Contains("\"memory_dedicated_mb\":2048", json);
    }

    [Fact]
    public void Fast_interval_floor_is_five_seconds_unless_the_danger_zone_unlocks_it()
    {
        var locked = new CompanionSettings { FastSensorIntervalSeconds = 2 };
        locked.Normalize();
        Assert.Equal(5, locked.FastSensorIntervalSeconds);

        var unlocked = new CompanionSettings { FastSensorIntervalSeconds = 2, FastSensorsUnlocked = true };
        unlocked.Normalize();
        Assert.Equal(2, unlocked.FastSensorIntervalSeconds);

        var seven = new CompanionSettings { FastSensorIntervalSeconds = 7 };
        seven.Normalize();
        Assert.Equal(7, seven.FastSensorIntervalSeconds);

        // Nonsense still falls back to the default.
        var broken = new CompanionSettings { FastSensorIntervalSeconds = 0, FastSensorsUnlocked = true };
        broken.Normalize();
        Assert.Equal(10, broken.FastSensorIntervalSeconds);
    }

    [Fact]
    public void Editor_list_keeps_the_megabyte_twins_after_the_gigabyte_ones()
    {
        var gpu = BuiltInSensorCatalog.Find("gpu_usage")!;
        var paths = BuiltInSensorCatalog.EditorAttributePaths(gpu);

        Assert.Contains("gpu_usage.memory_dedicated_gb", paths);
        Assert.Contains("gpu_usage.memory_dedicated_mb", paths);
        Assert.Contains("gpu_usage.adapters[0].memory_mb", paths);
        Assert.True(paths.ToList().IndexOf("gpu_usage.memory_dedicated_gb") < paths.ToList().IndexOf("gpu_usage.memory_dedicated_mb"));

        // Totals have no megabyte twin.
        var memory = BuiltInSensorCatalog.Find("memory_usage")!;
        Assert.DoesNotContain("memory_usage.total_mb", BuiltInSensorCatalog.EditorAttributePaths(memory));
    }
}

public class SensorProfileTests
{
    [Fact]
    public void A_built_in_sensor_runs_on_the_profile_the_user_picked_when_it_may()
    {
        var gpu = BuiltInSensorCatalog.Find("gpu_usage")!;
        var volume = BuiltInSensorCatalog.Find("volume")!;
        var bootTime = BuiltInSensorCatalog.Find("boot_time")!;

        Assert.True(BuiltInSensorCatalog.CanChangeProfile(gpu));
        Assert.False(BuiltInSensorCatalog.CanChangeProfile(volume));
        Assert.False(BuiltInSensorCatalog.CanChangeProfile(bootTime));

        Assert.Equal(SensorPollingProfile.Fast, BuiltInSensorCatalog.EffectiveProfile(gpu, new BuiltInSensorSetting { Key = "gpu_usage", PollingProfile = "fast" }));
        Assert.Equal(SensorPollingProfile.Hourly, BuiltInSensorCatalog.EffectiveProfile(gpu, new BuiltInSensorSetting { Key = "gpu_usage", PollingProfile = "HOURLY" }));
        // The catalog's own when there is no choice, nonsense, startup, or a sensor that cannot move.
        Assert.Equal(SensorPollingProfile.Normal, BuiltInSensorCatalog.EffectiveProfile(gpu, null));
        Assert.Equal(SensorPollingProfile.Normal, BuiltInSensorCatalog.EffectiveProfile(gpu, new BuiltInSensorSetting { Key = "gpu_usage", PollingProfile = "weekly" }));
        Assert.Equal(SensorPollingProfile.Normal, BuiltInSensorCatalog.EffectiveProfile(gpu, new BuiltInSensorSetting { Key = "gpu_usage", PollingProfile = "startup" }));
        Assert.Equal(SensorPollingProfile.Fast, BuiltInSensorCatalog.EffectiveProfile(volume, new BuiltInSensorSetting { Key = "volume", PollingProfile = "hourly" }));
        Assert.Equal(SensorPollingProfile.Startup, BuiltInSensorCatalog.EffectiveProfile(bootTime, new BuiltInSensorSetting { Key = "boot_time", PollingProfile = "fast" }));
    }

    [Fact]
    public void Settings_keep_a_profile_only_when_it_is_a_real_change()
    {
        var settings = new CompanionSettings
        {
            BuiltInSensors =
            [
                new BuiltInSensorSetting { Key = "gpu_usage", Service = true, PollingProfile = "fast" },
                new BuiltInSensorSetting { Key = "cpu_usage", Service = true, PollingProfile = "fast" },
                new BuiltInSensorSetting { Key = "volume", TrayApp = true, PollingProfile = "hourly" },
                new BuiltInSensorSetting { Key = "boot_time", Service = true, PollingProfile = "normal" },
                new BuiltInSensorSetting { Key = "memory_usage", Service = true, PollingProfile = "sometimes" }
            ]
        };

        settings.Normalize();

        string? Profile(string key) => settings.BuiltInSensors.Single(sensor => sensor.Key == key).PollingProfile;
        Assert.Equal("fast", Profile("gpu_usage"));
        Assert.Null(Profile("cpu_usage"));
        Assert.Null(Profile("volume"));
        Assert.Null(Profile("boot_time"));
        Assert.Null(Profile("memory_usage"));
        Assert.Equal(SensorPollingProfile.Fast, BuiltInSensorCatalog.EffectiveProfile("gpu_usage", settings.BuiltInSensors));
        Assert.Equal(SensorPollingProfile.Fast, BuiltInSensorCatalog.EffectiveProfile("cpu_usage", settings.BuiltInSensors));
    }
}

public class CustomSensorUnitTests
{
    [Theory]
    [InlineData("°C", "temperature")]
    [InlineData(" °F ", "temperature")]
    [InlineData("GB", "data_size")]
    [InlineData("GiB", "data_size")]
    [InlineData("MB/s", "data_rate")]
    [InlineData("h", "duration")]
    [InlineData("W", "power")]
    [InlineData("MHz", "frequency")]
    [InlineData("kWh", null)]
    [InlineData("%", null)]
    [InlineData("RPM", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void A_custom_sensor_gets_a_device_class_from_its_unit(string? unit, string? deviceClass)
    {
        Assert.Equal(deviceClass, CustomSensorUnits.DeviceClassFor(unit));
    }
}

public class PublishPaceTests
{
    [Fact]
    public async Task A_fast_custom_sensor_refreshes_its_source_while_the_hourly_built_in_keeps_its_pace()
    {
        var log = new HASS.Agent.Companion.Logging.FileLog(Path.Combine(Path.GetTempPath(), "hass-agent-tests.log"));
        using var service = new SystemMetricsService(log, null);
        // Only the memory usage, on hourly: nothing else may touch the memory read.
        var builtIn = new List<BuiltInSensorSetting>
        {
            new() { Key = "memory_usage", TrayApp = true, Service = true, PollingProfile = "hourly" }
        };
        var custom = new List<CustomSensorDefinition>
        {
            new() { Id = "mem", Type = CustomSensorTypes.BuiltInAttribute, Parameter = "memory_usage.available_gb", PollingProfile = "fast", TrayApp = true, Service = true }
        };
        var fast = new HashSet<SensorPollingProfile> { SensorPollingProfile.Fast };

        // The first read takes everything.
        var first = service.Read(custom, serviceRole: false, dueProfiles: SensorPollingProfiles.All, builtInSensors: builtIn);
        Assert.Equal(1, service.MemoryReads);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        // A fast cycle: the custom sensor is fast, so the memory is read again for it...
        var second = service.Read(custom, serviceRole: false, dueProfiles: fast, builtInSensors: builtIn);
        Assert.Equal(2, service.MemoryReads);
        Assert.NotNull(second.CustomSensors.Single(sensor => sensor.Id == "mem").Value);
        // ...while Home Assistant is shown the hourly sensor's earlier value and attributes.
        Assert.Equal(first.MemoryUsage, second.MemoryUsage);
        Assert.Same(first.Attributes["memory_usage"], second.Attributes["memory_usage"]);

        // Without the custom sensor a fast cycle leaves the hourly memory read alone.
        service.Read([], serviceRole: false, dueProfiles: fast, builtInSensors: builtIn);
        Assert.Equal(2, service.MemoryReads);
    }
}

public class PushReadTests
{
    [Fact]
    public void A_push_read_refreshes_the_push_driven_sensors_only()
    {
        var log = new HASS.Agent.Companion.Logging.FileLog(Path.Combine(Path.GetTempPath(), "hass-agent-tests.log"));
        using var service = new SystemMetricsService(log, null);
        var builtIn = new List<BuiltInSensorSetting>
        {
            new() { Key = "memory_usage", TrayApp = true, Service = true },
            new() { Key = "volume", TrayApp = true, Service = false }
        };
        var pushProfiles = new HashSet<SensorPollingProfile> { SensorPollingProfile.Fast, SensorPollingProfile.Normal };
        // A fast custom sensor on a clock-driven source: a push event must not run it either.
        var custom = new List<CustomSensorDefinition>
        {
            new() { Id = "mem", Type = CustomSensorTypes.BuiltInAttribute, Parameter = "memory_usage.used_gb", PollingProfile = "fast", TrayApp = true, Service = true }
        };

        var first = service.Read(custom, serviceRole: false, dueProfiles: SensorPollingProfiles.All, builtInSensors: builtIn);
        Assert.Equal(1, service.MemoryReads);

        // A push event: the fast memory usage is not push-driven, so it is left alone, and
        // the custom sensor keeps its earlier state...
        var pushed = service.Read(custom, serviceRole: false, dueProfiles: pushProfiles, builtInSensors: builtIn, pushOnly: true);
        Assert.Equal(1, service.MemoryReads);
        Assert.Same(first.CustomSensors.Single(), pushed.CustomSensors.Single());

        // ...and a timed fast cycle reads both as before.
        var timed = service.Read(custom, serviceRole: false, dueProfiles: pushProfiles, builtInSensors: builtIn);
        Assert.Equal(2, service.MemoryReads);
        Assert.NotSame(first.CustomSensors.Single(), timed.CustomSensors.Single());
    }
}

public class DriveSpaceTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DriveSpaceInfo C = new("C", "Windows", "NTFS", Removable: false, TotalBytes: 100 * GiB, FreeBytes: 40 * GiB);
    private static readonly DriveSpaceInfo D = new("D", "Data", "NTFS", Removable: false, TotalBytes: 1000 * GiB, FreeBytes: 100 * GiB);
    private static readonly DriveSpaceInfo E = new("E", "STICK", "FAT32", Removable: true, TotalBytes: 16 * GiB, FreeBytes: GiB / 2);

    [Fact]
    public void Fixed_drives_come_first_so_a_stick_does_not_shift_them()
    {
        Assert.Equal(["C", "D", "E"], DriveSpace.Order([E, D, C]).Select(drive => drive.Letter));
        Assert.Equal(["C", "F", "B"], DriveSpace.Order([E with { Letter = "B" }, D with { Letter = "F" }, C]).Select(drive => drive.Letter));
    }

    [Fact]
    public void The_value_is_always_the_system_drive()
    {
        // D: and the stick are fuller, but the value stays on the system drive: it does not jump
        // when a stick is plugged in.
        Assert.Equal(60, DriveSpace.SystemPercent([C, D, E], "C"));
        Assert.Equal("C", DriveSpace.Attributes([C, D, E], "C")["system"]);

        Assert.Null(DriveSpace.SystemPercent([D, E], "C"));
        Assert.False(DriveSpace.Attributes([D, E], "C").ContainsKey("system"));
    }

    [Fact]
    public void Each_drive_is_found_by_its_letter()
    {
        var attributes = new Dictionary<string, IReadOnlyDictionary<string, object?>>
        {
            ["drive_space"] = DriveSpace.Attributes([C, D, E], "C")
        };

        // A whole number comes back as one (100, not 100.0), as the attribute's JSON has it.
        double Number(string path) => Convert.ToDouble(SystemMetricsService.ReadBuiltInAttributeValue(path, attributes));
        Assert.Equal(100, Number("drive_space.D.free_gb"));
        Assert.Equal(900, Number("drive_space.D.used_gb"));
        Assert.Equal(60, Number("drive_space.C.used_percent"));
        Assert.Equal(40, Number("drive_space.C.free_percent"));
        Assert.Equal(true, SystemMetricsService.ReadBuiltInAttributeValue("drive_space.E.removable", attributes));
        // A drive that is not there is no value, not another drive's.
        Assert.Null(SystemMetricsService.ReadBuiltInAttributeValue("drive_space.G.free_gb", attributes));
    }

    [Fact]
    public void A_little_free_space_is_not_rounded_away_from_the_percentage()
    {
        // 1 GiB with 40 MiB free: 0.0 GB free once rounded, but 96.1 % used, not 100.
        var small = new DriveSpaceInfo("Z", "", "NTFS", Removable: false, TotalBytes: GiB, FreeBytes: 40L * 1024 * 1024);

        Assert.Equal(96.1, DriveSpace.UsedPercent(small));
        var attributes = (IReadOnlyDictionary<string, object?>)DriveSpace.Attributes([small], "C")["Z"]!;
        Assert.Equal(0.0, attributes["free_gb"]);
        Assert.Equal(3.9, attributes["free_percent"]);
    }

    [Fact]
    public void The_attribute_list_offers_every_drive_by_letter()
    {
        var paths = new[] { "drive_space.system", "drive_space.{drive}.free_gb", "drive_space.{drive}.total_gb", "gpu_usage.adapters[0].usage" };

        var expanded = BuiltInSensorCatalog.ExpandAttributePaths(paths, _ => null, () => ["C", "D"]);

        // Drive by drive: all of C:, then all of D:.
        Assert.Equal(
        [
            "drive_space.system",
            "drive_space.C.free_gb", "drive_space.C.total_gb",
            "drive_space.D.free_gb", "drive_space.D.total_gb",
            "gpu_usage.adapters[0].usage"
        ], expanded);
        // No drive, no drive path.
        Assert.Equal(["drive_space.system"], BuiltInSensorCatalog.ExpandAttributePaths(paths[..2], _ => null, () => []));
    }

    [Theory]
    [InlineData("drive_space.C.used_percent", "%")]
    [InlineData("drive_space.D.free_percent", "%")]
    [InlineData("drive_space.D.free_gb", "GB")]
    [InlineData("drive_space.D.label", "")]
    public void A_drive_sensor_made_from_the_list_gets_its_unit(string path, string unit)
    {
        Assert.Equal(unit, BuiltInSensorCatalog.AttributeUnit(path));
    }
}
