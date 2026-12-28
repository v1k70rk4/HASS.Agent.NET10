using System.Text.Json;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Http;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Media;
using HASS.Agent.Companion.SystemStatus;
using NAudio.CoreAudioApi;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// The audio devices that get a volume and a mute entity of their own in Home Assistant: the
/// setting, the list of the settings window, what is sent, and, on a PC that has an output, the
/// read of a real device. The tests that change a volume run only with HASS_AGENT_AUDIO_TESTS=1.
/// </summary>
[Collection(AudioDeviceCollection.Name)]
public sealed class AudioLevelDeviceTests
{
    private const string SpeakersId = "{0.0.0.00000000}.{aaaa}";
    private const string HeadsetId = "{0.0.0.00000000}.{bbbb}";
    private const string MicrophoneId = "{0.0.1.00000000}.{cccc}";

    private static readonly AudioLevelDevice Speakers = new(SpeakersId, "Speakers (Realtek)", AudioLevelDevice.Output);
    private static readonly AudioLevelDevice Headset = new(HeadsetId, "Headset (USB)", AudioLevelDevice.Output);
    private static readonly AudioLevelDevice Microphone = new(MicrophoneId, "Microphone (USB)", AudioLevelDevice.Input);

    [Fact]
    public void The_chosen_devices_are_kept_once_each_in_their_order_with_a_kind()
    {
        var kept = AudioLevelDevices.Normalize(
        [
            new AudioLevelDevice($" {HeadsetId} ", " Headset (USB) ", "OUTPUT"),
            null,
            new AudioLevelDevice(" ", "No id", AudioLevelDevice.Output),
            new AudioLevelDevice(null!, "No id either", AudioLevelDevice.Output),
            new AudioLevelDevice(MicrophoneId, null!, "Input"),
            // The first one once more, written another way: it is one device.
            new AudioLevelDevice(HeadsetId.ToUpperInvariant(), "Headset again", AudioLevelDevice.Input),
            // A kind nobody knows is an output.
            new AudioLevelDevice(SpeakersId, new string('x', 300), "loudspeaker"),
        ]);

        Assert.Equal(
            [
                Headset,
                new AudioLevelDevice(MicrophoneId, string.Empty, AudioLevelDevice.Input),
                new AudioLevelDevice(SpeakersId, new string('x', 200), AudioLevelDevice.Output)
            ],
            kept);
        Assert.Empty(AudioLevelDevices.Normalize(null));

        var many = Enumerable.Range(0, 50).Select(number => new AudioLevelDevice($"id-{number}", "Device", AudioLevelDevice.Output));
        Assert.Equal(AudioLevelDevices.Most, AudioLevelDevices.Normalize(many).Count);
    }

