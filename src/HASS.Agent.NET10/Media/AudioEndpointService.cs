using System.Runtime.InteropServices;
using HASS.Agent.Companion.Logging;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace HASS.Agent.Companion.Media;

/// <summary>
/// An output device chosen in the settings: by its Windows endpoint id, and by its name when no
/// device has that id.
/// </summary>
internal sealed record AudioDeviceChoice(string Id, string Name);

internal sealed class AudioEndpointService : IDisposable
{
    private readonly FileLog _log;
    private readonly Func<AudioDeviceChoice?>? _volumeDevice;
    private readonly Func<IReadOnlyList<AudioLevelDevice>>? _levelDevices;
    // The devices chosen for Home Assistant that are there, kept open by their chosen id: an open
    // device is what tells of a change of its volume.
    private readonly Dictionary<string, MMDevice> _followedLevels = new(StringComparer.OrdinalIgnoreCase);
    // Those whose read failed, said once each until it works again.
    private readonly HashSet<string> _failedLevels = new(StringComparer.OrdinalIgnoreCase);
    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDeviceNotificationClient? _notifications;
    private MMDevice? _renderDevice;
    // The id of the device the volume notifications come from now; null when from none.
    private string? _followedId;
    // The device whose notifications could not be had, and when to ask again: a failure is not
    // tried again on every read, and it is not given up either.
    private string? _followFailedId;
    private DateTime _followRetryAt;
    internal static readonly TimeSpan FollowRetryAfter = TimeSpan.FromSeconds(30);
    // The name of the chosen device while it is not there: logged when that starts and when it ends.
    private string? _awayVolumeDevice;
    private readonly object _gate = new();
    private bool _disposed;

    // ERROR_NOT_FOUND from GetDefaultAudioEndpoint: there is no default device of that kind
    // right now (an HDMI output whose screen is off, a PC without a microphone). That is a
    // state, not a fault, and it lasts, so it is logged once when it starts and once when
    // it ends rather than on every read.
    private const int NoDefaultDevice = unchecked((int)0x80070490);
    private bool _noRenderDevice;
    private bool _captureSessionsFailed;

    /// <param name="volumeDevice">
    /// The output device whose volume and mute are read and set, or null (also as its answer) for
    /// the Windows default. Asked at every read, so a change in the settings applies by itself.
    /// </param>
    /// <param name="levelDevices">
    /// The outputs and microphones whose volume and mute Home Assistant has entities for. Asked at
    /// every read, as the volume device is.
    /// </param>
    public AudioEndpointService(FileLog log, Func<AudioDeviceChoice?>? volumeDevice = null, Func<IReadOnlyList<AudioLevelDevice>>? levelDevices = null)
    {
        _log = log;
        _volumeDevice = volumeDevice;
        _levelDevices = levelDevices;
        _enumerator = new MMDeviceEnumerator();

        try
        {
            // As they come, on Windows' own thread: the handler below hands the work on at once.
            _notifications = _enumerator.CreateNotificationClient(useSynchronizationContext: false);
            _notifications.DefaultDeviceChanged += (_, e) =>
            {
                if (e.Flow == DataFlow.Render && e.Role == Role.Multimedia)
                {
                    OnDefaultRenderDeviceChanged();
                }
                else
                {
                    // Capture device (microphone) change — still worth a refresh.
                    StateChanged?.Invoke(this, EventArgs.Empty);
                }
            };
            _notifications.DeviceStateChanged += (_, e) => OnDevicesChanged(e.DeviceId);
            _notifications.DeviceAdded += (_, e) => OnDevicesChanged(e.DeviceId);
            _notifications.DeviceRemoved += (_, e) => OnDevicesChanged(e.DeviceId);
        }
        catch (Exception ex)
        {
            _log.Warning($"Unable to register audio notification callback: {ex.Message}");
        }

        SubscribeRenderDevice();
    }

    /// <summary>
    /// Raised on volume/mute change or default output device change, and when a device chosen for
    /// the volume comes or goes — drives push updates.
    /// </summary>
    public event EventHandler? StateChanged;

    // All audio COM access is serialized through _gate. Concurrent access during an
    // audio device change (e.g. monitor/HDMI output disappearing when the screen
    // powers off) deadlocks inside the WASAPI COM layer (Marshal.ReleaseComObject),
    // which froze the push update, the media loop and the device-change callback.

    /// <summary>
    /// False when a device is chosen for the volume. The volume keys of Windows work on the default
    /// device only, so a caller that would press one has to set the volume itself then.
    /// </summary>
    public bool VolumeFollowsDefault => VolumeDeviceChoice() is null;

