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
[Collection(AudioDeviceCollection.Name)]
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

    /// <summary>An output as Windows has it: active, or known and not there now (unplugged, switched off).</summary>
    private sealed record Output(string Id, string Name, bool Active = true);

    private static readonly Output[] TwoOfOneName =
    [
        new("{0.0.0.00000000}.{aaaa}", "Speakers (USB Audio)"),
        new("{0.0.0.00000000}.{bbbb}", "Speakers (USB Audio)"),
        new("{0.0.0.00000000}.{cccc}", "Headphones (Dock)"),
    ];

    /// <summary>The device the app takes for the chosen one on a PC with these outputs.</summary>
    private static Output? Picked(string id, string name, Output[] outputs) =>
        AudioEndpointService.Pick(
            new AudioDeviceChoice(id, name),
            wanted =>
            {
                var output = outputs.FirstOrDefault(output => string.Equals(output.Id, wanted, StringComparison.OrdinalIgnoreCase));
                return (output is not null, output is { Active: true } ? output : null);
            },
            () => outputs.Where(output => output.Active).ToList(),
            output => output.Name);

    [Fact]
    public void The_chosen_device_is_the_one_with_its_id_also_among_devices_of_one_name()
    {
        // By the name alone it would be the first of the two.
        Assert.Same(TwoOfOneName[1], Picked("{0.0.0.00000000}.{bbbb}", "Speakers (USB Audio)", TwoOfOneName));
    }

    [Fact]
    public void A_renamed_device_is_still_the_chosen_one()
    {
        // The id decides: the name in the settings is the old one, and another device has it now.
        Assert.Same(TwoOfOneName[2], Picked("{0.0.0.00000000}.{cccc}", "Speakers (USB Audio)", TwoOfOneName));
    }

    [Fact]
    public void A_chosen_device_that_is_unplugged_is_not_replaced_by_another_of_its_name()
    {
        // Two monitors of one model, the chosen one switched off: Windows still has its id.
        Output[] oneOff =
        [
            new("{0.0.0.00000000}.{aaaa}", "Speakers (USB Audio)"),
            new("{0.0.0.00000000}.{bbbb}", "Speakers (USB Audio)", Active: false),
        ];
        Assert.Null(Picked("{0.0.0.00000000}.{bbbb}", "Speakers (USB Audio)", oneOff));
        // Back on, it is the one again.
        Assert.Same(TwoOfOneName[1], Picked("{0.0.0.00000000}.{bbbb}", "Speakers (USB Audio)", TwoOfOneName));
    }

    [Fact]
    public void The_name_decides_only_when_windows_does_not_have_the_id()
    {
        // Settings brought over from another PC: the id means nothing here.
        Assert.Same(TwoOfOneName[2], Picked("{0.0.0.00000000}.{other-pc}", "headphones (dock)", TwoOfOneName));
        // Settings written by hand, with the name only.
        Assert.Same(TwoOfOneName[0], Picked(string.Empty, "Speakers (USB Audio)", TwoOfOneName));
        // A device that is not active is not found by its name either.
        Assert.Null(Picked(string.Empty, "Headphones (Dock)", [new("{0.0.0.00000000}.{cccc}", "Headphones (Dock)", Active: false)]));
    }

    [Fact]
    public void A_chosen_device_that_is_not_among_them_is_none_of_them()
    {
        Assert.Null(Picked("{0.0.0.00000000}.{other-pc}", "Headset (Bluetooth)", TwoOfOneName));
        Assert.Null(Picked(string.Empty, "Headset (Bluetooth)", TwoOfOneName));
        Assert.Null(Picked("{0.0.0.00000000}.{aaaa}", "Speakers (USB Audio)", []));
    }

    [Theory]
    [InlineData("{0.0.0.00000000}.{11111111-2222-3333-4444-555555555555}")] // an id of the right shape that no device has
    [InlineData("{no-such-id}")] // not an id at all
    public void An_id_windows_does_not_have_leaves_it_to_the_name(string id)
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");

        using var enumerator = new MMDeviceEnumerator();
        using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        Assert.False(AudioEndpointService.IsKnownEndpoint(enumerator, id));
        Assert.True(AudioEndpointService.IsKnownEndpoint(enumerator, defaultDevice.ID));

        using var found = AudioEndpointService.FindOutput(enumerator, new AudioDeviceChoice(id, defaultDevice.FriendlyName.ToUpperInvariant()));
        Assert.NotNull(found);
        Assert.Equal(defaultDevice.FriendlyName, found.FriendlyName);
    }

    [Fact]
    public void An_output_windows_has_but_that_is_not_there_now_is_not_found_by_another_ones_name()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");

        using var enumerator = new MMDeviceEnumerator();
        string? away = null;
        foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Unplugged | DeviceState.Disabled | DeviceState.NotPresent))
        {
            using (device)
            {
                away ??= device.ID;
            }
        }

        Assert.SkipUnless(away is not null, "Every output Windows knows on this PC is active.");
        Assert.True(AudioEndpointService.IsKnownEndpoint(enumerator, away!));

        // The settings name an output that is away, and its name is that of one that is there
        // (here the default output's): the app does not take the one for the other.
        using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        using var found = AudioEndpointService.FindOutput(enumerator, new AudioDeviceChoice(away!, defaultDevice.FriendlyName));
        Assert.Null(found);
    }

    [Fact]
    public void Notifications_that_could_not_be_had_are_asked_for_again_but_not_at_every_read()
    {
        var failedAt = new DateTime(2026, 12, 21, 12, 0, 0, DateTimeKind.Utc);
        var retryAt = failedAt + AudioEndpointService.FollowRetryAfter;

        // The device that failed: not again until the time is up, then again.
        Assert.False(AudioEndpointService.MayAskToFollow("a", "a", retryAt, failedAt.AddSeconds(2)));
        Assert.False(AudioEndpointService.MayAskToFollow("a", "a", retryAt, retryAt.AddTicks(-1)));
        Assert.True(AudioEndpointService.MayAskToFollow("a", "a", retryAt, retryAt));
        // Another device, or none failed: at once.
        Assert.True(AudioEndpointService.MayAskToFollow("b", "a", retryAt, failedAt.AddSeconds(2)));
        Assert.True(AudioEndpointService.MayAskToFollow("a", null, default, failedAt));
        // The chosen device gone: the notifications of the old one are let go at once.
        Assert.True(AudioEndpointService.MayAskToFollow(null, "a", retryAt, failedAt.AddSeconds(2)));
    }

    [Fact]
    public void The_labels_of_the_device_list_are_all_different()
    {
        // Two outputs of one name get a number each, and not one another output has.
        Assert.Equal(
            ["Speakers (2)", "Speakers (3)", "Speakers (1)", "Headphones"],
            HASS.Agent.Companion.Tray.MainForm.DistinctLabels(["Speakers", "Speakers", "Speakers (1)", "Headphones"], "Windows default"));
        // A device named as the list's first entry is told apart from it.
        Assert.Equal(
            ["Windows default (1)", "Speakers"],
            HASS.Agent.Companion.Tray.MainForm.DistinctLabels(["Windows default", "Speakers"], "Windows default"));
        // Names that are all different stay as they are.
        Assert.Equal(["A", "B"], HASS.Agent.Companion.Tray.MainForm.DistinctLabels(["A", "B"], "Windows default"));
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
    public void With_no_device_chosen_the_key_is_left_to_the_caller()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");

        using var log = NewLog();
        using var audio = new AudioEndpointService(log, () => null);
        var volume = audio.GetDefaultOutputVolume();
        var muted = audio.GetDefaultOutputMuted();
        try
        {
            // Nothing is done to the default output here: the caller presses the Windows key.
            // (An app that stepped it anyway would change the PC's volume by two.)
            Assert.False(audio.StepChosenVolume(volume >= 50 ? -2 : 2));
            Assert.False(audio.ToggleChosenMuted());
            Assert.Equal(volume, audio.GetDefaultOutputVolume());
            Assert.Equal(muted, audio.GetDefaultOutputMuted());
        }
        finally
        {
            if (audio.GetDefaultOutputVolume() != volume) audio.SetDefaultOutputVolume(volume);
            if (audio.GetDefaultOutputMuted() != muted) audio.SetDefaultOutputMuted(muted);
        }
    }

    private static (string[] Labels, AudioDeviceChoice[] Choices, int Chosen) Rows(AudioDeviceChoice? choice, bool known, params AudioDeviceChoice[] outputs)
    {
        var (rows, chosen) = HASS.Agent.Companion.Tray.MainForm.VolumeDeviceRows(outputs, choice, _ => known, "(not connected)", "Windows default");
        return (rows.Select(row => row.Label).ToArray(), rows.Select(row => row.Choice).ToArray(), chosen is null ? -1 : rows.IndexOf(chosen));
    }

    [Fact]
    public void The_window_saves_the_choice_as_it_read_it()
    {
        var dock = new AudioDeviceChoice("{0.0.0.00000000}.{cccc}", "Headphones (Dock)");
        var usb = new AudioDeviceChoice("{0.0.0.00000000}.{aaaa}", "Speakers (USB Audio)");

        // A choice by the name alone (settings written by hand, or from another PC) is shown as
        // the device it is found as, and saved as it was: a save of something else in the
        // window must not write a choice of its own.
        var byName = new AudioDeviceChoice(string.Empty, "Speakers (USB Audio)");
        var (labels, choices, chosen) = Rows(byName, known: false, dock, usb);
        Assert.Equal(["Headphones (Dock)", "Speakers (USB Audio)"], labels);
        Assert.Equal(1, chosen);
        Assert.Equal([dock, byName], choices);

        var fromAnotherPc = new AudioDeviceChoice("{0.0.0.00000000}.{other-pc}", "Speakers (USB Audio)");
        (_, choices, chosen) = Rows(fromAnotherPc, known: false, dock, usb);
        Assert.Equal(fromAnotherPc, choices[chosen]);

        // The other rows are the devices themselves, with their ids.
        (_, choices, chosen) = Rows(null, known: false, dock, usb);
        Assert.Equal(-1, chosen);
        Assert.Equal([dock, usb], choices);
    }

    [Fact]
    public void The_window_keeps_a_chosen_device_that_is_not_there_and_says_so()
    {
        var one = new AudioDeviceChoice("{0.0.0.00000000}.{aaaa}", "Speakers (USB Audio)");
        var two = new AudioDeviceChoice("{0.0.0.00000000}.{bbbb}", "Speakers (USB Audio)");

        // The second of two monitors of one model is off: it is not the first one.
        var (labels, choices, chosen) = Rows(two, known: true, one);
        Assert.Equal(["Speakers (USB Audio)", "Speakers (USB Audio) (not connected)"], labels);
        Assert.Equal(1, chosen);
        Assert.Equal([one, two], choices);

        // Both on: each has a number, and the chosen one is the one with its id.
        (labels, choices, chosen) = Rows(two, known: true, one, two);
        Assert.Equal(["Speakers (USB Audio) (1)", "Speakers (USB Audio) (2)"], labels);
        Assert.Equal(two, choices[chosen]);
        Assert.Equal(1, chosen);
    }

    private static readonly AudioEndpointService.OutputLevel SpeakersAtTwenty = new("{0.0.0.00000000}.{speakers}", 20, false);
    private static readonly AudioEndpointService.OutputLevel HeadsetAtThirtyFive = new("{0.0.0.00000000}.{headset}", 35, true);

    /// <summary>A PC's outputs for an announcement: one is the default, and one may be gone.</summary>
    private sealed class FakeOutputs
    {
        public Dictionary<string, AudioEndpointService.OutputLevel> Devices { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? Default { get; set; }
        public HashSet<string> Gone { get; } = new(StringComparer.OrdinalIgnoreCase);
        public List<AudioEndpointService.OutputLevel> PutBack { get; } = [];

        public AnnouncementOutputs Announcement() => new(Raise, Restore);

        private AudioEndpointService.OutputLevel? Raise(int volume)
        {
            if (Default is null) return null;
            // The id as Windows gives it at that moment.
            var before = Devices[Default] with { DeviceId = Default };
            Devices[Default] = before with { Volume = volume, Muted = false };
            return before;
        }

        private bool Restore(AudioEndpointService.OutputLevel level)
        {
            PutBack.Add(level);
            if (Gone.Contains(level.DeviceId)) return false;
            Devices[level.DeviceId] = level;
            return true;
        }
    }

    [Fact]
    public void After_an_announcement_each_output_has_what_the_user_had_on_it()
    {
        var pc = new FakeOutputs { Default = SpeakersAtTwenty.DeviceId };
        pc.Devices[SpeakersAtTwenty.DeviceId] = SpeakersAtTwenty;
        pc.Devices[HeadsetAtThirtyFive.DeviceId] = HeadsetAtThirtyFive;
        var announcement = pc.Announcement();

        announcement.Raise(70);
        // A second announcement before the first is over reads the raised volume: not the user's.
        announcement.Raise(70);
        // A headset is switched on and is the default now: the next one is made heard on that.
        pc.Default = HeadsetAtThirtyFive.DeviceId;
        announcement.Raise(70);
        // The same device is the same device, however the letters of its id are written.
        pc.Default = HeadsetAtThirtyFive.DeviceId.ToUpperInvariant();
        announcement.Raise(70);
        Assert.Equal(70, pc.Devices[SpeakersAtTwenty.DeviceId].Volume);
        Assert.Equal((70, false), (pc.Devices[HeadsetAtThirtyFive.DeviceId].Volume, pc.Devices[HeadsetAtThirtyFive.DeviceId].Muted));

        Assert.Equal(0, announcement.PutBack());

        // Each on its own device, once: the speakers' volume did not land on the headset.
        Assert.Equal([SpeakersAtTwenty, HeadsetAtThirtyFive], pc.PutBack);
        Assert.Equal(SpeakersAtTwenty, pc.Devices[SpeakersAtTwenty.DeviceId]);
        Assert.Equal(HeadsetAtThirtyFive, pc.Devices[HeadsetAtThirtyFive.DeviceId]);

        // Nothing is left to put back a second time.
        Assert.Equal(0, announcement.PutBack());
        Assert.Equal(2, pc.PutBack.Count);
    }

    [Fact]
    public void An_output_that_is_gone_does_not_keep_the_others_from_getting_theirs_back()
    {
        var pc = new FakeOutputs { Default = SpeakersAtTwenty.DeviceId };
        pc.Devices[SpeakersAtTwenty.DeviceId] = SpeakersAtTwenty;
        pc.Devices[HeadsetAtThirtyFive.DeviceId] = HeadsetAtThirtyFive;
        var announcement = pc.Announcement();
        announcement.Raise(70);
        pc.Default = HeadsetAtThirtyFive.DeviceId;
        announcement.Raise(70);

        // The speakers were unplugged before the announcement was over.
        pc.Gone.Add(SpeakersAtTwenty.DeviceId);

        Assert.Equal(1, announcement.PutBack());
        Assert.Equal(HeadsetAtThirtyFive, pc.Devices[HeadsetAtThirtyFive.DeviceId]);
        Assert.Equal(70, pc.Devices[SpeakersAtTwenty.DeviceId].Volume);
    }

    [Fact]
    public void An_announcement_on_a_pc_without_an_output_has_nothing_to_put_back()
    {
        var pc = new FakeOutputs();
        var announcement = pc.Announcement();

        announcement.Raise(70);

        Assert.Equal(0, announcement.PutBack());
        Assert.Empty(pc.PutBack);
    }

    [Fact]
    public void An_output_that_is_not_there_gets_nothing_back_and_no_other_takes_it()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");

        using var log = NewLog();
        using var audio = new AudioEndpointService(log);
        var volume = audio.GetDefaultOutputVolume();
        var muted = audio.GetDefaultOutputMuted();
        try
        {
            // (An app that fell back to the default would change the PC's volume and mute here.)
            Assert.False(audio.RestoreOutput(new AudioEndpointService.OutputLevel("{no-such-id}", volume >= 50 ? volume - 3 : volume + 3, !muted)));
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
    public void An_announcement_raises_the_default_output_and_puts_back_what_it_had()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("HASS_AGENT_AUDIO_TESTS") == "1",
            "HASS_AGENT_AUDIO_TESTS is not set: this test changes the volume and the mute of the PC for a moment.");

        using var log = NewLog();
        using var enumerator = new MMDeviceEnumerator();
        using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        static int Read(MMDevice of) => Convert.ToInt32(Math.Round(of.AudioEndpointVolume.MasterVolumeLevelScalar * 100, 0));
        var volume = Read(defaultDevice);
        var muted = defaultDevice.AudioEndpointVolume.Mute;
        try
        {
            using var audio = new AudioEndpointService(log);
            // Muted first, so that the announcement has something to undo there too.
            defaultDevice.AudioEndpointVolume.Mute = true;
            var target = volume >= 50 ? volume - 9 : volume + 9;

            var before = audio.RaiseDefaultOutput(target);

            Assert.Equal(new AudioEndpointService.OutputLevel(defaultDevice.ID, volume, true), before);
            Assert.Equal(target, Read(defaultDevice));
            Assert.False(defaultDevice.AudioEndpointVolume.Mute);

            Assert.True(audio.RestoreOutput(before!));
            Assert.Equal(volume, Read(defaultDevice));
            Assert.True(defaultDevice.AudioEndpointVolume.Mute);
        }
        finally
        {
            defaultDevice.AudioEndpointVolume.MasterVolumeLevelScalar = volume / 100f;
            defaultDevice.AudioEndpointVolume.Mute = muted;
        }
    }

    [Fact]
    public void What_an_announcement_raised_goes_back_on_that_device_whichever_is_the_default_by_then()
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
        var volume = Read(device);
        var muted = device.AudioEndpointVolume.Mute;
        var defaultVolume = Read(defaultDevice);
        var defaultMuted = defaultDevice.AudioEndpointVolume.Mute;
        try
        {
            using var audio = new AudioEndpointService(log);

            // The announcement began while this device was the default, and another one is by its
            // end. A value neither has now, so that it shows which of the two took it.
            var target = new[] { volume + 7, volume - 7, volume + 13, volume - 13 }.First(value => value is >= 0 and <= 100 && value != defaultVolume);
            Assert.True(audio.RestoreOutput(new AudioEndpointService.OutputLevel(other.Id, target, !muted)));

            Assert.Equal(target, Read(device));
            Assert.Equal(!muted, device.AudioEndpointVolume.Mute);
            Assert.Equal(defaultVolume, Read(defaultDevice));
            Assert.Equal(defaultMuted, defaultDevice.AudioEndpointVolume.Mute);
        }
        finally
        {
            device.AudioEndpointVolume.MasterVolumeLevelScalar = volume / 100f;
            device.AudioEndpointVolume.Mute = muted;
            defaultDevice.AudioEndpointVolume.MasterVolumeLevelScalar = defaultVolume / 100f;
            defaultDevice.AudioEndpointVolume.Mute = defaultMuted;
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

    [Theory]
    [InlineData("volume read")]
    [InlineData("mute read")] // the Muted sensor alone: the volume is never read
    [InlineData("volume set")]
    [InlineData("mute set")]
    [InlineData("step")] // a volume_up command as the first thing after the choice changed
    [InlineData("toggle")]
    public void A_device_that_was_away_tells_of_its_volume_once_it_is_the_chosen_one_again(string firstUse)
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");
        // Another output than the default when there is one: what is changed for a moment is
        // then not what the PC plays on.
        var other = AnOutputThatIsNotTheDefault() ?? TheDefaultOutput();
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
            // The next use is where the app notices it, with no word from Windows. Each of
            // these leaves the device as it is.
            var percent = Convert.ToInt32(Math.Round(volume * 100, 0));
            var muted = device.AudioEndpointVolume.Mute;
            switch (firstUse)
            {
                case "volume read": Assert.Equal(percent, audio.GetVolume()); break;
                case "mute read": Assert.Equal(muted, audio.GetMuted()); break;
                case "volume set": audio.SetVolume(percent); break;
                case "mute set": audio.SetMuted(muted); break;
                case "step": audio.StepVolume(0, unmute: false); break;
                case "toggle": audio.ToggleMuted(); audio.ToggleMuted(); break;
            }

            // What the use itself may have told of is not what is waited for.
            Thread.Sleep(300);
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

    [Fact]
    public void A_volume_step_on_a_chosen_device_does_what_a_volume_key_does()
    {
        Assert.SkipUnless(HasDefaultOutput(), "This PC has no audio output device.");
        // Another output than the default when there is one: what is changed for a moment is
        // then not what the PC plays on.
        var other = AnOutputThatIsNotTheDefault() ?? TheDefaultOutput();
        Assert.SkipUnless(
            Environment.GetEnvironmentVariable("HASS_AGENT_AUDIO_TESTS") == "1",
            "HASS_AGENT_AUDIO_TESTS is not set: this test changes the volume and the mute of an output device for a moment.");

        using var log = NewLog();
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDevice(other!.Id);
        var endpoint = device.AudioEndpointVolume;
        var (volume, muted) = (endpoint.MasterVolumeLevelScalar, endpoint.Mute);
        try
        {
            using var audio = new AudioEndpointService(log, () => new AudioDeviceChoice(other.Id, other.Name));
            endpoint.MasterVolumeLevelScalar = 0.50f;

            // Up: the step, and a muted device is heard again.
            endpoint.Mute = true;
            audio.StepVolume(2, unmute: true);
            Assert.Equal(52, audio.GetVolume());
            Assert.False(audio.GetMuted());

            // Down unmutes too, as the key does.
            endpoint.Mute = true;
            audio.StepVolume(-2, unmute: true);
            Assert.Equal(50, audio.GetVolume());
            Assert.False(audio.GetMuted());

            // The volume_up and volume_down commands: the step, and the mute stays.
            endpoint.Mute = true;
            audio.StepVolume(5, unmute: false);
            Assert.Equal(55, audio.GetVolume());
            Assert.True(audio.GetMuted());

            // The mute is turned over, each way.
            audio.ToggleMuted();
            Assert.False(endpoint.Mute);
            audio.ToggleMuted();
            Assert.True(endpoint.Mute);

            // And it stops at the ends.
            endpoint.MasterVolumeLevelScalar = 0.99f;
            audio.StepVolume(2, unmute: true);
            Assert.Equal(100, audio.GetVolume());

            // What the media player does in place of a key press, with a device chosen.
            endpoint.MasterVolumeLevelScalar = 0.50f;
            endpoint.Mute = true;
            Assert.True(audio.StepChosenVolume(-2));
            Assert.Equal(48, audio.GetVolume());
            Assert.False(audio.GetMuted());
            Assert.True(audio.ToggleChosenMuted());
            Assert.True(endpoint.Mute);
        }
        finally
        {
            endpoint.MasterVolumeLevelScalar = volume;
            endpoint.Mute = muted;
        }
    }

    private static Output TheDefaultOutput()
    {
        using var enumerator = new MMDeviceEnumerator();
        using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return new Output(device.ID, device.FriendlyName);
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