    [Theory]
    [InlineData(SpeakersId, true)]
    [InlineData("{0.0.0.00000000}.{AAAA}", true)]
    [InlineData(" {0.0.0.00000000}.{aaaa} ", true)]
    // Not chosen, however real the device may be: a command never reaches it.
    [InlineData(HeadsetId, false)]
    [InlineData("Speakers (Realtek)", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_command_reaches_a_chosen_device_only(string? id, bool chosen)
    {
        Assert.Equal(chosen ? Speakers : null, AudioLevelDevices.Chosen([Speakers, Microphone], id));
    }

    [Fact]
    public void The_settings_have_no_device_until_one_is_chosen_and_a_chosen_one_needs_the_commands_heard()
    {
        var settings = new CompanionSettings { TrayAppCommands = [] };
        settings.Normalize();
        Assert.Empty(settings.AudioLevelDevices);

        // Edits by hand are cleaned like the rest.
        var edited = new CompanionSettings { AudioLevelDevices = [new AudioLevelDevice($" {SpeakersId} ", " Speakers (Realtek) ", "x"), null!, Speakers] };
        edited.Normalize();
        Assert.Equal([Speakers], edited.AudioLevelDevices);
        var none = new CompanionSettings { AudioLevelDevices = null! };
        none.Normalize();
        Assert.Empty(none.AudioLevelDevices);
    }

    [Fact]
    public void A_chosen_device_has_the_command_topic_listened_to_even_with_no_command_ticked()
    {
        // Its volume is set by a command, and over MQTT those are heard only while this is on.
        var settings = new CompanionSettings();
        settings.Normalize();
        settings.TrayAppCommands = [];
        settings.CustomCommands = [];
        settings.Normalize();
        // With no command at all it is off: the device below is what turns it on.
        Assert.False(settings.MqttButtonsEnabled);

        settings.AudioLevelDevices = [Speakers];
        settings.Normalize();

        Assert.True(settings.MqttButtonsEnabled);
    }

    [Fact]
    public void The_window_lists_what_is_there_and_keeps_what_was_chosen()
    {
        AudioEndpoint[] outputs = [new(SpeakersId, "Speakers (Realtek)"), new("{0.0.0.00000000}.{dddd}", "TV (HDMI)")];
        AudioEndpoint[] inputs = [new("{0.0.1.00000000}.{eeee}", "Webcam microphone")];

        var rows = AudioLevelDevices.Rows(outputs, inputs, [Microphone, Speakers], "Output: {0}", "Microphone: {0}", "(not connected)");

        Assert.Equal(
            [
                ("Output: Speakers (Realtek)", true),
                ("Output: TV (HDMI)", false),
                ("Microphone: Webcam microphone", false),
                // Chosen and not there now: it stays, ticked, with a note.
                ("Microphone: Microphone (USB) (not connected)", true)
            ],
            rows.Select(row => (row.Label, row.Ticked)));
        // A ticked row saves the device as it was chosen, an unticked one as it is now.
        Assert.Same(Speakers, rows[0].Device);
        Assert.Equal(new AudioLevelDevice("{0.0.0.00000000}.{dddd}", "TV (HDMI)", AudioLevelDevice.Output), rows[1].Device);
        Assert.Equal(new AudioLevelDevice("{0.0.1.00000000}.{eeee}", "Webcam microphone", AudioLevelDevice.Input), rows[2].Device);
        Assert.Same(Microphone, rows[3].Device);
    }

    [Fact]
    public void A_device_is_its_id_and_never_another_one_of_its_name()
    {
        // Settings brought from another PC: the id is not one of this PC's, the name and the kind are.
        var brought = new AudioLevelDevice("{0.0.0.00000000}.{from-elsewhere}", "Speakers (Realtek)", AudioLevelDevice.Output);

        var rows = AudioLevelDevices.Rows([new(SpeakersId, "Speakers (Realtek)")], [], [brought], "Output: {0}", "Microphone: {0}", "(not connected)");

        // The output of that name was not chosen: it is there to be ticked, and the brought one is away.
        Assert.Equal(
            [("Output: Speakers (Realtek)", false), ("Output: Speakers (Realtek) (not connected)", true)],
            rows.Select(row => (row.Label, row.Ticked)));
        Assert.Equal(new AudioLevelDevice(SpeakersId, "Speakers (Realtek)", AudioLevelDevice.Output), rows[0].Device);
        Assert.Same(brought, rows[1].Device);

        // A device whose own id is there is that one, whatever it or another one is called now.
        var renamed = Speakers with { Name = "TV (HDMI)" };
        rows = AudioLevelDevices.Rows([new(SpeakersId, "Speakers (Realtek)"), new("{0.0.0.00000000}.{dddd}", "TV (HDMI)")], [], [renamed], "{0}", "{0}", "(away)");
        Assert.Equal([("Speakers (Realtek)", true), ("TV (HDMI)", false)], rows.Select(row => (row.Label, row.Ticked)));

        // And an output is no microphone, even under one id.
        rows = AudioLevelDevices.Rows([], [new(SpeakersId, "Line in")], [Speakers], "Output: {0}", "Microphone: {0}", "(away)");
        Assert.Equal([("Microphone: Line in", false), ("Output: Speakers (Realtek) (away)", true)], rows.Select(row => (row.Label, row.Ticked)));
    }

    [Fact]
    public void A_save_keeps_the_saved_order_and_adds_the_newly_ticked_last()
    {
        // The window shows the outputs first; the list was saved with the microphone first.
        Assert.Equal([Microphone, Speakers], AudioLevelDevices.InSavedOrder([Microphone, Speakers], [Speakers, Microphone]));
        // One unticked, one newly ticked.
        Assert.Equal([Speakers, Headset], AudioLevelDevices.InSavedOrder([Microphone, Speakers], [Headset, Speakers]));
        // A saved device stays as it was saved, not as the window has it.
        Assert.Same(Speakers, Assert.Single(AudioLevelDevices.InSavedOrder([Speakers], [Speakers with { Name = "Another name" }])));
        Assert.Empty(AudioLevelDevices.InSavedOrder([Speakers], []));
    }

    [Fact]
    public void A_save_that_switches_the_sensors_on_or_off_makes_the_connection_again()
    {
        var settings = new CompanionSettings { MqttNotificationsEnabled = true, MqttMediaPlayerEnabled = true, MqttButtonsEnabled = true };

        Assert.True(Mqtt.MqttCompanionService.StartedAsTheSettingsAsk(true, true, true, systemSensors: true, settings, systemSensorsWanted: true));
        Assert.True(Mqtt.MqttCompanionService.StartedAsTheSettingsAsk(true, true, true, systemSensors: false, settings, systemSensorsWanted: false));
        // Connected with the sensors off and now they are on: told to Home Assistant alone,
        // the sensors and the chosen audio devices would be announced and never send a value.
        Assert.False(Mqtt.MqttCompanionService.StartedAsTheSettingsAsk(true, true, true, systemSensors: false, settings, systemSensorsWanted: true));
        Assert.False(Mqtt.MqttCompanionService.StartedAsTheSettingsAsk(true, true, true, systemSensors: true, settings, systemSensorsWanted: false));
        // As before: what the connection listens to.
        Assert.False(Mqtt.MqttCompanionService.StartedAsTheSettingsAsk(false, true, true, true, settings, true));
        Assert.False(Mqtt.MqttCompanionService.StartedAsTheSettingsAsk(true, false, true, true, settings, true));
        Assert.False(Mqtt.MqttCompanionService.StartedAsTheSettingsAsk(true, true, false, true, settings, true));
    }

    [Fact]
    public void The_levels_go_out_with_the_sensors_by_id_and_are_left_out_when_none_is_chosen()
    {
        var constructor = typeof(SystemMetricsMessage).GetConstructors().Single();
        var arguments = constructor.GetParameters()
            .Select(parameter => parameter.Name == "Attributes"
                ? new Dictionary<string, IReadOnlyDictionary<string, object?>>()
                : parameter.ParameterType.IsValueType ? Activator.CreateInstance(parameter.ParameterType) : null)
            .ToArray();
        var message = (SystemMetricsMessage)constructor.Invoke(arguments);
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

        // Whatever sensors are switched off: these are no sensor of the list.
        var none = SensorPayloadFilter.WithoutDisabled(message, options, [], serviceRole: false);
        Assert.False(none.ContainsKey("audio_device_levels"));

        var some = SensorPayloadFilter.WithoutDisabled(
            message with { AudioDeviceLevels = [new AudioDeviceLevel(SpeakersId, 40, false), new AudioDeviceLevel(MicrophoneId, 85, true)] },
            options,
            [],
            serviceRole: false);
        Assert.Equal(
            """[{"id":"{0.0.0.00000000}.{aaaa}","volume":40,"muted":false},{"id":"{0.0.1.00000000}.{cccc}","volume":85,"muted":true}]""",
            some["audio_device_levels"]!.ToJsonString());
    }

    [Fact]
    public void Home_Assistant_is_told_of_the_chosen_devices_with_their_kind()
    {
        var apis = new ApiCapabilitiesResponse(false, false, false, true, true, [], AudioDevices:
        [
            new AudioDeviceDescriptor(SpeakersId, "Speakers (Realtek)", AudioLevelDevice.Output),
            new AudioDeviceDescriptor(MicrophoneId, "Microphone (USB)", AudioLevelDevice.Input)
        ]);

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(apis));

        Assert.Equal(
            """[{"id":"{0.0.0.00000000}.{aaaa}","name":"Speakers (Realtek)","kind":"output"},{"id":"{0.0.1.00000000}.{cccc}","name":"Microphone (USB)","kind":"input"}]""",
            json.RootElement.GetProperty("audio_devices").GetRawText());
    }

    [Fact]
    public void The_tray_app_tells_of_the_chosen_devices_only_while_its_system_sensors_are_on()
    {
        var settings = new CompanionSettings { AudioLevelDevices = [Speakers, Microphone] };

        Assert.Equal(
            [
                new AudioDeviceDescriptor(SpeakersId, "Speakers (Realtek)", AudioLevelDevice.Output),
                new AudioDeviceDescriptor(MicrophoneId, "Microphone (USB)", AudioLevelDevice.Input)
            ],
            Mqtt.MqttCompanionService.AudioDevicesFor(settings, systemSensorsEnabled: true));
        // The values travel with those sensors: with them off there would be entities with no value.
        Assert.Empty(Mqtt.MqttCompanionService.AudioDevicesFor(settings, systemSensorsEnabled: false));
        Assert.Empty(Mqtt.MqttCompanionService.AudioDevicesFor(new CompanionSettings(), systemSensorsEnabled: true));
    }

    [Fact]
    public void A_command_sets_a_chosen_device_in_the_tray_app_and_nothing_else()
    {
        var settings = new CompanionSettings { AudioLevelDevices = [Speakers, Microphone] };

        Assert.Equal(Microphone, Mqtt.MqttCompanionService.DeviceOfCommand(settings, serviceRole: false, MicrophoneId));
        // A device that is not ticked is never set, whatever id Home Assistant sends.
        Assert.Null(Mqtt.MqttCompanionService.DeviceOfCommand(settings, serviceRole: false, HeadsetId));
        Assert.Null(Mqtt.MqttCompanionService.DeviceOfCommand(settings, serviceRole: false, null));
        // The service has no audio of the user's session.
        Assert.Null(Mqtt.MqttCompanionService.DeviceOfCommand(settings, serviceRole: true, MicrophoneId));
    }

    [Fact]
    public void With_the_tray_apps_sensors_off_a_command_sets_no_device()
    {
        // Home Assistant is told of no device then and has no entity for one: a command that
        // still comes (sent by hand, or by an automation of before) is not carried out.
        var settings = new CompanionSettings { AudioLevelDevices = [Speakers, Microphone], MqttSystemSensorsEnabled = false };

        Assert.Empty(Mqtt.MqttCompanionService.AudioDevicesFor(settings, settings.MqttSystemSensorsEnabled));
        Assert.Null(Mqtt.MqttCompanionService.DeviceOfCommand(settings, serviceRole: false, MicrophoneId));
        Assert.Null(Mqtt.MqttCompanionService.DeviceOfCommand(settings, serviceRole: false, SpeakersId));

        // The service's own sensors are another switch, and no word on the tray app's devices.
        settings.MqttServiceSystemSensorsEnabled = true;
        Assert.Null(Mqtt.MqttCompanionService.DeviceOfCommand(settings, serviceRole: false, MicrophoneId));

        settings.MqttSystemSensorsEnabled = true;
        Assert.Equal(Microphone, Mqtt.MqttCompanionService.DeviceOfCommand(settings, serviceRole: false, MicrophoneId));
    }

    [Fact]
    public void The_tray_app_sends_the_levels_with_its_sensors_and_the_service_never_does()
    {
        using var log = NewLog();
        // Chosen, but not a device of this PC: the list is there and it is empty.
        using var audio = new AudioEndpointService(log, null, () => [Speakers]);
        using var trayApp = new SystemMetricsService(log, null, audio, includeInteractiveMetrics: true);
        using var service = new SystemMetricsService(log, null, audio, includeInteractiveMetrics: false);
        using var nothingChosen = new AudioEndpointService(log, null, () => []);
        using var trayAppWithNone = new SystemMetricsService(log, null, nothingChosen, includeInteractiveMetrics: true);

        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<AudioDeviceLevel>>(trayApp.Read().AudioDeviceLevels));
        Assert.Null(service.Read(serviceRole: true).AudioDeviceLevels);
        Assert.Null(trayAppWithNone.Read().AudioDeviceLevels);
    }