    /// <summary>The volume of the volume device: the chosen one, or the Windows default. 0 while a chosen device is not there.</summary>
    public int GetVolume() => ReadVolume(ofDefault: false);

    /// <summary>The mute of the volume device. False while a chosen device is not there.</summary>
    public bool GetMuted() => ReadMuted(ofDefault: false);

    /// <summary>The volume of the Windows default output, whatever is chosen for the volume: where a sound of the app's own plays.</summary>
    public int GetDefaultOutputVolume() => ReadVolume(ofDefault: true);

    /// <summary>The mute of the Windows default output, whatever is chosen for the volume.</summary>
    public bool GetDefaultOutputMuted() => ReadMuted(ofDefault: true);

    private int ReadVolume(bool ofDefault)
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return 0;
                var choice = ofDefault ? null : VolumeDeviceChoice();
                if (!ofDefault && choice is null)
                {
                    // Back on the Windows default: the device that was away is not waited for.
                    _awayVolumeDevice = null;
                }

                using var device = OpenOutput(choice);
                if (!ofDefault)
                {
                    FollowVolumeDevice(device);
                }

                if (device is null) return 0;
                var volume = Convert.ToInt32(Math.Round(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100, 0));
                if (choice is null)
                {
                    RenderDeviceFound();
                }

