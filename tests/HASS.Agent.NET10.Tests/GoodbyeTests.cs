using System.Text.Json;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Http;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Mqtt;
using HASS.Agent.Companion.Runtime;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// The PC going away: a shutdown, a sign-out, sleep. Home Assistant is told so at once, and not
/// left to find out from the heartbeats that stop coming.
/// </summary>
public sealed class GoodbyeTests : IDisposable
{
    private const string Serial = "0123456789abcdef0123456789abcdef";
    private const string Availability = $"hass.agent/devices/{Serial}/availability";
    private const string ServiceState = $"hass.agent/system/{Serial}/state";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);
    private readonly string _folder = Directory.CreateTempSubdirectory("hass-agent-goodbye-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A log still held open for a moment: the temp folder is cleaned by Windows.
        }
    }

    [Fact]
    public async Task The_tray_app_says_that_it_is_away_and_that_it_is_back()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var app = NewRuntime(CompanionRuntimeRole.App, sent);

        Assert.True(await app.SayGoodbyeAsync("The PC is going to sleep", Patience));

        // Kept by the broker, as the Last Will would be: a Home Assistant that starts while the PC sleeps reads it.
        Assert.Equal([(Availability, "offline", true)], Sent(sent));
        Assert.True(app.IsAway);

        await app.SayBackAsync("The PC woke up", Patience);

        Assert.Equal([(Availability, "offline", true), (Availability, "online", true)], Sent(sent));
        Assert.False(app.IsAway);
    }

    [Fact]
    public async Task The_service_says_so_with_its_own_status_and_keeps_what_it_offers_in_it()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var service = NewRuntime(CompanionRuntimeRole.Service, sent);

        Assert.True(await service.SayGoodbyeAsync("Windows is shutting down", Patience));
        await service.SayBackAsync("The PC woke up", Patience);

        var messages = Sent(sent);
        Assert.Equal([ServiceState, ServiceState], messages.Select(m => m.Topic));
        Assert.All(messages, m => Assert.True(m.Retain));
        using var away = JsonDocument.Parse(messages[0].Payload!);
        using var back = JsonDocument.Parse(messages[1].Payload!);
        Assert.False(away.RootElement.GetProperty("online").GetBoolean());
        Assert.True(back.RootElement.GetProperty("online").GetBoolean());
        // Not the empty status of a service that was turned off: its sensors stay in Home
        // Assistant, unavailable, and are not taken out of it.
        Assert.True(away.RootElement.GetProperty("system_sensors").GetBoolean());
        Assert.Equal("service", away.RootElement.GetProperty("role").GetString());
        // Nothing of the tray app's.
        Assert.DoesNotContain(messages, m => m.Topic == Availability);
    }

    [Fact]
    public async Task A_runtime_that_talks_to_nobody_has_nobody_to_tell()
    {
        // Another session's app stands for the PC, or the connection is down: no outbox, no broker.
        var settings = new CompanionSettings { DeviceName = "pc", MqttEnabled = true, HaApiEnabled = true };
        settings.SerialNumber = Serial;
        var idle = new MqttCompanionService(
            settings, new NullNotificationSink(), mediaSessionService: null, systemMetricsService: null,
            systemCommandService: null!, CompanionRuntimeRole.App, new FileLog(Path.Combine(_folder, "idle.log")));

        Assert.False(await idle.SayGoodbyeAsync("The user is signing out", Patience));
        await idle.SayBackAsync("The PC woke up", Patience);
    }

    [Fact]
    public async Task A_broker_that_does_not_take_the_word_is_not_waited_for()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var stuck = new TaskCompletionSource();
        var app = NewRuntime(CompanionRuntimeRole.App, sent, outbox: (_, _, _) => stuck.Task);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(await app.SayGoodbyeAsync("Windows is shutting down", TimeSpan.FromMilliseconds(200)));

        // Windows is waiting: back within the patience, not when the broker answers.
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(3));
        stuck.SetResult();
    }

    [Fact]
    public async Task A_message_the_broker_drops_is_not_counted_as_said()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var app = NewRuntime(CompanionRuntimeRole.App, sent, drops: (topic, _) => topic == Availability);

        Assert.False(await app.SayGoodbyeAsync("Windows is shutting down", Patience));
        Assert.Empty(Sent(sent));
    }

    [Fact]
    public async Task A_pc_that_is_still_running_after_its_goodbye_is_here_again()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        // A shutdown that was called off: nothing tells the app of that.
        var app = NewRuntime(CompanionRuntimeRole.App, sent, awayFor: TimeSpan.FromMilliseconds(300));

        Assert.True(await app.SayGoodbyeAsync("Windows is shutting down", Patience));
        Assert.True(app.IsAway);

        await WaitFor(() => Sent(sent).Count == 2);
        Assert.Equal([(Availability, "offline", true), (Availability, "online", true)], Sent(sent));
        Assert.False(app.IsAway);
    }

    [Fact]
    public async Task A_pc_that_said_it_is_back_does_not_say_so_a_second_time()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var app = NewRuntime(CompanionRuntimeRole.App, sent, awayFor: TimeSpan.FromMilliseconds(300));

        await app.SayGoodbyeAsync("The PC is going to sleep", Patience);
        await app.SayBackAsync("The PC woke up", Patience);
        await Task.Delay(TimeSpan.FromMilliseconds(900), TestContext.Current.CancellationToken);

        Assert.Equal([(Availability, "offline", true), (Availability, "online", true)], Sent(sent));
    }

    [Fact]
    public async Task A_second_goodbye_is_the_one_the_quiet_time_counts_from()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var app = NewRuntime(CompanionRuntimeRole.App, sent, awayFor: TimeSpan.FromMilliseconds(600));

        await app.SayGoodbyeAsync("The user is signing out", Patience);
        await Task.Delay(TimeSpan.FromMilliseconds(400), TestContext.Current.CancellationToken);
        await app.SayGoodbyeAsync("Windows is shutting down", Patience);
        // The first goodbye's time is over here, the second one's is not.
        await Task.Delay(TimeSpan.FromMilliseconds(350), TestContext.Current.CancellationToken);

        Assert.Equal([(Availability, "offline", true), (Availability, "offline", true)], Sent(sent));
        Assert.True(app.IsAway);

        await WaitFor(() => Sent(sent).Count == 3);
        Assert.Equal((Availability, "online", true), Sent(sent)[2]);
    }

    private static bool IsAvailability(string message, bool online) =>
        message.Contains("\"event_type\":\"hass_agent_availability\"", StringComparison.Ordinal)
        && message.Contains($"\"online\":{(online ? "true" : "false")}", StringComparison.Ordinal);

    [Fact]
    public async Task Over_the_ha_api_the_tray_app_says_it_is_away_and_no_heartbeat_takes_that_back()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "ha-api-app.log"));
        using var app = OnTheHaApi(homeAssistant, CompanionRuntimeRole.App, log, heartbeat: TimeSpan.FromMilliseconds(100), awayFor: TimeSpan.FromMilliseconds(1500));

        app.Start();
        await homeAssistant.SubscribedAsync(Patience);
        // The heartbeat runs: the PC is here.
        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: m => IsAvailability(m, online: true)), m => IsAvailability(m, online: true));

        Assert.True(await app.SayGoodbyeAsync("The PC is going to sleep", Patience));

        // The goodbye, and after it not one "here" for as long as the PC may still be going down.
        var after = await homeAssistant.ReceivedForAsync(TimeSpan.FromMilliseconds(900));
        var goodbye = after.FindIndex(m => IsAvailability(m, online: false));
        Assert.True(goodbye >= 0, "the goodbye did not arrive");
        Assert.DoesNotContain(after.Skip(goodbye + 1), m => IsAvailability(m, online: true));

        // Still running when that time is over: it did not go away, and says so.
        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: m => IsAvailability(m, online: true)), m => IsAvailability(m, online: true));
    }

    [Fact]
    public async Task Over_the_ha_api_the_tray_app_back_from_sleep_is_here_at_once()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "ha-api-back.log"));
        // A heartbeat that would not come by itself within the test.
        using var app = OnTheHaApi(homeAssistant, CompanionRuntimeRole.App, log, heartbeat: TimeSpan.FromMinutes(5), awayFor: TimeSpan.FromMinutes(5));

        app.Start();
        await homeAssistant.SubscribedAsync(Patience);
        Assert.True(await app.SayGoodbyeAsync("The PC is going to sleep", Patience));
        await homeAssistant.ReceivedForAsync(Patience, until: m => IsAvailability(m, online: false));

        await app.SayBackAsync("The PC woke up", Patience);

        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: m => IsAvailability(m, online: true)), m => IsAvailability(m, online: true));
    }

    [Fact]
    public async Task Over_the_ha_api_the_service_says_it_with_its_status()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "ha-api-service.log"));
        using var service = OnTheHaApi(homeAssistant, CompanionRuntimeRole.Service, log, heartbeat: TimeSpan.FromMinutes(5), awayFor: TimeSpan.FromMinutes(5));

        static bool IsStatus(string message, bool online) =>
            message.Contains("\"event_type\":\"hass_agent_service_update\"", StringComparison.Ordinal)
            && message.Contains($"\"online\":{(online ? "true" : "false")}", StringComparison.Ordinal);

        service.Start();
        await homeAssistant.SubscribedAsync(Patience);
        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: m => IsStatus(m, online: true)), m => IsStatus(m, online: true));

        Assert.True(await service.SayGoodbyeAsync("Windows is shutting down", Patience));

        var after = await homeAssistant.ReceivedForAsync(Patience, until: m => IsStatus(m, online: false));
        Assert.Contains(after, m => IsStatus(m, online: false));
        // The service does not speak for the tray app.
        Assert.DoesNotContain(after, m => m.Contains("hass_agent_availability", StringComparison.Ordinal));

        await service.SayBackAsync("The PC woke up", Patience);
        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: m => IsStatus(m, online: true)), m => IsStatus(m, online: true));
    }

    /// <summary>A runtime on the HA API alone, talking to the made-up Home Assistant.</summary>
    private static MqttCompanionService OnTheHaApi(
        MadeUpHomeAssistant homeAssistant, CompanionRuntimeRole role, FileLog log, TimeSpan heartbeat, TimeSpan awayFor)
    {
        var settings = new CompanionSettings { SerialNumber = Serial, HaApiUrl = homeAssistant.Address };
        settings.MqttEnabled = false;
        settings.HaApiEnabled = true;
        settings.MqttMediaPlayerEnabled = false;
        settings.MqttSystemSensorsEnabled = false;
        settings.MqttServiceSystemSensorsEnabled = false;
        settings.SettingsAccessDecided = true;
        var runtime = new MqttCompanionService(
            settings, new NullNotificationSink(), mediaSessionService: null, systemMetricsService: null,
            systemCommandService: null!, role, log)
        {
            WebSocketHeartbeat = heartbeat,
            AwayFor = awayFor
        };

        // An update check that has just been made: none goes out to GitHub from here.
        var upToDate = new AppUpdateState(
            "HASS.Agent .NET10", "10.14.1", "10.14.1", UpdateAvailable: false, ReleaseUrl: null, DownloadUrl: null,
            AssetName: null, DateTimeOffset.UtcNow, Error: null);
        Assert.True(runtime.TryKeepUpdateResult(upToDate, settings.UpdateCheckOrigin(), DateTimeOffset.UtcNow));
        return runtime;
    }

    private static List<(string Topic, string? Payload, bool Retain)> Sent(List<(string Topic, string? Payload, bool Retain)> sent)
    {
        lock (sent)
        {
            return [.. sent];
        }
    }

    private static async Task WaitFor(Func<bool> done)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!done() && DateTime.UtcNow < until)
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        Assert.True(done(), "it did not happen in ten seconds");
    }

    /// <summary>A runtime on a broker; the outbox stands for the connection it has.</summary>
    private MqttCompanionService NewRuntime(
        CompanionRuntimeRole role,
        List<(string Topic, string? Payload, bool Retain)> sent,
        Func<string, string?, bool, Task>? outbox = null,
        Func<string, string?, bool>? drops = null,
        TimeSpan? awayFor = null)
    {
        var settings = new CompanionSettings { DeviceName = "pc", MqttEnabled = true, HaApiEnabled = false };
        settings.SerialNumber = Serial;
        var log = new FileLog(Path.Combine(_folder, $"{Guid.NewGuid():N}.log"));
        return new MqttCompanionService(
            settings, new NullNotificationSink(), mediaSessionService: null, systemMetricsService: null,
            systemCommandService: null!, role, log)
        {
            Outbox = outbox ?? ((topic, payload, retain) =>
            {
                lock (sent)
                {
                    sent.Add((topic, payload, retain));
                }

                return Task.CompletedTask;
            }),
            OutboxDrops = drops,
            AwayFor = awayFor ?? TimeSpan.FromSeconds(60)
        };
    }
}
