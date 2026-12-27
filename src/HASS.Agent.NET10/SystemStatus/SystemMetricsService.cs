using System.Collections;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using Microsoft.Win32;
using System.Windows.Forms;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Media;
using HASS.Agent.Companion.Runtime;
using HASS.Agent.Companion.SystemCommands;

namespace HASS.Agent.Companion.SystemStatus;

internal sealed class SystemMetricsService : IDisposable
{
    private static readonly TimeSpan WindowsUpdatePendingCacheDuration = TimeSpan.FromMinutes(30);

    private const uint EsSystemRequired = 0x00000001;
    private const uint EsDisplayRequired = 0x00000002;
    private const uint EsAwayModeRequired = 0x00000040;
    private const int PowerInformationSystemExecutionState = 16;
    private const int PowerRequestsTimeoutMs = 5000;
    private const int MaxPowerRequests = 20;
    private const string CapabilityConsentStorePath = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
    private const string CapabilityNonPackagedKey = "NonPackaged";
    private const int MaxCapabilityApps = 10;

    // A desktop resuming from sleep or hibernate logs Power-Troubleshooter 1; a Modern Standby
    // machine never really sleeps, and logs Kernel-Power 507 each time it leaves standby.
    private const string WakeEventQuery =
        "*[System[(Provider[@Name='Microsoft-Windows-Power-Troubleshooter'] and EventID=1) or " +
        "(Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=507)]]";
    private const int ModernStandbyExitEventId = 507;

    // The counters behind Task Manager's GPU page. They come from the Windows graphics
    // stack (WDDM), so they are the same on Intel, AMD and NVIDIA.
    private const string GpuEngineCategoryName = "GPU Engine";
    private const string GpuEngineUtilizationCounter = "Utilization Percentage";
    private const string GpuAdapterMemoryCategoryName = "GPU Adapter Memory";
    private const string GpuNeuralEngineType = "neural";
    private const int GpuFirstSampleDelayMs = 250;
    private const long GpuAdapterRefreshMs = 5 * 60 * 1000;
    private static readonly Regex GpuEngineInstancePattern = new(
        @"luid_(0x[0-9a-f]+_0x[0-9a-f]+)_phys_\d+_eng_\d+_engtype_(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex GpuMemoryInstancePattern = new(
        @"^luid_(0x[0-9a-f]+_0x[0-9a-f]+)_phys_\d+$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly JsonSerializerOptions AttributeJsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _cpuLock = new();
    private readonly FileLog _log;
    private readonly AudioEndpointService? _audioEndpointService;
    private readonly MonitorPowerStateService? _monitorPowerStateService;
    private readonly CameraActivityMonitor? _cameraActivityMonitor;
    private readonly bool _includeInteractiveMetrics;
    private ulong? _lastIdleTime;
    private ulong? _lastKernelTime;
    private ulong? _lastUserTime;
    private long _windowsUpdateCheckedAtTicks;
    private int _windowsUpdateCheckRunning;
    // -1 until the first search has finished, then 0 / 1.
    private volatile int _windowsUpdatePendingState = -1;
    private SystemMetricsMessage? _lastMessage;
    private long _memoryTotalMb;
    private double _driveTotalGb;
    private string _driveLetter = string.Empty;
    private IReadOnlyList<DriveHealthInfo>? _lastDrives;
    private IReadOnlyList<DriveSpaceInfo>? _lastDriveSpace;
    private PrintQueueSnapshot? _lastPrintQueues;
    private bool _printQueuesAsked;

    /// <summary>What reads the print queues; the tests put one of their own here.</summary>
    internal Func<PrintQueueSnapshot> PrintQueueReader { get; init; } = PrintQueues.Read;
    private Dictionary<string, IReadOnlyDictionary<string, object?>>? _lastShownAttributes;

    // How many items each list attribute had the last time it was read (gpu_usage.adapters: 2),
    // for the attribute list in the settings window to offer every item, not just [0].
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> ListCounts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The item count of a list attribute by its path, or null when it has not been read yet.</summary>
    public static int? ListCount(string listPath) => ListCounts.TryGetValue(listPath, out var count) ? count : null;
    private IReadOnlyList<NetworkAddressInfo> _lastNetworkAddresses = [];
    private IReadOnlyList<DisplayInfo> _lastDisplays = [];
    private IReadOnlyList<EventLogErrorInfo> _lastRecentErrors = [];
    private ShutdownInfo _lastShutdown = new(string.Empty, string.Empty, null, 0, string.Empty);
    private volatile WakeInfo _lastWake = WakeInfo.None;
    private EventLogWatcher? _wakeWatcher;
    private bool _wakeInitialized;
    private PerformanceCounterCategory? _gpuEngineCategory;
    private InstanceDataCollection? _lastGpuEngineSamples;
    private IReadOnlyList<GpuAdapterIdentity>? _gpuAdapterIdentities;
    private long _gpuAdaptersReadAtTicks;
    private GpuInfo? _lastGpu;
    private uint? _lastExecutionState;
    private IReadOnlyList<PowerRequestInfo> _lastPowerRequests = [];
    private IReadOnlyList<string>? _lastCameraApps;
    private IReadOnlyList<string>? _lastMicrophoneApps;
    private int? _lastDisplayBrightness;
    private IReadOnlyList<string>? _audioOutputDevices;
    private IReadOnlyList<Media.AudioDeviceLevel>? _audioDeviceLevels;
    private IReadOnlyList<AudioEndpointService.AudioSessionInfo>? _audioSessions;
    private string? _audioInputDevice;
    private IReadOnlyList<string>? _audioInputDevices;
    private bool? _displayBrightnessSupported;

    public SystemMetricsService(
        FileLog log,
        MonitorPowerStateService? monitorPowerStateService,
        AudioEndpointService? audioEndpointService = null,
        bool includeInteractiveMetrics = true)
    {
        // The audio service is owned by the caller (it pushes change events), so
        // it is injected rather than created/disposed here.
        _log = log;
        _audioEndpointService = audioEndpointService;
        _monitorPowerStateService = monitorPowerStateService;
        _includeInteractiveMetrics = includeInteractiveMetrics;

        // Starts on the first read of the Camera in use sensor, not here.
        _cameraActivityMonitor = includeInteractiveMetrics ? new CameraActivityMonitor(log) : null;
    }

    public SystemMetricsMessage Read(
        IReadOnlyList<CustomSensorDefinition>? customSensors = null,
        bool serviceRole = false,
        IReadOnlySet<SensorPollingProfile>? dueProfiles = null,
        IReadOnlyList<BuiltInSensorSetting>? builtInSensors = null,
        bool pushOnly = false)
    {
        // The reads that cost something (a process start, performance counters, an event log
        // subscription) are skipped for a sensor nobody uses: not enabled for this role, and
        // not the source of a custom attribute sensor. Without settings everything is read.
        bool Wanted(string key) =>
            builtInSensors is null ||
            builtInSensors.Any(sensor =>
                string.Equals(sensor.Key, key, StringComparison.OrdinalIgnoreCase) &&
                (serviceRole ? sensor.Service : sensor.TrayApp)) ||
            (customSensors?.Any(sensor =>
                sensor.Enabled &&
                sensor.IsBuiltInAttribute &&
                (serviceRole ? sensor.Service : sensor.TrayApp) &&
                ReadsFrom(sensor, key)) ?? false);

        // The sensor itself (active_window) or one of its attributes (gpu_usage.adapters[0].usage).
        static bool ReadsFrom(CustomSensorDefinition sensor, string key) =>
            string.Equals(sensor.Parameter, key, StringComparison.OrdinalIgnoreCase) ||
            sensor.Parameter.StartsWith($"{key}.", StringComparison.OrdinalIgnoreCase);

        var profiles = dueProfiles ?? SensorPollingProfiles.All;
        var previous = _lastMessage;
        if (previous is null)
        {
            profiles = SensorPollingProfiles.All;
        }

        // The normal cycle proper; a push read is not one, whatever profiles it carries.
        var updateNormal = !pushOnly && profiles.Contains(SensorPollingProfile.Normal);
        var updateStartup = profiles.Contains(SensorPollingProfile.Startup);

        // A sensor is read when it is wanted and its profile is due: the catalog's profile, or
        // the one the user moved it to. A read that serves several sensors runs for the
        // earliest of the wanted ones. The first read takes everything, so that every field
        // has a value to carry forward.
        bool Due(params string[] keys) =>
            previous is null ||
            keys.Any(key =>
                Pushable(key) &&
                ((Wanted(key) && profiles.Contains(BuiltInSensorCatalog.EffectiveProfile(key, builtInSensors))) ||
                 CustomSensorDue(key)));

        // A read for a push event (a volume change, a lock) refreshes the push-driven sensors
        // only: the clock-driven ones keep their own pace, so an evening of media playing does
        // not turn the uptime or the GPU into fast sensors.
        bool Pushable(string key) => !pushOnly || BuiltInSensorCatalog.Find(key) is { PushDriven: true };

        // What Home Assistant is shown follows the built-in sensor's own profile: a custom
        // sensor on a faster profile refreshes the shared source, the built-in sensor still
        // publishes its value and attributes at its own pace (the first read shows everything).
        // A push-driven sensor is always shown: it reports on change, and its profile (the
        // last wake reason's is "startup") is only a safety net, never a gate.
        bool Shown(string key) =>
            previous is null ||
            BuiltInSensorCatalog.Find(key) is { PushDriven: true } ||
            (!pushOnly && profiles.Contains(BuiltInSensorCatalog.EffectiveProfile(key, builtInSensors)));

        // A custom sensor built on one of the sensor's attributes refreshes the source on its
        // own profile too: GPU usage on hourly with an adapter's load wanted every minute.
        bool CustomSensorDue(string key) =>
            customSensors?.Any(sensor =>
                sensor.Enabled &&
                sensor.IsBuiltInAttribute &&
                (serviceRole ? sensor.Service : sensor.TrayApp) &&
                ReadsFrom(sensor, key) &&
                profiles.Contains(SensorPollingProfiles.FromKey(sensor.PollingProfile, SensorPollingProfile.Normal))) ?? false;
        var activeWindowDue = Due("active_window", "active_process", "foreground_app_title") && _includeInteractiveMetrics;
        var sessionLockedDue = Due("session_locked", "user_present") && _includeInteractiveMetrics;

        var memory = Due("memory_usage", "memory_available") ? Safe(ReadMemoryCounted, (UsagePercent: previous?.MemoryUsage ?? 0, AvailableMb: previous?.MemoryAvailableMb ?? 0, TotalMb: _memoryTotalMb)) : (UsagePercent: previous!.MemoryUsage, AvailableMb: previous.MemoryAvailableMb, TotalMb: _memoryTotalMb);
        _memoryTotalMb = memory.TotalMb;
        var activeWindow = activeWindowDue ? Safe(ReadActiveWindow, (Title: previous?.ActiveWindow ?? string.Empty, ProcessName: previous?.ActiveProcess ?? string.Empty)) : (Title: previous?.ActiveWindow ?? string.Empty, ProcessName: previous?.ActiveProcess ?? string.Empty);
        var sessionLocked = sessionLockedDue ? Safe(ReadSessionLocked, previous?.SessionLocked) : previous?.SessionLocked;

        var drive = Due("system_drive_free_percent", "system_drive") ? Safe(ReadSystemDrive, (FreePercent: previous?.SystemDriveFreePercent ?? 0, FreeGb: previous?.SystemDriveFreeGb ?? 0, TotalGb: _driveTotalGb, Drive: _driveLetter)) : (FreePercent: previous!.SystemDriveFreePercent, FreeGb: previous.SystemDriveFreeGb, TotalGb: _driveTotalGb, Drive: _driveLetter);
        _driveTotalGb = drive.TotalGb;
        _driveLetter = drive.Drive;

        // Drive health comes from Windows' storage provider, which only an administrator may
        // ask: the service reads it, the tray app leaves the sensor out.
        if (!serviceRole || !Wanted("drive_health"))
        {
            _lastDrives = null;
        }
        else if (Due("drive_health") || _lastDrives is null)
        {
            _lastDrives = Safe(() => DriveHealth.Read(_log), _lastDrives ?? []);
        }

        // The space on every drive with a letter; anyone may ask, so both roles read it.
        if (!Wanted("drive_space"))
        {
            _lastDriveSpace = null;
        }
        else if (Due("drive_space") || _lastDriveSpace is null)
        {
            _lastDriveSpace = Safe(DriveSpace.Read, _lastDriveSpace ?? []);
        }

        // The print queues; anyone may ask the spooler, so both roles read them. A read that
        // fails keeps what the last one found, and before any has worked there is no value.
        // The sensor is read once when it becomes wanted, and from then on at its own pace
        // only, whether that read worked or not: one that fails slowly must not be tried again
        // with every fast cycle and every push.
        if (!Wanted("print_jobs"))
        {
            _lastPrintQueues = null;
            _printQueuesAsked = false;
        }
        else if (Due("print_jobs") || !_printQueuesAsked)
        {
            _printQueuesAsked = true;
            _lastPrintQueues = Safe<PrintQueueSnapshot?>(() => PrintQueueReader(), _lastPrintQueues);
        }
        var power = Due("battery_level", "power_status", "battery_time_remaining") ? Safe(ReadPowerStatus, (BatteryLevel: previous?.BatteryLevel, Status: previous?.PowerStatus ?? "unknown", TimeRemainingSeconds: previous?.BatteryTimeRemaining)) : (BatteryLevel: previous!.BatteryLevel, Status: previous.PowerStatus, TimeRemainingSeconds: previous.BatteryTimeRemaining);
        var session = Due("session_state", "logged_in_user", "user_present") ? Safe(ReadSessionStatus, (State: previous?.SessionState ?? "none", User: previous?.LoggedInUser ?? string.Empty)) : (State: previous!.SessionState, User: previous.LoggedInUser);
        var wifi = Due("wifi_ssid", "wifi_signal") ? Safe(ReadWifiStatus, (Ssid: previous?.WifiSsid ?? string.Empty, Signal: previous?.WifiSignal)) : (Ssid: previous!.WifiSsid, Signal: previous.WifiSignal);
        var sessions = Due("logged_in_users", "rdp_sessions") ? Safe(ReadSessionCounts, (LoggedInUsers: previous?.LoggedInUsers ?? 0, RdpSessions: previous?.RdpSessions ?? 0)) : (LoggedInUsers: previous!.LoggedInUsers, RdpSessions: previous.RdpSessions);

        if (Due("network_address"))
        {
            _lastNetworkAddresses = Safe(ReadNetworkAddresses, _lastNetworkAddresses);
        }

        if (Due("active_display"))
        {
            _lastDisplays = _includeInteractiveMetrics ? Safe(ReadDisplaysSafe, _lastDisplays) : [];
        }

        // Service only. Who holds a power request is visible to administrators alone
        // (powercfg /requests refuses otherwise), so the list needs the SYSTEM service.
        // And both roles publish to one state topic, where Home Assistant replaces a
        // sensor's attributes wholesale: a tray app without the list would blank out
        // the service's on every cycle. Leaving the sensor out of its payload is what
        // makes Home Assistant skip it.
        if (!serviceRole || !Wanted("sleep_blocked"))
        {
            _lastExecutionState = null;
            _lastPowerRequests = [];
        }
        else if (Due("sleep_blocked") || updateNormal)
        {
            var previousExecutionState = _lastExecutionState;
            _lastExecutionState = Safe(ReadSystemExecutionState, _lastExecutionState);

            // The flags are one cheap call, so they follow the Fast cycle. The holders need a
            // powercfg process: listed only while something is held, at once when the flags
            // change, and otherwise refreshed on the Normal cycle (a video handing over from
            // one browser to another keeps the same flags).
            if (_lastExecutionState is not > 0)
            {
                _lastPowerRequests = [];
            }
            else if (updateNormal || _lastExecutionState != previousExecutionState || CustomSensorDue("sleep_blocked"))
            {
                _lastPowerRequests = Safe(ReadPowerRequests, _lastPowerRequests);
            }
        }

        // Tray app only: the privacy record the older source reads lives in the signed-in
        // user's hive, and the service's HKCU is SYSTEM's. Null (never read) keeps both
        // sensors out of the payload.
        if (_includeInteractiveMetrics)
        {
            // Each on its own profile: the two are separate reads.
            _lastCameraApps = !Wanted("camera_in_use") ? null : Due("camera_in_use") ? Safe(ReadCameraUsers, _lastCameraApps) : _lastCameraApps;
            _lastMicrophoneApps = !Wanted("microphone_in_use") ? null : Due("microphone_in_use") ? Safe(ReadMicrophoneUsers, _lastMicrophoneApps) : _lastMicrophoneApps;
        }

        // The device lists behind the integration's audio selects; only for a sensor that is on.
        if (_includeInteractiveMetrics)
        {
            // The devices chosen for Home Assistant are no sensor with a profile: they are read
            // every time, a push included, since a change of their volume is what pushes.
            _audioDeviceLevels = Safe(() => _audioEndpointService?.GetDeviceLevels(), _audioDeviceLevels);

            // Three separate reads, each on its own sensor's profile.
            _audioSessions = !Wanted("audio_sessions") ? null : Due("audio_sessions") ? Safe(() => _audioEndpointService?.GetSessions(), _audioSessions) : _audioSessions;
            _audioOutputDevices = !Wanted("audio_output_device") ? null : Due("audio_output_device") ? Safe(() => _audioEndpointService?.GetOutputDeviceNames(), _audioOutputDevices) : _audioOutputDevices;
            if (!Wanted("audio_input_device"))
            {
                _audioInputDevice = null;
                _audioInputDevices = null;
            }
            else if (Due("audio_input_device"))
            {
                _audioInputDevice = Safe<string?>(() => LimitState(_audioEndpointService?.GetInputDeviceName() ?? string.Empty), _audioInputDevice);
                _audioInputDevices = Safe(() => _audioEndpointService?.GetInputDeviceNames(), _audioInputDevices);
            }
        }

        // Tray app only: the service has no desktop and sees no monitors. With no display
        // that can be adjusted there is no value, and "supported" says so: the integration
        // then offers the display as a plain on/off light.
        if (Due("display_brightness") && _includeInteractiveMetrics)
        {
            var wanted = Wanted("display_brightness");
            _lastDisplayBrightness = wanted ? Safe(DisplayBrightness.Get, _lastDisplayBrightness) : null;
            _displayBrightnessSupported = wanted ? _lastDisplayBrightness is not null : null;
        }

        if (!Wanted("gpu_usage"))
        {
            _lastGpu = null;
            _lastGpuEngineSamples = null;
        }
        else if (Due("gpu_usage"))
        {
            _lastGpu = Safe(ReadGpu, _lastGpu);
        }

        if (!Wanted("windows_update_pending"))
        {
            // Forget the last search too, so switching the sensor back on asks again at once.
            _windowsUpdatePendingState = -1;
            Interlocked.Exchange(ref _windowsUpdateCheckedAtTicks, 0);
        }
        else if (Due("windows_update_pending") || _windowsUpdatePendingState < 0)
        {
            // Unknown also means "switched on while running": that must not wait for the
            // next hourly cycle.
            RefreshWindowsUpdatePending();
        }

        if (Due("event_log_errors_recent"))
        {
            _lastRecentErrors = Safe(() => ReadRecentEventLogErrors(TimeSpan.FromHours(1)), _lastRecentErrors);
        }

        if (updateStartup)
        {
            _lastShutdown = Safe(ReadLastShutdownInfo, _lastShutdown);
        }

        // Not tied to the Startup cycle: the sensor can be switched on while the agent runs,
        // long after that cycle has passed. It is read once when it is first wanted; from then
        // on the event log itself reports every wake (the agent keeps running across a sleep,
        // so a single read would go stale).
        if (!Wanted("last_wake_reason"))
        {
            StopWakeWatcher();
        }
        else if (!_wakeInitialized)
        {
            // Once, even if the subscription could not start: retrying (and logging why) on
            // every cycle would help nobody.
            _wakeInitialized = true;
            _lastWake = Safe(ReadLastWakeInfo, _lastWake);
            StartWakeWatcher();
        }

        // Null for a role that does not report the sensor: both roles publish to one state
        // topic, and an empty value from one would blank out what the other reports.
        var lastWake = Wanted("last_wake_reason") ? _lastWake : null;
        var attributes = BuildAttributes(_lastNetworkAddresses, _lastDisplays, _lastRecentErrors, _lastShutdown,
            lastWake, _lastExecutionState, _lastPowerRequests, _lastCameraApps, _lastMicrophoneApps, _lastGpu, _audioSessions,
            memory, drive, _lastDrives, _lastDriveSpace, _lastPrintQueues);
        var shownAttributes = new Dictionary<string, IReadOnlyDictionary<string, object?>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, values) in attributes)
        {
            shownAttributes[key] = Shown(key) || _lastShownAttributes is null || !_lastShownAttributes.TryGetValue(key, out var kept) ? values : kept;
        }
        _lastShownAttributes = shownAttributes;

