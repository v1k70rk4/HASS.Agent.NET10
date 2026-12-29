using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Http;
using HASS.Agent.Companion.Localization;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Mqtt;
using HASS.Agent.Companion.Runtime;
using HASS.Agent.Companion.SystemCommands;
using HASS.Agent.Companion.SystemStatus;

using HASS.Agent.Companion.Security;

namespace HASS.Agent.Companion.SystemService;

internal sealed class CompanionWindowsService : ServiceBase
{
    private readonly object _runtimeLock = new();
    private AppPaths? _paths;
    private FileLog? _log;
    private SystemCommandService? _systemCommandService;
    private SystemMetricsService? _systemMetricsService;
    private MqttCompanionService? _mqttService;
    private FileSystemWatcher? _settingsWatcher;
    private FileSystemWatcher? _policyWatcher;
    private System.Threading.Timer? _settingsReloadTimer;
    private string? _updatedFrom;
    private string _runningVersion = string.Empty;
    private string? _runtimeSettings;
    private bool _disposed;
    private int _asleep;

    public CompanionWindowsService()
    {
        ServiceName = CompanionServiceManager.ServiceName;
        CanStop = true;
        CanPauseAndContinue = false;
        // Asked for, so that Windows says when it shuts down or goes to sleep: the service then
        // tells Home Assistant that the PC is going away (see OnShutdown and OnPowerEvent).
        CanShutdown = true;
        CanHandlePowerEvent = true;
        AutoLog = true;
    }

    protected override void OnStart(string[] args)
    {
        // Nothing is written as SYSTEM where a user pointed the settings folder, or into a folder
        // a user who is no administrator made there and still has a hold on. The folder's
        // anchor (SettingsAccess.CreateAnchor) keeps it from becoming a link, and an elevated
        // command puts another user's folder aside; this is for a folder no such command got
        // to, or could not put right. The service then does not start, and Windows writes why
        // to the Application log.
        // A folder that is not there is made with its rule and its anchor from the start, open
        // to every user as a silent first install leaves it. Made the usual way it would take
        // ProgramData's rule and be empty for a moment: a user waiting for that could make it
        // a link before the first line of the log is written.
        if (!Directory.Exists(AppPaths.ConfigDirectoryPath))
        {
            SettingsAccess.OpenToEveryone(AppPaths.ConfigDirectoryPath);
        }

        if (!SettingsAccess.IsOfThePc(AppPaths.ConfigDirectoryPath))
        {
            throw new IOException(
                $"{AppPaths.ConfigDirectoryPath} is a link, or was made by a user who is no administrator: the service does not use it as the settings folder. " +
                "Sign the other users of this PC out, or restart it, and run the installer again to put the folder right.");
        }

        _paths = AppPaths.Create();
        _log = new FileLog(_paths.LogFile, "service");
        _log.Info($"Starting {AppIdentity.DisplayName} system service.");

        try
        {
            try
            {
                // The PC's record of the version that last ran, which the tray apps write too.
                LastRunRecord.Prepare();
            }
            catch (Exception ex)
            {
                _log.Warning($"Unable to prepare the record of the version that last ran: {ex.Message}");
            }

            var settings = LoadSettings(_paths, _log);
            ApplyLanguage(settings);
            _updatedFrom = DetectCompletedUpdate(settings);
            _systemCommandService = new SystemCommandService(_log);
            _systemMetricsService = new SystemMetricsService(_log, monitorPowerStateService: null, includeInteractiveMetrics: false);
            _runtimeSettings = WhatTheRuntimeUses(settings);
            StartRuntime(settings);
            StartSettingsWatcher();
        }
        catch (Exception ex)
        {
            _log?.Error(ex, "Unable to start system service.");
            DisposeRuntime();
            throw;
        }
    }

    protected override void OnStop()
    {
        _log?.Info($"Stopping {AppIdentity.DisplayName} system service.");

        try
        {
            StopSettingsWatcher();
            StopRuntime();
        }
        finally
        {
            DisposeRuntime();
        }
    }

    /// <summary>
    /// Windows is shutting down. A service is not stopped then, it is ended: this is the moment
    /// to say that the PC is going away. Nothing else is done, there is no time for it.
    /// </summary>
    protected override void OnShutdown()
    {
        SayGoodbye("Windows is shutting down");
    }

