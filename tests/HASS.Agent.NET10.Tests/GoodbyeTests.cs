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
    public async Task A_status_of_the_service_that_the_broker_drops_is_not_counted_as_said_either()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var service = NewRuntime(CompanionRuntimeRole.Service, sent, drops: (topic, _) => topic == ServiceState);

        Assert.False(await service.SayGoodbyeAsync("Windows is shutting down", Patience));
        Assert.Empty(Sent(sent));
    }

    [Fact]
    public async Task While_a_goodbye_stands_nothing_says_that_the_pc_is_here()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var app = NewRuntime(CompanionRuntimeRole.App, sent);
        await app.SayGoodbyeAsync("The PC is going to sleep", Patience);

        // A heartbeat, a connection made anew, an announcement: each says "here" this way.
        Assert.False(await app.PublishPresenceAsync(online: true));
        Assert.Equal([(Availability, "offline", true)], Sent(sent));

        // The goodbye itself can be said again.
        Assert.True(await app.PublishPresenceAsync(online: false));
    }

    [Fact]
    public async Task While_a_goodbye_stands_the_services_discovery_says_what_it_offers_and_not_that_it_is_here()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var service = NewRuntime(CompanionRuntimeRole.Service, sent);
        await service.SayGoodbyeAsync("The PC is going to sleep", Patience);

        // As after a connection made anew in the second before the PC sleeps.
        await service.PublishDiscoveryAsync();

        using (var status = JsonDocument.Parse(Sent(sent)[^1].Payload!))
        {
            Assert.False(status.RootElement.GetProperty("online").GetBoolean());
            Assert.True(status.RootElement.GetProperty("system_sensors").GetBoolean());
        }

        await service.SayBackAsync("The PC woke up", Patience);
        await service.PublishDiscoveryAsync();
        using var back = JsonDocument.Parse(Sent(sent)[^1].Payload!);
        Assert.True(back.RootElement.GetProperty("online").GetBoolean());
    }

    [Fact]
    public async Task The_timer_of_an_older_goodbye_takes_a_newer_one_not_back()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var app = NewRuntime(CompanionRuntimeRole.App, sent);
        await app.SayGoodbyeAsync("The user is signing out", Patience);
        await app.SayGoodbyeAsync("Windows is shutting down", Patience);

        // The first goodbye's timer comes to its end only now: it is out of date.
        await app.ComeBackAsync("The PC did not go away", Patience, onlyAfterGoodbye: 1);

        Assert.True(app.IsAway);
        Assert.Equal([(Availability, "offline", true), (Availability, "offline", true)], Sent(sent));

        // The second one's is not.
        await app.ComeBackAsync("The PC did not go away", Patience, onlyAfterGoodbye: 2);
        Assert.False(app.IsAway);
        Assert.Equal((Availability, "online", true), Sent(sent)[^1]);
    }

    [Fact]
    public async Task A_word_that_hangs_does_not_keep_the_next_one_waiting_for_ever()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var stuck = new TaskCompletionSource();
        var app = NewRuntime(
            CompanionRuntimeRole.App, sent, outbox: (_, _, _) => stuck.Task, presencePatience: TimeSpan.FromMilliseconds(300));

        // The first word hangs in the broker, and has the turn.
        Assert.False(await app.SayGoodbyeAsync("The PC is going to sleep", TimeSpan.FromMilliseconds(100)));

        // The next one gives up when its turn does not come, long before its own patience is over.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(await app.SayGoodbyeAsync("Windows is shutting down", TimeSpan.FromSeconds(30)));
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(5));
        stuck.SetResult();
    }

    [Fact]
    public async Task A_send_that_is_given_up_is_a_word_not_said_and_nothing_is_thrown_for_it()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        // As a send over the HA API ends when its time is over.
        var app = NewRuntime(CompanionRuntimeRole.App, sent, outbox: (_, _, _) => throw new OperationCanceledException());

        // The heartbeat goes on after this: it stops only when the runtime does.
        Assert.False(await app.PublishPresenceAsync(online: true));
        Assert.False(await app.SayGoodbyeAsync("The PC is going to sleep", Patience));
    }

    [Fact]
    public async Task A_return_that_did_not_go_out_is_said_again_and_goes_out_once()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var tries = 0;
        // The broker does not take the first "here"; it takes every one after it.
        var app = NewRuntime(
            CompanionRuntimeRole.App,
            sent,
            drops: (_, payload) => payload == "online" && Interlocked.Increment(ref tries) == 1,
            returnRetryAfter: TimeSpan.FromMilliseconds(100));
        await app.SayGoodbyeAsync("The PC is going to sleep", Patience);

        await app.SayBackAsync("The PC woke up", Patience);

        // Not dropped with its first try: said again, it is on the broker.
        await WaitFor(() => Sent(sent).Count == 2);
        Assert.Equal([(Availability, "offline", true), (Availability, "online", true)], Sent(sent));
        Assert.False(app.IsAway);

        // And once only: nothing says it again after it went out.
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        Assert.Equal(2, Sent(sent).Count);
        Assert.Equal(2, Volatile.Read(ref tries));
    }

    [Fact]
    public async Task A_goodbye_that_waited_for_its_turn_while_the_pc_came_back_is_not_sent()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var first = new TaskCompletionSource();
        var calls = 0;
        // A heartbeat is on its way out and holds the turn; everything is taken note of as it comes.
        var app = NewRuntime(
            CompanionRuntimeRole.App,
            sent,
            outbox: (topic, payload, retain) =>
            {
                lock (sent)
                {
                    sent.Add((topic, payload, retain));
                }

                return Interlocked.Increment(ref calls) == 1 ? first.Task : Task.CompletedTask;
            });
        var heartbeat = app.PublishPresenceAsync(online: true);
        await WaitFor(() => Sent(sent).Count == 1);

        // The goodbye waits behind it, and the PC is back before its turn comes.
        Assert.False(await app.SayGoodbyeAsync("The PC is going to sleep", TimeSpan.FromMilliseconds(50)));
        await app.SayBackAsync("The PC woke up", TimeSpan.FromMilliseconds(50));
        first.SetResult();
        Assert.True(await heartbeat);

        // The late goodbye is dropped: "away" is never on the broker, and the return is.
        await WaitFor(() => Sent(sent).Count == 2);
        await Task.Delay(TimeSpan.FromMilliseconds(300), TestContext.Current.CancellationToken);
        Assert.Equal([(Availability, "online", true), (Availability, "online", true)], Sent(sent));
        Assert.False(app.IsAway);
    }

    [Fact]
    public async Task A_return_is_not_said_again_once_a_newer_goodbye_stands()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var blocked = true;
        var app = NewRuntime(
            CompanionRuntimeRole.App, sent, drops: (_, payload) => payload == "online" && Volatile.Read(ref blocked),
            returnRetryAfter: TimeSpan.FromMilliseconds(100));
        await app.SayGoodbyeAsync("The PC is going to sleep", Patience);
        // The broker does not take the "here": it is being said again and again.
        await app.SayBackAsync("The PC woke up", TimeSpan.FromMilliseconds(50));

        await app.SayGoodbyeAsync("The PC is going to sleep", Patience);
        Volatile.Write(ref blocked, false);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);

        // The older return gave up when the goodbye was said: the goodbye is the last word.
        Assert.Equal([(Availability, "offline", true), (Availability, "offline", true)], Sent(sent));
        Assert.True(app.IsAway);
    }

    [Fact]
    public async Task A_return_that_keeps_failing_is_said_again_at_its_own_pace_and_stops_for_a_newer_one()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var blocked = true;
        var tries = 0;
        var app = NewRuntime(
            CompanionRuntimeRole.App,
            sent,
            drops: (_, payload) =>
            {
                if (payload != "online" || !Volatile.Read(ref blocked))
                {
                    return false;
                }

                Interlocked.Increment(ref tries);
                return true;
            },
            returnRetryAfter: TimeSpan.FromMilliseconds(200));
        await app.SayGoodbyeAsync("The PC is going to sleep", Patience);

        await app.SayBackAsync("The PC woke up", TimeSpan.FromMilliseconds(20));
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        // At once, after 200 ms and after 400 ms: not all its tries in one go.
        Assert.InRange(Volatile.Read(ref tries), 2, 4);

        // The PC is said to be back once more, and this time the broker takes it.
        Volatile.Write(ref blocked, false);
        await app.SayBackAsync("The PC woke up", Patience);
        await Task.Delay(TimeSpan.FromMilliseconds(600), TestContext.Current.CancellationToken);

        // The older return left it to the newer one: "here" is on the broker once.
        Assert.Equal([(Availability, "offline", true), (Availability, "online", true)], Sent(sent));
    }

    [Fact]
    public async Task The_services_discovery_that_hangs_gives_the_turn_back_too()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var never = new TaskCompletionSource();
        var calls = 0;
        var service = NewRuntime(
            CompanionRuntimeRole.Service,
            sent,
            outbox: (topic, payload, retain) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return never.Task;
                }

                lock (sent)
                {
                    sent.Add((topic, payload, retain));
                }

                return Task.CompletedTask;
            },
            presencePatience: TimeSpan.FromMilliseconds(300));

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await service.PublishDiscoveryAsync();
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(5));

        // The next word has its turn.
        Assert.True(await service.SayGoodbyeAsync("Windows is shutting down", Patience));
        Assert.Single(Sent(sent));
        never.SetResult();
    }

    [Fact]
    public async Task A_send_over_mqtt_that_is_given_up_asks_for_the_connection_to_be_made_anew()
    {
        var sent = new List<(string Topic, string? Payload, bool Retain)>();
        var never = new TaskCompletionSource();
        var settings = new CompanionSettings { DeviceName = "pc", MqttEnabled = true, HaApiEnabled = false };
        settings.SerialNumber = Serial;
        var app = new MqttCompanionService(
            settings, new NullNotificationSink(), mediaSessionService: null, systemMetricsService: null,
            systemCommandService: null!, CompanionRuntimeRole.App, new FileLog(Path.Combine(_folder, "given-up.log")))
        {
            Outbox = (_, _, _) => never.Task,
            ClientInUse = System.Reflection.DispatchProxy.Create<MQTTnet.IMqttClient, ConnectionLossTests.ClientThatFails>(),
            PresenceSendPatience = TimeSpan.FromMilliseconds(200)
        };
        Assert.False(app.ReconnectForced);

        Assert.False(await app.PublishPresenceAsync(online: false));

        // Not left as it is: the connection the send hangs on is made anew, and what is true then is said on the new one.
        Assert.True(app.ReconnectForced);
        never.SetResult();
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
        // What the start sends by itself is over first: the "here" of the new connection.
        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: m => IsAvailability(m, online: true)), m => IsAvailability(m, online: true));
        Assert.True(await app.SayGoodbyeAsync("The PC is going to sleep", Patience));
        await homeAssistant.ReceivedForAsync(Patience, until: m => IsAvailability(m, online: false));
        // And nothing says "here" after the goodbye without being asked: the one below is the wake-up's.
        Assert.DoesNotContain(await homeAssistant.ReceivedForAsync(TimeSpan.FromMilliseconds(600)), m => IsAvailability(m, online: true));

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

        // Asked to announce itself in the second before the PC is gone: what it offers, and still away.
        await service.AnnounceOverWebSocketAsync();
        var announced = await homeAssistant.ReceivedForAsync(TimeSpan.FromMilliseconds(800));
        Assert.Contains(announced, m => IsStatus(m, online: false));
        Assert.DoesNotContain(announced, m => IsStatus(m, online: true));

        await service.SayBackAsync("The PC woke up", Patience);
        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: m => IsStatus(m, online: true)), m => IsStatus(m, online: true));
    }

    [Fact]
    public async Task Over_the_ha_api_what_the_service_offers_is_not_lost_when_it_could_not_be_sent_in_time()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "ha-api-service-held.log"));
        using var service = OnTheHaApi(
            homeAssistant, CompanionRuntimeRole.Service, log, heartbeat: TimeSpan.FromMinutes(5), awayFor: TimeSpan.FromMinutes(5),
            presencePatience: TimeSpan.FromMilliseconds(300));

        static bool IsStatus(string message) =>
            message.Contains("\"event_type\":\"hass_agent_service_update\"", StringComparison.Ordinal)
            && message.Contains("\"online\":true", StringComparison.Ordinal);

        service.Start();
        Assert.Equal(1, await homeAssistant.SubscribedAsync(Patience));
        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: IsStatus), IsStatus);

        // Another send hangs on the socket, and Home Assistant asks the service to announce itself.
        var haApi = service.HaApi!;
        var held = await haApi.HoldSendsAsync();
        var announcing = service.AnnounceOverWebSocketAsync();
        try
        {
            // Its word could not go out in its time: the connection is given up for that.
            await WaitFor(() => !haApi.IsConnected);
            Assert.DoesNotContain(await homeAssistant.ReceivedForAsync(TimeSpan.FromMilliseconds(300)), IsStatus);
        }
        finally
        {
            // Only now does the send that hung end, as it does on a socket that was closed under it.
            // Not after the announcement: what follows the status in it may wait for a send of its own.
            held.SetResult();
        }

        await announcing.WaitAsync(Patience, TestContext.Current.CancellationToken);

        // The connection is made anew, and the new one starts with what the service offers.
        Assert.Equal(2, await homeAssistant.SubscribedAsync(TimeSpan.FromSeconds(40)));
        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: IsStatus), IsStatus);
    }

    [Fact]
    public async Task Over_the_ha_api_an_announcement_after_a_goodbye_does_not_say_that_the_pc_is_here()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "ha-api-announce.log"));
        using var app = OnTheHaApi(homeAssistant, CompanionRuntimeRole.App, log, heartbeat: TimeSpan.FromMinutes(5), awayFor: TimeSpan.FromMinutes(5));

        app.Start();
        await homeAssistant.SubscribedAsync(Patience);
        Assert.Contains(await homeAssistant.ReceivedForAsync(Patience, until: m => IsAvailability(m, online: true)), m => IsAvailability(m, online: true));
        Assert.True(await app.SayGoodbyeAsync("The PC is going to sleep", Patience));
        await homeAssistant.ReceivedForAsync(Patience, until: m => IsAvailability(m, online: false));

        // Home Assistant asks every PC to announce itself, as it does after its own start.
        await app.AnnounceOverWebSocketAsync();

        var announced = await homeAssistant.ReceivedForAsync(TimeSpan.FromMilliseconds(800));
        // What the PC has goes out, and nothing says that it is here.
        Assert.Contains(announced, m => m.Contains("hass_agent_device_update", StringComparison.Ordinal));
        Assert.DoesNotContain(announced, m => IsAvailability(m, online: true));
    }

    /// <summary>A runtime on the HA API alone, talking to the made-up Home Assistant.</summary>
    private static MqttCompanionService OnTheHaApi(
        MadeUpHomeAssistant homeAssistant, CompanionRuntimeRole role, FileLog log, TimeSpan heartbeat, TimeSpan awayFor,
        TimeSpan? presencePatience = null)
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
            AwayFor = awayFor,
            PresenceSendPatience = presencePatience ?? TimeSpan.FromSeconds(5)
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
        TimeSpan? awayFor = null,
        TimeSpan? presencePatience = null,
        TimeSpan? returnRetryAfter = null)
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
            AwayFor = awayFor ?? TimeSpan.FromSeconds(60),
            PresenceSendPatience = presencePatience ?? TimeSpan.FromSeconds(5),
            ReturnRetryAfter = returnRetryAfter ?? TimeSpan.FromSeconds(2)
        };
    }
}
