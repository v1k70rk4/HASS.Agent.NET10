using System.Diagnostics;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Media;
using NAudio.CoreAudioApi;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// The audio devices of the PC the tests run on, read through NAudio as the app reads them. A PC
/// without an output device (a build server) has nothing to read, and the tests are skipped there.
/// Reading changes nothing. The tests that change something, the mute or a volume for a moment, run
/// only when they are asked for: set HASS_AGENT_AUDIO_TESTS=1.
/// </summary>
public sealed class AudioEndpointServiceTests
{
    [Fact]
    public void The_volume_the_devices_and_the_sessions_of_this_pc_can_be_read()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");

        using var log = NewLog();
        using var audio = new AudioEndpointService(log);

        Assert.InRange(audio.GetVolume(), 0, 100);
        _ = audio.GetMuted();

        var name = audio.GetOutputDeviceName();
        Assert.False(string.IsNullOrWhiteSpace(name));
        Assert.Contains(name, audio.GetOutputDeviceNames());

        // Whatever plays or records right now: the lists come back, each entry with a name.
        Assert.All(audio.GetSessions(), session =>
        {
            Assert.False(string.IsNullOrWhiteSpace(session.App));
            Assert.InRange(session.Volume, 0, 100);
        });
        _ = audio.GetInputDeviceNames();
        _ = audio.GetCapturingProcessIds();
    }

    [Fact]
    public void A_change_of_the_mute_is_told_without_a_window_to_carry_it()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("HASS_AGENT_AUDIO_TESTS") == "1",
            "HASS_AGENT_AUDIO_TESTS is not set: this test turns the mute of the PC over for a moment.");

        using var log = NewLog();

        // As in the app, where the service is made on the thread of the window: the notification
        // must not wait for that thread, which here never runs a message loop at all.
        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new NeverRunContext());
        try
        {
            using var audio = new AudioEndpointService(log);
            using var told = new ManualResetEventSlim();
            audio.StateChanged += (_, _) => told.Set();

            // Windows tells of a change only, not of the same value set again.
            var muted = audio.GetMuted();
            try
            {
                audio.SetMuted(!muted);
                Assert.True(told.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), "No notification came for the mute.");
            }
            finally
            {
                audio.SetMuted(muted);
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    private sealed record Output(string Id, string Name);

    private static readonly Output[] TwoOfOneName =
    [
        new("{0.0.0.00000000}.{aaaa}", "Speakers (USB Audio)"),
        new("{0.0.0.00000000}.{bbbb}", "Speakers (USB Audio)"),
        new("{0.0.0.00000000}.{cccc}", "Headphones (Dock)"),
    ];

    private static Output? Picked(string id, string name, Output[] devices) =>
        AudioEndpointService.Pick(new AudioDeviceChoice(id, name), devices, device => device.Id, device => device.Name);

    [Fact]
    public void The_chosen_device_is_the_one_with_its_id_also_among_devices_of_one_name()
    {
        // By the name alone it would be the first of the two.
        Assert.Same(TwoOfOneName[1], Picked("{0.0.0.00000000}.{bbbb}", "Speakers (USB Audio)", TwoOfOneName));
        // Windows spells an id in one case, a file edited by hand may not.
        Assert.Same(TwoOfOneName[1], Picked("{0.0.0.00000000}.{BBBB}", "Speakers (USB Audio)", TwoOfOneName));
    }

    [Fact]
    public void A_renamed_device_is_still_the_chosen_one()
    {
        // The id is asked first: the name in the settings is the old one, and another device has it now.
        Assert.Same(TwoOfOneName[2], Picked("{0.0.0.00000000}.{cccc}", "Speakers (USB Audio)", TwoOfOneName));
    }

    [Fact]
    public void A_device_whose_id_is_gone_is_found_by_its_name()
    {
        // A driver installed again gives the device a new id.
        Assert.Same(TwoOfOneName[2], Picked("{0.0.0.00000000}.{old}", "headphones (dock)", TwoOfOneName));
        // Settings written by hand, with the name only.
        Assert.Same(TwoOfOneName[0], Picked(string.Empty, "Speakers (USB Audio)", TwoOfOneName));
    }

    [Fact]
    public void A_chosen_device_that_is_not_among_them_is_none_of_them()
    {
        Assert.Null(Picked("{0.0.0.00000000}.{old}", "Headset (Bluetooth)", TwoOfOneName));
        Assert.Null(Picked(string.Empty, "Headset (Bluetooth)", TwoOfOneName));
        Assert.Null(Picked("{0.0.0.00000000}.{aaaa}", "Speakers (USB Audio)", []));
    }

    [Fact]
    public void A_chosen_device_that_is_not_there_is_not_replaced_by_the_default()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");

        using var log = NewLog();
        using var audio = new AudioEndpointService(log, () => new AudioDeviceChoice("{no-such-id}", "No such output " + Guid.NewGuid().ToString("N")));
        Assert.False(audio.VolumeFollowsDefault);

        var volume = audio.GetDefaultOutputVolume();
        var muted = audio.GetDefaultOutputMuted();
        try
        {
            // Nothing to read, and what is set goes nowhere: the default output keeps what it had.
            // (An app that fell back to the default would change the PC's volume by one here.)
            Assert.Equal(0, audio.GetVolume());
            Assert.False(audio.GetMuted());
            audio.SetVolume(volume >= 50 ? volume - 1 : volume + 1);
            audio.SetMuted(!muted);
            Assert.Equal(volume, audio.GetDefaultOutputVolume());
            Assert.Equal(muted, audio.GetDefaultOutputMuted());
        }
        finally
        {
            if (audio.GetDefaultOutputVolume() != volume) audio.SetDefaultOutputVolume(volume);
            if (audio.GetDefaultOutputMuted() != muted) audio.SetDefaultOutputMuted(muted);
        }
    }

    [Fact]
    public void No_choice_is_the_default_output()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");

        using var log = NewLog();
        // An empty name is what the settings hold for the Windows default.
        using var audio = new AudioEndpointService(log, () => new AudioDeviceChoice("{left-over-id}", " "));
        Assert.True(audio.VolumeFollowsDefault);
        Assert.Equal(audio.GetDefaultOutputVolume(), audio.GetVolume());
        Assert.Equal(audio.GetDefaultOutputMuted(), audio.GetMuted());
    }

    [Fact]
    public void The_volume_of_a_chosen_device_is_read_set_and_told_and_the_default_is_left_alone()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");
        var other = AnOutputThatIsNotTheDefault();
        Assert.SkipUnless(other is not null, "This PC has one audio output device only.");
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("HASS_AGENT_AUDIO_TESTS") == "1",
            "HASS_AGENT_AUDIO_TESTS is not set: this test changes the volume of an output device for a moment.");

        using var log = NewLog();
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(other!.Id);
        using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        static int Read(MMDevice of) => Convert.ToInt32(Math.Round(of.AudioEndpointVolume.MasterVolumeLevelScalar * 100, 0));

        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new NeverRunContext());
        var volume = Read(device);
        var defaultVolume = Read(defaultDevice);
        try
        {
            using var audio = new AudioEndpointService(log, () => new AudioDeviceChoice(other.Id, other.Name));
            using var told = new ManualResetEventSlim();
            audio.StateChanged += (_, _) => told.Set();

            Assert.Equal(defaultVolume, audio.GetDefaultOutputVolume());
            Assert.Equal(volume, audio.GetVolume());

            // A value neither device has now, so that it shows which of the two took it.
            var target = new[] { volume + 7, volume - 7, volume + 13, volume - 13 }.First(value => value is >= 0 and <= 100 && value != defaultVolume);
            audio.SetVolume(target);

            Assert.True(told.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), "No notification came from the chosen device.");
            Assert.Equal(target, Read(device));
            Assert.Equal(target, audio.GetVolume());
            Assert.Equal(defaultVolume, Read(defaultDevice));
        }
        finally
        {
            // Both, as they were: an app that set the wrong device has changed the default one.
            device.AudioEndpointVolume.MasterVolumeLevelScalar = volume / 100f;
            if (Read(defaultDevice) != defaultVolume)
            {
                defaultDevice.AudioEndpointVolume.MasterVolumeLevelScalar = defaultVolume / 100f;
            }

            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    [Fact]
    public void A_device_that_was_away_tells_of_its_volume_once_it_is_the_chosen_one_again()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");
        var other = AnOutputThatIsNotTheDefault();
        Assert.SkipUnless(other is not null, "This PC has one audio output device only.");
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("HASS_AGENT_AUDIO_TESTS") == "1",
            "HASS_AGENT_AUDIO_TESTS is not set: this test changes the volume of an output device for a moment.");

        using var log = NewLog();
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(other!.Id);
        var volume = device.AudioEndpointVolume.MasterVolumeLevelScalar;

        var before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new NeverRunContext());
        try
        {
            // What the app sees when the chosen device is unplugged and plugged in again, or when
            // another device is chosen in the window: first nothing under the choice, then a device.
            var choice = new AudioDeviceChoice("{no-such-id}", "No such output " + Guid.NewGuid().ToString("N"));
            using var audio = new AudioEndpointService(log, () => choice);
            using var told = new ManualResetEventSlim();
            audio.StateChanged += (_, _) => told.Set();
            Assert.Equal(0, audio.GetVolume());

            choice = new AudioDeviceChoice(other.Id, other.Name);
            // The next read is where the app notices it, with no word from Windows.
            Assert.Equal(Convert.ToInt32(Math.Round(volume * 100, 0)), audio.GetVolume());
            told.Reset();

            // Changed as the user would change it, not through the app.
            device.AudioEndpointVolume.MasterVolumeLevelScalar = volume >= 0.5f ? volume - 0.07f : volume + 0.07f;
            Assert.True(told.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken), "No notification came from the device that is the chosen one again.");
        }
        finally
        {
            device.AudioEndpointVolume.MasterVolumeLevelScalar = volume;
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    private static Output? AnOutputThatIsNotTheDefault()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var defaultId = defaultDevice.ID;
            Output? other = null;
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    if (other is null && device.ID != defaultId)
                    {
                        other = new Output(device.ID, device.FriendlyName);
                    }
                }
            }

            return other;
        }
        catch
        {
            return null;
        }
    }

    private static FileLog NewLog() => new(Path.Combine(Path.GetTempPath(), "hass-agent-tests.log"));

    private static bool HasDefaultOutput()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>A context nobody pumps: what is posted to it is never run.</summary>
    private sealed class NeverRunContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
        }
    }
}