    /// <summary>
    /// The PC goes to sleep or into hibernation, which is also what a shutdown with fast startup
    /// is for a service: it is not stopped, only frozen, and closes no connection.
    /// </summary>
    protected override bool OnPowerEvent(PowerBroadcastStatus powerStatus)
    {
        switch (powerStatus)
        {
            case PowerBroadcastStatus.Suspend:
                Interlocked.Exchange(ref _asleep, 1);
                SayGoodbye("The PC is going to sleep");
                break;
            case PowerBroadcastStatus.ResumeAutomatic:
            case PowerBroadcastStatus.ResumeSuspend:
                // Windows tells of a wake-up twice when somebody is at the PC: said once.
                if (Interlocked.Exchange(ref _asleep, 0) == 1)
                {
                    SayBack("The PC woke up");
                }

                break;
        }

        return true;
    }

    // Windows waits for these to return, and not for long. Run on a thread of the pool, and
    // left to finish alone when the word is slow.
    private void SayGoodbye(string why)
    {
        try
        {
            var runtime = _mqttService;
            if (runtime is not null)
            {
                Task.Run(() => runtime.SayGoodbyeAsync(why, MqttCompanionService.GoodbyePatience))
                    .Wait(MqttCompanionService.GoodbyePatience + TimeSpan.FromMilliseconds(500));
            }
        }
        catch (Exception ex)
        {
            _log?.Debug($"{why}: {ex.Message}");
        }
    }

    private void SayBack(string why)
    {
        var runtime = _mqttService;
        if (runtime is not null)
        {
            _ = Task.Run(() => runtime.SayBackAsync(why, TimeSpan.FromSeconds(5)));
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _disposed = true;
            StopSettingsWatcher();
            DisposeRuntime();
        }

        base.Dispose(disposing);
    }