        var message = new SystemMetricsMessage(
            CpuUsage: Shown("cpu_usage") ? (Due("cpu_usage") ? Safe(ReadCpuUsage, previous?.CpuUsage ?? 0) : previous!.CpuUsage) : previous!.CpuUsage,
            MemoryUsage: Shown("memory_usage") ? (memory.UsagePercent) : previous!.MemoryUsage,
            MemoryAvailableMb: Shown("memory_available") ? (memory.AvailableMb) : previous!.MemoryAvailableMb,
            SystemDriveFreePercent: Shown("system_drive_free_percent") ? (drive.FreePercent) : previous!.SystemDriveFreePercent,
            SystemDriveFreeGb: Shown("system_drive") ? (drive.FreeGb) : previous!.SystemDriveFreeGb,
            UptimeSeconds: Shown("uptime_seconds") ? (Due("uptime_seconds") ? Math.Max(0, Environment.TickCount64 / 1000) : previous!.UptimeSeconds) : previous!.UptimeSeconds,
            // Null, not empty: a role that cannot measure these (the service runs without
            // interactive metrics) must leave them out of the payload entirely. The
            // serializer drops nulls and Home Assistant ignores absent fields, so the
            // service no longer overwrites the tray app's values with blanks.
            ActiveWindow: Shown("active_window") ? (activeWindowDue ? LimitState(activeWindow.Title) : previous?.ActiveWindow) : previous!.ActiveWindow,
            ActiveProcess: Shown("active_process") ? (activeWindowDue ? LimitState(activeWindow.ProcessName) : previous?.ActiveProcess) : previous!.ActiveProcess,
            ForegroundAppTitle: Shown("foreground_app_title") ? (activeWindowDue ? BuildForegroundAppTitle(activeWindow) : previous?.ForegroundAppTitle) : previous!.ForegroundAppTitle,
            Volume: Shown("volume") ? (Due("volume") ? Safe(() => _audioEndpointService?.GetVolume(), previous?.Volume) : previous!.Volume) : previous!.Volume,
            Muted: Shown("muted") ? (Due("muted") ? Safe(() => _audioEndpointService?.GetMuted(), previous?.Muted) : previous!.Muted) : previous!.Muted,
            AudioOutputDevice: Shown("audio_output_device") ? (Due("audio_output_device") && _includeInteractiveMetrics ? Safe<string?>(() => LimitState(_audioEndpointService?.GetOutputDeviceName() ?? string.Empty), previous?.AudioOutputDevice) : previous?.AudioOutputDevice) : previous!.AudioOutputDevice,
            MicrophoneMuted: Shown("microphone_muted") ? (Due("microphone_muted") && _includeInteractiveMetrics ? Safe(() => _audioEndpointService?.GetMicrophoneMuted(), previous?.MicrophoneMuted) : previous?.MicrophoneMuted) : previous!.MicrophoneMuted,
            BatteryLevel: Shown("battery_level") ? (power.BatteryLevel) : previous!.BatteryLevel,
            PowerStatus: Shown("power_status") ? (power.Status) : previous!.PowerStatus,
            BatteryTimeRemaining: Shown("battery_time_remaining") ? (power.TimeRemainingSeconds) : previous!.BatteryTimeRemaining,
            MonitorPowerState: Shown("monitor_power_state") ? (Due("monitor_power_state") ? Safe(() => _monitorPowerStateService?.State, previous?.MonitorPowerState) : previous!.MonitorPowerState) : previous!.MonitorPowerState,
            ActiveDisplay: Shown("active_display") ? (Due("active_display") && _includeInteractiveMetrics ? Safe<string?>(() => FormatDisplayState(_lastDisplays), previous?.ActiveDisplay) : previous?.ActiveDisplay) : previous!.ActiveDisplay,
            NetworkAddress: Shown("network_address") ? (Due("network_address") ? _lastNetworkAddresses.FirstOrDefault()?.Address ?? string.Empty : previous!.NetworkAddress) : previous!.NetworkAddress,
            VpnConnected: Shown("vpn_connected") ? (Due("vpn_connected") ? Safe(ReadVpnConnected, previous?.VpnConnected ?? false) : previous!.VpnConnected) : previous!.VpnConnected,
            WifiSsid: Shown("wifi_ssid") ? (wifi.Ssid) : previous!.WifiSsid,
            WifiSignal: Shown("wifi_signal") ? (wifi.Signal) : previous!.WifiSignal,
            IdleTimeSeconds: Shown("idle_time_seconds") ? (Due("idle_time_seconds") && _includeInteractiveMetrics ? Safe(ReadIdleTimeSeconds, previous?.IdleTimeSeconds) : previous?.IdleTimeSeconds) : previous!.IdleTimeSeconds,
            SessionLocked: Shown("session_locked") ? (sessionLocked) : previous!.SessionLocked,
            UserPresent: Shown("user_present") ? (sessionLockedDue ? session.State == "active" && sessionLocked is false && !string.IsNullOrWhiteSpace(session.User) : previous?.UserPresent) : previous!.UserPresent,
            ClipboardTextAvailable: Shown("clipboard_text_available") ? (Due("clipboard_text_available") && _includeInteractiveMetrics ? Safe(ReadClipboardTextAvailable, previous?.ClipboardTextAvailable) : previous?.ClipboardTextAvailable) : previous!.ClipboardTextAvailable,
            CameraInUse: Shown("camera_in_use") ? (_lastCameraApps is { } cameraApps ? cameraApps.Count > 0 : null) : previous!.CameraInUse,
            MicrophoneInUse: Shown("microphone_in_use") ? (_lastMicrophoneApps is { } microphoneApps ? microphoneApps.Count > 0 : null) : previous!.MicrophoneInUse,
            AudioSessions: Shown("audio_sessions") ? (_audioSessions is { } audioSessions ? audioSessions.Count(session => session.Active) : null) : previous!.AudioSessions,
            AudioOutputDevices: Shown("audio_output_device") ? (_audioOutputDevices) : previous!.AudioOutputDevices,
            AudioInputDevice: Shown("audio_input_device") ? (_audioInputDevice) : previous!.AudioInputDevice,
            AudioInputDevices: Shown("audio_input_device") ? (_audioInputDevices) : previous!.AudioInputDevices,
            DisplayBrightness: Shown("display_brightness") ? (_lastDisplayBrightness) : previous!.DisplayBrightness,
            DisplayBrightnessSupported: Shown("display_brightness") ? (_displayBrightnessSupported) : previous!.DisplayBrightnessSupported,
            GpuUsage: Shown("gpu_usage") ? (_lastGpu?.Usage) : previous!.GpuUsage,
            // Windows' verdict on the drives, the worst of them; the temperatures are attributes.
            DriveHealth: Shown("drive_health") ? (_lastDrives is null ? null : DriveHealth.WorstHealth(_lastDrives)) : previous!.DriveHealth,
            // How full the system drive is; every drive's figures are attributes.
            DriveSpace: Shown("drive_space") ? (_lastDriveSpace is null ? null : SystemStatus.DriveSpace.SystemPercent(_lastDriveSpace, SystemStatus.DriveSpace.SystemLetter())) : previous!.DriveSpace,
            PrintJobs: Shown("print_jobs") ? _lastPrintQueues?.JobCount : previous!.PrintJobs,
            SessionState: Shown("session_state") ? (session.State) : previous!.SessionState,
            LoggedInUser: Shown("logged_in_user") ? (session.User) : previous!.LoggedInUser,
            LoggedInUsers: Shown("logged_in_users") ? (sessions.LoggedInUsers) : previous!.LoggedInUsers,
            RdpSessions: Shown("rdp_sessions") ? (sessions.RdpSessions) : previous!.RdpSessions,
            PendingReboot: Shown("pending_reboot") ? (Due("pending_reboot") ? Safe(ReadPendingReboot, previous?.PendingReboot ?? false) : previous!.PendingReboot) : previous!.PendingReboot,
            // A display request counts too: a browser playing video raises only that one on
            // many machines (whether audio adds a system request depends on the audio driver),
            // and the machine still does not go to sleep while it is held.
            SleepBlocked: Shown("sleep_blocked") ? (_lastExecutionState is { } executionState ? (executionState & (EsSystemRequired | EsDisplayRequired | EsAwayModeRequired)) != 0 : null) : previous!.SleepBlocked,
            WindowsUpdatePending: Shown("windows_update_pending") ? (_windowsUpdatePendingState switch { 0 => false, 1 => true, _ => null }) : previous!.WindowsUpdatePending,
            BluetoothEnabled: Shown("bluetooth_enabled") ? (Due("bluetooth_enabled") ? Safe(ReadBluetoothEnabled, previous?.BluetoothEnabled ?? false) : previous!.BluetoothEnabled) : previous!.BluetoothEnabled,
            EventLogErrorsRecent: Shown("event_log_errors_recent") ? (_lastRecentErrors.Count) : previous!.EventLogErrorsRecent,
            LastShutdownReason: Shown("last_shutdown_reason") ? (_lastShutdown.Summary) : previous!.LastShutdownReason,
            LastWakeReason: Shown("last_wake_reason") ? (lastWake?.Summary) : previous!.LastWakeReason,
            BootTime: Shown("boot_time") ? (updateStartup ? Safe(ReadBootTime, previous?.BootTime ?? ReadBootTimeFromTicks()) : previous!.BootTime) : previous!.BootTime,
            CustomSensors: Safe(() => ReadCustomSensors(customSensors ?? [], serviceRole, attributes, profiles, previous?.CustomSensors ?? [], pushOnly), previous?.CustomSensors ?? []),
            Attributes: shownAttributes,
            UpdatedAt: DateTimeOffset.UtcNow)
        {
            AudioDeviceLevels = _includeInteractiveMetrics ? _audioDeviceLevels : null
        };

