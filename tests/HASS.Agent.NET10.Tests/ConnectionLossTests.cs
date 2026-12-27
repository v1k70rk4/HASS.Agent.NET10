using System.Diagnostics;
using System.Reflection;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Http;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Media;
using HASS.Agent.Companion.Mqtt;
using HASS.Agent.Companion.Runtime;
using HASS.Agent.Companion.SystemStatus;
using MQTTnet;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// A HA API connection that is lost must be made again, whatever state it was lost in: one
/// that is up but has nobody answering at the other end (a PC back from sleep), and one whose
/// loss comes while Windows' media sessions do not answer.
/// </summary>
public sealed class ConnectionLossTests : IDisposable
{
    private const string Serial = "0123456789abcdef0123456789abcdef";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    // The companion waits ten seconds before it connects again.
    private static readonly TimeSpan ReconnectPatience = TimeSpan.FromSeconds(40);

    private readonly string _folder = Directory.CreateTempSubdirectory("hass-agent-loss-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // The log may still be held for a moment; the temp folder is cleaned by Windows.
        }
    }

    [Fact]
    public async Task A_Home_Assistant_that_stopped_answering_ends_the_connection()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "silent.log"));
        using var client = new HaWebSocketService(SettingsFor(homeAssistant), log) { HeartbeatInterval = TimeSpan.FromMilliseconds(200) };
        await client.ConnectAsync(TestContext.Current.CancellationToken);

        homeAssistant.GoSilent();
        await client.ReceiveLoopAsync(TestContext.Current.CancellationToken).WaitAsync(Patience, TestContext.Current.CancellationToken);

        Assert.False(client.IsConnected);
        Assert.Contains("HA WebSocket connection lost: Home Assistant did not answer 2 heartbeats in a row", LogIn("silent.log"));
    }

    [Fact]
    public async Task A_Home_Assistant_that_says_nothing_from_the_start_fails_the_connecting()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        homeAssistant.GoSilent();
        using var log = new FileLog(Path.Combine(_folder, "mute.log"));
        using var client = new HaWebSocketService(SettingsFor(homeAssistant), log) { ConnectPatience = TimeSpan.FromSeconds(1) };

        var connecting = client.ConnectAsync(TestContext.Current.CancellationToken);
        await Task.WhenAny(connecting, Task.Delay(Patience, TestContext.Current.CancellationToken));

        // A timeout, and not a cancellation, which would pass for the runtime being stopped.
        Assert.True(connecting.IsCompleted, "still connecting");
        var failure = await Assert.ThrowsAsync<TimeoutException>(() => connecting);
        Assert.Equal("Home Assistant did not answer in 1s", failure.Message);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task A_Home_Assistant_that_answers_keeps_the_connection()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "answers.log"));
        using var client = new HaWebSocketService(SettingsFor(homeAssistant), log) { HeartbeatInterval = TimeSpan.FromMilliseconds(200) };
        await client.ConnectAsync(TestContext.Current.CancellationToken);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var receiving = client.ReceiveLoopAsync(stop.Token);
        // Fifteen heartbeats, with nothing but the answers to them coming in.
        var ended = await Task.WhenAny(receiving, Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken));

        Assert.NotSame(receiving, ended);
        Assert.True(client.IsConnected);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receiving);
    }

    [Fact]
    public async Task A_lost_connection_is_made_again()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "again.log"));
        using var companion = CompanionFor(homeAssistant, mediaSessions: null, log);

        companion.Start();
        Assert.Equal(1, await homeAssistant.SubscribedAsync(Patience));
        homeAssistant.HangUp();

        Assert.Equal(2, await homeAssistant.SubscribedAsync(ReconnectPatience));
    }

    [Fact]
    public async Task A_lost_connection_is_made_again_when_the_media_monitor_does_not_stop()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "stuck.log"));
        // Not disposed with a using: that is the very wait this is about.
        var mediaSessions = new MediaSessionService(log, audioEndpoint: null!, new CompanionSettings());
        // A monitor in a call into Windows that does not come back, not even when it is cancelled.
        var callIntoWindows = new TaskCompletionSource();
        mediaSessions.RunningAs(callIntoWindows.Task, new CancellationTokenSource());
        var companion = CompanionFor(homeAssistant, mediaSessions, log);
        try
        {
            companion.Start();
            Assert.Equal(1, await homeAssistant.SubscribedAsync(Patience));
            homeAssistant.HangUp();

            Assert.Equal(2, await homeAssistant.SubscribedAsync(ReconnectPatience));
            Assert.Contains("The media session monitor is stuck in a call into Windows", LogIn("stuck.log"));
        }
        finally
        {
            callIntoWindows.TrySetResult();
            companion.Dispose();
            mediaSessions.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Sensors_read_for_a_connection_that_is_over_are_not_sent_on_the_next(bool over)
    {
        var sent = new List<string>();
        using var log = new FileLog(Path.Combine(_folder, "sensors.log"));
        using var metrics = new SystemMetricsService(log, null);
        var companion = new MqttCompanionService(
            new CompanionSettings { SerialNumber = Serial }, new NullNotificationSink(), mediaSessionService: null, metrics,
            systemCommandService: null!, CompanionRuntimeRole.App, log)
        {
            Outbox = (topic, _, _) =>
            {
                sent.Add(topic);
                return Task.CompletedTask;
            }
        };
        using var connection = new CancellationTokenSource();
        if (over)
        {
            await connection.CancelAsync();
        }

        var publishing = companion.PublishSensorsAsync(new HashSet<SensorPollingProfile> { SensorPollingProfile.Fast }, connection.Token);

        if (over)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publishing);
            Assert.Empty(sent);
        }
        else
        {
            await publishing;
            Assert.Equal([$"hass.agent/sensors/{Serial}/state"], sent);
        }
    }

    [Fact]
    public async Task The_sensors_are_read_by_one_connection_at_a_time()
    {
        using var log = new FileLog(Path.Combine(_folder, "loops.log"));
        var companion = new MqttCompanionService(
            new CompanionSettings { SerialNumber = Serial }, new NullNotificationSink(), mediaSessionService: null, systemMetricsService: null,
            systemCommandService: null!, CompanionRuntimeRole.App, log);
        var reading = new TaskCompletionSource();
        var read = new TaskCompletionSource();
        var third = new TaskCompletionSource();

        // The first connection's read is stuck when the connection goes. The second one comes
        // and goes before the read is back.
        using var firstConnection = new CancellationTokenSource();
        _ = companion.RunSensorLoop(
            _ =>
            {
                reading.SetResult();
                return read.Task;
            },
            firstConnection.Token);
        await reading.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
        await firstConnection.CancelAsync();
        using var secondConnection = new CancellationTokenSource();
        var second = companion.RunSensorLoop(_ => throw new InvalidOperationException("read at the same time"), secondConnection.Token);
        await secondConnection.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);

        _ = companion.RunSensorLoop(
            _ =>
            {
                third.SetResult();
                return Task.CompletedTask;
            },
            TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
        Assert.False(third.Task.IsCompleted, "the third connection read while the first one's read was stuck");

        read.SetException(new InvalidOperationException("the read failed in the end"));
        await third.Task.WaitAsync(Patience, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_publish_that_fails_asks_for_a_reconnect_only_on_the_client_in_use(bool inUse)
    {
        using var log = new FileLog(Path.Combine(_folder, "client.log"));
        var failing = DispatchProxy.Create<IMqttClient, ClientThatFails>();
        var companion = new MqttCompanionService(
            new CompanionSettings { SerialNumber = Serial }, new NullNotificationSink(), mediaSessionService: null, systemMetricsService: null,
            systemCommandService: null!, CompanionRuntimeRole.App, log)
        {
            ClientInUse = inUse ? failing : DispatchProxy.Create<IMqttClient, ClientThatFails>()
        };
        var message = new MqttApplicationMessageBuilder().WithTopic("a/topic").WithPayload("x").Build();

        Assert.False(await companion.TryPublishAsync(failing, message, "a/topic"));

        Assert.Equal(inUse, companion.ReconnectForced);
    }

    [Theory]
    // It never ends by itself in the time given.
    [InlineData("ping -n 60 127.0.0.1", null)]
    // It ends at once, and leaves one behind that holds its output open.
    [InlineData("echo 5& start /b ping -n 60 127.0.0.1", null)]
    // The one that holds it open was started by one that is gone as well.
    [InlineData("echo 5& cmd /d /c start /b ping -n 20 127.0.0.1", null)]
    [InlineData("echo 5", "5")]
    public async Task A_process_is_not_waited_for_longer_than_the_time_given(string command, string? expected)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/d /c {command}")
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        })!;
        var watch = Stopwatch.StartNew();

        var output = SystemMetricsService.OutputOf(process, timeoutMs: 4000, out var reads);
        // However the reads ended, they have: they would hold a thread each.
        await Task.WhenAny(reads, Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        Assert.Equal(expected, output?.Trim());
        Assert.True(reads.IsCompleted, "the pipes are still being read");
        Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(20));
    }

    /// <summary>An MQTT client whose every call fails.</summary>
    public class ClientThatFails : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException("not connected");
    }

    private string LogIn(string name)
    {
        using var file = new FileStream(Path.Combine(_folder, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(file);
        return reader.ReadToEnd();
    }

    private static CompanionSettings SettingsFor(MadeUpHomeAssistant homeAssistant) =>
        new() { SerialNumber = Serial, HaApiUrl = homeAssistant.Address };

    private static MqttCompanionService CompanionFor(MadeUpHomeAssistant homeAssistant, MediaSessionService? mediaSessions, FileLog log)
    {
        var settings = SettingsFor(homeAssistant);
        settings.MqttEnabled = false;
        settings.HaApiEnabled = true;
        settings.MqttMediaPlayerEnabled = false;
        settings.MqttSystemSensorsEnabled = false;
        settings.SettingsAccessDecided = true;
        var companion = new MqttCompanionService(
            settings, new NullNotificationSink(), mediaSessions, systemMetricsService: null,
            systemCommandService: null!, CompanionRuntimeRole.App, log);

        // An update check that has just been made: none goes out to GitHub from here.
        var upToDate = new AppUpdateState(
            "HASS.Agent .NET10", "10.14.1", "10.14.1", UpdateAvailable: false, ReleaseUrl: null, DownloadUrl: null,
            AssetName: null, DateTimeOffset.UtcNow, Error: null);
        Assert.True(companion.TryKeepUpdateResult(upToDate, settings.UpdateCheckOrigin(), DateTimeOffset.UtcNow));
        return companion;
    }
}