                return volume;
            }
            catch (Exception ex)
            {
                ReportRenderFailure("read the audio volume", ex);
                return 0;
            }
        }
    }

    private bool ReadMuted(bool ofDefault)
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return false;
                using var device = OpenOutput(ofDefault ? null : VolumeDeviceChoice());
                if (!ofDefault)
                {
                    // The mute may be the only thing read (the Muted sensor alone).
                    FollowVolumeDevice(device);
                }

                return device is not null && device.AudioEndpointVolume.Mute;
            }
            catch (Exception ex)
            {
                ReportRenderFailure("read the audio mute state", ex);
                return false;
            }
        }
    }

    public string GetOutputDeviceName()
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return string.Empty;
                using var device = GetDefaultDevice(DataFlow.Render);
                return device.FriendlyName;
            }
            catch (Exception ex)
            {
                ReportRenderFailure("read default audio output device", ex);
                return string.Empty;
            }
        }
    }

    public bool? GetMicrophoneMuted()
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return null;
                using var device = GetDefaultDevice(DataFlow.Capture);
                return device.AudioEndpointVolume.Mute;
            }
            catch (Exception ex)
            {
                // No microphone: null says so, there is nothing to log.
                if (ex.HResult != NoDefaultDevice)
                {
                    _log.Warning($"Unable to read default microphone mute state: {ex.Message}");
                }

                return null;
            }
        }
    }

    /// <summary>The default recording device, or empty when there is none.</summary>
    public string GetInputDeviceName()
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return string.Empty;
                using var device = GetDefaultDevice(DataFlow.Capture);
                return device.FriendlyName;
            }
            catch (Exception ex)
            {
                if (ex.HResult != NoDefaultDevice)
                {
                    _log.Warning($"Unable to read default audio input device: {ex.Message}");
                }

                return string.Empty;
            }
        }
    }

    /// <summary>The playback devices that can be made the default right now.</summary>
    public IReadOnlyList<string> GetOutputDeviceNames() => GetDeviceNames(DataFlow.Render);

    /// <summary>The recording devices that can be made the default right now.</summary>
    public IReadOnlyList<string> GetInputDeviceNames() => GetDeviceNames(DataFlow.Capture);

    /// <summary>Makes the playback device with this name the default. False when there is no such device.</summary>
    public bool SetOutputDevice(string name) => SetDefaultDevice(DataFlow.Render, name);

    /// <summary>Makes the recording device with this name the default. False when there is no such device.</summary>
    public bool SetInputDevice(string name) => SetDefaultDevice(DataFlow.Capture, name);

    /// <summary>One app's audio session on the default playback device.</summary>
    public sealed record AudioSessionInfo(string App, int Volume, bool Muted, bool Active);

    /// <summary>
    /// The apps that have a session on the default playback device: what the Windows
    /// volume mixer shows. The system sounds session is left out.
    /// </summary>
    public IReadOnlyList<AudioSessionInfo> GetSessions()
    {
        lock (_gate)
        {
            var sessions = new List<AudioSessionInfo>();
            try
            {
                if (_disposed) return sessions;
                using var device = GetDefaultDevice(DataFlow.Render);
                var collection = device.AudioSessionManager.Sessions;
                // One app may hold several sessions (browsers, some games): they are merged
                // into one entry, which plays when any of them does, is muted when all of
                // them are, and shows the volume of a playing one when there is one.
                var byApp = new Dictionary<string, AudioSessionInfo>(StringComparer.OrdinalIgnoreCase);
                var order = new List<string>();
                for (var index = 0; index < collection.Count; index++)
                {
                    using var session = collection[index];
                    var app = SessionAppName(session);
                    if (app is null)
                    {
                        continue;
                    }

                    var volume = (int)Math.Round(session.SimpleAudioVolume.Volume * 100);
                    var muted = session.SimpleAudioVolume.Mute;
                    var active = session.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
                    if (byApp.TryGetValue(app, out var existing))
                    {
                        byApp[app] = new AudioSessionInfo(
                            app,
                            active && !existing.Active ? volume : existing.Volume,
                            existing.Muted && muted,
                            existing.Active || active);
                    }
                    else
                    {
                        byApp[app] = new AudioSessionInfo(app, volume, muted, active);
                        order.Add(app);
                    }
                }

                sessions.AddRange(order.Select(app => byApp[app]));
            }
            catch (Exception ex)
            {
                ReportRenderFailure("list audio sessions", ex);
            }

            return sessions;
        }
    }

    /// <summary>
    /// The processes recording from any microphone right now: an active session on a
    /// recording device. Null when the sessions could not be read.
    /// </summary>
    public IReadOnlyList<int>? GetCapturingProcessIds()
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return null;
                var processIds = new HashSet<int>();
                foreach (var device in _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    using (device)
                    {
                        var collection = device.AudioSessionManager.Sessions;
                        for (var index = 0; index < collection.Count; index++)
                        {
                            using var session = collection[index];
                            if (session.State == AudioSessionState.AudioSessionStateActive
                                && !session.IsSystemSoundsSession
                                && (int)session.GetProcessID is > 0 and var processId)
                            {
                                processIds.Add(processId);
                            }
                        }
                    }
                }

                _captureSessionsFailed = false;
                return processIds.ToList();
            }
            catch (Exception ex)
            {
                // Read on every fast cycle: logged when it starts failing, not each time.
                if (!_captureSessionsFailed)
                {
                    _captureSessionsFailed = true;
                    _log.Warning($"Unable to list recording sessions: {ex.Message}");
                }

                return null;
            }
        }
    }

    /// <summary>Sets the volume (and/or mute) of every session of this app. False when the app has none.</summary>
    public bool SetSessionVolume(string app, int? volume, bool? muted)
    {
        lock (_gate)
        {
            var found = false;
            try
            {
                if (_disposed) return false;
                using var device = GetDefaultDevice(DataFlow.Render);
                var collection = device.AudioSessionManager.Sessions;
                for (var index = 0; index < collection.Count; index++)
                {
                    using var session = collection[index];
                    if (!string.Equals(SessionAppName(session), app, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    found = true;
                    if (volume is { } percent)
                    {
                        session.SimpleAudioVolume.Volume = Math.Clamp(percent, 0, 100) / 100f;
                    }

                    if (muted is { } mute)
                    {
                        session.SimpleAudioVolume.Mute = mute;
                    }
                }
            }
            catch (Exception ex)
            {
                ReportRenderFailure($"set the volume of '{app}'", ex);
            }

            return found;
        }
    }

    // The process name, as it appears in Task Manager (without .exe); null for the
    // system sounds session and for a process that is already gone.
    private static string? SessionAppName(AudioSessionControl session)
    {
        try
        {
            if (session.IsSystemSoundsSession)
            {
                return null;
            }

            var processId = (int)session.GetProcessID;
            if (processId <= 0)
            {
                return null;
            }

            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    private IReadOnlyList<string> GetDeviceNames(DataFlow dataFlow)
    {
        lock (_gate)
        {
            var names = new List<string>();
            try
            {
                if (_disposed) return names;
                foreach (var device in _enumerator.EnumerateAudioEndPoints(dataFlow, DeviceState.Active))
                {
                    using (device)
                    {
                        // An endpoint without a readable name (it happens with stale
                        // entries) must not cut the list short.
                        var name = TryGetFriendlyName(device);
                        if (name is not null)
                        {
                            names.Add(name);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.Warning($"Unable to list audio devices: {ex.Message}");
            }

            return names;
        }
    }

    internal static string? TryGetFriendlyName(MMDevice device)
    {
        try
        {
            var name = device.FriendlyName;
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch
        {
            return null;
        }
    }

    private bool SetDefaultDevice(DataFlow dataFlow, string name)
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return false;

                string? deviceId = null;
                foreach (var device in _enumerator.EnumerateAudioEndPoints(dataFlow, DeviceState.Active))
                {
                    using (device)
                    {
                        if (deviceId is null && string.Equals(TryGetFriendlyName(device), name, StringComparison.OrdinalIgnoreCase))
                        {
                            deviceId = device.ID;
                        }
                    }
                }

                if (deviceId is null)
                {
                    return false;
                }

                // What the Sound settings page does when a device is picked: the default
                // for every role (console, multimedia, communications).
                var policy = (IPolicyConfig)new PolicyConfigClient();
                try
                {
                    foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
                    {
                        Marshal.ThrowExceptionForHR(policy.SetDefaultEndpoint(deviceId, role));
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(policy);
                }

                return true;
            }
            catch (Exception ex)
            {
                _log.Warning($"Unable to set the default audio device to '{name}': {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>Sets the volume of the volume device. Nothing happens while a chosen device is not there.</summary>
    public void SetVolume(int volume) => WriteVolume(volume, ofDefault: false);

    /// <summary>Sets the mute of the volume device. Nothing happens while a chosen device is not there.</summary>
    public void SetMuted(bool muted) => WriteMuted(muted, ofDefault: false);

    /// <summary>Sets the volume of the Windows default output, whatever is chosen for the volume.</summary>
    public void SetDefaultOutputVolume(int volume) => WriteVolume(volume, ofDefault: true);

    /// <summary>Sets the mute of the Windows default output, whatever is chosen for the volume.</summary>
    public void SetDefaultOutputMuted(bool muted) => WriteMuted(muted, ofDefault: true);

    /// <summary>What an output was set to, with the id of the device it was read from.</summary>
    internal sealed record OutputLevel(string DeviceId, int Volume, bool Muted);

    /// <summary>
    /// Makes the Windows default output heard at this volume, and tells what it was set to before,
    /// with its id. The read and the write are one step on one device: the default cannot become
    /// another one between the two. Null when there is no default output, or it could not be set.
    /// </summary>
    public OutputLevel? RaiseDefaultOutput(int volume)
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return null;
                using var device = GetDefaultDevice(DataFlow.Render);
                var endpoint = device.AudioEndpointVolume;
                var before = new OutputLevel(
                    device.ID,
                    Convert.ToInt32(Math.Round(endpoint.MasterVolumeLevelScalar * 100, 0)),
                    endpoint.Mute);
                endpoint.Mute = false;
                endpoint.MasterVolumeLevelScalar = Math.Clamp(volume, 0, 100) / 100f;
                RenderDeviceFound();
                return before;
            }
            catch (Exception ex)
            {
                ReportRenderFailure("set the audio volume", ex);
                return null;
            }
        }
    }

    /// <summary>
    /// Puts back what an output was set to, on that device and on no other, whichever one is the
    /// Windows default by now. False when the device is not there any more.
    /// </summary>
    public bool RestoreOutput(OutputLevel level)
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return false;
                using var device = OutputById(_enumerator, level.DeviceId).Active;
                if (device is null) return false;
                device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(level.Volume, 0, 100) / 100f;
                device.AudioEndpointVolume.Mute = level.Muted;
                return true;
            }
            catch (Exception ex)
            {
                ReportRenderFailure("set the audio volume", ex);
                return false;
            }
        }
    }

    private void WriteVolume(int volume, bool ofDefault)
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return;
                using var device = OpenOutput(ofDefault ? null : VolumeDeviceChoice());
                if (!ofDefault)
                {
                    FollowVolumeDevice(device);
                }

                if (device is null) return;
                device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(volume, 0, 100) / 100f;
            }
            catch (Exception ex)
            {
                ReportRenderFailure("set the audio volume", ex);
            }
        }
    }

    private void WriteMuted(bool muted, bool ofDefault)
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return;
                using var device = OpenOutput(ofDefault ? null : VolumeDeviceChoice());
                if (!ofDefault)
                {
                    FollowVolumeDevice(device);
                }

                if (device is null) return;
                device.AudioEndpointVolume.Mute = muted;
            }
            catch (Exception ex)
            {
                ReportRenderFailure("set the audio mute state", ex);
            }
        }
    }

    /// <summary>
    /// Moves the volume of the volume device by a step. The read and the write are one step on
    /// one device: a choice that changes in the settings meanwhile cannot put one device's
    /// volume on another.
    /// </summary>
    /// <param name="unmute">
    /// True for what a volume key of Windows does: a muted device is heard again (both keys do
    /// that, the one that turns down too). False leaves the mute as it is.
    /// </param>
    public void StepVolume(int delta, bool unmute) => Step(VolumeDeviceChoice(), delta, unmute);

    /// <summary>Turns the mute of the volume device over: read and set in one step, on one device.</summary>
    public void ToggleMuted() => Toggle(VolumeDeviceChoice());

    /// <summary>
    /// For a caller that presses a Windows volume key when the volume follows the default
    /// output: with a device chosen, does to that device what the key does (the step, and the
    /// mute off) and answers true; with none chosen, does nothing and answers false. The
    /// question and the work are one look at the choice, so a change in the settings meanwhile
    /// cannot send the step to the default output instead.
    /// </summary>
    public bool StepChosenVolume(int delta)
    {
        if (VolumeDeviceChoice() is not { } choice)
        {
            return false;
        }

        Step(choice, delta, unmute: true);
        return true;
    }

    /// <summary>As <see cref="StepChosenVolume"/>, for the mute key: turns the chosen device's mute over, or answers false.</summary>
    public bool ToggleChosenMuted()
    {
        if (VolumeDeviceChoice() is not { } choice)
        {
            return false;
        }

        Toggle(choice);
        return true;
    }

    private void Step(AudioDeviceChoice? choice, int delta, bool unmute)
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return;
                using var device = OpenOutput(choice);
                // A command may be the first to use a device chosen a moment ago.
                FollowVolumeDevice(device);
                if (device is null) return;
                var volume = device.AudioEndpointVolume;
                var now = Convert.ToInt32(Math.Round(volume.MasterVolumeLevelScalar * 100, 0));
                volume.MasterVolumeLevelScalar = Math.Clamp(now + delta, 0, 100) / 100f;
                if (unmute && volume.Mute)
                {
                    volume.Mute = false;
                }
            }
            catch (Exception ex)
            {
                ReportRenderFailure("change the audio volume", ex);
            }
        }
    }

    private void Toggle(AudioDeviceChoice? choice)
    {
        lock (_gate)
        {
            try
            {
                if (_disposed) return;
                using var device = OpenOutput(choice);
                FollowVolumeDevice(device);
                if (device is null) return;
                var volume = device.AudioEndpointVolume;
                volume.Mute = !volume.Mute;
            }
            catch (Exception ex)
            {
                ReportRenderFailure("toggle the audio mute state", ex);
            }
        }
    }

    // Null: the Windows default is the volume device.
    private AudioDeviceChoice? VolumeDeviceChoice()
    {
        var choice = _volumeDevice?.Invoke();
        return choice is null || string.IsNullOrWhiteSpace(choice.Name) ? null : choice;
    }

    // Caller holds _gate. The output to read or set: the default one for no choice, which throws
    // when there is none; else the chosen one, or null while it is not there.
    private MMDevice? OpenOutput(AudioDeviceChoice? choice)
    {
        if (choice is null)
        {
            return GetDefaultDevice(DataFlow.Render);
        }

        var chosen = FindOutput(_enumerator, choice);

        // The chosen one only: a volume meant for one device must not land on another. Its
        // absence is a state that lasts (a headset unplugged, a TV switched off), so it is
        // logged when it starts and when it ends.
        if (chosen is null)
        {
            if (!string.Equals(_awayVolumeDevice, choice.Name, StringComparison.OrdinalIgnoreCase))
            {
                _awayVolumeDevice = choice.Name;
                _log.Info($"The output device chosen for the volume, '{choice.Name}', is not there; its volume and mute are unavailable until it is back.");
            }
        }
        else if (_awayVolumeDevice is not null)
        {
            // Said of the device that was away, not of another one chosen in the meantime.
            if (string.Equals(_awayVolumeDevice, choice.Name, StringComparison.OrdinalIgnoreCase))
            {
                _log.Info($"The output device chosen for the volume, '{choice.Name}', is there again.");
            }

            _awayVolumeDevice = null;
        }

        return chosen;
    }

    /// <summary>
    /// The chosen output as an open device, or null while it is not there. The caller disposes it.
    /// </summary>
    internal static MMDevice? FindOutput(MMDeviceEnumerator enumerator, AudioDeviceChoice choice, DataFlow flow = DataFlow.Render)
    {
        List<MMDevice>? listed = null;
        MMDevice? chosen = null;
        try
        {
            chosen = Pick(
                choice,
                id => OutputById(enumerator, id, flow),
                () => listed = enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active).ToList(),
                TryGetFriendlyName);
            return chosen;
        }
        finally
        {
            foreach (var device in listed ?? [])
            {
                if (!ReferenceEquals(device, chosen))
                {
                    device.Dispose();
                }
            }
        }
    }

    // What Windows answers for an id it does not have, and for a text that is no id at all.
    private const int InvalidArgument = unchecked((int)0x80070057);

    /// <summary>Whether Windows has an endpoint of this id, in any state: active, unplugged, disabled, or gone with its device.</summary>
    internal static bool IsKnownEndpoint(MMDeviceEnumerator enumerator, string id)
    {
        try
        {
            using var device = enumerator.GetDevice(id);
            return true;
        }
        catch (Exception ex) when (ex.HResult is NoDefaultDevice or InvalidArgument)
        {
            return false;
        }
    }

    // One call to Windows, which is all the usual read takes. Any other failure than "no such
    // id" is not taken for one: the caller reports it, and no other device is tried.
    private static (bool Known, MMDevice? Active) OutputById(MMDeviceEnumerator enumerator, string id, DataFlow flow = DataFlow.Render)
    {
        MMDevice device;
        try
        {
            device = enumerator.GetDevice(id);
        }
        catch (Exception ex) when (ex.HResult is NoDefaultDevice or InvalidArgument)
        {
            return (false, null);
        }

        if (device.DataFlow == flow && device.State == DeviceState.Active)
        {
            return (true, device);
        }

        device.Dispose();
        return (true, null);
    }

    /// <summary>
    /// Which device is the chosen one now, or null when it is not there.
    /// An id Windows still has is that device and no other: active, it is the one; unplugged or
    /// switched off, it is away, and another device of its name is not taken for it. Only an id
    /// Windows does not have at all (settings from another PC, or written by hand with the name
    /// alone) leaves it to the name: the first active device that has it.
    /// </summary>
    /// <param name="byId">For an id: whether Windows has it, and the device when it is active.</param>
    /// <param name="active">The active devices, asked only when the name decides.</param>
    internal static T? Pick<T>(AudioDeviceChoice choice, Func<string, (bool Known, T? Active)> byId, Func<IReadOnlyList<T>> active, Func<T, string?> name)
        where T : class
    {
        if (!string.IsNullOrWhiteSpace(choice.Id))
        {
            var (known, device) = byId(choice.Id);
            if (known)
            {
                return device;
            }
        }

        foreach (var device in active())
        {
            if (string.Equals(name(device), choice.Name, StringComparison.OrdinalIgnoreCase))
            {
                return device;
            }
        }

        return null;
    }

    // Caller holds _gate. The notifications are wanted from the device the volume is read from.
    // A change of the choice in the settings, and a device that came back without Windows
    // telling of it, are noticed here, at the next read.
    private void FollowVolumeDevice(MMDevice? device)
    {
        var id = device?.ID;
        if (string.Equals(id, _followedId, StringComparison.Ordinal))
        {
            return;
        }

        if (!MayAskToFollow(id, _followFailedId, _followRetryAt, DateTime.UtcNow))
        {
            return;
        }

        SubscribeRenderDevice();
    }

    /// <summary>
    /// Whether the notifications of the device with this id are asked for now: yes, unless it is
    /// the one whose notifications could not be had and it is not time to try again.
    /// </summary>
    internal static bool MayAskToFollow(string? id, string? failedId, DateTime retryAt, DateTime now) =>
        id is null || !string.Equals(id, failedId, StringComparison.Ordinal) || now >= retryAt;

    // Subscribes volume/mute notifications on the volume device: the chosen one, or the default.
    private void SubscribeRenderDevice()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            UnsubscribeRenderDevice();

            string? asked = null;
            try
            {
                var choice = VolumeDeviceChoice();
                _renderDevice = OpenOutput(choice);
                if (_renderDevice is null)
                {
                    return;
                }

                asked = _renderDevice.ID;
                VolumeNotificationsOf(_renderDevice).OnVolumeNotification += OnVolumeNotification;
                // Followed only once the notifications are had.
                _followedId = asked;
                _followFailedId = null;
                if (choice is null)
                {
                    RenderDeviceFound();
                }
            }
            catch (Exception ex)
            {
                // Said once for a device; the reads ask again every half a minute until it works.
                if (asked is null || !string.Equals(asked, _followFailedId, StringComparison.Ordinal))
                {
                    ReportRenderFailure("subscribe to audio volume notifications", ex);
                }

                _followFailedId = asked;
                _followRetryAt = DateTime.UtcNow + FollowRetryAfter;
                try { _renderDevice?.Dispose(); } catch { }
                _renderDevice = null;
            }
        }
    }

    // Caller holds _gate.
    private void ReportRenderFailure(string action, Exception ex)
    {
        if (ex.HResult != NoDefaultDevice)
        {
            _log.Warning($"Unable to {action}: {ex.Message}");
            return;
        }

        if (!_noRenderDevice)
        {
            _noRenderDevice = true;
            _log.Info("No default audio output device; volume and mute are unavailable until one appears.");
        }
    }

    // Caller holds _gate.
    private void RenderDeviceFound()
    {
        if (_noRenderDevice)
        {
            _noRenderDevice = false;
            _log.Info("A default audio output device is available again.");
        }
    }

    // NAudio posts the volume notifications to the synchronization context it finds when a device's
    // volume object is first asked for, which here can be the window's. They are wanted as they come:
    // a push update must not wait for a busy window.
    private static AudioEndpointVolume VolumeNotificationsOf(MMDevice device)
    {
        var context = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(null);
        try
        {
            return device.AudioEndpointVolume;
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    private void UnsubscribeRenderDevice()
    {
        _followedId = null;
        if (_renderDevice is null)
        {
            return;
        }

        try
        {
            _renderDevice.AudioEndpointVolume.OnVolumeNotification -= OnVolumeNotification;
        }
        catch
        {
            // The device may already be gone.
        }

        try { _renderDevice.Dispose(); } catch { }
        _renderDevice = null;
    }

    private void OnVolumeNotification(AudioVolumeNotificationData data)
    {
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    // Called from the device notification when the default output device changes.
    private void OnDefaultRenderDeviceChanged()
    {
        // CRITICAL: this runs inside Windows' device notification callback, which holds a
        // WASAPI lock. Doing COM work here (re-subscribe disposes MMDevice →
        // ReleaseComObject) deadlocks against that lock. Defer to a background thread
        // so the callback returns immediately and frees the WASAPI lock.
        Task.Run(() =>
        {
            // With a device chosen for the volume, the notifications stay where they are: the
            // default going elsewhere is nothing to that device.
            if (VolumeFollowsDefault)
            {
                SubscribeRenderDevice();
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    // A device came, went or changed its state. With a device chosen for the volume it may be
    // that one: the one followed now, or, while none is followed, the chosen one coming back.
    // A microphone or another output is neither, and plugging in one headset tells of several
    // endpoints in a row. As above, this runs inside Windows' notification callback: the work
    // is handed on.
    private void OnDevicesChanged(string? deviceId)
    {
        if (_disposed)
        {
            return;
        }

        // One of the devices chosen for Home Assistant came or went: the next read, which this
        // asks for, finds it or leaves it out. Nothing of Windows is touched here.
        if (LevelDevices().Any(device => string.Equals(device.Id, deviceId, StringComparison.OrdinalIgnoreCase)))
        {
            Task.Run(() => StateChanged?.Invoke(this, EventArgs.Empty));
        }

        if (VolumeFollowsDefault)
        {
            return;
        }

        if (!IsAboutTheFollowedDevice(deviceId))
        {
            return;
        }

        Task.Run(() =>
        {
            lock (_gate)
            {
                // Asked again, now that the work runs: a read may have moved the notifications
                // to another device since Windows told of this one, and those are left alone.
                if (!IsAboutTheFollowedDevice(deviceId))
                {
                    return;
                }

                SubscribeRenderDevice();
            }

            StateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private bool IsAboutTheFollowedDevice(string? deviceId)
    {
        var followed = _followedId;
        return followed is null || string.Equals(deviceId, followed, StringComparison.OrdinalIgnoreCase);
    }

    private IReadOnlyList<AudioLevelDevice> LevelDevices() => _levelDevices?.Invoke() ?? [];

    /// <summary>
    /// The volume and mute of the devices chosen for Home Assistant that are there now, each under
    /// the id it was chosen by. Null when none is chosen.
    /// </summary>
    public IReadOnlyList<AudioDeviceLevel>? GetDeviceLevels()
    {
        var chosen = LevelDevices();
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            // A device that is no longer chosen is let go of.
            foreach (var id in _followedLevels.Keys.Where(id => AudioLevelDevices.Chosen(chosen, id) is null).ToList())
            {
                StopFollowingLevel(id);
            }

            if (chosen.Count == 0)
            {
                return null;
            }

            var levels = new List<AudioDeviceLevel>(chosen.Count);
            foreach (var device in chosen)
            {
                try
                {
                    if (FollowLevel(device) is { } open)
                    {
                        var volume = open.AudioEndpointVolume;
                        levels.Add(new AudioDeviceLevel(device.Id, (int)Math.Round(volume.MasterVolumeLevelScalar * 100, 0), volume.Mute));
                        _failedLevels.Remove(device.Id);
                    }
                }
                catch (Exception ex)
                {
                    // Gone in the middle of the read, mostly: it is looked for again at the next one.
                    StopFollowingLevel(device.Id);
                    if (_failedLevels.Add(device.Id))
                    {
                        _log.Debug($"Unable to read the volume of {device.Name}: {ex.Message}");
                    }
                }
            }

            return levels;
        }
    }

    /// <summary>Sets the volume of one of the devices chosen for Home Assistant. False when it is not one of them, or not there.</summary>
    public bool SetDeviceVolume(string id, int volume) =>
        ChangeLevel(id, device => device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(volume, 0, 100) / 100f);

    /// <summary>Mutes or unmutes one of the devices chosen for Home Assistant. False when it is not one of them, or not there.</summary>
    public bool SetDeviceMuted(string id, bool muted) =>
        ChangeLevel(id, device => device.AudioEndpointVolume.Mute = muted);

    private bool ChangeLevel(string id, Action<MMDevice> change)
    {
        if (AudioLevelDevices.Chosen(LevelDevices(), id) is not { } device)
        {
            return false;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            try
            {
                if (FollowLevel(device) is not { } open)
                {
                    return false;
                }

                change(open);
                return true;
            }
            catch (Exception ex)
            {
                StopFollowingLevel(device.Id);
                _log.Warning($"Unable to set the volume of {device.Name}: {ex.Message}");
                return false;
            }
        }
    }

    // Caller holds _gate. The chosen device, open and telling of its changes, or null while it
    // is not there.
    private MMDevice? FollowLevel(AudioLevelDevice device)
    {
        if (_followedLevels.TryGetValue(device.Id, out var held))
        {
            if (held.State == DeviceState.Active)
            {
                return held;
            }

            StopFollowingLevel(device.Id);
        }

        // By its id alone: a device of the same name is another device, and was not chosen.
        var (_, open) = OutputById(_enumerator, device.Id, device.IsInput ? DataFlow.Capture : DataFlow.Render);
        if (open is null)
        {
            return null;
        }

        try
        {
            VolumeNotificationsOf(open).OnVolumeNotification += OnVolumeNotification;
        }
        catch
        {
            open.Dispose();
            throw;
        }

        _followedLevels[device.Id] = open;
        return open;
    }

    // Caller holds _gate.
    private void StopFollowingLevel(string id)
    {
        if (!_followedLevels.Remove(id, out var held))
        {
            return;
        }

        try
        {
            held.AudioEndpointVolume.OnVolumeNotification -= OnVolumeNotification;
        }
        catch
        {
            // The device may already be gone.
        }

        try { held.Dispose(); } catch { }
    }

    /// <summary>The outputs or the microphones that are there now, for the settings window. With a list of its own: the window does not wait for a read.</summary>
    public static IReadOnlyList<AudioEndpoint> ListEndpoints(bool inputs)
    {
        using var enumerator = new MMDeviceEnumerator();
        var endpoints = new List<AudioEndpoint>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(inputs ? DataFlow.Capture : DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                if (TryGetFriendlyName(device) is { Length: > 0 } name)
                {
                    endpoints.Add(new AudioEndpoint(device.ID, name));
                }
            }
        }

        return endpoints;
    }

    // Caller must hold _gate. Uses the shared enumerator instead of creating a new
    // COM enumerator on every call, reducing COM churn during device changes.
    private MMDevice GetDefaultDevice(DataFlow dataFlow)
    {
        return _enumerator.GetDefaultAudioEndpoint(dataFlow, Role.Multimedia);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            UnsubscribeRenderDevice();
            foreach (var id in _followedLevels.Keys.ToList())
            {
                StopFollowingLevel(id);
            }

            try { _notifications?.Dispose(); } catch { }
            try { _enumerator.Dispose(); } catch { }
        }
    }

}

// Windows has no documented call for choosing the default audio device; this is the
// interface its own Sound settings use, the same one every audio switcher relies on.
// Only SetDefaultEndpoint is called; the other slots keep the vtable order.
[ComImport]
[Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
internal class PolicyConfigClient
{
}

[ComImport]
[Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IPolicyConfig
{
    [PreserveSig] int GetMixFormat();
    [PreserveSig] int GetDeviceFormat();
    [PreserveSig] int ResetDeviceFormat();
    [PreserveSig] int SetDeviceFormat();
    [PreserveSig] int GetProcessingPeriod();
    [PreserveSig] int SetProcessingPeriod();
    [PreserveSig] int GetShareMode();
    [PreserveSig] int SetShareMode();
    [PreserveSig] int GetPropertyValue();
    [PreserveSig] int SetPropertyValue();
    [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, Role role);
    [PreserveSig] int SetEndpointVisibility();
}