        _lastMessage = message;
        return message;
    }

    public void Dispose()
    {
        StopWakeWatcher();
        _cameraActivityMonitor?.Dispose();
    }

    private void StopWakeWatcher()
    {
        _wakeWatcher?.Dispose();
        _wakeWatcher = null;
        _wakeInitialized = false;
    }

    // Isolates a single metric read: on failure it logs which read threw (and the full
    // exception, so the real method shows even when the Release build inlines the caller)
    // and returns a fallback, so one bad read can't take the whole sensor cycle offline.
    private T Safe<T>(Func<T> read, T fallback, [CallerArgumentExpression(nameof(read))] string name = "")
    {
        try
        {
            return read();
        }
        catch (Exception ex)
        {
            _log.Warning($"Metric read failed [{name}]: {ex}");
            return fallback;
        }
    }

    private double ReadCpuUsage()
    {
        lock (_cpuLock)
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
            {
                return 0;
            }

            var idleTime = idle.ToUInt64();
            var kernelTime = kernel.ToUInt64();
            var userTime = user.ToUInt64();

            if (_lastIdleTime is null || _lastKernelTime is null || _lastUserTime is null)
            {
                _lastIdleTime = idleTime;
                _lastKernelTime = kernelTime;
                _lastUserTime = userTime;
                return 0;
            }

            var idleDelta = idleTime - _lastIdleTime.Value;
            var kernelDelta = kernelTime - _lastKernelTime.Value;
            var userDelta = userTime - _lastUserTime.Value;
            var totalDelta = kernelDelta + userDelta;

            _lastIdleTime = idleTime;
            _lastKernelTime = kernelTime;
            _lastUserTime = userTime;

            if (totalDelta == 0)
            {
                return 0;
            }

            var usage = (totalDelta - idleDelta) * 100d / totalDelta;
            return Math.Round(Math.Clamp(usage, 0, 100), 1);
        }
    }

    /// <summary>How many times the memory was read; a seam for the tests of the read scheduling.</summary>
    internal int MemoryReads { get; private set; }

    private (double UsagePercent, long AvailableMb, long TotalMb) ReadMemoryCounted()
    {
        MemoryReads++;
        return ReadMemory();
    }

    private static (double UsagePercent, long AvailableMb, long TotalMb) ReadMemory()
    {
        var status = new MemoryStatusEx
        {
            Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
        };

        if (!GlobalMemoryStatusEx(ref status))
        {
            return (0, 0, 0);
        }

        return (
            Math.Round((double)status.MemoryLoad, 1),
            Convert.ToInt64(status.AvailablePhysical / 1024 / 1024),
            Convert.ToInt64(status.TotalPhysical / 1024 / 1024));
    }

    private static (double FreePercent, double FreeGb, double TotalGb, string Drive) ReadSystemDrive()
    {
        var root = Path.GetPathRoot(Environment.SystemDirectory);
        if (string.IsNullOrWhiteSpace(root))
        {
            return (0, 0, 0, string.Empty);
        }

        var letter = root.TrimEnd('\\');
        try
        {
            var drive = new DriveInfo(root);
            if (!drive.IsReady || drive.TotalSize <= 0)
            {
                return (0, 0, 0, letter);
            }

            return (
                Math.Round(drive.AvailableFreeSpace * 100d / drive.TotalSize, 1),
                Gb(drive.AvailableFreeSpace),
                Gb(drive.TotalSize),
                letter);
        }
        catch
        {
            return (0, 0, 0, letter);
        }
    }

    private static double Gb(long bytes) => Math.Round(bytes / 1024d / 1024d / 1024d, 1);

    /// <summary>Megabytes as gigabytes with one decimal, for the _gb attributes next to the _mb ones.</summary>
    internal static double? MbToGb(long? mb) => mb is null ? null : Math.Round(mb.Value / 1024d, 1);

    private static (string Title, string ProcessName) ReadActiveWindow()
    {
        var handle = GetForegroundWindow();
        if (handle == IntPtr.Zero)
        {
            return (string.Empty, string.Empty);
        }

        var titleBuilder = new StringBuilder(512);
        _ = GetWindowText(handle, titleBuilder, titleBuilder.Capacity);

        var processName = string.Empty;
        _ = GetWindowThreadProcessId(handle, out var processId);
        if (processId > 0)
        {
            try
            {
                using var process = Process.GetProcessById((int)processId);
                processName = process.ProcessName;
            }
            catch
            {
                processName = string.Empty;
            }
        }

        return (titleBuilder.ToString(), processName);
    }

    private static string BuildForegroundAppTitle((string Title, string ProcessName) activeWindow)
    {
        if (string.IsNullOrWhiteSpace(activeWindow.ProcessName))
        {
            return LimitState(activeWindow.Title);
        }

        if (string.IsNullOrWhiteSpace(activeWindow.Title))
        {
            return LimitState(activeWindow.ProcessName);
        }

        return LimitState($"{activeWindow.ProcessName} - {activeWindow.Title}");
    }

    private static (int? BatteryLevel, string Status, long? TimeRemainingSeconds) ReadPowerStatus()
    {
        var status = SystemInformation.PowerStatus;
        long? timeRemaining = status.BatteryLifeRemaining >= 0 ? status.BatteryLifeRemaining : null;
        if (status.BatteryChargeStatus.HasFlag(BatteryChargeStatus.NoSystemBattery))
        {
            return (null, "no_battery", null);
        }

        int? batteryLevel = status.BatteryLifePercent >= 0
            ? Convert.ToInt32(Math.Clamp(Math.Round(status.BatteryLifePercent * 100), 0, 100))
            : null;

        if (status.PowerLineStatus == PowerLineStatus.Online &&
            status.BatteryChargeStatus.HasFlag(BatteryChargeStatus.Charging))
        {
            return (batteryLevel, "charging", timeRemaining);
        }

        return status.PowerLineStatus switch
        {
            PowerLineStatus.Online => (batteryLevel, "plugged_in", timeRemaining),
            PowerLineStatus.Offline => (batteryLevel, "battery", timeRemaining),
            _ => (batteryLevel, "unknown", timeRemaining)
        };
    }

    // The LAN IP is the first address. Windows lists the adapters in no useful order, and a
    // virtual one (VirtualBox, Hyper-V, WSL, Docker, a VPN) often comes before the real one,
    // so the adapter Windows routes through comes first, then those with a gateway.
    private static IReadOnlyList<NetworkAddressInfo> ReadNetworkAddresses()
    {
        var result = new List<(NetworkAddressInfo Address, int InterfaceIndex, bool HasGateway)>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    // Any adapter property (status, GetIPProperties, …) can throw on an adapter
                    // that is mid-reinitialization after startup/resume; skip just that adapter
                    // instead of failing the whole read.
                    if (adapter.OperationalStatus != OperationalStatus.Up ||
                        adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    {
                        continue;
                    }

                    var properties = adapter.GetIPProperties();
                    var interfaceIndex = properties.GetIPv4Properties()?.Index ?? -1;
                    var hasGateway = properties.GatewayAddresses.Any(gateway =>
                        gateway.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !gateway.Address.Equals(IPAddress.Any));
                    foreach (var address in properties.UnicastAddresses)
                    {
                        if (address.Address.AddressFamily == AddressFamily.InterNetwork &&
                            !IPAddress.IsLoopback(address.Address) &&
                            !address.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            result.Add((new NetworkAddressInfo(
                                adapter.Name ?? string.Empty,
                                adapter.Description ?? string.Empty,
                                address.Address.ToString()), interfaceIndex, hasGateway));
                        }
                    }
                }
                catch
                {
                    // Ignore this adapter and keep going.
                }
            }
        }
        catch
        {
            // Enumerating interfaces failed entirely — return whatever was collected.
        }

        return OrderNetworkAddresses(result, ReadRoutedInterfaceIndex());
    }

    /// <summary>
    /// The adapter Windows routes through first, then adapters with a gateway, then the rest,
    /// each group in Windows' own order.
    /// </summary>
    internal static IReadOnlyList<NetworkAddressInfo> OrderNetworkAddresses(
        IReadOnlyList<(NetworkAddressInfo Address, int InterfaceIndex, bool HasGateway)> addresses,
        int? routedInterfaceIndex)
    {
        return addresses
            .Select((entry, order) => (entry, order))
            .OrderBy(item => item.entry.InterfaceIndex == routedInterfaceIndex ? 0 : item.entry.HasGateway ? 1 : 2)
            .ThenBy(item => item.order)
            .Select(item => item.entry.Address)
            .ToList();
    }

    // The interface Windows would send to a public address through (the default route);
    // only the routing table is asked, nothing is sent. Null without a route out.
    private static int? ReadRoutedInterfaceIndex()
    {
        var destination = BitConverter.ToUInt32(IPAddress.Parse("1.1.1.1").GetAddressBytes(), 0);
        return GetBestInterface(destination, out var index) == 0 ? (int)index : null;
    }

    /// <summary>
    /// Reads displays with a timeout. Screen.AllScreens can block while Windows
    /// reconfigures the display subsystem during a monitor power transition
    /// (dimmed/off) — exactly when a push update fires — so fall back to the last
    /// known displays instead of freezing the whole sensor loop.
    /// </summary>
    private IReadOnlyList<DisplayInfo> ReadDisplaysSafe()
    {
        try
        {
            var task = Task.Run(ReadDisplays);
            return task.Wait(TimeSpan.FromSeconds(2)) ? task.Result : _lastDisplays;
        }
        catch
        {
            return _lastDisplays;
        }
    }

    private static IReadOnlyList<DisplayInfo> ReadDisplays()
    {
        try
        {
            return Screen.AllScreens
                .Select(screen => new DisplayInfo(
                    screen.DeviceName,
                    screen.Primary,
                    screen.Bounds.Width,
                    screen.Bounds.Height,
                    screen.Bounds.X,
                    screen.Bounds.Y))
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string FormatDisplayState(IReadOnlyList<DisplayInfo> displays)
    {
        return LimitState(string.Join(
            ", ",
            displays.Select(display =>
                $"{(display.Primary ? "primary:" : string.Empty)}{display.Name} {display.Width}x{display.Height}")));
    }

    private static bool ReadVpnConnected()
    {
        string[] vpnHints = ["vpn", "wireguard", "tailscale", "zerotier", "tap", "tun", "openvpn", "nord", "proton", "surfshark"];
        NetworkInterface[] adapters;
        try
        {
            adapters = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return false;
        }

        foreach (var adapter in adapters)
        {
            try
            {
                // Right after startup/resume an adapter can be "Up" but still have a null
                // Name/Description while the network stack re-initializes. Guard each adapter
                // on its own so one flaky adapter doesn't hide a VPN on a later one.
                if (adapter.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                var name = adapter.Name ?? string.Empty;
                var description = adapter.Description ?? string.Empty;
                if (vpnHints.Any(hint => name.Contains(hint, StringComparison.OrdinalIgnoreCase)) ||
                    vpnHints.Any(hint => description.Contains(hint, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
            catch
            {
                // Skip this adapter and keep checking the rest.
            }
        }

        return false;
    }

    /// <summary>
    /// What a process wrote until it ended, or null when that took longer than the time given;
    /// it is ended then. Both pipes are read while it runs: one that fills up unread blocks the
    /// process. And its output is waited for no longer than the process: one it started and left
    /// behind can hold the pipes open long after it. That one is ended with it, also when the
    /// process itself is gone; one further down is out of reach, so the reads are given up too.
    /// </summary>
    internal static string? OutputOf(Process process, int timeoutMs) => OutputOf(process, timeoutMs, out _);

    /// <param name="reads">The reads of the two pipes, for the tests: none may outlast the call.</param>
    internal static string? OutputOf(Process process, int timeoutMs, out Task reads)
    {
        using var givenUp = new CancellationTokenSource();
        var started = Environment.TickCount64;
        var output = process.StandardOutput.ReadToEndAsync(givenUp.Token);
        var error = process.StandardError.ReadToEndAsync(givenUp.Token);
        reads = Task.WhenAll(output, error);
        try
        {
            if (process.WaitForExit(timeoutMs)
                && output.Wait((int)Math.Max(0, timeoutMs - (Environment.TickCount64 - started))))
            {
                return output.Result;
            }
        }
        finally
        {
            givenUp.Cancel();
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // It may already be ending, or be gone.
        }

        return null;
    }

    private static (string Ssid, int? Signal) ReadWifiStatus()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = SystemTools.InSystem32("netsh.exe"),
                Arguments = "wlan show interfaces",
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            });

            if (process is null)
            {
                return (string.Empty, null);
            }

            var output = OutputOf(process, timeoutMs: 3000);
            if (output is null || process.ExitCode != 0)
            {
                return (string.Empty, null);
            }

            var ssid = Regex.Match(output, @"^\s*SSID\s*:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase).Groups[1].Value.Trim();
            var signalText = Regex.Match(output, @"^\s*(Signal|Jel)\s*:\s*(\d+)%", RegexOptions.Multiline | RegexOptions.IgnoreCase).Groups[2].Value;
            int? signal = int.TryParse(signalText, out var parsedSignal) ? parsedSignal : null;
            return (LimitState(ssid), signal);
        }
        catch
        {
            return (string.Empty, null);
        }
    }

    private static long? ReadIdleTimeSeconds()
    {
        var input = new LastInputInfo
        {
            Size = (uint)Marshal.SizeOf<LastInputInfo>()
        };

        if (!GetLastInputInfo(ref input))
        {
            return null;
        }

        var idleMilliseconds = Environment.TickCount64 - input.Time;
        return Math.Max(0, idleMilliseconds / 1000);
    }

    // The user's session: the console's when someone is signed in at the screen. On a PC used
    // only over Remote Desktop the console shows the sign-in screen with nobody in it
    // ("connected", no user), so then the active session with a user is taken, and failing
    // that one that was disconnected without signing out.
    /// <summary>
    /// The session whose user the PC is reported for (the console's, else the first active
    /// one, else the first one at all), or null when nobody is logged in.
    /// </summary>
    internal static uint? LoggedInUserSessionId()
    {
        var consoleId = WTSGetActiveConsoleSessionId();
        var sessions = ReadUserSessions();
        if (sessions is null)
        {
            // The list could not be read: the console's session alone, when it has a user.
            return consoleId != uint.MaxValue && QuerySessionUser(consoleId).Length > 0 ? consoleId : null;
        }

        var chosen = ChooseUserSession(sessions.Select(session => (session.Id, session.State)).ToList(), consoleId);
        return chosen >= 0 ? sessions[chosen].Id : null;
    }

    private static (string State, string User) ReadSessionStatus()
    {
        var consoleId = WTSGetActiveConsoleSessionId();
        var sessions = ReadUserSessions();
        if (sessions is null)
        {
            // The list could not be read: the console's session alone, as before.
            return consoleId == uint.MaxValue
                ? ("none", string.Empty)
                : (QuerySessionConnectState(consoleId), LimitState(QuerySessionUser(consoleId)));
        }

        var chosen = ChooseUserSession(sessions.Select(session => (session.Id, session.State)).ToList(), consoleId);
        if (chosen >= 0)
        {
            return (sessions[chosen].State, LimitState(sessions[chosen].User));
        }

        return consoleId == uint.MaxValue ? ("none", string.Empty) : (QuerySessionConnectState(consoleId), string.Empty);
    }

    private static string QuerySessionUser(uint sessionId)
    {
        var userName = QuerySessionString(sessionId, WtsInfoClass.UserName);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return string.Empty;
        }

        var domain = QuerySessionString(sessionId, WtsInfoClass.DomainName);
        return string.IsNullOrWhiteSpace(domain) ? userName : $"{domain}\\{userName}";
    }

    /// <summary>
    /// The session that stands for the PC (SessionRole): the one ReadSessionStatus reports, or,
    /// when that one runs no tray app, the same choice among the sessions that do. Null when
    /// the sessions cannot be listed, or none has a user.
    /// </summary>
    internal static SessionElection? ElectUserSession(IReadOnlyCollection<uint> sessionsWithApp)
    {
        var sessions = ReadUserSessions();
        return sessions is null
            ? null
            : ElectAmong(sessions.Select(session => (session.Id, session.State)).ToList(), WTSGetActiveConsoleSessionId(), sessionsWithApp);
    }

    /// <summary>
    /// The choice of ChooseUserSession, taken among the sessions that run a tray app when the
    /// session it would choose does not: a user who may not use the settings has no app, and
    /// the PC would otherwise have nobody talking to Home Assistant. Such a choice is
    /// provisional, the app at the console may be about to start.
    /// </summary>
    internal static SessionElection? ElectAmong(IReadOnlyList<(uint Id, string State)> sessions, uint consoleId, IReadOnlyCollection<uint> sessionsWithApp)
    {
        var strict = ChooseUserSession(sessions, consoleId);
        if (strict < 0)
        {
            return null;
        }

        if (sessionsWithApp.Count == 0 || sessionsWithApp.Contains(sessions[strict].Id))
        {
            return new SessionElection(sessions[strict].Id, Provisional: false);
        }

        var candidates = sessions.Where(session => sessionsWithApp.Contains(session.Id)).ToList();
        if (candidates.Count == 0)
        {
            return new SessionElection(sessions[strict].Id, Provisional: false);
        }

        return new SessionElection(candidates[ChooseUserSession(candidates, consoleId)].Id, Provisional: true);
    }

    /// <summary>
    /// Index of the session to report among the sessions with a user: the console's, else
    /// the first active one, else the first one at all (disconnected). -1 without any.
    /// </summary>
    internal static int ChooseUserSession(IReadOnlyList<(uint Id, string State)> sessions, uint consoleId)
    {
        for (var index = 0; index < sessions.Count; index++)
        {
            if (sessions[index].Id == consoleId)
            {
                return index;
            }
        }

        for (var index = 0; index < sessions.Count; index++)
        {
            if (sessions[index].State == "active")
            {
                return index;
            }
        }

        return sessions.Count > 0 ? 0 : -1;
    }

    // The sessions with a signed-in user, in Windows' order; null when they cannot be listed
    // (as opposed to a list with nobody signed in).
    private static List<(uint Id, string State, string User)>? ReadUserSessions()
    {
        var sessions = new List<(uint, string, string)>();
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var sessionsPointer, out var sessionCount))
        {
            return null;
        }

        try
        {
            var itemSize = Marshal.SizeOf<WtsSessionInfo>();
            for (var index = 0; index < sessionCount; index++)
            {
                var session = Marshal.PtrToStructure<WtsSessionInfo>(IntPtr.Add(sessionsPointer, index * itemSize));
                var user = QuerySessionUser(session.SessionId);
                if (user.Length > 0)
                {
                    sessions.Add((session.SessionId, QuerySessionConnectState(session.SessionId), user));
                }
            }
        }
        finally
        {
            WTSFreeMemory(sessionsPointer);
        }

        return sessions;
    }

    /// <summary>
    /// Whether there is text on the clipboard. Windows tells without the clipboard being opened.
    /// Asked through Windows Forms it took a thread of its own every time, and the handles of
    /// those threads stayed: thousands of them in a day.
    /// </summary>
    internal static bool? ReadClipboardTextAvailable() => IsClipboardFormatAvailable(ClipboardUnicodeText);

    private static (int LoggedInUsers, int RdpSessions) ReadSessionCounts()
    {
        if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out var sessionsPointer, out var sessionCount))
        {
            return (0, 0);
        }

        try
        {
            var loggedInUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rdpSessions = 0;
            var itemSize = Marshal.SizeOf<WtsSessionInfo>();

            for (var index = 0; index < sessionCount; index++)
            {
                var itemPointer = IntPtr.Add(sessionsPointer, index * itemSize);
                var session = Marshal.PtrToStructure<WtsSessionInfo>(itemPointer);
                if (session.State != WtsConnectState.Active)
                {
                    continue;
                }

                var userName = QuerySessionString(session.SessionId, WtsInfoClass.UserName);
                if (!string.IsNullOrWhiteSpace(userName))
                {
                    var domain = QuerySessionString(session.SessionId, WtsInfoClass.DomainName);
                    loggedInUsers.Add(string.IsNullOrWhiteSpace(domain) ? userName : $"{domain}\\{userName}");
                }

                var clientProtocol = QuerySessionUInt16(session.SessionId, WtsInfoClass.ClientProtocolType);
                if (clientProtocol == 2)
                {
                    rdpSessions++;
                }
            }

            return (loggedInUsers.Count, rdpSessions);
        }
        finally
        {
            WTSFreeMemory(sessionsPointer);
        }
    }

    // Whether this session is locked, as Windows keeps it for the session itself
    // (WTSSessionInfoEx). The input desktop was read before: Windows 11 shows the lock
    // screen on the user's own desktop, so it read as locked only for a moment while the
    // lock screen came up and the sensor fell back to unlocked within seconds.
    private static bool? ReadSessionLocked()
    {
        using var current = Process.GetCurrentProcess();
        var sessionId = (uint)current.SessionId;
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WtsInfoClass.SessionInfoEx, out var buffer, out var bytesReturned))
        {
            return IsLogonUiRunning(sessionId);
        }

        try
        {
            if (bytesReturned < WtsInfoExFlagsOffset + sizeof(int) || Marshal.ReadInt32(buffer) != 1)
            {
                return IsLogonUiRunning(sessionId);
            }

            return SessionLockedFromFlags(Marshal.ReadInt32(buffer, WtsInfoExFlagsOffset)) ?? IsLogonUiRunning(sessionId);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    // WTS_SESSIONSTATE_LOCK (0) and WTS_SESSIONSTATE_UNLOCK (1); anything else is unknown.
    // (Windows 7 had the two the other way round; this app needs Windows 10.)
    internal static bool? SessionLockedFromFlags(int sessionFlags) => sessionFlags switch
    {
        0 => true,
        1 => false,
        _ => null
    };

    // The fallback: the lock screen's credential UI runs in the session only while it is locked.
    private static bool IsLogonUiRunning(uint sessionId)
    {
        var processes = Process.GetProcessesByName("LogonUI");
        try
        {
            return processes.Any(process => process.SessionId == sessionId);
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    /// <summary>Whether the session has no one at it: disconnected (a user switched away, a Remote Desktop closed).</summary>
    internal static bool IsSessionDisconnected(uint sessionId) => QuerySessionConnectState(sessionId) == "disconnected";

    private static string QuerySessionConnectState(uint sessionId)
    {
        if (!WTSQuerySessionInformation(
            IntPtr.Zero,
            sessionId,
            WtsInfoClass.ConnectState,
            out var buffer,
            out var bytesReturned))
        {
            return "unknown";
        }

        try
        {
            if (bytesReturned < sizeof(int))
            {
                return "unknown";
            }

            var state = (WtsConnectState)Marshal.ReadInt32(buffer);
            return state switch
            {
                WtsConnectState.Active => "active",
                WtsConnectState.Connected => "connected",
                WtsConnectState.ConnectQuery => "connect_query",
                WtsConnectState.Shadow => "shadow",
                WtsConnectState.Disconnected => "disconnected",
                WtsConnectState.Idle => "idle",
                WtsConnectState.Listen => "listen",
                WtsConnectState.Reset => "reset",
                WtsConnectState.Down => "down",
                WtsConnectState.Init => "init",
                _ => "unknown"
            };
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private static string QuerySessionString(uint sessionId, WtsInfoClass infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buffer, out _))
        {
            return string.Empty;
        }

        try
        {
            return Marshal.PtrToStringUni(buffer) ?? string.Empty;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    private static ushort? QuerySessionUInt16(uint sessionId, WtsInfoClass infoClass)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out var buffer, out var bytesReturned))
        {
            return null;
        }

        try
        {
            return bytesReturned >= sizeof(ushort)
                ? unchecked((ushort)Marshal.ReadInt16(buffer))
                : null;
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    /// <summary>
    /// The system-wide execution state: the union of every power request, including the
    /// modern PowerSetRequest ones (browsers, media players) and driver requests (an open
    /// audio stream), not just SetThreadExecutionState.
    /// </summary>
    private static uint? ReadSystemExecutionState()
    {
        var status = CallNtPowerInformation(PowerInformationSystemExecutionState, IntPtr.Zero, 0, out var state, sizeof(uint));
        return status == 0 ? state : null;
    }

    private static IReadOnlyList<PowerRequestInfo> ReadPowerRequests()
    {
        // powercfg writes in the OEM code page: the request reasons are localized
        // ("Egy hangadatfolyam használatban van."), so reading it as UTF-8 mangles them.
        var encoding = ConsoleOutputEncoding.Oem;

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = SystemTools.InSystem32("powercfg.exe"),
            Arguments = "/requests",
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = encoding,
            StandardErrorEncoding = encoding
        });

        if (process is null)
        {
            return [];
        }

        return OutputOf(process, PowerRequestsTimeoutMs) is { } output && process.ExitCode == 0 ? ParsePowerRequests(output) : [];
    }

    /// <summary>
    /// Parses <c>powercfg /requests</c>. The category headers ("DISPLAY:") and the holder
    /// tags ("[PROCESS]") stay English on localized Windows; only the reason lines are
    /// translated, and they are passed through as they are.
    /// </summary>
    internal static IReadOnlyList<PowerRequestInfo> ParsePowerRequests(string output)
    {
        var requests = new List<PowerRequestInfo>();
        string? category = null;
        string? type = null;
        string? name = null;
        var reason = new StringBuilder();

        void Flush()
        {
            if (category is "display" or "system" or "awaymode" or "execution" && type is not null && name is not null)
            {
                // An execution request keeps its process running (it matters in Modern Standby),
                // but it does not stop the machine from going to sleep and sets no flag.
                requests.Add(new PowerRequestInfo(category, type, name, reason.ToString().Trim(), Blocking: category != "execution"));
            }

            type = null;
            name = null;
            reason.Clear();
        }

        foreach (var rawLine in output.Split('\n'))
        {
            var line = rawLine.Trim();
            var header = Regex.Match(line, @"^([A-Z]+):$");
            if (header.Success)
            {
                Flush();
                category = header.Groups[1].Value.ToLowerInvariant();
                continue;
            }

            var holder = Regex.Match(line, @"^\[([A-Z]+)\]\s*(.+)$");
            if (holder.Success)
            {
                Flush();
                type = holder.Groups[1].Value.ToLowerInvariant();
                name = PowerRequestHolderName(type, holder.Groups[2].Value.Trim());
                continue;
            }

            if (line.Length == 0)
            {
                Flush();
            }
            else if (name is not null)
            {
                // "None." under an empty category never follows a holder, so it is skipped.
                reason.Append(reason.Length == 0 ? string.Empty : " ").Append(line);
            }
        }

        Flush();
        return requests.Take(MaxPowerRequests).ToList();
    }

    private static string PowerRequestHolderName(string type, string holder)
    {
        // [PROCESS] \Device\HarddiskVolume3\...\msedge.exe
        // [SERVICE] \Device\HarddiskVolume3\...\svchost.exe (AudioSrv)
        // [DRIVER]  NVIDIA High Definition Audio (HDAUDIO\FUNC_01&...)
        var detailStart = holder.LastIndexOf(" (", StringComparison.Ordinal);
        var main = detailStart > 0 && holder.EndsWith(')') ? holder[..detailStart] : holder;
        var detail = detailStart > 0 && holder.EndsWith(')') ? holder[(detailStart + 2)..^1] : null;
        return type switch
        {
            "driver" => LimitState(main),
            "service" when detail is not null => LimitState(detail),
            _ => LimitState(Path.GetFileName(main))
        };
    }

    // Windows 11 26H2 stopped keeping the privacy record below up to date (behind a feature
    // flag that Microsoft turns on gradually), so the apps are taken from the camera and
    // audio stacks themselves. The record stays as the fallback for when those can't be read.
    private IReadOnlyList<string> ReadCameraUsers()
    {
        var processIds = _cameraActivityMonitor?.GetStreamingProcessIds();
        return processIds is null ? ReadCapabilityUsers("webcam") : CaptureAppNames(processIds);
    }

    private IReadOnlyList<string> ReadMicrophoneUsers()
    {
        var processIds = _audioEndpointService?.GetCapturingProcessIds();
        return processIds is null ? ReadCapabilityUsers("microphone") : CaptureAppNames(processIds);
    }

    // Named the way the privacy record names them, so the apps attribute keeps its values:
    // a Store app by its package (MSTeams), a desktop app by its file (msedge.exe).
    private static IReadOnlyList<string> CaptureAppNames(IReadOnlyList<int> processIds)
    {
        var apps = new List<string>();
        foreach (var processId in processIds)
        {
            var name = CaptureAppName(processId);
            if (name is not null)
            {
                apps.Add(LimitState(name));
            }
        }

        return apps
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxCapabilityApps)
            .ToList();
    }

    private static string? CaptureAppName(int processId)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var length = 256u;
            var buffer = new StringBuilder((int)length);
            if (GetPackageFamilyName(process, ref length, buffer) == 0)
            {
                // Microsoft.WindowsCamera_8wekyb3d8bbwe -> Microsoft.WindowsCamera
                var family = buffer.ToString();
                var publisherStart = family.LastIndexOf('_');
                return publisherStart > 0 ? family[..publisherStart] : family;
            }

            length = 1024;
            buffer = new StringBuilder((int)length);
            return QueryFullProcessImageName(process, 0, buffer, ref length)
                ? Path.GetFileName(buffer.ToString())
                : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    /// <summary>
    /// The apps using the camera or the microphone right now, from the record behind the
    /// Windows privacy indicator: every app that ever used the capability has a key with
    /// LastUsedTimeStart / LastUsedTimeStop, and the stop time is 0 while it is in use.
    /// </summary>
    private static IReadOnlyList<string> ReadCapabilityUsers(string capability)
    {
        using var store = Registry.CurrentUser.OpenSubKey($@"{CapabilityConsentStorePath}\{capability}");
        if (store is null)
        {
            return [];
        }

        var apps = new List<string>();
        foreach (var packageName in store.GetSubKeyNames())
        {
            if (string.Equals(packageName, CapabilityNonPackagedKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            using var package = store.OpenSubKey(packageName);
            if (IsCapabilityInUse(package))
            {
                // MSTeams_8wekyb3d8bbwe -> MSTeams
                var publisherStart = packageName.LastIndexOf('_');
                apps.Add(LimitState(publisherStart > 0 ? packageName[..publisherStart] : packageName));
            }
        }

        using var nonPackaged = store.OpenSubKey(CapabilityNonPackagedKey);
        foreach (var appKeyName in nonPackaged?.GetSubKeyNames() ?? [])
        {
            using var app = nonPackaged!.OpenSubKey(appKeyName);
            if (!IsCapabilityInUse(app))
            {
                continue;
            }

            // C:#Program Files (x86)#Microsoft#Edge#Application#msedge.exe
            var fileName = Path.GetFileName(appKeyName.Replace('#', '\\'));

            // An app that crashed mid-call never writes its stop time, and would hold the
            // sensor on until it next uses the device. Only desktop apps can be checked.
            if (IsProcessRunning(Path.GetFileNameWithoutExtension(fileName)))
            {
                apps.Add(LimitState(fileName));
            }
        }

        return apps
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxCapabilityApps)
            .ToList();
    }

    private static bool IsCapabilityInUse(RegistryKey? app)
    {
        return app?.GetValue("LastUsedTimeStart") is long and not 0
            && app.GetValue("LastUsedTimeStop") is long and 0;
    }

    private static bool IsProcessRunning(string processName)
    {
        var processes = Process.GetProcessesByName(processName);
        foreach (var process in processes)
        {
            process.Dispose();
        }

        return processes.Length > 0;
    }

    private static bool ReadPendingReboot()
    {
        return RegistryKeyExists(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending") ||
            RegistryKeyExists(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired") ||
            RegistryValueExists(RegistryHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager", "PendingFileRenameOperations");
    }

    /// <summary>
    /// The Windows Update search takes 5-30 seconds. Run inside the sensor cycle it held back
    /// every other sensor for that long - at startup and again every hour - so it runs on its
    /// own, and the cycles publish whatever the last finished search found.
    /// </summary>
    private void RefreshWindowsUpdatePending()
    {
        // The cache only spares a repeat search while a result is known. A search that was
        // still running when the sensor was switched off leaves a fresh timestamp behind, and
        // that must not stop the search after it is switched back on.
        var checkedAt = Interlocked.Read(ref _windowsUpdateCheckedAtTicks);
        if (_windowsUpdatePendingState >= 0 &&
            checkedAt != 0 &&
            DateTime.UtcNow.Ticks - checkedAt < WindowsUpdatePendingCacheDuration.Ticks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _windowsUpdateCheckRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                _windowsUpdatePendingState = ReadWindowsUpdatePendingFromAgent() ? 1 : 0;
                Interlocked.Exchange(ref _windowsUpdateCheckedAtTicks, DateTime.UtcNow.Ticks);
            }
            catch (Exception ex)
            {
                _log.Warning($"Windows Update check failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _windowsUpdateCheckRunning, 0);
            }
        });
    }

    private static bool ReadWindowsUpdatePendingFromAgent()
    {
        object? session = null;
        object? searcher = null;
        object? result = null;
        object? updates = null;

        try
        {
            var sessionType = Type.GetTypeFromProgID("Microsoft.Update.Session");
            if (sessionType is null)
            {
                return false;
            }

            session = Activator.CreateInstance(sessionType);
            if (session is null)
            {
                return false;
            }

            searcher = sessionType.InvokeMember(
                "CreateUpdateSearcher",
                System.Reflection.BindingFlags.InvokeMethod,
                null,
                session,
                null);
            if (searcher is null)
            {
                return false;
            }

            result = searcher.GetType().InvokeMember(
                "Search",
                System.Reflection.BindingFlags.InvokeMethod,
                null,
                searcher,
                ["IsInstalled=0 and IsHidden=0 and Type='Software'"]);

            updates = result?.GetType().InvokeMember(
                "Updates",
                System.Reflection.BindingFlags.GetProperty,
                null,
                result,
                null);

            var count = updates?.GetType().InvokeMember(
                "Count",
                System.Reflection.BindingFlags.GetProperty,
                null,
                updates,
                null);

            return count is int updateCount && updateCount > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            ReleaseComObject(updates);
            ReleaseComObject(result);
            ReleaseComObject(searcher);
            ReleaseComObject(session);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            _ = Marshal.ReleaseComObject(value);
        }
    }

    private static bool ReadBluetoothEnabled()
    {
        try
        {
            using var controller = new ServiceController("bthserv");
            if (controller.Status is not (ServiceControllerStatus.Running or ServiceControllerStatus.StartPending))
            {
                return false;
            }

            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var devices = root.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices");
            return devices?.GetSubKeyNames().Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyList<EventLogErrorInfo> ReadRecentEventLogErrors(TimeSpan window)
    {
        var since = DateTime.UtcNow - window;
        return ReadRecentLogErrors("System", since)
            .Concat(ReadRecentLogErrors("Application", since))
            .OrderByDescending(error => error.CreatedAt)
            .Take(20)
            .ToList();
    }

    private static IReadOnlyList<EventLogErrorInfo> ReadRecentLogErrors(string logName, DateTime sinceUtc)
    {
        try
        {
            var query = new EventLogQuery(
                logName,
                PathType.LogName,
                "*[System[(Level=1 or Level=2)]]")
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            var errors = new List<EventLogErrorInfo>();
            for (var record = reader.ReadEvent(); record is not null; record = reader.ReadEvent())
            {
                using (record)
                {
                    if (record.TimeCreated is null || record.TimeCreated.Value.ToUniversalTime() < sinceUtc)
                    {
                        break;
                    }

                    errors.Add(new EventLogErrorInfo(
                        logName,
                        record.ProviderName ?? string.Empty,
                        record.Id,
                        record.LevelDisplayName ?? string.Empty,
                        record.TimeCreated.Value));
                }
            }

            return errors;
        }
        catch
        {
            return [];
        }
    }

    private static ShutdownInfo ReadLastShutdownInfo()
    {
        try
        {
            var query = new EventLogQuery(
                "System",
                PathType.LogName,
                "*[System[(EventID=1074 or EventID=6008 or EventID=41)]]")
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            using var record = reader.ReadEvent();
            if (record is null)
            {
                return new ShutdownInfo(string.Empty, string.Empty, null, 0, string.Empty);
            }

            var message = string.Empty;
            try
            {
                message = record.FormatDescription() ?? string.Empty;
            }
            catch
            {
                // Some localized event messages cannot be formatted if the provider resources are unavailable.
            }

            var reason = record.Id switch
            {
                1074 => "planned",
                6008 => "unexpected",
                41 => "kernel_power",
                _ => "unknown"
            };

            var created = record.TimeCreated?.ToString("yyyy-MM-dd HH:mm:ss") ?? "unknown time";
            var summary = LimitState(string.IsNullOrWhiteSpace(message)
                ? $"{reason} at {created}"
                : $"{reason} at {created}: {message}");
            return new ShutdownInfo(summary, reason, record.TimeCreated, record.Id, LimitState(message));
        }
        catch
        {
            return new ShutdownInfo(string.Empty, string.Empty, null, 0, string.Empty);
        }
    }

    /// <summary>
    /// GPU load the way Task Manager shows it: every process has a counter per engine, the
    /// engines of one type add up, and the busiest engine type is the GPU's load.
    /// </summary>
    private GpuInfo? ReadGpu()
    {
        if (_gpuEngineCategory is null)
        {
            if (!PerformanceCounterCategory.Exists(GpuEngineCategoryName))
            {
                return null;
            }

            _gpuEngineCategory = new PerformanceCounterCategory(GpuEngineCategoryName);
        }

        var current = _gpuEngineCategory.ReadCategory()[GpuEngineUtilizationCounter];
        var previous = _lastGpuEngineSamples;
        if (previous is null && current is not null)
        {
            // The load is the difference between two samples. Later cycles use the one from
            // the cycle before; only the very first read has to wait for a second sample.
            Thread.Sleep(GpuFirstSampleDelayMs);
            previous = current;
            current = _gpuEngineCategory.ReadCategory()[GpuEngineUtilizationCounter];
        }

        _lastGpuEngineSamples = current;
        if (current is null || previous is null)
        {
            return null;
        }

        // adapter LUID -> engine type -> load
        var adapters = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in current)
        {
            if (entry.Value is not InstanceData instance ||
                previous[instance.InstanceName] is not { } before ||
                GpuEngineInstancePattern.Match(instance.InstanceName) is not { Success: true } match)
            {
                continue;
            }

            var load = CounterSample.Calculate(before.Sample, instance.Sample);
            if (float.IsNaN(load) || float.IsInfinity(load))
            {
                continue;
            }

            var engineType = match.Groups[2].Value.Trim().ToLowerInvariant().Replace(' ', '_');
            if (!adapters.TryGetValue(match.Groups[1].Value, out var engines))
            {
                adapters[match.Groups[1].Value] = engines = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            }

            engines[engineType] = engines.GetValueOrDefault(engineType) + load;
        }

        // An NPU shows up as an adapter of its own with nothing but neural engines. It is
        // reported next to the GPU, never as the GPU's load.
        var npu = adapters.Values
            .Where(engines => engines.Keys.All(type => type.StartsWith(GpuNeuralEngineType, StringComparison.Ordinal)))
            .Select(engines => (double?)engines.Values.Max())
            .Max();

        // The busiest adapter; when all are idle, the one with the most engine types (the
        // Microsoft software renderer has a single one).
        var gpu = adapters
            .Where(adapter => !adapter.Value.Keys.All(type => type.StartsWith(GpuNeuralEngineType, StringComparison.Ordinal)))
            .OrderByDescending(adapter => adapter.Value.Values.Max())
            .ThenByDescending(adapter => adapter.Value.Count)
            .FirstOrDefault();
        if (gpu.Value is null)
        {
            return null;
        }

        var memoryByLuid = ReadGpuMemory();
        var memory = memoryByLuid.GetValueOrDefault(gpu.Key);
        var adapterList = GpuAdapters(adapters, memoryByLuid);
        return new GpuInfo(
            Percent(gpu.Value.Values.Max()),
            GraphicsEngines(gpu.Value),
            npu is { } npuLoad ? Percent(npuLoad) : null,
            memory.DedicatedMb,
            memory.SharedMb,
            adapterList,
            _gpuAdapterIdentities?.FirstOrDefault(adapter => string.Equals(adapter.Luid, gpu.Key, StringComparison.OrdinalIgnoreCase))?.Name);
    }

    private static double Percent(double value) => Math.Round(Math.Clamp(value, 0, 100), 1);

    private static Dictionary<string, double> GraphicsEngines(IReadOnlyDictionary<string, double> engines) =>
        engines
            .Where(engine => !engine.Key.StartsWith(GpuNeuralEngineType, StringComparison.Ordinal))
            .OrderBy(engine => engine.Key, StringComparer.Ordinal)
            .ToDictionary(engine => engine.Key, engine => Percent(engine.Value));

    /// <summary>
    /// Every installed adapter with its own load and memory use. The top-level values follow
    /// the busiest adapter, which on a PC with two GPUs can be either; these stay with one.
    /// </summary>
    private IReadOnlyList<GpuAdapterInfo> GpuAdapters(
        IReadOnlyDictionary<string, Dictionary<string, double>> engineLoads,
        IReadOnlyDictionary<string, (long? DedicatedMb, long? SharedMb)> memoryByLuid)
    {
        // An adapter's LUID changes when its driver restarts (an update, a TDR): an unknown
        // one in the counters reads the list again, at most every few minutes.
        var known = _gpuAdapterIdentities?.Select(adapter => adapter.Luid).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknownLuid = known is not null && engineLoads.Keys.Concat(memoryByLuid.Keys).Any(luid => !known.Contains(luid));
        if (_gpuAdapterIdentities is null ||
            (unknownLuid && Environment.TickCount64 - _gpuAdaptersReadAtTicks > GpuAdapterRefreshMs))
        {
            _gpuAdapterIdentities = GpuAdapterList.Read(LimitState);
            _gpuAdaptersReadAtTicks = Environment.TickCount64;
        }

        return BuildGpuAdapters(_gpuAdapterIdentities, engineLoads, memoryByLuid);
    }

    internal static IReadOnlyList<GpuAdapterInfo> BuildGpuAdapters(
        IReadOnlyList<GpuAdapterIdentity> identities,
        IReadOnlyDictionary<string, Dictionary<string, double>> engineLoads,
        IReadOnlyDictionary<string, (long? DedicatedMb, long? SharedMb)> memoryByLuid)
    {
        return identities.Select(adapter =>
        {
            if (adapter.Luid is null)
            {
                return new GpuAdapterInfo(adapter.Name, adapter.MemoryMb, null, null, null, null);
            }

            // No counter for an adapter no process uses: idle.
            var engines = engineLoads.TryGetValue(adapter.Luid, out var loads) ? GraphicsEngines(loads) : [];
            var memory = memoryByLuid.GetValueOrDefault(adapter.Luid);
            return new GpuAdapterInfo(
                adapter.Name,
                adapter.MemoryMb,
                engines.Count > 0 ? engines.Values.Max() : 0,
                engines,
                memory.DedicatedMb,
                memory.SharedMb);
        }).ToList();
    }

    /// <summary>Dedicated and shared GPU memory in use, per adapter LUID.</summary>
    private static Dictionary<string, (long? DedicatedMb, long? SharedMb)> ReadGpuMemory()
    {
        var memory = new Dictionary<string, (long? DedicatedMb, long? SharedMb)>(StringComparer.OrdinalIgnoreCase);
        if (!PerformanceCounterCategory.Exists(GpuAdapterMemoryCategoryName))
        {
            return memory;
        }

        var data = new PerformanceCounterCategory(GpuAdapterMemoryCategoryName).ReadCategory();
        Read("Dedicated Usage", (current, mb) => (mb, current.SharedMb));
        Read("Shared Usage", (current, mb) => (current.DedicatedMb, mb));
        return memory;

        void Read(string counter, Func<(long? DedicatedMb, long? SharedMb), long, (long?, long?)> set)
        {
            if (data[counter] is not { } instances)
            {
                return;
            }

            foreach (DictionaryEntry entry in instances)
            {
                // luid_0x00000000_0x0000E9FD_phys_0
                if (entry.Value is InstanceData instance &&
                    GpuMemoryInstancePattern.Match(instance.InstanceName) is { Success: true } match)
                {
                    var luid = match.Groups[1].Value;
                    memory[luid] = set(memory.GetValueOrDefault(luid), instance.RawValue / (1024 * 1024));
                }
            }
        }
    }

    private static WakeInfo ReadLastWakeInfo()
    {
        var query = new EventLogQuery("System", PathType.LogName, WakeEventQuery)
        {
            ReverseDirection = true
        };

        using var reader = new EventLogReader(query);
        using var record = reader.ReadEvent();
        return record is null ? WakeInfo.None : ParseWakeEvent(record);
    }

    private void StartWakeWatcher()
    {
        if (_wakeWatcher is not null)
        {
            return;
        }

        try
        {
            var watcher = new EventLogWatcher(new EventLogQuery("System", PathType.LogName, WakeEventQuery));
            watcher.EventRecordWritten += (_, e) =>
            {
                using var record = e.EventRecord;
                if (record is not null)
                {
                    // Picked up by the next sensor cycle, which publishes the whole state.
                    _lastWake = Safe(() => ParseWakeEvent(record), _lastWake);
                }
            };
            watcher.Enabled = true;
            _wakeWatcher = watcher;
        }
        catch (Exception ex)
        {
            _log.Warning($"Wake event watcher could not start: {ex.Message}");
        }
    }

    private static WakeInfo ParseWakeEvent(EventRecord record)
    {
        var data = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in XDocument.Parse(record.ToXml()).Descendants().Where(element => element.Name.LocalName == "Data"))
        {
            if (element.Attribute("Name")?.Value is { Length: > 0 } name)
            {
                data.TryAdd(name, element.Value);
            }
        }

        var message = string.Empty;
        try
        {
            message = record.FormatDescription() ?? string.Empty;
        }
        catch
        {
            // Some localized event messages cannot be formatted if the provider resources are unavailable.
        }

        var modernStandby = record.Id == ModernStandbyExitEventId;
        var source = WakeSourceFromMessage(message);
        if (source.Length == 0)
        {
            source = modernStandby
                ? $"Reason {data.GetValueOrDefault("Reason", "unknown")}"
                : data.GetValueOrDefault("WakeSourceText") is { Length: > 0 } text ? text : "Unknown";
        }

        // A reason Windows has no name for is rendered as its bare number.
        if (source.All(char.IsAsciiDigit))
        {
            source = $"Unknown ({source})";
        }

        string kind;
        long? durationSeconds = null;
        bool? sleepEntered;
        var detail = string.Empty;
        if (modernStandby)
        {
            kind = "modern_standby";
            // False when only the screen was off and the machine never reached its sleep state.
            sleepEntered = bool.TryParse(data.GetValueOrDefault("SleepEntered"), out var entered) ? entered : null;
            if (long.TryParse(data.GetValueOrDefault("DurationInUs"), NumberStyles.None, CultureInfo.InvariantCulture, out var microseconds))
            {
                durationSeconds = microseconds / 1_000_000;
            }
        }
        else
        {
            // SYSTEM_POWER_STATE: 4 = S3, 5 = hibernate, 6 = shutdown. A shutdown that ended up
            // in hibernate is Fast Startup: the "wake" is the next power-on.
            kind = data.GetValueOrDefault("TargetState") == "6"
                ? "fast_startup"
                : data.GetValueOrDefault("EffectiveState") switch
                {
                    "4" => "sleep",
                    "5" => "hibernate",
                    _ => "unknown"
                };
            sleepEntered = true;
            if (DateTime.TryParse(data.GetValueOrDefault("SleepTime"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var sleepTime) &&
                DateTime.TryParse(data.GetValueOrDefault("WakeTime"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var wakeTime) &&
                wakeTime >= sleepTime)
            {
                durationSeconds = (long)(wakeTime - sleepTime).TotalSeconds;
            }

            // The device that woke the machine, or the task behind a wake timer.
            detail = data.GetValueOrDefault("WakeTimerOwner") is { Length: > 0 } owner
                ? owner
                : data.GetValueOrDefault("WakeSourceText", string.Empty);
        }

        var created = record.TimeCreated?.ToString("yyyy-MM-dd HH:mm:ss") ?? "unknown time";
        return new WakeInfo(
            LimitState($"{source} at {created}"),
            LimitState(source),
            kind,
            record.TimeCreated,
            durationSeconds,
            sleepEntered,
            LimitState(detail));
    }

    /// <summary>
    /// Both events end in "&lt;label&gt;: &lt;source&gt;". The label is localized, the source is not
    /// ("Felébresztés forrása: Unknown", "Ok: Input Mouse."), so it reads the same everywhere.
    /// </summary>
    internal static string WakeSourceFromMessage(string message)
    {
        var line = message
            .Split('\n')
            .Select(part => part.Replace("\u200E", string.Empty).Trim())
            .LastOrDefault(part => part.Length > 0) ?? string.Empty;
        var labelEnd = line.IndexOf(':');
        return labelEnd < 0 ? string.Empty : line[(labelEnd + 1)..].Trim().TrimEnd('.').Trim();
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> BuildAttributes(
        IReadOnlyList<NetworkAddressInfo> networkAddresses,
        IReadOnlyList<DisplayInfo> displays,
        IReadOnlyList<EventLogErrorInfo> recentErrors,
        ShutdownInfo lastShutdown,
        WakeInfo? lastWake,
        uint? executionState,
        IReadOnlyList<PowerRequestInfo> powerRequests,
        IReadOnlyList<string>? cameraApps,
        IReadOnlyList<string>? microphoneApps,
        GpuInfo? gpu,
        IReadOnlyList<AudioEndpointService.AudioSessionInfo>? audioSessions,
        (double UsagePercent, long AvailableMb, long TotalMb) memory = default,
        (double FreePercent, double FreeGb, double TotalGb, string Drive) drive = default,
        IReadOnlyList<DriveHealthInfo>? drives = null,
        IReadOnlyList<DriveSpaceInfo>? driveSpace = null,
        PrintQueueSnapshot? printQueues = null)
    {
        var attributes = new Dictionary<string, IReadOnlyDictionary<string, object?>>
        {
            ["network_address"] = new Dictionary<string, object?>
            {
                ["addresses"] = networkAddresses
            },
            ["active_display"] = new Dictionary<string, object?>
            {
                ["displays"] = displays
            },
            ["event_log_errors_recent"] = new Dictionary<string, object?>
            {
                ["window_minutes"] = 60,
                ["events"] = recentErrors
            },
            ["last_shutdown_reason"] = new Dictionary<string, object?>
            {
                ["reason"] = lastShutdown.Reason,
                ["event_id"] = lastShutdown.EventId,
                ["created_at"] = lastShutdown.CreatedAt,
                ["message"] = lastShutdown.Message
            }
        };

        if (lastWake is not null)
        {
            attributes["last_wake_reason"] = new Dictionary<string, object?>
            {
                ["source"] = lastWake.Source,
                ["kind"] = lastWake.Kind,
                ["created_at"] = lastWake.CreatedAt,
                ["duration_seconds"] = lastWake.DurationSeconds,
                ["sleep_entered"] = lastWake.SleepEntered,
                ["detail"] = lastWake.Detail
            };
        }

        // No execution state means this role does not report the sensor (see Read).
        if (executionState is { } state)
        {
            attributes["sleep_blocked"] = new Dictionary<string, object?>
            {
                ["system_required"] = (state & EsSystemRequired) != 0,
                ["display_required"] = (state & EsDisplayRequired) != 0,
                ["away_mode_required"] = (state & EsAwayModeRequired) != 0,
                // The first holder that actually keeps the machine awake, for a notification
                // that does not want to walk the list.
                ["primary_blocker"] = powerRequests.FirstOrDefault(request => request.Blocking)?.Name ?? string.Empty,
                ["blockers"] = powerRequests
            };
        }

        if (cameraApps is not null)
        {
            attributes["camera_in_use"] = new Dictionary<string, object?>
            {
                ["apps"] = cameraApps
            };
        }

        if (audioSessions is not null)
        {
            attributes["audio_sessions"] = new Dictionary<string, object?>
            {
                ["apps"] = audioSessions.Select(session => new Dictionary<string, object?>
                {
                    ["app"] = session.App,
                    ["volume"] = session.Volume,
                    ["muted"] = session.Muted,
                    ["active"] = session.Active
                }).ToList()
            };
        }

        if (gpu is not null)
        {
            attributes["gpu_usage"] = new Dictionary<string, object?>
            {
                // Which adapter the main value and these top-level numbers follow.
                ["name"] = gpu.Name,
                ["engines"] = gpu.Engines,
                ["npu_usage"] = gpu.NpuUsage,
                ["memory_dedicated_mb"] = gpu.MemoryDedicatedMb,
                ["memory_shared_mb"] = gpu.MemorySharedMb,
                ["memory_dedicated_gb"] = MbToGb(gpu.MemoryDedicatedMb),
                ["memory_shared_gb"] = MbToGb(gpu.MemorySharedMb),
                ["adapters"] = gpu.Adapters
            };
        }

        if (microphoneApps is not null)
        {
            attributes["microphone_in_use"] = new Dictionary<string, object?>
            {
                ["apps"] = microphoneApps
            };
        }

        if (memory.TotalMb > 0)
        {
            attributes["memory_usage"] = new Dictionary<string, object?>
            {
                ["total_gb"] = MbToGb(memory.TotalMb),
                ["used_gb"] = MbToGb(memory.TotalMb - memory.AvailableMb),
                ["available_gb"] = MbToGb(memory.AvailableMb)
            };
        }

        if (drive.TotalGb > 0)
        {
            var driveTotals = new Dictionary<string, object?>
            {
                ["drive"] = drive.Drive,
                ["total_gb"] = drive.TotalGb,
                ["used_gb"] = Math.Round(drive.TotalGb - drive.FreeGb, 1),
                ["free_gb"] = drive.FreeGb
            };
            attributes["system_drive_free_percent"] = driveTotals;
            attributes["system_drive"] = driveTotals;
            // Under the key of before too, for an integration from before (BuiltInSensorCatalog.RenamedKeys).
            attributes["system_drive_free_gb"] = driveTotals;
        }

        if (drives is not null)
        {
            attributes["drive_health"] = new Dictionary<string, object?>
            {
                // The system drive's temperature, or the first drive's that reports one: one
                // attribute sensor away from a °C entity.
                ["temperature"] = (drives.FirstOrDefault(drive => drive.System && drive.Temperature is not null)
                                   ?? drives.FirstOrDefault(drive => drive.Temperature is not null))?.Temperature,
                ["drives"] = drives
            };
        }

        if (driveSpace is not null)
        {
            attributes["drive_space"] = DriveSpace.Attributes(driveSpace, DriveSpace.SystemLetter());
        }

        if (printQueues is not null)
        {
            attributes["print_jobs"] = printQueues.Attributes();
        }

        RememberListCounts(attributes);
        return attributes;
    }

    // Lists one level down (gpu_usage.adapters, active_display.displays, drive_health.drives).
    private static void RememberListCounts(IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> attributes)
    {
        foreach (var (sensor, values) in attributes)
        {
            foreach (var (name, value) in values)
            {
                if (value is ICollection list && value is not IDictionary)
                {
                    ListCounts[$"{sensor}.{name}"] = list.Count;
                }
            }
        }
    }

    /// <summary>
    /// Reads a single custom sensor value for the settings "Test value" button.
    /// Process / service / disk sensors need no system metrics, so they skip the
    /// full Read() (which would scan the event log etc. — seconds of work).
    /// Only built-in-attribute sensors fall back to a full snapshot.
    /// </summary>
    public static object? TestCustomSensorValue(CustomSensorDefinition sensor, FileLog log)
    {
        if (sensor.IsProcessRunning || sensor.IsServiceStatus || sensor.IsDiskFree || sensor.IsAnyCommand || sensor.IsLibreHardwareMonitor)
        {
            var empty = new Dictionary<string, IReadOnlyDictionary<string, object?>>();
            return ReadCustomSensor(sensor, empty).Value;
        }

        using var service = new SystemMetricsService(log, null);
        return service.Read([sensor], serviceRole: false).CustomSensors.FirstOrDefault()?.Value;
    }

    /// <summary>
    /// Several built-in-attribute sensors from one snapshot, by sensor id: the "Test value"
    /// button with several rows selected. One full read instead of one per row.
    /// </summary>
    public static IReadOnlyDictionary<string, object?> TestCustomSensorValues(IReadOnlyList<CustomSensorDefinition> sensors, FileLog log)
    {
        using var service = new SystemMetricsService(log, null);
        return service.Read(sensors, serviceRole: false).CustomSensors
            .GroupBy(sensor => sensor.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<CustomSensorState> ReadCustomSensors(
        IReadOnlyList<CustomSensorDefinition> sensors,
        bool serviceRole,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> attributes,
        IReadOnlySet<SensorPollingProfile> dueProfiles,
        IReadOnlyList<CustomSensorState> previousStates,
        bool pushOnly = false)
    {
        var previousById = previousStates.ToDictionary(state => state.Id, StringComparer.OrdinalIgnoreCase);

        // On a push read only a sensor built on a push-driven source is due: a command or a
        // process check must not run because the volume changed.
        static bool PushDrivenSource(CustomSensorDefinition sensor) =>
            sensor.IsBuiltInAttribute && BuiltInSensorCatalog.ForAttributePath(sensor.Parameter) is { PushDriven: true };

        var active = sensors
            .Where(sensor => sensor.Enabled && (serviceRole ? sensor.Service : sensor.TrayApp))
            .ToList();

        // On a push read a sensor on a push-driven source is due whatever its profile (it
        // reports on change); on a timed read the profile decides.
        bool IsDue(CustomSensorDefinition sensor) =>
            !previousById.ContainsKey(sensor.Id) ||
            (pushOnly ? PushDrivenSource(sensor) : dueProfiles.Contains(sensor.EffectivePollingProfile));

        // Command sensors can each block up to the command timeout, so run the due ones
        // concurrently — a slow or hung command then delays the snapshot by roughly one
        // timeout instead of the sum of all of them.
        var commandTasks = active
            .Where(sensor => sensor.IsAnyCommand && IsDue(sensor))
            .ToDictionary(
                sensor => sensor.Id,
                sensor => Task.Run(() => ReadCustomSensor(sensor, attributes)),
                StringComparer.OrdinalIgnoreCase);

        return active
            .Select(sensor =>
            {
                if (commandTasks.TryGetValue(sensor.Id, out var task))
                {
                    return task.GetAwaiter().GetResult();
                }

                return IsDue(sensor)
                    ? ReadCustomSensor(sensor, attributes)
                    : previousById[sensor.Id];
            })
            .ToList();
    }

    private static CustomSensorState ReadCustomSensor(
        CustomSensorDefinition sensor,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> attributes)
    {
        try
        {
            if (sensor.IsProcessRunning)
            {
                var processName = Path.GetFileNameWithoutExtension(sensor.Parameter.Trim());
                return new CustomSensorState(sensor.Id, Process.GetProcessesByName(processName).Length > 0);
            }

            if (sensor.IsServiceStatus)
            {
                using var controller = new ServiceController(sensor.Parameter.Trim());
                return new CustomSensorState(sensor.Id, controller.Status.ToString().ToLowerInvariant());
            }

            if (sensor.IsDiskFree)
            {
                var root = NormalizeDriveRoot(sensor.Parameter);
                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    return new CustomSensorState(sensor.Id, null);
                }

                return new CustomSensorState(sensor.Id, Math.Round(drive.AvailableFreeSpace / 1024d / 1024d / 1024d, 1));
            }

            if (sensor.IsBuiltInAttribute)
            {
                return new CustomSensorState(sensor.Id, ReadBuiltInAttributeValue(sensor.Parameter, attributes));
            }

            if (sensor.IsAnyCommand)
            {
                return new CustomSensorState(sensor.Id, ReadCommandSensorValue(sensor));
            }

            if (sensor.IsLibreHardwareMonitor)
            {
                // Null while LibreHardwareMonitor is not running, or has no such sensor.
                var reading = LibreHardwareMonitorClient.Find(LibreHardwareMonitorClient.ParseSensorId(sensor.Parameter));
                return new CustomSensorState(
                    sensor.Id,
                    reading is null ? null : LibreHardwareMonitorClient.ValueFor(reading, sensor.Unit));
            }
        }
        catch
        {
            return new CustomSensorState(sensor.Id, null);
        }

        return new CustomSensorState(sensor.Id, null);
    }

    // A command sensor runs a program (or PowerShell / pwsh command / .ps1) and uses its
    // captured stdout as the value. The command is defined by the user; Home Assistant
    // only reads the resulting value. Runs with a bounded wait so a hung command cannot
    // stall the polling thread.
    private const int CommandSensorTimeoutMs = 10_000;

    private static object? ReadCommandSensorValue(CustomSensorDefinition sensor)
    {
        var parameter = sensor.Parameter?.Trim() ?? string.Empty;
        if (parameter.Length == 0)
        {
            return null;
        }

        var startInfo = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            UseShellExecute = false
        };

        if (sensor.IsCommandPowerShell || sensor.IsCommandPwsh)
        {
            startInfo.FileName = sensor.IsCommandPwsh ? SystemTools.Pwsh : SystemTools.WindowsPowerShell;
            var isScriptFile = parameter.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);
            startInfo.Arguments = isScriptFile
                ? $"-NoProfile -ExecutionPolicy Bypass -File \"{parameter}\""
                : $"-NoProfile -ExecutionPolicy Bypass -Command \"{parameter}\"";
        }
        else
        {
            if (SystemCommandService.HasUnquotedSpaceInPath(parameter))
            {
                throw new InvalidOperationException(SystemCommandService.UnquotedPathMessage);
            }

            var (fileName, arguments) = SystemCommandService.SplitProcessCommand(parameter);
            startInfo.FileName = fileName;
            startInfo.Arguments = arguments;
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return null;
        }

        return OutputOf(process, CommandSensorTimeoutMs) is { } output ? ExtractFirstLine(output) : null;
    }

    private static object? ExtractFirstLine(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            // Publish a numeric value when the output is a plain number (invariant culture),
            // so a unit + measurement state class produces a proper numeric HA sensor.
            if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var longValue))
            {
                return longValue;
            }

            // Guard against NaN / Infinity: double.TryParse accepts "NaN"/"Infinity",
            // which System.Text.Json cannot serialize by default — keep those as strings.
            if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var doubleValue)
                && !double.IsNaN(doubleValue)
                && !double.IsInfinity(doubleValue))
            {
                return doubleValue;
            }

            return trimmed.Length <= 255 ? trimmed : trimmed[..255];
        }

        return null;
    }

    internal static object? ReadBuiltInAttributeValue(
        string parameter,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> attributes)
    {
        var path = parameter.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var element = JsonSerializer.SerializeToElement(attributes, AttributeJsonOptions);
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!TryApplyAttributePathPart(ref element, part))
            {
                return null;
            }
        }

        return ToSensorValue(element);
    }

    private static bool TryApplyAttributePathPart(ref JsonElement element, string part)
    {
        var bracketIndex = part.IndexOf('[', StringComparison.Ordinal);
        var propertyName = bracketIndex >= 0 ? part[..bracketIndex] : part;

        if (!string.IsNullOrWhiteSpace(propertyName))
        {
            if (element.ValueKind != JsonValueKind.Object ||
                !element.TryGetProperty(propertyName, out var property))
            {
                return false;
            }

            element = property;
        }

        while (bracketIndex >= 0)
        {
            var bracketEnd = part.IndexOf(']', bracketIndex + 1);
            if (bracketEnd < 0 ||
                !int.TryParse(part[(bracketIndex + 1)..bracketEnd], out var index) ||
                index < 0 ||
                element.ValueKind != JsonValueKind.Array ||
                element.GetArrayLength() <= index)
            {
                return false;
            }

            element = element[index];
            bracketIndex = part.IndexOf('[', bracketEnd + 1);
        }

        return true;
    }

    private static object? ToSensorValue(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => LimitState(element.GetString() ?? string.Empty),
            JsonValueKind.Number when element.TryGetInt64(out var longValue) => longValue,
            JsonValueKind.Number when element.TryGetDouble(out var doubleValue) => doubleValue,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.Array or JsonValueKind.Object => LimitState(element.GetRawText()),
            _ => null
        };
    }

    private static string NormalizeDriveRoot(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length == 1 && char.IsLetter(trimmed[0]))
        {
            return $"{trimmed}:\\";
        }

        if (trimmed.Length == 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
        {
            return $"{trimmed}\\";
        }

        return trimmed;
    }

    private static bool RegistryKeyExists(RegistryHive hive, string path)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(path);
            return key is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool RegistryValueExists(RegistryHive hive, string path, string valueName)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var key = root.OpenSubKey(path);
            return key?.GetValue(valueName) is not null;
        }
        catch
        {
            return false;
        }
    }

    private static string LimitState(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= 255 ? trimmed : $"{trimmed[..252]}...";
    }

    /// <summary>
    /// The boot time as the kernel keeps it. The service and the tray app both publish this
    /// sensor; "now minus the tick count" gave each a value a few milliseconds apart, and
    /// Home Assistant recorded the two, rounded to different seconds, as a change every
    /// few seconds. The kernel's value is the same in both processes, and it follows
    /// clock adjustments the way the tick count does.
    /// </summary>
    private static DateTimeOffset ReadBootTime()
    {
        var info = new SystemTimeOfDayInformation();
        var status = NtQuerySystemInformation(SystemTimeOfDayInformationClass, ref info, Marshal.SizeOf<SystemTimeOfDayInformation>(), out _);
        return status == 0 && info.BootTime > 0
            ? DateTimeOffset.FromFileTime(info.BootTime)
            : ReadBootTimeFromTicks();
    }

    private static DateTimeOffset ReadBootTimeFromTicks()
    {
        var bootTime = DateTimeOffset.Now.AddMilliseconds(-Environment.TickCount64);
        return new DateTimeOffset(bootTime.Ticks - bootTime.Ticks % TimeSpan.TicksPerSecond, bootTime.Offset);
    }

    private const int SystemTimeOfDayInformationClass = 3;

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int informationClass, ref SystemTimeOfDayInformation information, int length, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idleTime, out FileTime kernelTime, out FileTime userTime);

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, uint inputBufferLength, out uint outputBuffer, uint outputBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    // CF_UNICODETEXT: Windows offers text of the older kinds under it too.
    private const uint ClipboardUnicodeText = 13;

    [DllImport("user32.dll")]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowText(IntPtr handle, StringBuilder text, int count);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetLastInputInfo(ref LastInputInfo lastInputInfo);

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    // destAddr is an IPv4 address in network byte order.
    [DllImport("iphlpapi.dll")]
    private static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    // 0 (ERROR_SUCCESS) for a packaged process; APPMODEL_ERROR_NO_PACKAGE for a desktop one.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(IntPtr process, ref uint length, StringBuilder familyName);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr server,
        uint sessionId,
        WtsInfoClass infoClass,
        out IntPtr buffer,
        out uint bytesReturned);

    [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
    private static extern bool WTSEnumerateSessions(
        IntPtr server,
        uint reserved,
        uint version,
        out IntPtr sessions,
        out int count);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;

        public ulong ToUInt64()
        {
            return ((ulong)HighDateTime << 32) | LowDateTime;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTimeOfDayInformation
    {
        public long BootTime;
        public long CurrentTime;
        public long TimeZoneBias;
        public uint TimeZoneId;
        public uint Reserved;
        public ulong BootTimeBias;
        public ulong SleepTimeBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    private enum WtsInfoClass
    {
        UserName = 5,
        DomainName = 7,
        ConnectState = 8,
        ClientProtocolType = 16,
        SessionInfoEx = 25
    }

    // WTSINFOEXW: a DWORD Level, then the level 1 data, which holds LARGE_INTEGERs and so
    // starts at 8: SessionId, SessionState, then SessionFlags.
    private const int WtsInfoExFlagsOffset = 16;

    private enum WtsConnectState
    {
        Active = 0,
        Connected = 1,
        ConnectQuery = 2,
        Shadow = 3,
        Disconnected = 4,
        Idle = 5,
        Listen = 6,
        Reset = 7,
        Down = 8,
        Init = 9
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo
    {
        public uint SessionId;
        public IntPtr WinStationName;
        public WtsConnectState State;
    }
}

internal sealed record SystemMetricsMessage(
    [property: JsonPropertyName("cpu_usage")] double CpuUsage,
    [property: JsonPropertyName("memory_usage")] double MemoryUsage,
    [property: JsonPropertyName("memory_available")] long MemoryAvailableMb,
    [property: JsonPropertyName("system_drive_free_percent")] double SystemDriveFreePercent,
    [property: JsonPropertyName("system_drive")] double SystemDriveFreeGb,
    [property: JsonPropertyName("uptime_seconds")] long UptimeSeconds,
    [property: JsonPropertyName("active_window")] string? ActiveWindow,
    [property: JsonPropertyName("active_process")] string? ActiveProcess,
    [property: JsonPropertyName("foreground_app_title")] string? ForegroundAppTitle,
    [property: JsonPropertyName("volume")] int? Volume,
    [property: JsonPropertyName("muted")] bool? Muted,
    [property: JsonPropertyName("audio_output_device")] string? AudioOutputDevice,
    [property: JsonPropertyName("microphone_muted")] bool? MicrophoneMuted,
    [property: JsonPropertyName("battery_level")] int? BatteryLevel,
    [property: JsonPropertyName("power_status")] string PowerStatus,
    [property: JsonPropertyName("battery_time_remaining")] long? BatteryTimeRemaining,
    [property: JsonPropertyName("monitor_power_state")] string? MonitorPowerState,
    [property: JsonPropertyName("active_display")] string? ActiveDisplay,
    [property: JsonPropertyName("network_address")] string NetworkAddress,
    [property: JsonPropertyName("vpn_connected")] bool VpnConnected,
    [property: JsonPropertyName("wifi_ssid")] string WifiSsid,
    [property: JsonPropertyName("wifi_signal")] int? WifiSignal,
    [property: JsonPropertyName("idle_time_seconds")] long? IdleTimeSeconds,
    [property: JsonPropertyName("session_locked")] bool? SessionLocked,
    [property: JsonPropertyName("user_present")] bool? UserPresent,
    [property: JsonPropertyName("clipboard_text_available")] bool? ClipboardTextAvailable,
    [property: JsonPropertyName("camera_in_use")] bool? CameraInUse,
    [property: JsonPropertyName("microphone_in_use")] bool? MicrophoneInUse,
    [property: JsonPropertyName("audio_sessions")] int? AudioSessions,
    [property: JsonPropertyName("audio_output_devices")] IReadOnlyList<string>? AudioOutputDevices,
    [property: JsonPropertyName("audio_input_device")] string? AudioInputDevice,
    [property: JsonPropertyName("audio_input_devices")] IReadOnlyList<string>? AudioInputDevices,
    [property: JsonPropertyName("display_brightness")] int? DisplayBrightness,
    [property: JsonPropertyName("display_brightness_supported")] bool? DisplayBrightnessSupported,
    [property: JsonPropertyName("gpu_usage")] double? GpuUsage,
    [property: JsonPropertyName("drive_health")] string? DriveHealth,
    [property: JsonPropertyName("drive_space")] double? DriveSpace,
    [property: JsonPropertyName("print_jobs")] int? PrintJobs,
    [property: JsonPropertyName("session_state")] string SessionState,
    [property: JsonPropertyName("logged_in_user")] string LoggedInUser,
    [property: JsonPropertyName("logged_in_users")] int LoggedInUsers,
    [property: JsonPropertyName("rdp_sessions")] int RdpSessions,
    [property: JsonPropertyName("pending_reboot")] bool PendingReboot,
    [property: JsonPropertyName("sleep_blocked")] bool? SleepBlocked,
    [property: JsonPropertyName("windows_update_pending")] bool? WindowsUpdatePending,
    [property: JsonPropertyName("bluetooth_enabled")] bool BluetoothEnabled,
    [property: JsonPropertyName("event_log_errors_recent")] int EventLogErrorsRecent,
    [property: JsonPropertyName("last_shutdown_reason")] string LastShutdownReason,
    [property: JsonPropertyName("last_wake_reason")] string? LastWakeReason,
    [property: JsonPropertyName("boot_time")] DateTimeOffset BootTime,
    [property: JsonPropertyName("custom_sensors")] IReadOnlyList<CustomSensorState> CustomSensors,
    [property: JsonPropertyName("attributes")] IReadOnlyDictionary<string, IReadOnlyDictionary<string, object?>> Attributes,
    [property: JsonPropertyName("updated_at")] DateTimeOffset UpdatedAt)
{
    // The two renamed sensors under their keys of before as well, for an integration from
    // before 10.9.2-beta.5 (BuiltInSensorCatalog.RenamedKeys); a newer one reads the new keys.
    [JsonPropertyName("memory_available_mb")]
    public long MemoryAvailableMbLegacy => MemoryAvailableMb;

    /// <summary>
    /// The volume and mute of the audio devices chosen for Home Assistant that are there now;
    /// null (left out) when none is chosen, and from the service, which has no audio.
    /// </summary>
    [JsonPropertyName("audio_device_levels")]
    public IReadOnlyList<Media.AudioDeviceLevel>? AudioDeviceLevels { get; init; }

    [JsonPropertyName("system_drive_free_gb")]
    public double SystemDriveFreeGbLegacy => SystemDriveFreeGb;
}

internal sealed record NetworkAddressInfo(
    [property: JsonPropertyName("adapter")] string Adapter,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("address")] string Address);

internal sealed record DisplayInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("primary")] bool Primary,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y);