    private static FileLog NewLog() => new(Path.Combine(Path.GetTempPath(), "hass-agent-tests.log"));

    private static AudioLevelDevice? TheDefault(DataFlow flow)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            if (!enumerator.HasDefaultAudioEndpoint(flow, Role.Multimedia))
            {
                return null;
            }

            using var device = enumerator.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            return new AudioLevelDevice(device.ID, device.FriendlyName, flow == DataFlow.Capture ? AudioLevelDevice.Input : AudioLevelDevice.Output);
        }
        catch
        {
            return null;
        }
    }

    [Fact]
    public void With_no_device_chosen_there_are_no_levels_and_nothing_can_be_set()
    {
        using var log = NewLog();
        using var audio = new AudioEndpointService(log, null, () => []);

        Assert.Null(audio.GetDeviceLevels());
        // Not even a device that is there: only a chosen one is ever set.
        var real = TheDefault(DataFlow.Render);
        Assert.False(audio.SetDeviceVolume(real?.Id ?? SpeakersId, 10));
        Assert.False(audio.SetDeviceMuted(real?.Id ?? SpeakersId, true));
    }

    [Fact]
    public void A_chosen_id_that_is_not_there_is_not_the_device_of_the_same_name()
    {
        var output = TheDefault(DataFlow.Render);
        Assert.SkipUnless(output is not null, "This PC has no audio output device.");
        using var log = NewLog();
        // As settings brought from another PC name it: this PC's name, an id that is not this PC's.
        var brought = output! with { Id = "{0.0.0.00000000}.{00000000-0000-0000-0000-000000000000}" };
        using var theRealOne = new AudioEndpointService(log, null, () => [output]);
        using var audio = new AudioEndpointService(log, null, () => [brought]);
        var now = Assert.Single(theRealOne.GetDeviceLevels()!);

        Assert.Empty(audio.GetDeviceLevels()!);
        // Asked for what the real one is at already, so a wrong pick would change nothing on this PC.
        Assert.False(audio.SetDeviceVolume(brought.Id, now.Volume));
        Assert.False(audio.SetDeviceMuted(brought.Id, now.Muted));
    }

    [Fact]
    public void A_chosen_device_that_is_there_has_a_level_and_one_that_is_not_has_none()
    {
        var output = TheDefault(DataFlow.Render);
        Assert.SkipUnless(output is not null, "This PC has no audio output device.");

        using var log = NewLog();
        // The real one, one that Windows does not have, and the microphone when there is one.
        var gone = new AudioLevelDevice("{0.0.0.00000000}.{00000000-0000-0000-0000-000000000000}", "No such device", AudioLevelDevice.Output);
        var input = TheDefault(DataFlow.Capture);
        List<AudioLevelDevice> chosen = input is null ? [output!, gone] : [output!, gone, input];
        using var audio = new AudioEndpointService(log, null, () => chosen);

        var levels = audio.GetDeviceLevels();

        Assert.NotNull(levels);
        Assert.Equal(chosen.Where(device => device != gone).Select(device => device.Id), levels.Select(level => level.Id));
        Assert.All(levels, level => Assert.InRange(level.Volume, 0, 100));
        // The output's is what the default device has: it is that device.
        Assert.Equal(audio.GetDefaultOutputVolume(), levels[0].Volume);
        Assert.Equal(audio.GetDefaultOutputMuted(), levels[0].Muted);
        // And a second read gives the same devices: the first one left them open, not broken.
        Assert.Equal(levels.Select(level => level.Id), audio.GetDeviceLevels()!.Select(level => level.Id));

        // The one that is not there cannot be set; no longer chosen, the real one cannot either.
        Assert.False(audio.SetDeviceVolume(gone.Id, 10));
        chosen = [gone];
        Assert.Empty(audio.GetDeviceLevels()!);
        Assert.False(audio.SetDeviceVolume(output!.Id, 10));
    }

    [Fact]
    public async Task A_change_of_a_chosen_devices_volume_is_told_of_and_set_back()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("HASS_AGENT_AUDIO_TESTS") == "1", "Changes the volume of the default output for a moment: set HASS_AGENT_AUDIO_TESTS=1 to run it.");
        var output = TheDefault(DataFlow.Render);
        Assert.SkipUnless(output is not null, "This PC has no audio output device.");

        using var log = NewLog();
        using var audio = new AudioEndpointService(log, null, () => [output!]);
        var before = audio.GetDeviceLevels()!.Single();
        var told = 0;
        audio.StateChanged += (_, _) => Interlocked.Increment(ref told);
        try
        {
            var other = before.Volume >= 50 ? before.Volume - 7 : before.Volume + 7;
            Assert.True(audio.SetDeviceVolume(output!.Id, other));
            Assert.Equal(other, audio.GetDeviceLevels()!.Single().Volume);
            Assert.True(audio.SetDeviceMuted(output.Id, !before.Muted));
            Assert.Equal(!before.Muted, audio.GetDeviceLevels()!.Single().Muted);

            // Windows tells of the change on a thread of its own.
            for (var waited = 0; waited < 40 && Volatile.Read(ref told) == 0; waited++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }

            Assert.True(Volatile.Read(ref told) > 0, "The change of the chosen device's volume raised no StateChanged.");
        }
        finally
        {
            audio.SetDeviceMuted(output!.Id, before.Muted);
            audio.SetDeviceVolume(output.Id, before.Volume);
        }

        Assert.Equal(before, audio.GetDeviceLevels()!.Single());
    }
}

/// <summary>
/// The tests that change the volume or the mute of a real device for a moment (only with
/// HASS_AGENT_AUDIO_TESTS=1) put it back when they are done. Two of them at once would read
/// each other's changed value and put that back, so the classes that have such tests run
/// one after the other.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AudioDeviceCollection
{
    public const string Name = "Audio device changes";
}
