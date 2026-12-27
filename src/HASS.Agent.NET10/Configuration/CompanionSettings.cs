using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using HASS.Agent.Companion.Media;
using HASS.Agent.Companion.Runtime;
using HASS.Agent.Companion.Security;
using HASS.Agent.Companion.SystemCommands;
using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Configuration;

/// <summary>
/// The update proxy's settings field by field, compared as such (two different proxies never
/// look alike). The password only as its protected text.
/// </summary>
internal readonly record struct UpdateProxyFields(bool Custom, string Address, bool Login, string User, string PasswordProtected)
{
    /// <summary>Not the fields: it would print the protected password.</summary>
    public override string ToString() => nameof(UpdateProxyFields);
}

/// <summary>
/// What an update check is made with, taken when it starts: the channel, the proxy, and the
/// moment (a Stopwatch timestamp), so of two checks the one started later wins whichever ends first.
/// </summary>
internal readonly record struct UpdateCheckOrigin(bool Beta, UpdateProxyFields Proxy, long StartedAt);

internal sealed class CompanionSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;

    public string SerialNumber { get; set; } = string.Empty;

    /// <summary>
    /// The local HTTP API (notifications from Home Assistant without MQTT or the HA API). Off
    /// unless turned on: nothing listens on the port and there is no key while it is off.
    /// </summary>
    public bool LocalApiEnabled { get; set; }

    public string BindHost { get; set; } = "0.0.0.0";

    public int Port { get; set; } = 5115;

    /// <summary>The bearer key of the local HTTP API; made when it is turned on, dropped when it is off.</summary>
    public string ApiKey { get; set; } = string.Empty;

    public bool ShowStartupNotification { get; set; }

    public bool DangerZoneEnabled { get; set; }

    public bool BetaUpdatesEnabled { get; set; }

    /// <summary>
    /// About page: an update is installed only at this PC. An install asked for from Home
    /// Assistant (the update entity's button, on either transport) is refused before anything
    /// is downloaded; the checks and the About page work as before.
    /// </summary>
    public bool RemoteUpdateInstallBlocked { get; set; }

    /// <summary>
    /// Sets <see cref="RemoteUpdateInstallBlocked"/> and saves it. The service reads the switch
    /// from the file, so a value that could not be saved is taken back: what this app holds is
    /// never something the file does not say. Returns what went wrong, or null.
    /// </summary>
    internal Exception? TrySetRemoteUpdateInstallBlocked(bool blocked, Action<CompanionSettings> save)
    {
        var before = RemoteUpdateInstallBlocked;
        RemoteUpdateInstallBlocked = blocked;
        try
        {
            save(this);
            return null;
        }
        catch (Exception ex)
        {
            RemoteUpdateInstallBlocked = before;
            return ex;
        }
    }

    /// <summary>
    /// About page: the update checks and downloads (GitHub, the app's only traffic to the
    /// internet) go through <see cref="UpdateProxyAddress"/> instead of the proxy Windows is
    /// set to. The address is kept when this is off, so switching back does not lose it.
    /// </summary>
    public bool UpdateProxyCustom { get; set; }

    /// <summary>The proxy for the updates when <see cref="UpdateProxyCustom"/>: http://host:port.</summary>
    public string UpdateProxyAddress { get; set; } = string.Empty;

    /// <summary>The proxy asks for a user name and a password (either proxy: Windows' or the one set here).</summary>
    public bool UpdateProxyLogin { get; set; }

    public string UpdateProxyUser { get; set; } = string.Empty;

    public string UpdateProxyPasswordProtected { get; set; } = string.Empty;

    public string GetUpdateProxyPassword()
    {
        return ProtectedSecretStore.Unprotect(UpdateProxyPasswordProtected, SerialNumber);
    }

    public void SetUpdateProxyPassword(string password)
    {
        UpdateProxyPasswordProtected = ProtectUpdateProxyPassword(password);
    }

    /// <summary>The text <see cref="UpdateProxyPasswordProtected"/> would hold; DPAPI may throw.</summary>
    internal string ProtectUpdateProxyPassword(string password) =>
        string.IsNullOrEmpty(password) ? string.Empty : ProtectedSecretStore.Protect(password, SerialNumber);

    /// <summary>
    /// The proxy settings, to tell whether an update check's answer came through the proxy set
    /// now. Taken under <see cref="SettingsStore.Gate"/> together with the proxy itself.
    /// </summary>
    internal UpdateProxyFields UpdateProxyKey() =>
        new(UpdateProxyCustom, UpdateProxyAddress, UpdateProxyLogin, UpdateProxyUser, UpdateProxyPasswordProtected);

    /// <summary>An update check that starts now; taken under <see cref="SettingsStore.Gate"/> with the proxy.</summary>
    internal UpdateCheckOrigin UpdateCheckOrigin() =>
        new(BetaUpdatesEnabled, UpdateProxyKey(), System.Diagnostics.Stopwatch.GetTimestamp());

    /// <summary>Danger Zone: the fast sensor interval may go below 5 seconds, down to 1.</summary>
    public bool FastSensorsUnlocked { get; set; }

    public const int FastSensorIntervalFloor = 5;

    public const int FastSensorIntervalUnlockedFloor = 1;

    /// <summary>The lowest fast interval the settings allow right now.</summary>
    [JsonIgnore]
    public int FastSensorIntervalMinimum => FastSensorsUnlocked ? FastSensorIntervalUnlockedFloor : FastSensorIntervalFloor;

    // Someone answered "who may use HASS.Agent on this PC" (SettingsAccessForm): not asked again.
    public bool SettingsAccessDecided { get; set; }

    /// <summary>"Don't ask again" on the offer of a Home Assistant user of this PC's own.</summary>
    public bool HaApiOwnUserDeclined { get; set; }

    /// <summary>Taking over the classic HASS.Agent's settings was offered once (or done): not offered again.</summary>
    public bool ClassicImportOffered { get; set; }

    /// <summary>Version of the previous run — used to detect a completed update on startup.</summary>
    public string LastRunVersion { get; set; } = string.Empty;

    public bool AutoStartOnLogin { get; set; }

    /// <summary>
    /// Where LibreHardwareMonitor's "Remote Web Server" listens, for custom sensors of the
    /// LibreHardwareMonitor type. Set from the sensor editor's Connection button.
    /// </summary>
    public string LibreHardwareMonitorUrl { get; set; } = SystemStatus.LibreHardwareMonitorClient.DefaultUrl;

    /// <summary>Only when LibreHardwareMonitor's web server is set to ask for a login.</summary>
    public string LibreHardwareMonitorUser { get; set; } = string.Empty;

    public string LibreHardwareMonitorPasswordProtected { get; set; } = string.Empty;

    public string GetLibreHardwareMonitorPassword()
    {
        return ProtectedSecretStore.Unprotect(LibreHardwareMonitorPasswordProtected, SerialNumber);
    }

    public void SetLibreHardwareMonitorPassword(string password)
    {
        LibreHardwareMonitorPasswordProtected = string.IsNullOrEmpty(password)
            ? string.Empty
            : ProtectedSecretStore.Protect(password, SerialNumber);
    }

    /// <summary>Hands the connection settings to the reader the custom sensors use.</summary>
    public void ApplyLibreHardwareMonitor()
    {
        SystemStatus.LibreHardwareMonitorClient.Configure(
            LibreHardwareMonitorUrl,
            LibreHardwareMonitorUser,
            GetLibreHardwareMonitorPassword());
    }

    /// <summary>The page of the dashboard popup (a web view above the tray); empty = not set up.</summary>
    public string WebViewUrl { get; set; } = string.Empty;

    public int WebViewWidth { get; set; } = 420;

    public int WebViewHeight { get; set; } = 640;

    /// <summary>A left click on the tray icon opens the dashboard popup.</summary>
    public bool WebViewOnTrayClick { get; set; }

    /// <summary>
    /// The dashboard popup keeps its page loaded while it is out of sight: it comes up at once
    /// and where it was left, and the page stays in memory for as long as the app runs.
    /// </summary>
    public bool WebViewKeepLoaded { get; set; }

    public string Language { get; set; } = DetectSystemLanguage();

    public string HaLanguage { get; set; } = "en";

    /// <summary>The app's language for the language of Windows; English when the app has none for it.</summary>
    private static string NormalizeLanguage(string? language) =>
        language is not null && System.Text.RegularExpressions.Regex.IsMatch(language, @"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")
            ? language
            : Localization.Strings.English;

    internal static string DetectSystemLanguage() => Localization.Strings.LanguageForCulture(CultureInfo.CurrentUICulture);

    public string Manufacturer { get; set; } = "v1k70rk4";

    public string Model { get; set; } = AppIdentity.DisplayName;

    public string SoftwareVersion { get; set; } = GetSoftwareVersion();

    /// <summary>
    /// Prefers the informational version so pre-release suffixes (10.3.0-beta.1)
    /// survive — the assembly version would truncate them to 10.3.0.
    /// </summary>
    private static string GetSoftwareVersion()
    {
        var assembly = typeof(CompanionSettings).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var buildIndex = info.IndexOf('+');
            return buildIndex >= 0 ? info[..buildIndex] : info;
        }

        return assembly.GetName().Version?.ToString(3) ?? "10.3.0";
    }

    public bool MqttEnabled { get; set; }

    public string MqttHost { get; set; } = "homeassistant.local";

    public int MqttPort { get; set; } = 1883;

    public string MqttUsername { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string MqttPassword { get; set; } = string.Empty;

    public string MqttPasswordProtected { get; set; } = string.Empty;

    public bool MqttUseTls { get; set; }

    public bool MqttRetainDiscovery { get; set; } = true;

    public bool HaApiEnabled { get; set; }

    public string HaApiUrl { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string HaApiToken { get; set; } = string.Empty;

    public string HaApiTokenProtected { get; set; } = string.Empty;

    public bool MqttNotificationsEnabled { get; set; } = true;

    /// <summary>How a notification is shown: <see cref="NotificationStyles"/>.</summary>
    public string NotificationStyle { get; set; } = NotificationStyles.Toast;

    /// <summary>
    /// The monitor the app's own notification window opens on: null for the primary one, else
    /// the one with the mouse pointer or a chosen one (<see cref="NotificationMonitors"/>).
    /// </summary>
    public NotificationMonitorChoice? NotificationMonitor { get; set; }

    /// <summary>Where on its monitor the app's own notification window stands: <see cref="NotificationPositions"/>.</summary>
    public string NotificationPosition { get; set; } = NotificationPositions.BottomRight;

    /// <summary>How big the app's own notification window is: <see cref="NotificationSizes"/>.</summary>
    public string NotificationSize { get; set; } = NotificationSizes.Normal;

    /// <summary>A name of the user's own above the app's Windows notifications instead of the app's.</summary>
    public bool CustomNotificationNameEnabled { get; set; }

    public string CustomNotificationName { get; set; } = string.Empty;

    public const int MaxNotificationNameLength = 64;

    /// <summary>The name to show, or null for the app's own.</summary>
    [JsonIgnore]
    public string? EffectiveNotificationName =>
        CustomNotificationNameEnabled && !string.IsNullOrWhiteSpace(CustomNotificationName) ? CustomNotificationName.Trim() : null;

    public bool MqttMediaPlayerEnabled { get; set; } = true;

    /// <summary>The cover of what is playing goes to Home Assistant along with the media player's state.</summary>
    public bool MediaPlayerCoverArtEnabled { get; set; } = true;

    /// <summary>
    /// The output device whose volume and mute the media player, the Volume and Muted sensors and
    /// the volume commands work with; null for the Windows default, followed when it changes.
    /// The device is kept by its Windows endpoint id, which tells two devices of one name apart,
    /// and by its name, which decides only when Windows does not have the id at all (settings
    /// from another PC). The two are one setting: read, saved and merged with another app's
    /// save together, so an id is never left with another device's name.
    /// </summary>
    public AudioDeviceChoice? VolumeDevice { get; set; }

    /// <summary>
    /// The outputs and microphones whose volume and mute Home Assistant gets entities of their own
    /// for (<see cref="Media.AudioLevelDevices"/>). None by default: a PC can have a dozen.
    /// </summary>
    public List<AudioLevelDevice> AudioLevelDevices { get; set; } = [];

    /// <summary>
    /// An announcement from Home Assistant (play_media with announce) is heard: the PC is unmuted and set
    /// to <see cref="AnnouncementVolume"/> while it plays, then the volume and the mute go back to what they were.
    /// </summary>
    public bool AnnouncementVolumeEnabled { get; set; } = true;

    public int AnnouncementVolume { get; set; } = DefaultAnnouncementVolume;

    public const int DefaultAnnouncementVolume = 70;

    /// <summary>What was playing pauses for the announcement and goes on afterwards.</summary>
    public bool AnnouncementPausesMedia { get; set; } = true;

    /// <summary>
    /// The PC is a Sendspin player of Music Assistant (tray app): it plays what Music Assistant
    /// sends it, in sync with the other players of its group. Off until turned on.
    /// </summary>
    public bool SendspinEnabled { get; set; }

    /// <summary>The player's name in Music Assistant; empty for the device name.</summary>
    public string SendspinPlayerName { get; set; } = string.Empty;

    /// <summary>The output device by its Windows name; empty for the Windows default, followed when it changes.</summary>
    public string SendspinOutputDevice { get; set; } = string.Empty;

    /// <summary>
    /// False (the default): Music Assistant finds the PC on the network and connects to it.
    /// True: the PC connects to <see cref="SendspinServerAddress"/>, for a network where it is not found.
    /// </summary>
    public bool SendspinConnectToServer { get; set; }

    /// <summary>The Music Assistant to connect to: a host, host:port or a ws:// address.</summary>
    public string SendspinServerAddress { get; set; } = string.Empty;

    public const int MaxSendspinNameLength = 64;

    /// <summary>
    /// What the Screenshot command takes: 0 for every monitor in one picture, or one monitor,
    /// counted from 1 in the order Windows lists them.
    /// </summary>
    public int ScreenshotMonitor { get; set; } = ScreenCapture.AllMonitors;

    /// <summary>The screenshot is made no wider than this, in pixels; 0 leaves it as large as the screen.</summary>
    public int ScreenshotMaxWidth { get; set; } = ScreenCapture.DefaultMaxWidth;

    /// <summary>The JPEG quality of the screenshot, 30 to 95.</summary>
    public int ScreenshotQuality { get; set; } = ScreenCapture.DefaultQuality;

    [JsonIgnore]
    public string EffectiveSendspinPlayerName =>
        string.IsNullOrWhiteSpace(SendspinPlayerName) ? DeviceName : SendspinPlayerName.Trim();

    public bool MqttButtonsEnabled { get; set; } = true;

    public bool MqttSystemSensorsEnabled { get; set; } = true;

    public bool MqttServiceSystemSensorsEnabled { get; set; } = true;

    public int FastSensorIntervalSeconds { get; set; } = 10;

    public int NormalSensorIntervalSeconds { get; set; } = 60;

    public int HourlySensorIntervalSeconds { get; set; } = 3600;

    public List<string> TrayAppCommands { get; set; } = SystemCommandCatalog.DefaultTrayAppCommands.ToList();

    public List<string> ServiceCommands { get; set; } = SystemCommandCatalog.DefaultServiceCommands.ToList();

    public List<CustomSensorDefinition> CustomSensors { get; set; } = [];

    public List<CustomCommandDefinition> CustomCommands { get; set; } = [];

    /// <summary>Global key combinations reported to Home Assistant as events (tray app).</summary>
    public List<HotkeyDefinition> Hotkeys { get; set; } = [];

    public List<BuiltInSensorSetting> BuiltInSensors { get; set; } = [];

    [JsonIgnore]
    public string ListenUrl => $"http://{BindHost}:{Port}";

    [JsonIgnore]
    public string MqttClientId => GetMqttClientId("app");

    public string GetMqttClientId(string role)
    {
        var roleSuffix = string.IsNullOrWhiteSpace(role) ? "app" : role.Trim().ToLowerInvariant();
        return $"{AppIdentity.MqttClientIdPrefix}-{SerialNumber}-{roleSuffix}";
    }

    public string GetMqttPassword()
    {
        return ProtectedSecretStore.Unprotect(MqttPasswordProtected, SerialNumber);
    }

    public void SetMqttPassword(string password)
    {
        MqttPasswordProtected = ProtectedSecretStore.Protect(password, SerialNumber);
        MqttPassword = string.Empty;
    }

    public bool MigratePlainTextPassword()
    {
        if (string.IsNullOrEmpty(MqttPassword))
        {
            return false;
        }

        SetMqttPassword(MqttPassword);
        return true;
    }

    public string GetHaApiToken()
    {
        return ProtectedSecretStore.Unprotect(HaApiTokenProtected, SerialNumber);
    }

    public void SetHaApiToken(string token)
    {
        HaApiTokenProtected = ProtectedSecretStore.Protect(token, SerialNumber);
        HaApiToken = string.Empty;
    }

    public bool MigrateHaApiPlainTextToken()
    {
        if (string.IsNullOrEmpty(HaApiToken))
        {
            return false;
        }

        SetHaApiToken(HaApiToken);
        return true;
    }

    public bool MigrateProtectedPasswordToMachineScope()
    {
        if (string.IsNullOrWhiteSpace(MqttPasswordProtected) ||
            ProtectedSecretStore.IsMachineProtected(MqttPasswordProtected))
        {
            return false;
        }

        var password = GetMqttPassword();
        if (string.IsNullOrEmpty(password))
        {
            return false;
        }

        SetMqttPassword(password);
        return true;
    }

    public void Normalize()
    {
        DeviceName = NormalizeText(DeviceName, Environment.MachineName);
        BindHost = NormalizeText(BindHost, "0.0.0.0");
        if (BindHost is "127.0.0.1" or "localhost")
        {
            BindHost = "0.0.0.0";
        }
        Manufacturer = NormalizeText(Manufacturer, "v1k70rk4");
        Model = NormalizeText(Model, AppIdentity.DisplayName);
        SoftwareVersion = GetSoftwareVersion();
        MqttHost = NormalizeText(MqttHost, "homeassistant.local");
        MqttUsername = MqttUsername.Trim();
        HaApiUrl = NormalizeUrl(HaApiUrl);
        UpdateProxyAddress = (UpdateProxyAddress ?? string.Empty).Trim();
        UpdateProxyUser = (UpdateProxyUser ?? string.Empty).Trim();
        // Any well-formed language code stays: a language from a translator's own file is not
        // known to the service, which also loads these settings, and must not be lost there.
        // A language the app turns out not to have shows in English.
        Language = NormalizeLanguage(Language);
        HaLanguage = NormalizeLanguage(HaLanguage);
        NotificationStyle = NotificationStyles.Normalize(NotificationStyle);
        NotificationMonitor = NotificationMonitors.Normalize(NotificationMonitor);
        NotificationPosition = NotificationPositions.Normalize(NotificationPosition);
        NotificationSize = NotificationSizes.Normalize(NotificationSize);
        CustomNotificationName = CustomNotificationName.Trim();
        if (CustomNotificationName.Length > MaxNotificationNameLength)
        {
            CustomNotificationName = CustomNotificationName[..MaxNotificationNameLength];
        }

        if (string.IsNullOrWhiteSpace(SerialNumber))
        {
            SerialNumber = Guid.NewGuid().ToString("N");
        }

        if (!LocalApiEnabled)
        {
            // No key while nothing listens: an export, a backup or a glance at the settings file
            // gives away nothing, and turning the API on makes a fresh one.
            ApiKey = string.Empty;
        }
        else if (string.IsNullOrWhiteSpace(ApiKey))
        {
            // A secret, so from the cryptographic generator: a GUID is only promised to be unique.
            // Same 32 lowercase hex characters as the keys made before.
            ApiKey = RandomNumberGenerator.GetHexString(32, lowercase: true);
        }

        if (Port is < 1 or > 65535)
        {
            Port = 5115;
        }

        if (MqttPort is < 1 or > 65535)
        {
            MqttPort = MqttUseTls ? 8883 : 1883;
        }

        if (AnnouncementVolume is < 1 or > 100)
        {
            AnnouncementVolume = DefaultAnnouncementVolume;
        }

        // A null in the file (an edit by hand) is an empty text, as for the other texts.
        SendspinPlayerName = (SendspinPlayerName ?? string.Empty).Trim();
        if (SendspinPlayerName.Length > MaxSendspinNameLength)
        {
            SendspinPlayerName = SendspinPlayerName[..MaxSendspinNameLength];
        }

        ScreenshotMonitor = Math.Clamp(ScreenshotMonitor, ScreenCapture.AllMonitors, 16);
        ScreenshotMaxWidth = ScreenshotMaxWidth <= 0
            ? 0
            : Math.Clamp(ScreenshotMaxWidth, ScreenCapture.SmallestWidth, ScreenCapture.LargestWidth);
        ScreenshotQuality = ScreenshotQuality <= 0
            ? ScreenCapture.DefaultQuality
            : Math.Clamp(ScreenshotQuality, ScreenCapture.LowestQuality, ScreenCapture.HighestQuality);

        // No name, no device: an id alone would point at a device nobody can see in the window.
        // A null in the file (an edit by hand) is an empty text, as for the other texts.
        var volumeDeviceName = (VolumeDevice?.Name ?? string.Empty).Trim();
        var volumeDeviceId = (VolumeDevice?.Id ?? string.Empty).Trim();
        VolumeDevice = volumeDeviceName.Length == 0 ? null : new AudioDeviceChoice(volumeDeviceId, volumeDeviceName);

        SendspinOutputDevice = (SendspinOutputDevice ?? string.Empty).Trim();
        SendspinServerAddress = (SendspinServerAddress ?? string.Empty).Trim();

        // Below the floor that applies now (5 s, or 1 s with the Danger Zone switch) the value
        // rises to the floor: a 2 s set while unlocked becomes 5 s when the switch goes off.
        FastSensorIntervalSeconds = NormalizeInterval(FastSensorIntervalSeconds, 10, max: 3600, min: FastSensorIntervalUnlockedFloor);
        FastSensorIntervalSeconds = Math.Max(FastSensorIntervalSeconds, FastSensorIntervalMinimum);
        NormalSensorIntervalSeconds = NormalizeInterval(NormalSensorIntervalSeconds, 60, max: 86400);
        HourlySensorIntervalSeconds = NormalizeInterval(HourlySensorIntervalSeconds, 3600, max: 86400);

        TrayAppCommands = NormalizeCommandList(TrayAppCommands, SystemCommandCatalog.DefaultTrayAppCommands);
        ServiceCommands = NormalizeCommandList(ServiceCommands, SystemCommandCatalog.DefaultServiceCommands)
            .Where(command => SystemCommandCatalog.ServiceCapableCommands.Contains(command))
            .ToList();
        CustomSensors = NormalizeCustomSensors(CustomSensors);
        CustomCommands = NormalizeCustomCommands(CustomCommands);
        Hotkeys = NormalizeHotkeys(Hotkeys);
        BuiltInSensors = NormalizeBuiltInSensors(BuiltInSensors);
        AudioLevelDevices = Media.AudioLevelDevices.Normalize(AudioLevelDevices);
        // The volume of a chosen audio device is set by a command too.
        MqttButtonsEnabled = TrayAppCommands.Count > 0 || CustomCommands.Any(command => command.Enabled) || AudioLevelDevices.Count > 0;
    }

    private static string NormalizeText(string value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }

    private static string NormalizeUrl(string value)
    {
        var url = (value ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(url))
        {
            return string.Empty;
        }

        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            url = (IsLocalAddress(url) ? "http://" : "https://") + url;
        }

        return url;
    }

    /// <summary>
    /// Whether an address given without a scheme points into the home network, where Home
    /// Assistant usually answers on plain http. Anything else (a domain on the internet, a
    /// Nabu Casa address) gets https, so the token never goes out unencrypted by a guess.
    /// </summary>
    internal static bool IsLocalAddress(string address)
    {
        var host = address.Trim();
        var slash = host.IndexOfAny(['/', '?', '#']);
        if (slash >= 0)
        {
            host = host[..slash];
        }

        // "user:password@host": the host is what follows the last '@'.
        var at = host.LastIndexOf('@');
        if (at >= 0)
        {
            host = host[(at + 1)..];
        }

        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            host = close > 0 ? host[1..close] : host.Trim('[');
        }
        else if (host.Count(c => c == ':') == 1)
        {
            host = host[..host.IndexOf(':')];
        }

        if (System.Net.IPAddress.TryParse(host, out var ip))
        {
            if (System.Net.IPAddress.IsLoopback(ip))
            {
                return true;
            }

            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
            }

            var bytes = ip.GetAddressBytes();
            return bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168)
                || (bytes[0] == 169 && bytes[1] == 254);
            // Not 100.64.0.0/10: a Tailscale address is one, but so is an ISP's shared
            // network. Plain http there takes an http:// typed by the user.
        }

        host = host.TrimEnd('.').ToLowerInvariant();
        return !host.Contains('.')
            || host.EndsWith(".local", StringComparison.Ordinal)
            || host.EndsWith(".lan", StringComparison.Ordinal)
            || host.EndsWith(".home", StringComparison.Ordinal)
            || host.EndsWith(".internal", StringComparison.Ordinal)
            || host.EndsWith(".home.arpa", StringComparison.Ordinal);
    }

    private static int NormalizeInterval(int value, int fallback, int max, int min = 10)
    {
        return value < min || value > max ? fallback : value;
    }

    private static List<string> NormalizeCommandList(List<string>? commands, IReadOnlyList<string> defaults)
    {
        var source = commands ?? defaults;
        return source
            .Select(command => command.Trim().ToLowerInvariant())
            .Where(command => SystemCommandCatalog.AllCommandNames.Contains(command, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static List<CustomSensorDefinition> NormalizeCustomSensors(List<CustomSensorDefinition>? sensors)
    {
        if (sensors is null)
        {
            return [];
        }

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<CustomSensorDefinition>();

        foreach (var sensor in sensors)
        {
            sensor.Id = NormalizeCustomSensorId(sensor.Id, usedIds);
            sensor.Type = CustomSensorTypes.Normalize(sensor.Type);
            sensor.Name = NormalizeText(sensor.Name, sensor.Type);
            sensor.Parameter = sensor.Parameter.Trim();
            sensor.PollingProfile = SensorPollingProfiles.NormalizeKey(sensor.PollingProfile, SensorPollingProfile.Normal);

            if (string.IsNullOrWhiteSpace(sensor.Parameter))
            {
                continue;
            }

            if (sensor.IsBuiltInAttribute)
            {
                // Made before the sensor was renamed: follows it.
                sensor.Parameter = BuiltInSensorCatalog.CurrentAttributePath(sensor.Parameter);
            }

            // An attribute of a built-in sensor can only come from a role that reads that
            // sensor: the drive health is the service's alone, the active window the app's.
            // Ticked for the other role, the sensor would publish nothing and blank the value.
            if (sensor.IsBuiltInAttribute && BuiltInSensorCatalog.ForAttributePath(sensor.Parameter) is { } source)
            {
                sensor.TrayApp &= source.SupportsTrayApp;
                sensor.Service &= source.SupportsService;
            }

            normalized.Add(sensor);
        }

        return normalized;
    }

    private static List<HotkeyDefinition> NormalizeHotkeys(List<HotkeyDefinition>? hotkeys)
    {
        if (hotkeys is null)
        {
            return [];
        }

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<HotkeyDefinition>();
        foreach (var hotkey in hotkeys)
        {
            hotkey.Id = NormalizeCustomSensorId(hotkey.Id, usedIds);
            hotkey.Keys = (hotkey.Keys ?? string.Empty).Trim();
            hotkey.Name = NormalizeText(hotkey.Name, hotkey.Keys);
            if (hotkey.Keys.Length > 0)
            {
                normalized.Add(hotkey);
            }
        }

        return normalized;
    }

    private static List<CustomCommandDefinition> NormalizeCustomCommands(List<CustomCommandDefinition>? commands)
    {
        if (commands is null)
        {
            return [];
        }

        var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<CustomCommandDefinition>();

        foreach (var command in commands)
        {
            command.Id = NormalizeCustomSensorId(command.Id, usedIds);
            command.Type = CustomCommandTypes.Normalize(command.Type);
            command.Name = NormalizeText(command.Name, command.Type);
            command.Command = (command.Command ?? string.Empty).Trim();
            command.Arguments = (command.Arguments ?? string.Empty).Trim();

            if (string.IsNullOrWhiteSpace(command.Command))
            {
                continue;
            }

            if (command.NeedsUserSession)
            {
                command.Service = false;
            }

            normalized.Add(command);
        }

        return normalized;
    }

    internal static string NormalizeCustomSensorId(string value, HashSet<string> usedIds)
    {
        var id = new string((value ?? string.Empty)
            .Trim()
            .ToLowerInvariant()
            .Where(character => char.IsLetterOrDigit(character) || character == '_')
            .ToArray());

        if (string.IsNullOrWhiteSpace(id) || usedIds.Contains(id))
        {
            id = Guid.NewGuid().ToString("N");
        }

        usedIds.Add(id);
        return id;
    }

    private static List<BuiltInSensorSetting> NormalizeBuiltInSensors(List<BuiltInSensorSetting>? sensors)
    {
        // A sensor named by a key of before is the renamed one.
        sensors?.ForEach(sensor => sensor.Key = BuiltInSensorCatalog.CurrentKey(sensor.Key));
        var byKey = sensors?
            .Where(sensor => BuiltInSensorCatalog.AllKeys.Contains(sensor.Key))
            .GroupBy(sensor => sensor.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase) ??
            new Dictionary<string, BuiltInSensorSetting>(StringComparer.OrdinalIgnoreCase);

        return BuiltInSensorCatalog.Sensors
            .Select(definition =>
            {
                if (!byKey.TryGetValue(definition.Key, out var setting))
                {
                    setting = new BuiltInSensorSetting
                    {
                        Key = definition.Key,
                        Service = definition.SupportsService && definition.EnabledByDefault,
                        TrayApp = definition.SupportsTrayApp && definition.EnabledByDefault
                    };
                }

                setting.Key = definition.Key;
                setting.Service = definition.SupportsService && setting.Service;
                setting.TrayApp = definition.SupportsTrayApp && setting.TrayApp;
                // Only a real change is kept: the catalog's own profile, a profile the sensor
                // cannot take, or nonsense all read as "the default".
                var effective = BuiltInSensorCatalog.EffectiveProfile(definition, setting);
                setting.PollingProfile = effective == definition.PollingProfile ? null : SensorPollingProfiles.ToKey(effective);
                return setting;
            })
            .ToList();
    }

    public bool IsTrayAppCommandEnabled(string command)
    {
        return TrayAppCommands.Contains(command, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsServiceCommandEnabled(string command)
    {
        return ServiceCommands.Contains(command, StringComparer.OrdinalIgnoreCase);
    }
}