internal sealed record EventLogErrorInfo(
    [property: JsonPropertyName("log")] string Log,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("event_id")] int EventId,
    [property: JsonPropertyName("level")] string Level,
    [property: JsonPropertyName("created_at")] DateTime CreatedAt);

internal sealed record PowerRequestInfo(
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("blocking")] bool Blocking);

internal sealed record GpuInfo(
    double Usage,
    IReadOnlyDictionary<string, double> Engines,
    double? NpuUsage,
    long? MemoryDedicatedMb,
    long? MemorySharedMb,
    IReadOnlyList<GpuAdapterInfo> Adapters,
    // The busiest adapter, the one the top-level values follow; null when it is not known.
    string? Name = null);

internal sealed record GpuAdapterInfo(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("memory_mb")] long? MemoryMb,
    // Null when the adapter could not be matched to its performance counters.
    [property: JsonPropertyName("usage")] double? Usage,
    [property: JsonPropertyName("engines")] IReadOnlyDictionary<string, double>? Engines,
    [property: JsonPropertyName("memory_dedicated_mb")] long? MemoryDedicatedMb,
    [property: JsonPropertyName("memory_shared_mb")] long? MemorySharedMb)
{
    // The same in gigabytes; the _mb ones stay for the sensors people already built on them.
    [JsonPropertyName("memory_gb")]
    public double? MemoryGb => SystemMetricsService.MbToGb(MemoryMb);

    [JsonPropertyName("memory_dedicated_gb")]
    public double? MemoryDedicatedGb => SystemMetricsService.MbToGb(MemoryDedicatedMb);

    [JsonPropertyName("memory_shared_gb")]
    public double? MemorySharedGb => SystemMetricsService.MbToGb(MemorySharedMb);
}

internal sealed record WakeInfo(
    string Summary,
    string Source,
    string Kind,
    DateTime? CreatedAt,
    long? DurationSeconds,
    bool? SleepEntered,
    string Detail)
{
    public static WakeInfo None { get; } = new(string.Empty, string.Empty, string.Empty, null, null, null, string.Empty);
}

internal sealed record ShutdownInfo(
    string Summary,
    string Reason,
    DateTime? CreatedAt,
    int EventId,
    string Message);

/// <summary>The session that stands for the PC, and whether the choice is to be asked again (see SystemMetricsService.ElectAmong).</summary>
internal sealed record SessionElection(uint Elected, bool Provisional);