    private void StartSettingsWatcher()
    {
        if (_paths is null || _log is null)
        {
            return;
        }

        _settingsReloadTimer = new System.Threading.Timer(
            _ => ReloadSettings(),
            state: null,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        _settingsWatcher = new FileSystemWatcher(_paths.ConfigDirectory)
        {
            Filter = Path.GetFileName(_paths.SettingsFile),
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            EnableRaisingEvents = true
        };

        _settingsWatcher.Changed += ScheduleSettingsReload;
        _settingsWatcher.Created += ScheduleSettingsReload;
        _settingsWatcher.Renamed += ScheduleSettingsReload;

        // An approval arrives after the settings were saved (once the user said yes to the
        // prompt), so a new policy reloads the settings too.
        var policyFolder = Path.GetDirectoryName(ServicePolicy.DefaultPath);
        if (policyFolder is not null && Directory.Exists(policyFolder))
        {
            _policyWatcher = new FileSystemWatcher(policyFolder)
            {
                Filter = ServicePolicy.FileName,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
                EnableRaisingEvents = true
            };
            _policyWatcher.Changed += ScheduleSettingsReload;
            _policyWatcher.Created += ScheduleSettingsReload;
            _policyWatcher.Renamed += ScheduleSettingsReload;
            _policyWatcher.Deleted += ScheduleSettingsReload;
        }
    }

    private void ScheduleSettingsReload(object sender, FileSystemEventArgs args)
    {
        if (_disposed)
        {
            return;
        }

        _settingsReloadTimer?.Change(TimeSpan.FromSeconds(1), Timeout.InfiniteTimeSpan);
    }

    private void ReloadSettings()
    {
        if (_disposed || _paths is null || _log is null)
        {
            return;
        }

        try
        {
            // Timer callbacks can overlap: the comparison and the restart are one step, so a
            // second callback sees what the first one started.
            lock (_runtimeLock)
            {
                var settings = LoadSettings(_paths, _log);
                var uses = WhatTheRuntimeUses(settings);
                if (uses == _runtimeSettings)
                {
                    // The tray app's own bookkeeping (the version it last ran, after an
                    // update): a restart would only drop and rebuild the connection.
                    _log.Debug("Settings file written; nothing the service uses changed.");
                    return;
                }

                _log.Info("Settings changed; reloading system service runtime.");
                ApplyLanguage(settings);
                // MQTT turned off: the runtime that goes still has the broker, and takes what
                // it kept there off it as it stops; the new one would never connect to do so.
                StopRuntime(leaveBroker: !settings.MqttEnabled);
                _runtimeSettings = uses;
                StartRuntime(settings);
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Unable to reload system service settings.");
        }
    }

    /// <summary>
    /// The shared settings, with what the service policy does not approve taken away from the
    /// service: anyone who can log on to this PC can write the settings, and this runs as SYSTEM.
    /// </summary>
    private static CompanionSettings LoadSettings(AppPaths paths, FileLog log)
    {
        var settings = SettingsStore.LoadOrCreate(paths, log);
        var restricted = ServicePolicy.Load(ServicePolicy.DefaultPath).Restrict(settings);
        if (restricted.Count > 0)
        {
            log.Warning(
                $"Not run by the service, as no administrator approved them: {string.Join(", ", restricted)}. " +
                "Save the settings in the app and approve the prompt to let the service run them.");
        }

        ServicePolicy.DropTrayAppCommands(settings);

        return settings;
    }

    /// <summary>
    /// What the service's runtime is built from: the settings as loaded (the policy already
    /// applied), without what only the tray app keeps there for itself.
    /// </summary>
    internal static string WhatTheRuntimeUses(CompanionSettings settings)
    {
        var (lastRun, decided, declined) = (settings.LastRunVersion, settings.SettingsAccessDecided, settings.HaApiOwnUserDeclined);
        settings.LastRunVersion = string.Empty;
        settings.SettingsAccessDecided = false;
        settings.HaApiOwnUserDeclined = false;
        try
        {
            return JsonSerializer.Serialize(settings);
        }
        finally
        {
            settings.LastRunVersion = lastRun;
            settings.SettingsAccessDecided = decided;
            settings.HaApiOwnUserDeclined = declined;
        }
    }

    private void StopSettingsWatcher()
    {
        _settingsReloadTimer?.Dispose();
        _settingsReloadTimer = null;

        if (_policyWatcher is not null)
        {
            _policyWatcher.EnableRaisingEvents = false;
            _policyWatcher.Dispose();
            _policyWatcher = null;
        }

        if (_settingsWatcher is not null)
        {
            _settingsWatcher.EnableRaisingEvents = false;
            _settingsWatcher.Dispose();
            _settingsWatcher = null;
        }
    }

    private void StartRuntime(CompanionSettings settings)
    {
        if (_log is null || _systemCommandService is null)
        {
            return;
        }

        _mqttService = new MqttCompanionService(
            settings,
            new NullNotificationSink(),
            mediaSessionService: null,
            _systemMetricsService,
            _systemCommandService,
            CompanionRuntimeRole.Service,
            _log)
        {
            SettingsFile = _paths?.SettingsFile
        };

        if (_updatedFrom is not null)
        {
            _mqttService.NotifyUpdateCompleted(_updatedFrom);
            _mqttService.UpdateCompletionHandled = RecordServiceVersion;
        }

        _mqttService.Start();
    }

    /// <summary>
    /// The version the service ran as before this start, when it differs from the current
    /// one: an update was installed in between. The service tells Home Assistant, whether a
    /// tray app runs or not: it has every right, and the tray app may have few (kiosk mode).
    /// A tray app reports the update only while the service is not running; when it did,
    /// the PC's record (LastRunRecord) already has this version, and there is nothing left
    /// to report.
    /// The service's last version lives in a value of its own (UpdateMarkers), so the service
    /// never has to write settings.json (the tray app owns that, and a write reloads the
    /// runtime). The new version is only recorded once the notification is dealt with, so a
    /// restart while Home Assistant is unreachable does not lose it.
    /// The installer's own note (UpdatedFrom) comes first: it names the version it replaced
    /// whatever that version was, also one that predates this bookkeeping, or one installed
    /// again after a newer one had already been recorded here.
    /// </summary>
    private string? DetectCompletedUpdate(CompanionSettings settings)
    {
        if (_paths is null)
        {
            return null;
        }

        _runningVersion = settings.SoftwareVersion;
        // The files of the versions before 10.12 go at every start, whichever way the
        // bookkeeping below ends; what the version file said is kept for the fallback.
        var legacyVersion = TakeLegacyVersionFile(_paths);
        if (LastRunRecord.Read() == settings.SoftwareVersion)
        {
            // Reported already: by a tray app while the service was not running, or by the
            // service before a restart.
            RecordServiceVersion();
            return null;
        }

        try
        {
            var replaced = UpdateMarkers.ReadUpdatedFrom();
            if (replaced is not null && replaced != settings.SoftwareVersion)
            {
                _log?.Info($"Service updated from {replaced} to {settings.SoftwareVersion} (installer).");
                return replaced;
            }

            UpdateMarkers.ClearUpdatedFrom();

            // Before any record of the service's own, the old file's version, then the tray
            // app's: the best there is.
            var previous = UpdateMarkers.ReadServiceVersion() ?? legacyVersion ?? settings.LastRunVersion;
            if (previous == settings.SoftwareVersion)
            {
                return null;
            }

            if (string.IsNullOrEmpty(previous))
            {
                // Nothing to compare with: a first install, nothing to report.
                UpdateMarkers.WriteServiceVersion(settings.SoftwareVersion);
                return null;
            }

            _log?.Info($"Service updated from {previous} to {settings.SoftwareVersion}.");
            return previous;
        }
        catch (Exception ex)
        {
            _log?.Warning($"Unable to track the service version: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The "service-version" file the versions before 10.12 kept in the settings folder: its
    /// content when it is a version (no more than a version's length is read: every user
    /// could write the file, and a version is at most 64 characters), put in the registry
    /// before the file goes, so a restart cannot lose it; the file goes either way, with the
    /// installer's old "updated-from" note, which is not read at all.
    /// </summary>
    private static string? TakeLegacyVersionFile(AppPaths paths)
    {
        var versionFile = Path.Combine(paths.ConfigDirectory, "service-version");
        string? version = null;
        try
        {
            if (File.Exists(versionFile))
            {
                var buffer = new byte[65];
                int read;
                using (var stream = new FileStream(versionFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    // The whole file, or the first 65 bytes of a longer one: a short read
                    // must not pass a prefix off as the file.
                    read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
                }

                if (read <= 64)
                {
                    var text = Encoding.UTF8.GetString(buffer, 0, read).Trim('\uFEFF', ' ', '\r', '\n', '\t');
                    version = LastRunRecord.IsVersion(text) ? text : null;
                }

                if (version is not null && UpdateMarkers.ReadServiceVersion() is null)
                {
                    UpdateMarkers.WriteServiceVersion(version);
                }

                File.Delete(versionFile);
            }
        }
        catch (Exception)
        {
            // Left as it is: read again at the next start.
        }

        try
        {
            File.Delete(Path.Combine(paths.ConfigDirectory, "updated-from"));
        }
        catch (Exception)
        {
            // Left as it is.
        }

        return version;
    }

    /// <summary>The finished update was reported: this version is now the known one, for the service and for the tray apps.</summary>
    private void RecordServiceVersion()
    {
        _updatedFrom = null;
        if (_paths is null)
        {
            return;
        }

        if (!LastRunRecord.TryWrite(_runningVersion))
        {
            _log?.Warning("Unable to write the record of the version that last ran; a tray app started without the service may report this update again.");
        }

        try
        {
            UpdateMarkers.WriteServiceVersion(_runningVersion);
            UpdateMarkers.ClearUpdatedFrom();
        }
        catch (Exception ex)
        {
            _log?.Warning($"Unable to record the service version: {ex.Message}");
        }
    }

    private void StopRuntime(bool leaveBroker = false)
    {
        _mqttService?.StopAsync(publishOffline: true, leaveBroker).GetAwaiter().GetResult();
        _mqttService?.Dispose();
        _mqttService = null;
    }

    private static void ApplyLanguage(CompanionSettings settings)
    {
        Strings.Language = settings.Language;
        Strings.HaLanguage = settings.HaLanguage;
    }

    private void DisposeRuntime()
    {
        StopRuntime();

        _systemMetricsService?.Dispose();
        _systemMetricsService = null;

        _systemCommandService?.Dispose();
        _systemCommandService = null;

        _log?.Dispose();
        _log = null;
    }
}
