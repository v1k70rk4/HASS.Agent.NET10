using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Windows.Forms;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Localization;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Media;
using HASS.Agent.Companion.Media.Sendspin;
using HASS.Agent.Companion.Mqtt;
using HASS.Agent.Companion.Networking;
using HASS.Agent.Companion.Runtime;
using HASS.Agent.Companion.SystemCommands;
using HASS.Agent.Companion.SystemService;
using HASS.Agent.Companion.SystemStatus;
using MQTTnet;

namespace HASS.Agent.Companion.Tray;

internal sealed class MainForm : Form
{
    private static readonly Color SidebarBg = Color.FromArgb(15, 23, 42);
    private static readonly Color SidebarHover = Color.FromArgb(30, 41, 59);
    private static readonly Color SidebarActiveBg = Color.FromArgb(30, 41, 59);
    private static readonly Color SidebarText = Color.FromArgb(148, 163, 184);
    private static readonly Color SidebarTextActive = Color.White;
    private static readonly Color Accent = Color.FromArgb(56, 189, 248);
    private static readonly Color PageBg = Color.FromArgb(241, 245, 249);
    private static readonly Color CardBg = Color.White;
    private static readonly Color BorderClr = Color.FromArgb(226, 232, 240);
    private static readonly Color TextDark = Color.FromArgb(15, 23, 42);
    private static readonly Color TextBody = Color.FromArgb(51, 65, 85);
    private static readonly Color TextMuted = Color.FromArgb(100, 116, 139);
    private static readonly Color BtnBlue = Color.FromArgb(37, 99, 235);
    private static readonly Color BtnBlueHover = Color.FromArgb(29, 78, 216);

    private readonly CompanionSettings _settings;
    private readonly AppPaths _paths;
    private readonly FileLog _log;

    private int _selectedPage;
    private readonly List<NavEntry> _nav = [];
    private readonly List<Panel> _pages = [];
    private readonly Panel _content;

    private readonly TextBox _deviceName = new();
    private readonly TextBox _bindHost = new();
    private readonly NumericUpDown _port = new() { Minimum = 1, Maximum = 65535 };
    private readonly CheckBox _autoStart = new();
    private readonly CheckBox _showStartup = new();
    private readonly CheckBox _localApiEnabled = new();
    private TextBox? _apiKeyBox;
    private Button? _copyKeyButton;
    private readonly List<Control> _localApiControls = [];
    private readonly ComboBox _langCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _haLangCombo = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly Label _generalNotConfiguredError = new();
    private readonly Label _generalServiceWarning = new();
    private readonly Label _generalOtherSessionInfo = new();
    private Control? _generalDeviceCard;
    private Control? _generalNetworkCard;
    private Control? _generalFilesCard;
    private Control? _generalBackupCard;
    private Control? _generalDangerCard;
    private readonly Label _serviceWarning = new();
    private Control? _serviceStatusCard;
    private Control? _serviceActionsCard;
    private Control? _serviceUsersCard;

    // About page: what the Proxy settings row says the update check goes through now.
    private Label? _proxyHint;
    // About page: the two settings buttons, off while a check or download runs, so what it
    // was started with stays what is saved.
    private readonly List<Button> _updateSettingsButtons = [];

    private readonly CheckBox _mqttEnabled = new();
    private readonly Label _mqttWarning = new();
    private readonly TextBox _mqttHost = new();
    private readonly NumericUpDown _mqttPort = new() { Minimum = 1, Maximum = 65535 };
    private readonly TextBox _mqttUser = new();
    private readonly TextBox _mqttPass = new() { UseSystemPasswordChar = true };
    private readonly CheckBox _mqttTls = new();
    private readonly CheckBox _mqttRetain = new();
    private readonly Label _mqttTestResult = new();

    private readonly CheckBox _haApiEnabled = new();
    private readonly TextBox _haApiUrl = new();
    private readonly TextBox _haApiToken = new() { UseSystemPasswordChar = true };
    private readonly Label _haApiHttpWarningIcon = new();
    private readonly Label _haApiTestResult = new();
    private readonly Label _haApiTokenUser = new();
    private Button? _haApiCreateUser;
    // The last connection test: whose the token in the field was, while that token is not saved.
    private string? _testedToken;
    private HaTokenUser? _testedTokenUser;
    private readonly Label _haApiDisabledWarning = new();

    private readonly CheckBox _capNotify = new();
    private readonly ComboBox _notificationStyle = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _notificationMonitor = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _notificationPosition = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly ComboBox _notificationSize = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckBox _customNotificationName = new();
    private readonly TextBox _notificationName = new();
    private readonly TextBox _webViewUrl = new();
    private readonly NumericUpDown _webViewWidth = new() { Minimum = WebViewOptions.MinimumEdge, Maximum = WebViewOptions.MaximumEdge, Increment = 20 };
    private readonly NumericUpDown _webViewHeight = new() { Minimum = WebViewOptions.MinimumEdge, Maximum = WebViewOptions.MaximumEdge, Increment = 20 };
    private readonly CheckBox _webViewOnClick = new();
    private readonly CheckBox _webViewKeepLoaded = new();
    private readonly CheckBox _capMedia = new();
    private readonly CheckBox _mediaCoverArt = new();
    private readonly ComboBox _volumeDevice = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly CheckedListBox _levelDevices = new() { CheckOnClick = true, IntegralHeight = false, BorderStyle = BorderStyle.FixedSingle };
    // The rows of that list, in its order: what a ticked row saves.
    private List<AudioLevelDevices.Row> _levelRows = [];
    private readonly CheckBox _announceVolumeEnabled = new();
    private readonly NumericUpDown _announceVolume = new() { Minimum = 1, Maximum = 100, Increment = 5 };
    private readonly CheckBox _announcePausesMedia = new();
    private readonly CheckBox _sendspinEnabled = new();
    private readonly TextBox _sendspinName = new() { MaxLength = CompanionSettings.MaxSendspinNameLength };
    private readonly ComboBox _sendspinDevice = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly RadioButton _sendspinFound = new();
    private readonly RadioButton _sendspinConnect = new();
    private readonly TextBox _sendspinServer = new() { PlaceholderText = "192.168.1.10" };
    private readonly Label _sendspinState = new();
    private readonly List<Control> _sendspinControls = [];
    private SendspinPlayerService? _sendspinPlayer;
    private readonly Label _powerCommandsState = new();
    private readonly CheckBox _capSensorsService = new();
    private readonly CheckBox _capSensorsApp = new();
    private readonly NumericUpDown _fastSensorInterval = new() { Minimum = 10, Maximum = 3600 };
    private readonly NumericUpDown _normalSensorInterval = new() { Minimum = 10, Maximum = 86400 };
    private readonly NumericUpDown _hourlySensorInterval = new() { Minimum = 10, Maximum = 86400 };
    private readonly List<CmdRow> _cmdRows = [];

    private readonly DataGridView _builtInGrid = new();
    private readonly DataGridView _customGrid = new();
    private readonly DataGridView _customCommandGrid = new();
    private readonly DataGridView _hotkeyGrid = new();

    private readonly CheckBox _dangerZoneCheck = new();
    private readonly ListView _dangerList = new();
    private readonly Label _dangerStatus = new();
    private readonly List<Button> _dangerButtons = [];
    private readonly TextBox _debugLogBox = new();
    private readonly TextBox _debugFilter = new();
    private readonly System.Windows.Forms.Timer _debugTimer = new() { Interval = 1000 };
    private string _debugRendered = string.Empty;
    private readonly ListView _monitorList = new();
    private readonly TextBox _monitorPayload = new();
    private MqttLiveMonitor? _liveMonitor;

    public event EventHandler? SettingsSaved;

    /// <summary>Wired by TrayApplicationContext to the MQTT service's discovery republish.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<Task<bool>>? DiscoveryRepublishHandler { get; set; }

    /// <summary>Set by the tray context: shows the dashboard popup with the values on the page (address, size).</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    /// <summary>"Open now" of the dashboard popup: address, size, and whether the page is to be kept loaded.</summary>
    public Action<string, Size, bool>? DashboardPreviewHandler { get; set; }

    /// <summary>Wired by TrayApplicationContext: tells Home Assistant what a manual update check found.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<AppUpdateState, UpdateCheckOrigin, Task>? UpdateStateHandler { get; set; }

    /// <summary>Wired by TrayApplicationContext: tells Home Assistant that the About page's "updates only at this PC" was changed.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<Task>? RemoteInstallSwitchHandler { get; set; }

    /// <summary>Wired by TrayApplicationContext: whose the HA API token is, and whether a user of the PC's own can be made.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<(HaTokenUser? User, bool CanProvision)>? HaTokenProbe { get; set; }

    /// <summary>Wired by TrayApplicationContext: the Sendspin player, whose status the Media player page shows.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public SendspinPlayerService? SendspinPlayer
    {
        get => _sendspinPlayer;
        set
        {
            if (_sendspinPlayer is not null)
            {
                _sendspinPlayer.StatusChanged -= OnSendspinStatusChanged;
            }

            _sendspinPlayer = value;
            if (value is not null)
            {
                value.StatusChanged += OnSendspinStatusChanged;
            }

            RefreshSendspinStatus();
        }
    }

    /// <summary>Wired by TrayApplicationContext: a Home Assistant user of this PC's own and its token.</summary>
    [System.ComponentModel.Browsable(false)]
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Func<Task<(string Token, string User)>>? HaUserProvisioner { get; set; }

    public MainForm(CompanionSettings settings, AppPaths paths, FileLog log, int initialPage = 0)
    {
        _settings = settings;
        _paths = paths;
        _log = log;

        Text = AppIdentity.DisplayName;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9.5F);
        AutoScaleMode = AutoScaleMode.None;
        ClientSize = Sz(900, 600);
        MinimumSize = Sz(700, 480);
        BackColor = PageBg;
        Icon = LoadIcon();

        var sidebar = new Panel { Dock = DockStyle.Left, Width = D(200), BackColor = SidebarBg };
        BuildSidebar(sidebar);

        var bottomBar = BuildBottomBar();

        _content = new Panel { Dock = DockStyle.Fill, BackColor = PageBg };

        Controls.Add(_content);
        Controls.Add(bottomBar);
        Controls.Add(sidebar);

        _content.Controls.Add(BuildGeneralPage());
        _content.Controls.Add(BuildMqttPage());
        _content.Controls.Add(BuildHaApiPage());
        _content.Controls.Add(BuildCapabilitiesPage());
        _content.Controls.Add(BuildMediaPlayerPage());
        _content.Controls.Add(BuildSensorsPage());
        _content.Controls.Add(BuildServicePage());
        _content.Controls.Add(BuildAboutPage());
        _content.Controls.Add(BuildDangerZonePage());

        // A PC whose settings every user may still use, with a user who is not an administrator:
        // asked when someone opens this window, never by itself at logon.
        // One question per opening, not two in a row. The user of the PC's own first: an
        // administrator's token works from anywhere Home Assistant can be reached, and the swap is
        // one click; limiting the settings (against the other users of this PC) needs an
        // administrator, and comes the next time if the first question was asked.
        // A PC coming from the classic HASS.Agent hears about taking over its settings before
        // anything else: what follows only makes sense once the PC is set up.
        Shown += (_, _) => BeginInvoke(async () =>
        {
            if (OfferOwnUserWhenConnected)
            {
                // Opened right after the classic client's settings came over: the PC may well
                // connect with an administrator's token, which is known once it is connected.
                OfferOwnUserWhenConnected = false;
                await OfferAfterNewTokenAsync();
                return;
            }

            if (await OfferClassicImportAsync())
            {
                return;
            }

            if (!await OfferOwnHaUserAsync())
            {
                SettingsAccessForm.AskOnceIfOpen(this, _paths, _settings, _log);
            }
        });

        LoadSettings();
        SelectPage(initialPage);

        FormClosed += (_, _) =>
        {
            SendspinPlayer = null;
            _debugTimer.Stop();
            _ = _liveMonitor?.StopAsync();
            _liveMonitor = null;
        };
    }

    public void NavigateToPage(int index) => SelectPage(index);

    /// <summary>The page shown, for a window opened again in its place.</summary>
    public int CurrentPage { get; private set; }

    /// <summary>
    /// Set by the tray when the window is opened by a restart after a change of the connection
    /// (the classic import): the offer of a Home Assistant user of the PC's own waits for the
    /// connection instead of asking the first probe.
    /// </summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool OfferOwnUserWhenConnected { get; set; }

    // ── DPI helpers ────────────────────────────────────────────────
    // All layout values in this file are authored at 96 DPI (100%).
    // D() scales a single int, Pt()/Sz() scale a Point/Size.
    // Font sizes are in points and are NOT scaled (points are DPI-independent).

    private int D(int v) => (int)(v * DeviceDpi / 96f);
    private Point Pt(int x, int y) => new(D(x), D(y));
    private Size Sz(int w, int h) => new(D(w), D(h));

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var screen = Screen.FromControl(this).WorkingArea;
        if (Width > screen.Width || Height > screen.Height)
        {
            var w = Math.Min(Width, screen.Width);
            var h = Math.Min(Height, screen.Height);
            SetBounds(
                screen.X + (screen.Width - w) / 2,
                screen.Y + (screen.Height - h) / 2,
                w, h);
        }
    }

    private static string S(string key) => Strings.Get(key);

    // ── Sidebar ────────────────────────────────────────────────────

    private void BuildSidebar(Panel sidebar)
    {
        var header = new Panel { Dock = DockStyle.Top, Height = D(72), BackColor = SidebarBg };
        header.Controls.Add(new Label
        {
            Text = ".NET 10", Font = new Font("Segoe UI", 9F), ForeColor = Accent,
            Location = Pt(20, 46), AutoSize = true
        });
        header.Controls.Add(new Label
        {
            Text = "HASS.Agent", Font = new Font("Segoe UI", 15F, FontStyle.Bold),
            ForeColor = SidebarTextActive, Location = Pt(20, 18), AutoSize = true
        });

        var sep = new Panel { Dock = DockStyle.Top, Height = D(1), BackColor = Color.FromArgb(51, 65, 85) };

        var version = new Label
        {
            Text = $"v{_settings.SoftwareVersion}", Dock = DockStyle.Bottom, Height = D(36),
            ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F), TextAlign = ContentAlignment.MiddleCenter
        };

        var navContainer = new Panel { Dock = DockStyle.Fill, BackColor = SidebarBg };
        for (var i = 0; i < NavKeys.Length; i++)
            navContainer.Controls.Add(CreateNavItem(S(NavKeys[i]), i));

        // The Danger Zone tab is opt-in via the General page checkbox.
        _nav[^1].Panel.Visible = _settings.DangerZoneEnabled;

        sidebar.Controls.Add(navContainer);
        sidebar.Controls.Add(version);
        sidebar.Controls.Add(sep);
        sidebar.Controls.Add(header);
    }

    // The pages in the order of the sidebar and of _pages.
    private static readonly string[] NavKeys = ["Nav.General", "Nav.Mqtt", "Nav.HaApi", "Nav.Capabilities", "Nav.MediaPlayer", "Nav.Sensors", "Nav.Service", "Nav.About", "Nav.DangerZone"];

    private Panel CreateNavItem(string text, int index)
    {
        var item = new Panel { Location = new Point(0, D(8 + index * 44)), Size = Sz(200, 44), BackColor = SidebarBg, Cursor = Cursors.Hand };
        var indicator = new Panel { Location = Point.Empty, Size = Sz(3, 44), BackColor = Color.Transparent };
        var label = new Label
        {
            Text = text, ForeColor = SidebarText, Font = new Font("Segoe UI", 10.5F),
            AutoSize = false, Location = Pt(22, 0), Size = Sz(174, 44),
            TextAlign = ContentAlignment.MiddleLeft, BackColor = Color.Transparent
        };

        item.Controls.Add(indicator);
        item.Controls.Add(label);

        void onClick(object? s, EventArgs e) => SelectPage(index);
        item.Click += onClick;
        label.Click += onClick;

        void onEnter(object? s, EventArgs e) { if (_selectedPage != index) item.BackColor = SidebarHover; }
        void onLeave(object? s, EventArgs e)
        {
            if (!item.ClientRectangle.Contains(item.PointToClient(Cursor.Position)))
                if (_selectedPage != index) item.BackColor = SidebarBg;
        }
        item.MouseEnter += onEnter; item.MouseLeave += onLeave;
        label.MouseEnter += onEnter; label.MouseLeave += onLeave;
        indicator.MouseEnter += onEnter; indicator.MouseLeave += onLeave;

        _nav.Add(new NavEntry(item, indicator, label));
        return item;
    }

    private void SelectPage(int index)
    {
        _selectedPage = index;
        for (var i = 0; i < _nav.Count; i++)
        {
            var selected = i == index;
            _nav[i].Panel.BackColor = selected ? SidebarActiveBg : SidebarBg;
            _nav[i].Indicator.BackColor = selected ? Accent : Color.Transparent;
            _nav[i].Label.ForeColor = selected ? SidebarTextActive : SidebarText;
            _nav[i].Label.Font = new Font("Segoe UI", 10.5F, selected ? FontStyle.Bold : FontStyle.Regular);
        }
        for (var i = 0; i < _pages.Count; i++)
            _pages[i].Visible = i == index;
        CurrentPage = index;
    }

    // ── Bottom bar ─────────────────────────────────────────────────

    private Panel BuildBottomBar()
    {
        var bar = new Panel { Dock = DockStyle.Bottom, Height = D(56), BackColor = CardBg };
        bar.Paint += (_, e) => { using var p = new Pen(BorderClr); e.Graphics.DrawLine(p, 0, 0, bar.Width, 0); };

        var save = MakePrimaryButton(S("Btn.Save"), 110, 36);
        save.Anchor = AnchorStyles.Right | AnchorStyles.Top;
        save.Click += async (_, _) => await SaveSettingsAsync();

        var close = MakeSecondaryButton(S("Btn.Close"), 100, 36);
        close.Anchor = AnchorStyles.Right | AnchorStyles.Top;

        bar.Layout += (_, _) =>
        {
            close.Location = new Point(bar.ClientSize.Width - close.Width - D(20), D(10));
            save.Location = new Point(close.Left - save.Width - D(10), D(10));
        };
        close.Click += (_, _) => Close();

        bar.Controls.Add(save);
        bar.Controls.Add(close);
        return bar;
    }

    // ── Pages ──────────────────────────────────────────────────────

    private Panel BuildGeneralPage()
    {
        var page = MakePage();

        AddPageTitle(page, S("General.Title"));

        ConfigureStatusLabel(
            _generalNotConfiguredError,
            "⚠  " + S("General.NotConfiguredError"),
            Color.FromArgb(153, 27, 27),
            Color.White);
        ConfigureStatusLabel(
            _generalServiceWarning,
            "⚠  " + S("General.ServiceNotInstalledWarning"),
            Color.FromArgb(255, 243, 224),
            Color.FromArgb(180, 60, 0));
        ConfigureStatusLabel(
            _generalOtherSessionInfo,
            "ℹ  " + S("General.OtherSessionTalks"),
            Color.FromArgb(227, 242, 253),
            Color.FromArgb(13, 71, 161));
        page.Controls.Add(_generalNotConfiguredError);
        page.Controls.Add(_generalServiceWarning);
        page.Controls.Add(_generalOtherSessionInfo);
        page.Layout += (_, _) => LayoutGeneralStatusMessages();

        var card1 = MakeCard(page, 28, 64, 720, 252, S("General.Device"));
        _generalDeviceCard = card1;
        var y = 44;
        y = AddField(card1, S("General.DeviceName"), _deviceName, y);
        y = AddCheck(card1, _autoStart, S("General.AutoStart"), y + 4);
        y = AddCheck(card1, _showStartup, S("General.ShowStartup"), y);
        y += 6;

        card1.Controls.Add(new Label
        {
            Text = S("General.Language"), Location = Pt(20, y + 4),
            Size = Sz(160, 22), ForeColor = TextBody
        });
        foreach (var lang in Strings.AvailableLanguages)
        {
            _langCombo.Items.Add(Strings.GetDisplayName(lang));
            _haLangCombo.Items.Add(Strings.GetDisplayName(lang));
        }
        _langCombo.Location = Pt(188, y);
        _langCombo.Size = Sz(180, 28);
        card1.Controls.Add(_langCombo);
        y += 34;

        card1.Controls.Add(new Label
        {
            Text = S("General.HaLanguage"), Location = Pt(20, y + 4),
            Size = Sz(160, 22), ForeColor = TextBody
        });
        _haLangCombo.Location = Pt(188, y);
        _haLangCombo.Size = Sz(180, 28);
        card1.Controls.Add(_haLangCombo);

        // Off unless turned on here: nothing listens and there is no key while it is off.
        var card2 = MakeCard(page, 28, 404, 720, 332, S("General.LocalApi"));
        _generalNetworkCard = card2;
        y = AddCheck(card2, _localApiEnabled, S("General.LocalApiEnabled"), 44);
        // Room for two lines: in a narrow window the sentence wraps.
        var localApiHint = new Label
        {
            Text = S("General.LocalApiHint"), Location = Pt(20, y - 4),
            Size = Sz(660, 34), ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F)
        };
        card2.Controls.Add(localApiHint);
        y += 36;
        y = AddField(card2, S("General.BindHost"), _bindHost, y);
        y = AddField(card2, S("General.Port"), _port, y, inputWidth: 120);
        var urls = string.Join(Environment.NewLine, NetworkInfo.GetLanUrls(_settings.Port));
        var urlBox = new TextBox
        {
            Text = urls, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical,
            Location = Pt(20, y + 4), Size = Sz(540, 52),
            BackColor = PageBg, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Segoe UI", 9F)
        };
        card2.Controls.Add(urlBox);
        y += 60;
        var copyBtn = MakeSecondaryButton(S("General.CopyUrl"), 120, 30);
        copyBtn.Location = Pt(20, y);
        copyBtn.Click += (_, _) => Clipboard.SetText(NetworkInfo.GetPreferredLanUrl(_settings.Port));
        card2.Controls.Add(copyBtn);
        y += 40;

        // As wide as its text, and the box after it: "API-Schlüssel" did not fit a fixed width.
        var apiKeyLabel = new Label
        {
            Text = S("General.ApiKey"), Location = Pt(20, y + 4),
            AutoSize = true, ForeColor = TextBody
        };
        card2.Controls.Add(apiKeyLabel);
        var apiKeyBox = new TextBox
        {
            ReadOnly = true,
            Location = new Point(Math.Max(D(104), D(20) + apiKeyLabel.PreferredWidth + D(6)), D(y)), Size = Sz(400, 28),
            BackColor = PageBg, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 9F)
        };
        card2.Controls.Add(apiKeyBox);
        _apiKeyBox = apiKeyBox;
        var copyKeyBtn = MakeSecondaryButton(S("General.CopyApiKey"), 100, 28);
        copyKeyBtn.Location = Pt(512, y);
        copyKeyBtn.Click += (_, _) => Clipboard.SetText(_settings.ApiKey);
        card2.Controls.Add(copyKeyBtn);
        _copyKeyButton = copyKeyBtn;
        _localApiControls.AddRange([_bindHost, _port, urlBox, copyBtn, apiKeyBox]);
        _localApiEnabled.CheckedChanged += (_, _) => UpdateLocalApiControls();
        UpdateLocalApiControls();

        card2.Layout += (_, _) =>
        {
            var margin = D(20);
            localApiHint.Width = Math.Max(D(200), card2.ClientSize.Width - localApiHint.Left - margin);
            urlBox.Width = Math.Max(D(160), Math.Min(D(540), card2.ClientSize.Width - urlBox.Left - margin));
            copyKeyBtn.Left = Math.Min(D(512), card2.ClientSize.Width - copyKeyBtn.Width - margin);
            apiKeyBox.Width = Math.Max(D(100), copyKeyBtn.Left - apiKeyBox.Left - D(8));
        };

        var card3 = MakeCard(page, 28, 618, 720, 120, S("General.Files"));
        _generalFilesCard = card3;
        card3.Controls.Add(new Label
        {
            Text = $"{S("General.Settings")}: {_paths.SettingsFile}", Location = Pt(20, 42),
            Size = Sz(660, 20), ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F)
        });
        card3.Controls.Add(new Label
        {
            Text = $"{S("General.Log")}: {_paths.LogFile}", Location = Pt(20, 60),
            Size = Sz(660, 20), ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F)
        });
        var openBtn = MakeSecondaryButton(S("General.OpenFolder"), 140, 28);
        openBtn.Location = Pt(20, 82);
        openBtn.Click += (_, _) => OpenFolder(_paths.ConfigDirectory);
        card3.Controls.Add(openBtn);

        // Backup / restore and the classic HASS.Agent's settings: everyday tools. They were in the
        // Danger Zone, where the import from the classic app was hidden behind its switch.
        _generalBackupCard = BuildBackupCard(page);

        var card4 = MakeCard(page, 28, 758, 720, 64, null);
        _generalDangerCard = card4;
        AddCheck(card4, _dangerZoneCheck, S("Danger.Title"), 18);
        _dangerZoneCheck.ForeColor = Color.FromArgb(185, 28, 28);
        _dangerZoneCheck.CheckedChanged += (_, _) => _nav[^1].Panel.Visible = _dangerZoneCheck.Checked;

        UpdateGeneralStatusMessages();
        return page;
    }

    private Panel BuildMqttPage()
    {
        var page = MakePage();

        AddPageTitle(page, S("Mqtt.Title"));

        ConfigureStatusLabel(
            _mqttWarning,
            "⚠  " + S("Mqtt.NotConfigured"),
            Color.FromArgb(255, 243, 224),
            Color.FromArgb(180, 60, 0));
        _mqttWarning.Location = Pt(28, 56);
        _mqttWarning.Size = Sz(600, 34);
        _mqttWarning.Visible = !_settings.MqttEnabled;
        page.Controls.Add(_mqttWarning);

        var cardTop = _settings.MqttEnabled ? 56 : 96;
        var card = MakeCard(page, 28, cardTop, 600, 352, S("Mqtt.Connection"));
        void LayoutMqttPage()
        {
            _mqttWarning.Location = Pt(28, 56);
            _mqttWarning.Size = new Size(card.Width, D(34));
            card.Top = _mqttWarning.Visible ? D(96) : D(56);
            _mqttWarning.BringToFront();
            _mqttTestResult.Width = Math.Max(D(220), card.ClientSize.Width - D(208));
        }

        page.Layout += (_, _) => LayoutMqttPage();
        var y = 44;
        y = AddCheck(card, _mqttEnabled, S("Mqtt.Enable"), y);
        _mqttEnabled.CheckedChanged += (_, _) =>
        {
            _mqttWarning.Visible = !_mqttEnabled.Checked;
            LayoutMqttPage();
        };
        y += 6;
        y = AddField(card, S("Mqtt.BrokerHost"), _mqttHost, y);
        y = AddField(card, S("Mqtt.Port"), _mqttPort, y, inputWidth: 120);
        y = AddField(card, S("Mqtt.Username"), _mqttUser, y);
        y = AddField(card, S("Mqtt.Password"), _mqttPass, y);
        y += 4;
        y = AddCheck(card, _mqttTls, S("Mqtt.UseTls"), y);
        y = AddCheck(card, _mqttRetain, S("Mqtt.RetainDiscovery"), y);
        y += 6;

        var testBtn = MakeSecondaryButton(S("Mqtt.TestButton"), 160, 32);
        testBtn.Location = Pt(20, y);
        testBtn.Click += async (_, _) => await TestMqttConnectionAsync();
        card.Controls.Add(testBtn);

        _mqttTestResult.Location = Pt(188, y);
        _mqttTestResult.Size = Sz(380, 32);
        _mqttTestResult.ForeColor = TextMuted;
        _mqttTestResult.Font = new Font("Segoe UI", 9F);
        _mqttTestResult.TextAlign = ContentAlignment.MiddleLeft;
        card.Controls.Add(_mqttTestResult);

        return page;
    }

    private async Task TestMqttConnectionAsync()
    {
        var host = _mqttHost.Text.Trim();
        if (string.IsNullOrWhiteSpace(host))
        {
            _mqttTestResult.ForeColor = Color.FromArgb(153, 27, 27);
            _mqttTestResult.Text = S("Mqtt.HostRequired");
            return;
        }

        _mqttTestResult.ForeColor = TextMuted;
        _mqttTestResult.Text = "...";

        try
        {
            // Tests the values currently in the form, not the saved settings.
            var factory = new MQTTnet.MqttClientFactory();
            using var client = factory.CreateMqttClient();
            var builder = factory.CreateClientOptionsBuilder()
                .WithClientId(_settings.GetMqttClientId("test"))
                .WithTcpServer(host, (int)_mqttPort.Value)
                .WithCleanSession()
                .WithTimeout(TimeSpan.FromSeconds(10));

            if (!string.IsNullOrWhiteSpace(_mqttUser.Text))
            {
                builder.WithCredentials(_mqttUser.Text.Trim(), _mqttPass.Text);
            }

            if (_mqttTls.Checked)
            {
                builder.WithTlsOptions(tls => tls.UseTls());
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync(builder.Build(), cts.Token);
            await client.DisconnectAsync();

            _mqttTestResult.ForeColor = Color.FromArgb(21, 128, 61);
            _mqttTestResult.Text = "✓  " + S("Mqtt.TestSuccess");
        }
        catch (OperationCanceledException)
        {
            _mqttTestResult.ForeColor = Color.FromArgb(153, 27, 27);
            _mqttTestResult.Text = string.Format(S("Mqtt.TestFailed"), S("Mqtt.TestTimeout"));
        }
        catch (Exception ex)
        {
            _mqttTestResult.ForeColor = Color.FromArgb(153, 27, 27);
            _mqttTestResult.Text = string.Format(S("Mqtt.TestFailed"), ex.Message);
        }
    }

    private Panel BuildHaApiPage()
    {
        var page = MakePage();

        AddPageTitle(page, S("HaApi.Title"));

        // Warning when HA API is disabled
        ConfigureStatusLabel(
            _haApiDisabledWarning,
            "⚠  " + S("HaApi.DisabledWarning"),
            Color.FromArgb(255, 243, 224),
            Color.FromArgb(180, 60, 0));
        _haApiDisabledWarning.Location = Pt(28, 56);
        _haApiDisabledWarning.Size = Sz(600, 34);
        _haApiDisabledWarning.Visible = !_settings.HaApiEnabled;
        page.Controls.Add(_haApiDisabledWarning);

        // Description
        var descLabel = new Label
        {
            Text = "ℹ  " + S("HaApi.Description"),
            Font = new Font("Segoe UI", 9.5F),
            ForeColor = Color.FromArgb(21, 128, 61),
            BackColor = Color.FromArgb(220, 252, 231),
            AutoSize = false,
            Location = Pt(28, _haApiDisabledWarning.Visible ? 98 : 56),
            Size = Sz(600, 32),
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(D(12), 0, D(12), 0),
        };
        page.Controls.Add(descLabel);

        Label limLabel = null!;
        var cardTop = _haApiDisabledWarning.Visible ? 138 : 96;
        var card = MakeCard(page, 28, cardTop, 600, 336, S("HaApi.Connection"));
        void LayoutHaApiPage()
        {
            _haApiDisabledWarning.Location = Pt(28, 56);
            _haApiDisabledWarning.Size = new Size(card.Width, D(34));
            descLabel.Location = Pt(28, _haApiDisabledWarning.Visible ? 98 : 56);
            descLabel.Size = new Size(card.Width, D(32));
            card.Top = _haApiDisabledWarning.Visible ? D(138) : D(96);
            _haApiHttpWarningIcon.Location = new Point(_haApiUrl.Right + D(8), _haApiUrl.Top);
            _haApiTestResult.Width = Math.Max(D(220), card.ClientSize.Width - D(208));
            if (limLabel is not null)
            {
                limLabel.Location = new Point(D(28), card.Bottom + D(8));
                limLabel.Size = new Size(card.Width, D(44));
                limLabel.BringToFront();
            }

            _haApiDisabledWarning.BringToFront();
            descLabel.BringToFront();
        }

        page.Layout += (_, _) => LayoutHaApiPage();
        var y = 44;
        y = AddCheck(card, _haApiEnabled, S("HaApi.Enable"), y);
        _haApiEnabled.CheckedChanged += (_, _) =>
        {
            _haApiDisabledWarning.Visible = !_haApiEnabled.Checked;
            LayoutHaApiPage();
        };
        y += 6;
        y = AddField(card, S("HaApi.Url"), _haApiUrl, y);

        var httpWarningTip = new ToolTip
        {
            AutomaticDelay = 150,
            AutoPopDelay = 8000,
            InitialDelay = 150,
            ReshowDelay = 100,
            ShowAlways = true
        };
        _haApiHttpWarningIcon.Text = "⚠";
        _haApiHttpWarningIcon.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
        _haApiHttpWarningIcon.ForeColor = Color.FromArgb(180, 60, 0);
        _haApiHttpWarningIcon.BackColor = Color.Transparent;
        _haApiHttpWarningIcon.AutoSize = false;
        _haApiHttpWarningIcon.Size = Sz(28, 28);
        _haApiHttpWarningIcon.Location = new Point(_haApiUrl.Right + D(8), _haApiUrl.Top);
        _haApiHttpWarningIcon.TextAlign = ContentAlignment.MiddleCenter;
        _haApiHttpWarningIcon.Cursor = Cursors.Help;
        _haApiHttpWarningIcon.Visible = false;
        httpWarningTip.SetToolTip(_haApiHttpWarningIcon, S("HaApi.HttpWarning"));
        httpWarningTip.SetToolTip(_haApiUrl, S("HaApi.HttpWarning"));
        card.Controls.Add(_haApiHttpWarningIcon);
        card.Layout += (_, _) => _haApiHttpWarningIcon.Location = new Point(_haApiUrl.Right + D(8), _haApiUrl.Top);

        _haApiUrl.TextChanged += (_, _) =>
        {
            var url = _haApiUrl.Text.Trim();
            _haApiHttpWarningIcon.Visible = url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);
        };

        y += 4;
        y = AddField(card, S("HaApi.Token"), _haApiToken, y);

        // Whose the token is: an administrator's can be swapped for a user of the PC's own.
        _haApiTokenUser.Location = Pt(20, y);
        _haApiTokenUser.Size = Sz(330, 30);
        _haApiTokenUser.Font = new Font("Segoe UI", 9F);
        _haApiTokenUser.TextAlign = ContentAlignment.MiddleLeft;
        card.Controls.Add(_haApiTokenUser);
        _haApiCreateUser = MakeSecondaryButton(S("HaUser.Create"), 230, 30);
        _haApiCreateUser.Location = Pt(356, y);
        _haApiCreateUser.Visible = false;
        _haApiCreateUser.Click += async (_, _) => await CreateOwnHaUserAsync();
        card.Controls.Add(_haApiCreateUser);
        card.Layout += (_, _) => LayoutTokenUserLine();
        y += 36;

        // The connection comes up a moment after a save; the line follows it while the page shows.
        var tokenUserTimer = new System.Windows.Forms.Timer { Interval = 3000 };
        tokenUserTimer.Tick += (_, _) => ShowTokenUser();
        page.VisibleChanged += (_, _) =>
        {
            tokenUserTimer.Enabled = page.Visible;
            if (page.Visible)
            {
                ShowTokenUser();
            }
        };
        _haApiToken.TextChanged += (_, _) => ShowTokenUser();
        page.Disposed += (_, _) => tokenUserTimer.Dispose();
        y += 6;

        var testBtn = MakeSecondaryButton(S("HaApi.TestButton"), 160, 32);
        testBtn.Location = Pt(20, y);
        testBtn.Click += async (_, _) => await TestHaApiConnectionAsync();
        card.Controls.Add(testBtn);

        _haApiTestResult.Location = Pt(188, y);
        _haApiTestResult.Size = Sz(380, 46);
        _haApiTestResult.ForeColor = TextMuted;
        _haApiTestResult.Font = new Font("Segoe UI", 9F);
        _haApiTestResult.TextAlign = ContentAlignment.MiddleLeft;
        card.Controls.Add(_haApiTestResult);

        limLabel = new Label
        {
            Text = "⚠  " + S("HaApi.Limitations"),
            Font = new Font("Segoe UI", 8.5F),
            ForeColor = Color.FromArgb(120, 90, 0),
            BackColor = Color.FromArgb(255, 251, 235),
            AutoSize = false,
            Location = Pt(28, card.Bottom + D(8)),
            Size = Sz(600, 44),
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(D(12), 0, D(12), 0),
        };
        page.Controls.Add(limLabel);
        LayoutHaApiPage();

        return page;
    }

    private async Task TestHaApiConnectionAsync()
    {
        var url = _haApiUrl.Text.Trim();
        var token = _haApiToken.Text.Trim();

        if (string.IsNullOrWhiteSpace(url))
        {
            _haApiTestResult.ForeColor = Color.FromArgb(153, 27, 27);
            _haApiTestResult.Text = S("HaApi.UrlRequired");
            return;
        }

        _haApiTestResult.ForeColor = TextMuted;
        _haApiTestResult.Text = "...";

        try
        {
            using var testWs = new Mqtt.HaWebSocketService(_settings, _log);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var result = await testWs.TestConnectionAsync(url, token, cts.Token);
            if (!string.IsNullOrWhiteSpace(result.IntegrationVersionError))
            {
                _haApiTestResult.ForeColor = Color.FromArgb(194, 65, 12);
                _haApiTestResult.Text = string.Format(S("HaApi.TestIntegrationCheckFailed"), result.HomeAssistantVersion, result.IntegrationVersionError);
                return;
            }

            if (string.IsNullOrWhiteSpace(result.IntegrationVersion))
            {
                _haApiTestResult.ForeColor = Color.FromArgb(194, 65, 12);
                _haApiTestResult.Text = string.Format(S("HaApi.TestIntegrationMissing"), result.HomeAssistantVersion, Mqtt.HaWebSocketService.MinimumIntegrationVersion);
                return;
            }

            if (!Mqtt.HaWebSocketService.IsIntegrationVersionSupported(result.IntegrationVersion))
            {
                _haApiTestResult.ForeColor = Color.FromArgb(194, 65, 12);
                _haApiTestResult.Text = string.Format(S("HaApi.TestIntegrationOld"), result.HomeAssistantVersion, result.IntegrationVersion, Mqtt.HaWebSocketService.MinimumIntegrationVersion);
                return;
            }

            _haApiTestResult.ForeColor = Color.FromArgb(21, 128, 61);
            _haApiTestResult.Text = string.Format(S("HaApi.TestSuccess"), result.HomeAssistantVersion, result.IntegrationVersion);
            // The token in the field, saved or not.
            _testedToken = token;
            _testedTokenUser = result.TokenUser;
            ShowTokenUser();
        }
        catch (Exception ex)
        {
            _haApiTestResult.ForeColor = Color.FromArgb(153, 27, 27);
            _haApiTestResult.Text = string.Format(S("HaApi.TestFailed"), ex.Message);
        }
    }

    /// <summary>
    /// The line under the token: whose it is, and the button that swaps an administrator's for a
    /// user of the PC's own. For a token typed but not saved yet, what its connection test said;
    /// for the saved one, what the running connection knows.
    /// </summary>
    private void ShowTokenUser()
    {
        if (IsDisposed)
        {
            return;
        }

        var typed = _haApiToken.Text.Trim();
        var unsaved = typed != _settings.GetHaApiToken();
        var (live, canProvision) = HaTokenProbe?.Invoke() ?? (null, false);

        HaTokenUser? user;
        if (!unsaved)
        {
            user = live;
        }
        else if (typed == _testedToken && _testedTokenUser is not null)
        {
            user = _testedTokenUser;
        }
        else
        {
            // Typed, neither saved nor tested: the running connection says nothing about it.
            _haApiTokenUser.ForeColor = TextMuted;
            _haApiTokenUser.Text = typed.Length == 0 ? string.Empty : S("HaApi.TokenUntested");
            _haApiCreateUser?.Hide();
            return;
        }

        if (user is null)
        {
            _haApiTokenUser.Text = string.Empty;
            _haApiCreateUser?.Hide();
            return;
        }

        _haApiTokenUser.ForeColor = user.IsAdmin ? Color.FromArgb(180, 83, 9) : Color.FromArgb(21, 128, 61);
        _haApiTokenUser.Text = string.Format(S(user.IsAdmin ? "HaApi.TokenOfAdmin" : "HaApi.TokenOfUser"), user.Name)
            + (unsaved ? " " + S("HaApi.TokenNotSaved") : string.Empty);
        // Only for the saved token in use: the integration makes the user for the PC it is connected as.
        if (_haApiCreateUser is not null)
        {
            _haApiCreateUser.Visible = user.IsAdmin && !unsaved && canProvision;
        }

        LayoutTokenUserLine();
    }

    /// <summary>
    /// The line under the token has the room up to the button next to it, or the card's width
    /// when the button is hidden; with a fixed width a longer user name cut it to "not an".
    /// </summary>
    private void LayoutTokenUserLine()
    {
        if (_haApiTokenUser.Parent is not { } card)
        {
            return;
        }

        var width = _haApiCreateUser is { Visible: true }
            ? Math.Max(D(200), _haApiCreateUser.Left - _haApiTokenUser.Left - D(8))
            : Math.Max(D(330), card.ClientSize.Width - D(40));
        if (_haApiTokenUser.Width != width)
        {
            _haApiTokenUser.Width = width;
        }
    }

    private void ConfigureStatusLabel(Label label, string text, Color background, Color foreground)
    {
        label.Text = text;
        label.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
        label.ForeColor = foreground;
        label.BackColor = background;
        label.BorderStyle = BorderStyle.None;
        label.AutoSize = false;
        label.TextAlign = ContentAlignment.MiddleLeft;
        label.Padding = new Padding(D(12), 0, D(12), 0);
    }

    private void UpdateGeneralStatusMessages()
    {
        _generalNotConfiguredError.Visible = !_settings.MqttEnabled && !_settings.HaApiEnabled;
        _generalServiceWarning.Visible = !IsServiceHealthy();
        _generalOtherSessionInfo.Visible = SessionRole.WaitingForAnotherSession;
        LayoutGeneralStatusMessages();
    }

    /// <summary>From the tray, on any thread: the status lines of the General page again.</summary>
    public void RefreshStatus()
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(UpdateGeneralStatusMessages);
        }
        catch (InvalidOperationException)
        {
            // The window is closing.
        }
    }

    private void UpdateServiceStatusMessage()
    {
        _serviceWarning.Visible = !IsServiceHealthy();
        LayoutServiceStatusMessage();
    }

    // Warn when the service is missing OR installed-but-stopped: a stopped
    // service can't run commands/sensors and forces the update UAC prompt.
    private static bool IsServiceHealthy()
    {
        try
        {
            return CompanionServiceManager.IsInstalled() && CompanionServiceManager.IsRunning();
        }
        catch
        {
            return false;
        }
    }

    private void LayoutGeneralStatusMessages()
    {
        var y = D(56);
        var statusWidth = _generalDeviceCard?.Width ?? D(720);
        foreach (var label in new[] { _generalNotConfiguredError, _generalServiceWarning, _generalOtherSessionInfo })
        {
            if (!label.Visible)
            {
                continue;
            }

            // As tall as its text at this width: a longer translation wraps to a second line.
            var textHeight = TextRenderer.MeasureText(
                label.Text, label.Font, new Size(Math.Max(D(100), statusWidth - label.Padding.Horizontal), int.MaxValue),
                TextFormatFlags.WordBreak).Height;
            var height = Math.Max(D(34), textHeight + D(12));
            label.Location = new Point(D(28), y);
            label.Size = new Size(statusWidth, height);
            label.BringToFront();
            y += height + D(8);
        }

        var firstCardTop = y == D(56) ? D(64) : y + D(8);
        if (_generalDeviceCard is not null)
        {
            _generalDeviceCard.Top = firstCardTop;
        }

        if (_generalNetworkCard is not null && _generalDeviceCard is not null)
        {
            _generalNetworkCard.Top = _generalDeviceCard.Bottom + D(20);
        }

        if (_generalFilesCard is not null && _generalNetworkCard is not null)
        {
            _generalFilesCard.Top = _generalNetworkCard.Bottom + D(20);
        }

        if (_generalBackupCard is not null && _generalFilesCard is not null)
        {
            _generalBackupCard.Top = _generalFilesCard.Bottom + D(20);
        }

        if (_generalDangerCard is not null && _generalBackupCard is not null)
        {
            _generalDangerCard.Top = _generalBackupCard.Bottom + D(20);
        }
    }

    private void LayoutServiceStatusMessage()
    {
        var firstCardTop = D(56);
        if (_serviceWarning.Visible)
        {
            _serviceWarning.Location = Pt(28, 56);
            _serviceWarning.Size = new Size(_serviceStatusCard?.Width ?? D(600), D(34));
            _serviceWarning.BringToFront();
            firstCardTop = D(98);
        }

        if (_serviceStatusCard is not null)
        {
            _serviceStatusCard.Top = firstCardTop;
        }

        if (_serviceActionsCard is not null && _serviceStatusCard is not null)
        {
            _serviceActionsCard.Top = _serviceStatusCard.Bottom + D(12);
        }

        if (_serviceUsersCard is not null && _serviceActionsCard is not null)
        {
            _serviceUsersCard.Top = _serviceActionsCard.Bottom + D(12);
        }
    }

    private static readonly string[] NotificationStyleValues = [NotificationStyles.Toast, NotificationStyles.Window];

    private Panel BuildCapabilitiesPage()
    {
        var page = MakePage();

        AddPageTitle(page, S("Cap.Title"));

        var card1 = MakeCard(page, 28, 56, 600, 448, S("Cap.Functions"));
        var y = 44;
        y = AddCheck(card1, _capNotify, S("Cap.Notifications"), y);
        // Same order as NotificationStyleValues.
        _notificationStyle.Items.Add(S("Cap.NotificationStyleToast"));
        _notificationStyle.Items.Add(S("Cap.NotificationStyleWindow"));
        y = AddField(card1, S("Cap.NotificationStyle"), _notificationStyle, y + 2, inputWidth: 260) + 2;
        // Open to change with the Windows style too: a
        // single notification can ask for the window, and it is used when Windows shows none.
        y = AddField(card1, S("Cap.NotificationMonitor"), _notificationMonitor, y, inputWidth: 260) + 2;
        // A monitor connected since the window opened is in the list when it drops down.
        _notificationMonitor.DropDown += (_, _) => FillNotificationMonitors(ChosenMonitor());
        // Also when the row that is selected already is picked. Looked at afterwards: the list
        // tells of the pick before it has moved to the row.
        _notificationMonitor.SelectionChangeCommitted += (_, _) =>
            _notificationMonitor.BeginInvoke(() => _pickedMonitor = _notificationMonitor.SelectedItem as MonitorItem);
        // Same order as NotificationPositions.All.
        _notificationPosition.Items.AddRange([
            S("Cap.NotificationPositionBottomRight"), S("Cap.NotificationPositionBottomLeft"),
            S("Cap.NotificationPositionTopRight"), S("Cap.NotificationPositionTopLeft"), S("Cap.NotificationPositionCenter")]);
        y = AddField(card1, S("Cap.NotificationPosition"), _notificationPosition, y, inputWidth: 260) + 2;
        // Same order as NotificationSizes.All.
        _notificationSize.Items.AddRange([
            S("Cap.NotificationSizeNormal"), S("Cap.NotificationSizeLarge"), S("Cap.NotificationSizeExtraLarge")]);
        y = AddField(card1, S("Cap.NotificationSize"), _notificationSize, y, inputWidth: 260) + 2;

        // The tick box takes the place of the field's label.
        _customNotificationName.Text = S("Cap.CustomNotificationName");
        _customNotificationName.Location = Pt(20, y + 2);
        _customNotificationName.Size = Sz(160, 26);
        _customNotificationName.ForeColor = TextBody;
        _customNotificationName.CheckedChanged += (_, _) => _notificationName.Enabled = _customNotificationName.Checked;
        card1.Controls.Add(_customNotificationName);
        _notificationName.MaxLength = CompanionSettings.MaxNotificationNameLength;
        _notificationName.PlaceholderText = AppIdentity.DisplayName;
        // Where AddField puts its input, without the label under the tick box.
        _notificationName.Location = Pt(188, y);
        _notificationName.Size = Sz(260, 28);
        card1.Controls.Add(_notificationName);

        // The explanation sits behind a small info sign, like the HA API's http warning.
        var nameInfo = new Label
        {
            Text = "ⓘ",
            Font = new Font("Segoe UI", 12F, FontStyle.Bold),
            ForeColor = BtnBlue,
            AutoSize = false,
            Size = Sz(28, 28),
            Location = Pt(456, y),
            TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Help
        };
        var nameTip = new ToolTip { AutomaticDelay = 150, AutoPopDelay = 15000, InitialDelay = 150, ReshowDelay = 100, ShowAlways = true };
        nameTip.SetToolTip(nameInfo, S("Cap.CustomNotificationNameHint"));
        card1.Controls.Add(nameInfo);
        y += 36;
        y = AddCheck(card1, _capSensorsService, S("Cap.SensorsService"), y);
        y = AddCheck(card1, _capSensorsApp, S("Cap.SensorsApp"), y);
        y += 6;
        y = AddField(card1, S("Cap.FastSensorInterval"), _fastSensorInterval, y, inputWidth: 100);
        card1.Controls.Add(new Label
        {
            Text = S("Cap.Seconds"), Location = Pt(296, y - 30), AutoSize = true, ForeColor = TextMuted
        });
        y = AddField(card1, S("Cap.NormalSensorInterval"), _normalSensorInterval, y, inputWidth: 100);
        card1.Controls.Add(new Label
        {
            Text = S("Cap.Seconds"), Location = Pt(296, y - 30), AutoSize = true, ForeColor = TextMuted
        });
        y = AddField(card1, S("Cap.HourlySensorInterval"), _hourlySensorInterval, y, inputWidth: 100);
        card1.Controls.Add(new Label
        {
            Text = S("Cap.Seconds"), Location = Pt(296, y - 30), AutoSize = true, ForeColor = TextMuted
        });

        var cmdY = 516;
        var card2 = MakeCard(page, 28, cmdY, 600, 50 + SystemCommandCatalog.Commands.Count * 30 + 16, S("Cap.Commands"));
        y = 44;
        card2.Controls.Add(new Label { Text = S("Cap.ColTray"), Font = new Font("Segoe UI", 8.5F, FontStyle.Bold), ForeColor = TextMuted, Location = Pt(320, y), AutoSize = true });
        card2.Controls.Add(new Label { Text = S("Cap.ColService"), Font = new Font("Segoe UI", 8.5F, FontStyle.Bold), ForeColor = TextMuted, Location = Pt(410, y), AutoSize = true });
        y += 24;

        foreach (var cmd in SystemCommandCatalog.Commands)
        {
            card2.Controls.Add(new Label
            {
                Text = S($"Cmd.{cmd.Name}"), Location = Pt(20, y + 2),
                Size = Sz(280, 22), ForeColor = TextBody
            });

            var tray = new CheckBox { Location = Pt(324, y), AutoSize = true, Enabled = cmd.SupportsTrayApp };
            tray.CheckedChanged += (_, _) => RefreshPowerCommandsState();
            card2.Controls.Add(tray);

            CheckBox? service = null;
            if (cmd.SupportsService)
            {
                service = new CheckBox { Location = Pt(418, y), AutoSize = true };
                service.CheckedChanged += (_, _) => RefreshPowerCommandsState();
                card2.Controls.Add(service);
            }
            else
            {
                card2.Controls.Add(new Label
                {
                    Text = "—", Location = Pt(420, y + 1), AutoSize = true, ForeColor = TextMuted
                });
            }

            _cmdRows.Add(new CmdRow(cmd, tray, service));
            y += 30;
        }

        var customY = cmdY + (50 + SystemCommandCatalog.Commands.Count * 30 + 16) + 20;
        var card3 = MakeCard(page, 28, customY, 600, 250, S("Cap.CustomCommands"));

        AddCardHelp(card3, S("Cap.CustomCommandsHelp"));

        SetupCustomCommandGrid();
        _customCommandGrid.Location = Pt(20, 76);
        _customCommandGrid.Size = Sz(560, 130);
        card3.Controls.Add(_customCommandGrid);
        FollowCardWidth(card3, _customCommandGrid);

        var addCmdBtn = MakeSecondaryButton(S("Sensors.Add"), 110, 30);
        addCmdBtn.Location = Pt(20, 212);
        addCmdBtn.Click += (_, _) =>
        {
            using var editor = new CustomCommandEditorForm(new CustomCommandDefinition
            {
                Enabled = true,
                TrayApp = true,
                Service = false,
                Type = CustomCommandTypes.Process,
                Name = string.Empty,
                Command = string.Empty,
                Arguments = string.Empty
            });
            if (editor.ShowDialog(this) == DialogResult.OK)
            {
                var rowIndex = AddCustomCommandRow(editor.Result);
                _customCommandGrid.CurrentCell = _customCommandGrid.Rows[rowIndex].Cells["Name"];
            }
        };
        card3.Controls.Add(addCmdBtn);

        var editCmdBtn = MakeSecondaryButton(S("Sensors.Edit"), 110, 30);
        editCmdBtn.Location = new Point(addCmdBtn.Right + D(8), D(212));
        editCmdBtn.Click += (_, _) => EditCustomCommandRow(_customCommandGrid.CurrentRow);
        card3.Controls.Add(editCmdBtn);
        _customCommandGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0)
            {
                EditCustomCommandRow(_customCommandGrid.Rows[e.RowIndex]);
            }
        };

        var removeCmdBtn = MakeSecondaryButton(S("Sensors.Remove"), 90, 30);
        removeCmdBtn.Location = new Point(editCmdBtn.Right + D(8), D(212));
        removeCmdBtn.Click += (_, _) => RemoveSelectedRows(_customCommandGrid);
        card3.Controls.Add(removeCmdBtn);

        var card4 = MakeCard(page, 28, customY + 250 + 20, 600, 232, S("Cap.WebView"));
        AddCardHelp(card4, S("Cap.WebViewHelp"));
        y = 78;
        _webViewUrl.PlaceholderText = "http://homeassistant.local:8123/lovelace/0?kiosk";
        y = AddField(card4, S("Cap.WebViewUrl"), _webViewUrl, y, inputWidth: 392);
        var sizeY = y;
        y = AddField(card4, S("Cap.WebViewSize"), _webViewWidth, y, inputWidth: 80);
        card4.Controls.Add(new Label { Text = "×", Location = Pt(276, sizeY + 4), AutoSize = true, ForeColor = TextMuted });
        _webViewHeight.Location = Pt(296, sizeY);
        _webViewHeight.Size = Sz(80, 28);
        card4.Controls.Add(_webViewHeight);
        y = AddCheck(card4, _webViewOnClick, S("Cap.WebViewOnClick"), y + 2);
        y = AddCheck(card4, _webViewKeepLoaded, S("Cap.WebViewKeep"), y);
        var previewBtn = MakeSecondaryButton(S("Cap.WebViewOpen"), 130, 30);
        previewBtn.Location = Pt(20, y + 4);
        previewBtn.Click += (_, _) =>
        {
            var url = _webViewUrl.Text.Trim();
            if (!WebViewOptions.IsWebAddress(url))
            {
                MessageBox.Show(S("Editor.InvalidWebAddress"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            DashboardPreviewHandler?.Invoke(
                url, new Size((int)_webViewWidth.Value, (int)_webViewHeight.Value), _webViewKeepLoaded.Checked);
        };
        card4.Controls.Add(previewBtn);

        // As tall as its ticks make it: a text that wraps in some language takes a line more.
        var webViewCardHeight = y + 4 + 30 + 8;
        card4.Height = D(webViewCardHeight);

        var hotkeyY = customY + 250 + 20 + webViewCardHeight + 20;
        var card5 = MakeCard(page, 28, hotkeyY, 600, 250, S("Cap.Hotkeys"));
        AddCardHelp(card5, S("Cap.HotkeysHelp"));
        SetupHotkeyGrid();
        _hotkeyGrid.Location = Pt(20, 76);
        _hotkeyGrid.Size = Sz(560, 130);
        card5.Controls.Add(_hotkeyGrid);
        FollowCardWidth(card5, _hotkeyGrid);

        var addHotkeyBtn = MakeSecondaryButton(S("Sensors.Add"), 110, 30);
        addHotkeyBtn.Location = Pt(20, 212);
        addHotkeyBtn.Click += (_, _) =>
        {
            using var editor = new HotkeyEditorForm(new HotkeyDefinition(), HotkeysInGrid(except: null));
            if (editor.ShowDialog(this) == DialogResult.OK)
            {
                AddHotkeyRow(editor.Result);
            }
        };
        card5.Controls.Add(addHotkeyBtn);

        var editHotkeyBtn = MakeSecondaryButton(S("Sensors.Edit"), 110, 30);
        editHotkeyBtn.Location = new Point(addHotkeyBtn.Right + D(8), D(212));
        editHotkeyBtn.Click += (_, _) => EditHotkeyRow(_hotkeyGrid.CurrentRow);
        card5.Controls.Add(editHotkeyBtn);
        _hotkeyGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0)
            {
                EditHotkeyRow(_hotkeyGrid.Rows[e.RowIndex]);
            }
        };

        var removeHotkeyBtn = MakeSecondaryButton(S("Sensors.Remove"), 90, 30);
        removeHotkeyBtn.Location = new Point(editHotkeyBtn.Right + D(8), D(212));
        removeHotkeyBtn.Click += (_, _) => RemoveSelectedRows(_hotkeyGrid);
        card5.Controls.Add(removeHotkeyBtn);

        return page;
    }

    // The help line under a card title. It follows the card's width: the cards shrink with
    // the window, and a label of a fixed width was simply cut off at the card's edge.
    private void AddCardHelp(Panel card, string text)
    {
        var help = new Label
        {
            Text = text, Location = Pt(20, 40), Size = Sz(560, 32),
            ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F), AutoEllipsis = true
        };
        card.Controls.Add(help);
        FollowCardWidth(card, help);
    }

    // Keeps a control as wide as its card, with the card's 20 px margins. The cards follow
    // the window; whatever had a fixed width was cut off in a narrow window and left room
    // unused in a wide one.
    private void FollowCardWidth(Panel card, Control control)
    {
        card.Layout += (_, _) => control.Width = Math.Max(D(120), card.ClientSize.Width - control.Left - D(20));
    }

    private void SetupHotkeyGrid()
    {
        StyleGrid(_hotkeyGrid);
        _hotkeyGrid.MultiSelect = true;
        _hotkeyGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Enabled", HeaderText = S("Sensors.Active"), Width = D(50) });
        _hotkeyGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = S("Sensors.Name"), Width = D(220), ReadOnly = true });
        _hotkeyGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Keys", HeaderText = S("Cap.HotkeyKeys"),
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = D(120), ReadOnly = true
        });
        _hotkeyGrid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_hotkeyGrid.IsCurrentCellDirty)
            {
                _hotkeyGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };
    }

    private int AddHotkeyRow(HotkeyDefinition hotkey)
    {
        var rowIndex = _hotkeyGrid.Rows.Add(hotkey.Enabled, hotkey.Name, hotkey.Keys);
        _hotkeyGrid.Rows[rowIndex].Tag = hotkey.Id;
        return rowIndex;
    }

    // The hotkeys of the list as it is now, saved or not, but the one being edited.
    private List<HotkeyDefinition> HotkeysInGrid(DataGridViewRow? except) =>
        _hotkeyGrid.Rows.Cast<DataGridViewRow>()
            .Where(row => !row.IsNewRow && row != except)
            .Select(row => new HotkeyDefinition
            {
                Name = Convert.ToString(row.Cells["Name"].Value) ?? string.Empty,
                Keys = Convert.ToString(row.Cells["Keys"].Value) ?? string.Empty,
            })
            .ToList();

    private void EditHotkeyRow(DataGridViewRow? row)
    {
        if (row is null || row.IsNewRow)
        {
            return;
        }

        _hotkeyGrid.EndEdit();
        using var editor = new HotkeyEditorForm(new HotkeyDefinition
        {
            Id = Convert.ToString(row.Tag) ?? Guid.NewGuid().ToString("N"),
            Enabled = Convert.ToBoolean(row.Cells["Enabled"].Value ?? true),
            Name = Convert.ToString(row.Cells["Name"].Value) ?? string.Empty,
            Keys = Convert.ToString(row.Cells["Keys"].Value) ?? string.Empty
        }, HotkeysInGrid(except: row));
        if (editor.ShowDialog(this) == DialogResult.OK)
        {
            row.SetValues(editor.Result.Enabled, editor.Result.Name, editor.Result.Keys);
        }
    }

    private Panel BuildMediaPlayerPage()
    {
        var page = MakePage();

        AddPageTitle(page, S("Mp.Title"));

        var card1 = MakeCard(page, 28, 56, 600, 230, S("Mp.Player"));
        AddCardHelp(card1, S("Mp.PlayerHelp"));
        var y = 78;
        y = AddCheck(card1, _capMedia, S("Cap.MediaPlayer"), y);
        y = AddCheck(card1, _mediaCoverArt, S("Mp.CoverArt"), y);
        y = AddField(card1, S("Mp.VolumeDevice"), _volumeDevice, y + 2, labelWidth: 180, inputWidth: 300);
        // A device plugged in since the window opened is in the list when it drops down.
        _volumeDevice.DropDown += (_, _) =>
        {
            FillVolumeDevices((_volumeDevice.SelectedItem as OutputDeviceItem)?.Choice);
        };
        // Three lines of 8.5 pt text in the longer translations at the design width.
        var volumeHint = new Label
        {
            Text = S("Mp.VolumeDeviceHint"), Location = Pt(20, y + 2), Size = Sz(560, 48),
            ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F), UseMnemonic = false
        };
        card1.Controls.Add(volumeHint);
        FollowCardWidth(card1, volumeHint);

        // The outputs and microphones that get a volume and a mute entity of their own.
        var levels = MakeCard(page, 28, 306, 600, 270, S("Mp.LevelDevices"));
        // Three lines of 8.5 pt text in the longer translations at the design width.
        var levelsHelp = new Label
        {
            Text = S("Mp.LevelDevicesHelp"), Location = Pt(20, 40), Size = Sz(560, 48),
            ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F), UseMnemonic = false
        };
        levels.Controls.Add(levelsHelp);
        FollowCardWidth(levels, levelsHelp);
        _levelDevices.Location = Pt(20, 94);
        _levelDevices.Size = Sz(560, 156);
        _levelDevices.BackColor = Color.White;
        _levelDevices.ForeColor = TextBody;
        levels.Controls.Add(_levelDevices);
        FollowCardWidth(levels, _levelDevices);
        // A device plugged in since the window opened is in the list once the list is entered.
        _levelDevices.Enter += (_, _) => FillLevelDevices(ChosenLevelDevices());

        var card2 = MakeCard(page, 28, 596, 600, 190, S("Mp.Announcements"));
        AddCardHelp(card2, S("Mp.AnnouncementsHelp"));
        y = 78;
        y = AddCheck(card2, _announceVolumeEnabled, S("Mp.AnnounceVolume"), y);
        y = AddField(card2, S("Mp.AnnounceVolumeLevel"), _announceVolume, y + 2, inputWidth: 100);
        card2.Controls.Add(new Label
        {
            Text = "%", Location = Pt(296, y - 30), AutoSize = true, ForeColor = TextMuted
        });
        AddCheck(card2, _announcePausesMedia, S("Mp.AnnouncePauses"), y + 2);
        _announceVolumeEnabled.CheckedChanged += (_, _) =>
        {
            _announceVolume.Enabled = _announceVolumeEnabled.Checked;
            _announcePausesMedia.Enabled = _announceVolumeEnabled.Checked;
        };

        // Nothing to set here: turning the PC on and off from the media player lives in the
        // integration's options, and the PC's part is the commands it allows on Capabilities.
        var card3 = MakeCard(page, 28, 806, 600, 266, S("Mp.Power"));
        // Six lines of 8.5 pt text in Hungarian at the design width.
        var powerHelp = new Label
        {
            Text = S("Mp.PowerHelp"), Location = Pt(20, 40), Size = Sz(560, 110),
            ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F),
            // "Devices & services" is a menu of Home Assistant, not a keyboard shortcut.
            UseMnemonic = false
        };
        card3.Controls.Add(powerHelp);
        FollowCardWidth(card3, powerHelp);
        card3.Controls.Add(new Label
        {
            Text = S("Mp.PowerCommands"), Location = Pt(20, 158), Size = Sz(560, 22), ForeColor = TextBody
        });
        // One command per line: the three together do not fit a line in Hungarian.
        _powerCommandsState.Location = Pt(20, 182);
        _powerCommandsState.Size = Sz(560, 64);
        _powerCommandsState.ForeColor = TextBody;
        _powerCommandsState.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        card3.Controls.Add(_powerCommandsState);
        FollowCardWidth(card3, _powerCommandsState);

        BuildSendspinCard(page, 1092);

        return page;
    }

    // The devices that are ticked now, as they were chosen.
    private List<AudioLevelDevice> ChosenLevelDevices() =>
        _levelRows.Where((_, index) => index < _levelDevices.Items.Count && _levelDevices.GetItemChecked(index)).Select(row => row.Device).ToList();

    private void FillLevelDevices(IReadOnlyList<AudioLevelDevice> chosen)
    {
        IReadOnlyList<AudioEndpoint> outputs = [];
        IReadOnlyList<AudioEndpoint> inputs = [];
        try
        {
            outputs = AudioEndpointService.ListEndpoints(inputs: false);
            inputs = AudioEndpointService.ListEndpoints(inputs: true);
        }
        catch
        {
            // No audio service, or a device going just now: the chosen ones are listed all the same.
        }

        _levelRows = AudioLevelDevices.Rows(outputs, inputs, chosen, S("Mp.LevelOutput"), S("Mp.LevelInput"), S("Mp.VolumeDeviceAway"));
        var labels = DistinctLabels(_levelRows.Select(row => row.Label).ToList());
        _levelDevices.BeginUpdate();
        _levelDevices.Items.Clear();
        for (var index = 0; index < _levelRows.Count; index++)
        {
            _levelDevices.Items.Add(labels[index], _levelRows[index].Ticked);
        }

        _levelDevices.EndUpdate();
    }

    // The PC as a Sendspin player of Music Assistant. What is set here applies on Save, like the
    // rest of the window; the status line and the token buttons work right away.
    private void BuildSendspinCard(Panel page, int top)
    {
        var card = MakeCard(page, 28, top, 600, 420, S("Mp.Sendspin"));
        AddCardHelp(card, S("Mp.SendspinHelp"));
        var y = 78;
        y = AddCheck(card, _sendspinEnabled, S("Mp.SendspinEnable"), y);
        _sendspinName.PlaceholderText = _settings.DeviceName;
        y = AddField(card, S("Mp.SendspinName"), _sendspinName, y + 2, inputWidth: 300);
        y = AddField(card, S("Mp.SendspinDevice"), _sendspinDevice, y, inputWidth: 300);
        // A device plugged in since the window opened is in the list when it drops down.
        _sendspinDevice.DropDown += (_, _) => FillSendspinDevices(_sendspinDevice.SelectedIndex > 0 ? Convert.ToString(_sendspinDevice.SelectedItem) : string.Empty);

        y += 4;
        foreach (var radio in new[] { _sendspinFound, _sendspinConnect })
        {
            radio.Text = radio == _sendspinFound ? S("Mp.SendspinFound") : S("Mp.SendspinConnect");
            radio.Location = Pt(20, y);
            radio.Size = Sz(560, 26);
            radio.ForeColor = TextBody;
            card.Controls.Add(radio);
            FollowCardWidth(card, radio);
            y += 28;
        }

        _sendspinServer.Location = Pt(44, y);
        _sendspinServer.Size = Sz(300, 28);
        card.Controls.Add(_sendspinServer);
        y += 38;

        // Three lines: what plays can be long, and the output's line below it must stay in view.
        _sendspinState.Location = Pt(20, y);
        _sendspinState.Size = Sz(560, 60);
        _sendspinState.ForeColor = TextBody;
        _sendspinState.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        _sendspinState.UseMnemonic = false;
        _sendspinState.AutoEllipsis = true;
        card.Controls.Add(_sendspinState);
        FollowCardWidth(card, _sendspinState);
        y += 64;

        var copyToken = MakeSecondaryButton(S("Mp.SendspinCopyToken"), 180, 28);
        copyToken.Location = Pt(20, y);
        copyToken.Click += (_, _) => CopySendspinToken(rotate: false);
        card.Controls.Add(copyToken);
        var newToken = MakeSecondaryButton(S("Mp.SendspinNewToken"), 140, 28);
        newToken.Location = new Point(copyToken.Right + D(8), D(y));
        newToken.Click += (_, _) => CopySendspinToken(rotate: true);
        card.Controls.Add(newToken);
        y += 38;

        var pairHelp = new Label
        {
            Text = S("Mp.SendspinPairHelp"), Location = Pt(20, y), Size = Sz(560, 50),
            ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F), UseMnemonic = false
        };
        card.Controls.Add(pairHelp);
        FollowCardWidth(card, pairHelp);
        y += 56;
        card.Height = D(y);

        _sendspinControls.AddRange([_sendspinName, _sendspinDevice, _sendspinFound, _sendspinConnect, _sendspinServer]);
        _sendspinEnabled.CheckedChanged += (_, _) => UpdateSendspinControls();
        _sendspinConnect.CheckedChanged += (_, _) => UpdateSendspinControls();
    }

    private void UpdateSendspinControls()
    {
        foreach (var control in _sendspinControls)
        {
            control.Enabled = _sendspinEnabled.Checked;
        }

        _sendspinServer.Enabled = _sendspinEnabled.Checked && _sendspinConnect.Checked;
    }

    /// <summary>A row of the volume device list: what is saved when it is the chosen one, and how it is shown.</summary>
    internal sealed class OutputDeviceItem(AudioDeviceChoice choice, string label)
    {
        public AudioDeviceChoice Choice { get; } = choice;
        public string Label { get; set; } = label;
        public override string ToString() => Label;
    }

    /// <summary>
    /// The rows of the volume device list: the outputs that are there, and the chosen one among
    /// them, found as the app finds it (AudioEndpointService.Pick). A chosen one that is not
    /// there (a headset unplugged) gets a row that says so, so that saving the window does not
    /// lose it, nor swap it for another device of its name.
    /// The chosen row keeps the choice as the settings have it, not the id of the device it was
    /// found as: a choice by the name alone stays one, and a save of something else in the
    /// window writes no new choice over what another app may have saved.
    /// </summary>
    /// <param name="known">Whether Windows has an endpoint of this id, in any state.</param>
    internal static (List<OutputDeviceItem> Rows, OutputDeviceItem? Chosen) VolumeDeviceRows(
        IReadOnlyList<AudioDeviceChoice> outputs, AudioDeviceChoice? choice, Func<string, bool> known, string awayText, string defaultText)
    {
        var rows = outputs.Select(output => new OutputDeviceItem(output, output.Name)).ToList();
        OutputDeviceItem? chosen = null;
        if (choice is not null && !string.IsNullOrWhiteSpace(choice.Name))
        {
            var found = AudioEndpointService.Pick(
                choice,
                wanted =>
                {
                    var row = rows.FirstOrDefault(row => string.Equals(row.Choice.Id, wanted, StringComparison.OrdinalIgnoreCase));
                    return (row is not null || known(wanted), row);
                },
                () => rows,
                row => row.Choice.Name);
            chosen = found is null
                ? new OutputDeviceItem(choice, $"{choice.Name} {awayText}")
                : new OutputDeviceItem(choice, found.Label);
            if (found is null)
            {
                rows.Add(chosen);
            }
            else
            {
                rows[rows.IndexOf(found)] = chosen;
            }
        }

        // Two devices of one name (two monitors of one model) would look the same in the list.
        var labels = DistinctLabels(rows.Select(row => row.Label).ToList(), defaultText);
        for (var index = 0; index < rows.Count; index++)
        {
            rows[index].Label = labels[index];
        }

        return (rows.OrderBy(row => row.Label, StringComparer.CurrentCultureIgnoreCase).ToList(), chosen);
    }

    /// <param name="choice">The chosen device; null for the Windows default.</param>
    private void FillVolumeDevices(AudioDeviceChoice? choice)
    {
        var outputs = new List<AudioDeviceChoice>();
        var knownIds = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
            {
                using (device)
                {
                    // An endpoint without a readable name (it happens with stale entries) must
                    // not cut the list short.
                    if (AudioEndpointService.TryGetFriendlyName(device) is { } deviceName)
                    {
                        outputs.Add(new AudioDeviceChoice(device.ID, deviceName));
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(choice?.Id))
            {
                knownIds[choice.Id] = AudioEndpointService.IsKnownEndpoint(enumerator, choice.Id);
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Unable to list the audio outputs: {ex.Message}");
        }

        var (rows, chosen) = VolumeDeviceRows(
            outputs, choice, id => knownIds.TryGetValue(id, out var known) && known, S("Mp.VolumeDeviceAway"), S("Mp.SendspinDefaultDevice"));

        _volumeDevice.Items.Clear();
        _volumeDevice.Items.Add(S("Mp.SendspinDefaultDevice"));
        foreach (var row in rows)
        {
            _volumeDevice.Items.Add(row);
        }

        _volumeDevice.SelectedIndex = chosen is null ? 0 : _volumeDevice.Items.IndexOf(chosen);
    }

    /// <summary>
    /// A row of the notification monitor list: what is saved with it, and how it is shown. The
    /// row of a chosen monitor that was found by its model keeps the choice as it was, and has
    /// the monitor that is there as <paramref name="Connected"/>.
    /// </summary>
    internal sealed record MonitorItem(NotificationMonitorChoice? Choice, string Label, NotificationMonitorChoice? Connected = null)
    {
        /// <summary>What to save: the monitor that is there once the user picks its row, also when it was selected already.</summary>
        public NotificationMonitorChoice? Saved(bool picked) => picked ? Connected ?? Choice : Choice;

        public override string ToString() => Label;
    }

    // The row the user picked in the list since it was filled.
    private MonitorItem? _pickedMonitor;

    private NotificationMonitorChoice? ChosenMonitor() =>
        _notificationMonitor.SelectedItem is MonitorItem item ? item.Saved(picked: ReferenceEquals(item, _pickedMonitor)) : null;

    /// <summary>
    /// The rows of the notification monitor list: the primary monitor, the one with the pointer,
    /// and every connected one. A chosen monitor that is not connected gets a row that says so,
    /// so that saving the window does not lose it.
    /// </summary>
    internal static (List<MonitorItem> Rows, int Chosen) NotificationMonitorRows(
        IReadOnlyList<ConnectedMonitor> monitors, NotificationMonitorChoice? choice, string primaryText, string pointerText, string awayText)
    {
        var rows = new List<MonitorItem>
        {
            new(null, primaryText),
            new(new NotificationMonitorChoice(NotificationMonitors.Pointer, string.Empty), pointerText),
        };
        var listed = monitors.Where(monitor => monitor.Id.Length > 0 && monitor.Screen.Length > 0).ToList();
        rows.AddRange(listed.Select(monitor => new MonitorItem(
            new NotificationMonitorChoice(monitor.Id, monitor.Name.Length == 0 ? monitor.ShortScreen : monitor.Name),
            monitor.Label)));

        choice = NotificationMonitors.Normalize(choice);
        if (choice is null)
        {
            return (rows, 0);
        }

        if (choice.Id == NotificationMonitors.Pointer)
        {
            return (rows, 1);
        }

        // The chosen row keeps the choice as the settings have it, also when the monitor was found
        // by its model: a save of something else in the window writes no new choice.
        if (NotificationMonitors.Find(choice, monitors) is { } found && listed.IndexOf(found) is >= 0 and var index)
        {
            rows[2 + index] = new MonitorItem(choice, found.Label, rows[2 + index].Choice);
            return (rows, 2 + index);
        }

        rows.Add(new MonitorItem(choice, $"{(choice.Name.Length == 0 ? choice.Id : choice.Name)} {awayText}"));
        return (rows, rows.Count - 1);
    }

    private void FillNotificationMonitors(NotificationMonitorChoice? choice)
    {
        var (rows, chosen) = NotificationMonitorRows(
            ConnectedMonitors.Read(), choice, S("Cap.NotificationMonitorPrimary"), S("Cap.NotificationMonitorPointer"), S("Mp.VolumeDeviceAway"));
        _pickedMonitor = null;
        _notificationMonitor.Items.Clear();
        foreach (var row in rows)
        {
            _notificationMonitor.Items.Add(row);
        }

        _notificationMonitor.SelectedIndex = chosen;
    }

    /// <summary>
    /// The labels of a list, each one different: a label that is there once stays as it is, the
    /// ones that are there more than once (or are the list's own first entry, as
    /// <paramref name="taken"/>) get a number, and a number is one no other label has.
    /// </summary>
    internal static string[] DistinctLabels(IReadOnlyList<string> labels, params string[] taken)
    {
        var comparer = StringComparer.CurrentCultureIgnoreCase;
        var used = new HashSet<string>(taken, comparer);
        var once = labels.GroupBy(label => label, comparer).Where(group => group.Count() == 1 && !used.Contains(group.Key)).Select(group => group.Key).ToHashSet(comparer);
        used.UnionWith(once);

        var result = labels.ToArray();
        for (var index = 0; index < result.Length; index++)
        {
            if (once.Contains(result[index]))
            {
                continue;
            }

            var number = 1;
            string numbered;
            do
            {
                numbered = $"{result[index]} ({number++})";
            }
            while (!used.Add(numbered));

            result[index] = numbered;
        }

        return result;
    }

    // The output devices there are now, the one in the settings too when it is not there (a TV
    // switched off): choosing it again must not need the device to be on.
    /// <param name="selected">The choice to keep, or null for the one in the settings; empty for the Windows default.</param>
    private void FillSendspinDevices(string? selected = null)
    {
        _sendspinDevice.Items.Clear();
        _sendspinDevice.Items.Add(S("Mp.SendspinDefaultDevice"));
        var names = new List<string>();
        try
        {
            using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.DeviceState.Active))
            {
                names.Add(device.FriendlyName);
            }
        }
        catch (Exception ex)
        {
            _log.Debug($"Unable to list the audio outputs: {ex.Message}");
        }

        var saved = selected ?? _settings.SendspinOutputDevice;
        if (!string.IsNullOrWhiteSpace(saved) && !names.Contains(saved, StringComparer.OrdinalIgnoreCase))
        {
            names.Add(saved);
        }

        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.CurrentCultureIgnoreCase))
        {
            _sendspinDevice.Items.Add(name);
        }

        var index = string.IsNullOrWhiteSpace(saved) ? 0 : _sendspinDevice.FindStringExact(saved);
        _sendspinDevice.SelectedIndex = Math.Max(0, index);
    }

    private void OnSendspinStatusChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(RefreshSendspinStatus);
        }
        catch (InvalidOperationException)
        {
            // The window is closing.
        }
    }

    private void RefreshSendspinStatus()
    {
        var status = _sendspinPlayer?.Status ?? new SendspinStatus(SendspinState.Off);
        _sendspinState.Text = SendspinStatusText(status);
    }

    internal static string SendspinStatusText(SendspinStatus status)
    {
        var server = string.IsNullOrWhiteSpace(status.ServerName) ? "Music Assistant" : status.ServerName;
        var playing = string.Join(" \u2013 ", new[] { status.Title, status.Artist }.Where(t => !string.IsNullOrWhiteSpace(t)));
        return status.State switch
        {
            SendspinState.Off => S("Mp.SendspinOff"),
            SendspinState.Starting => S("Mp.SendspinStarting"),
            SendspinState.WaitingForServer => S("Mp.SendspinWaiting"),
            SendspinState.Connecting => S("Mp.SendspinConnecting"),
            SendspinState.NeedsPairing => string.Format(S("Mp.SendspinNeedsPairing"), server),
            SendspinState.Connected => string.Format(S("Mp.SendspinConnected"), server),
            SendspinState.Playing => string.Format(S("Mp.SendspinPlaying"), playing.Length > 0 ? playing : server, status.Device ?? string.Empty),
            SendspinState.NoOutputDevice => S("Mp.SendspinNoDevice"),
            SendspinState.PortInUse => string.Format(S("Mp.SendspinPortInUse"), SendspinPlayerService.ListenPort),
            SendspinState.ServerTooOld => S("Mp.SendspinTooOld"),
            SendspinState.InvalidAddress => string.Format(S("Mp.SendspinBadAddress"), status.Detail ?? string.Empty),
            SendspinState.NotAtConsole => S("Mp.SendspinNotConsole"),
            SendspinState.ReadOnly => S("Mp.SendspinReadOnly"),
            _ => string.Format(S("Mp.SendspinFailed"), status.Detail ?? string.Empty)
        };
    }

    // One token action at a time: an older one finishing last would put its token on the clipboard.
    private bool _tokenBusy;

    private async void CopySendspinToken(bool rotate)
    {
        if (_tokenBusy)
        {
            return;
        }

        if (rotate && MessageBox.Show(S("Mp.SendspinNewTokenConfirm"), AppIdentity.DisplayName,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }

        _tokenBusy = true;
        try
        {
            var player = _sendspinPlayer ?? new SendspinPlayerService(_settings, _log);
            // Off the UI thread: the token's lock may be another app's for up to five seconds.
            string token;
            UseWaitCursor = true;
            try
            {
                token = await Task.Run(() => rotate ? player.RotatePairingToken() : player.GetPairingToken());
            }
            finally
            {
                UseWaitCursor = false;
            }

            if (IsDisposed)
            {
                return;
            }

            Clipboard.SetText(token);
            MessageBox.Show(S("Mp.SendspinTokenCopied"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Sendspin: unable to make the pairing token.");
            MessageBox.Show(string.Format(S("Mp.SendspinTokenFailed"), ex.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _tokenBusy = false;
        }
    }

    /// <summary>Which of sleep, hibernate and shutdown the media player's turn off may use on this PC, as ticked on Capabilities.</summary>
    private void RefreshPowerCommandsState()
    {
        var parts = new List<string>();
        foreach (var row in _cmdRows)
        {
            if (row.Def.Name is not ("sleep" or "hibernate" or "shutdown"))
            {
                continue;
            }

            var by = new List<string>();
            if (row.TrayApp.Checked) by.Add(S("Mp.PowerByTray"));
            if (row.Service?.Checked == true) by.Add(S("Mp.PowerByService"));
            parts.Add($"{S($"Cmd.{row.Def.Name}")}: {(by.Count == 0 ? S("Mp.PowerOff") : string.Join(", ", by))}");
        }

        _powerCommandsState.Text = string.Join(Environment.NewLine, parts);
    }

    private Panel BuildSensorsPage()
    {
        var page = MakePage();

        AddPageTitle(page, S("Sensors.Title"));

        var tabs = new TabControl
        {
            Location = Pt(28, 56),
            Size = Sz(600, 420),
            Font = new Font("Segoe UI", 9.5F)
        };
        page.Layout += (_, _) =>
        {
            var hPad = D(28);
            var bottom = D(12);
            tabs.Width = Math.Max(D(400), page.ClientSize.Width - hPad * 2);
            tabs.Height = Math.Max(D(200), page.ClientSize.Height - tabs.Top - bottom);
        };

        var builtInTab = new TabPage(S("Sensors.BuiltIn")) { BackColor = CardBg, Padding = new Padding(D(4)) };
        SetupBuiltInGrid();
        _builtInGrid.Dock = DockStyle.Fill;
        builtInTab.Controls.Add(_builtInGrid);
        tabs.TabPages.Add(builtInTab);

        var customTab = new TabPage(S("Sensors.Custom")) { BackColor = CardBg, Padding = new Padding(D(4)) };
        SetupCustomGrid();
        _customGrid.Dock = DockStyle.Fill;

        var infoPanel = BuildCustomSensorInfoPanel();

        var btnPanel = new Panel { Dock = DockStyle.Bottom, Height = D(40), BackColor = CardBg };
        var addBtn = MakeSecondaryButton(S("Sensors.Add"), 110, 30);
        addBtn.Location = Pt(4, 6);
        addBtn.Click += (_, _) =>
        {
            using var editor = NewCustomSensorEditor(new CustomSensorDefinition
                {
                    Enabled = true,
                    TrayApp = true,
                    Service = true,
                    Type = CustomSensorTypes.ProcessRunning,
                    Name = string.Empty,
                    Parameter = string.Empty,
                    PollingProfile = SensorPollingProfiles.ToKey(SensorPollingProfile.Normal)
                });
            if (editor.ShowDialog(this) == DialogResult.OK)
            {
                var rowIndex = AddCustomSensorRow(editor.Result);
                MarkCustomSensorValueNotTested(_customGrid.Rows[rowIndex]);
                _customGrid.CurrentCell = _customGrid.Rows[rowIndex].Cells["Name"];
            }
        };

        var editBtn = MakeSecondaryButton(S("Sensors.Edit"), 110, 30);
        editBtn.Location = new Point(addBtn.Right + D(8), D(6));
        editBtn.Click += (_, _) => EditCustomSensorRow(_customGrid.CurrentRow);
        _customGrid.CellDoubleClick += (_, e) =>
        {
            if (e.RowIndex >= 0)
            {
                EditCustomSensorRow(_customGrid.Rows[e.RowIndex]);
            }
        };

        var removeBtn = MakeSecondaryButton(S("Sensors.Remove"), 90, 30);
        removeBtn.Location = new Point(editBtn.Right + D(8), D(6));
        removeBtn.Click += (_, _) => RemoveSelectedRows(_customGrid);
        var testBtn = MakeSecondaryButton(S("Sensors.TestValue"), 110, 30);
        testBtn.Location = new Point(removeBtn.Right + D(8), D(6));
        testBtn.Click += async (_, _) => await UpdateSelectedCustomSensorValueAsync();
        btnPanel.Controls.Add(addBtn);
        btnPanel.Controls.Add(editBtn);
        btnPanel.Controls.Add(removeBtn);
        btnPanel.Controls.Add(testBtn);

        _customGrid.CellEndEdit += (_, e) =>
        {
            if (e.RowIndex >= 0 &&
                _customGrid.Columns[e.ColumnIndex].Name is "Type" or "Parameter")
            {
                MarkCustomSensorValueNotTested(_customGrid.Rows[e.RowIndex]);
            }
        };
        _customGrid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_customGrid.IsCurrentCellDirty)
            {
                _customGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };

        _builtInGrid.CellClick += (_, e) =>
        {
            if (e.RowIndex < 0 ||
                e.ColumnIndex < 0 ||
                _builtInGrid.Columns[e.ColumnIndex].Name != "Attributes" ||
                _builtInGrid.Rows[e.RowIndex].Tag is not string key ||
                BuiltInSensorCatalog.Find(key) is not { HasMultipleValues: true } definition)
            {
                return;
            }

            var sensorRow = _builtInGrid.Rows[e.RowIndex];
            var roles = BuiltInSensorCatalog.AttributeSensorRoles(
                definition,
                Convert.ToBoolean(sensorRow.Cells["TrayApp"].Value ?? false),
                Convert.ToBoolean(sensorRow.Cells["Service"].Value ?? false));
            var rowIndexes = new List<int>();
            foreach (var attributePath in BuiltInSensorCatalog.SuggestedAttributePaths(definition))
            {
                rowIndexes.Add(AddCustomSensorRow(new CustomSensorDefinition
                {
                    Enabled = true,
                    TrayApp = roles.TrayApp,
                    Service = roles.Service,
                    Type = CustomSensorTypes.BuiltInAttribute,
                    // This becomes the entity name in Home Assistant, so it follows that language,
                    // like the built-in sensor names do.
                    Name = string.Format(Strings.GetHa("Sensors.AttributeSensorName"), Strings.GetHa($"Sensor.{definition.Key}"), GetAttributeDisplayName(attributePath)),
                    Parameter = attributePath,
                    Unit = BuiltInSensorCatalog.AttributeUnit(attributePath),
                    PollingProfile = SensorPollingProfiles.ToKey(definition.PollingProfile)
                }));
            }

            if (rowIndexes.Count == 0)
            {
                return;
            }

            tabs.SelectedTab = customTab;
            _customGrid.ClearSelection();
            _customGrid.Rows[rowIndexes[0]].Selected = true;
            _customGrid.CurrentCell = _customGrid.Rows[rowIndexes[0]].Cells["Parameter"];
            foreach (var rowIndex in rowIndexes)
            {
                MarkCustomSensorValueNotTested(_customGrid.Rows[rowIndex]);
            }
        };

        customTab.Controls.Add(_customGrid);
        customTab.Controls.Add(btnPanel);
        customTab.Controls.Add(infoPanel);
        tabs.TabPages.Add(customTab);

        page.Controls.Add(tabs);
        return page;
    }

    private void SetupBuiltInGrid()
    {
        StyleGrid(_builtInGrid);
        _builtInGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "TrayApp", HeaderText = S("Cap.ColTray"), Width = D(50) });
        _builtInGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Service", HeaderText = S("Cap.ColSvc"), Width = D(50) });
        _builtInGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Name", HeaderText = S("Sensors.Sensor"), AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            MinimumWidth = D(200), ReadOnly = true
        });
        // Fast, normal or hourly is the user's choice; push-driven and startup sensors keep
        // theirs (the cell is locked for them).
        _builtInGrid.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "Profile", HeaderText = S("Sensors.Profile"), Width = D(100),
            SortMode = DataGridViewColumnSortMode.NotSortable,
            DataSource = BuildPollingProfileOptions(editableOnly: true),
            DisplayMember = "Value", ValueMember = "Key",
            FlatStyle = FlatStyle.Flat, DisplayStyle = DataGridViewComboBoxDisplayStyle.Nothing
        });
        _builtInGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Attributes", HeaderText = string.Empty, Width = D(36), ReadOnly = true,
            SortMode = DataGridViewColumnSortMode.NotSortable,
            DefaultCellStyle = { Alignment = DataGridViewContentAlignment.MiddleCenter }
        });
    }

    private void SetupCustomGrid()
    {
        StyleGrid(_customGrid);
        // Shift and Ctrl pick several rows: Remove and Test then work on all of them.
        _customGrid.MultiSelect = true;
        _customGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Enabled", HeaderText = S("Sensors.Active"), Width = D(50) });
        _customGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "TrayApp", HeaderText = S("Cap.ColTray"), Width = D(50) });
        _customGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Service", HeaderText = S("Cap.ColSvc"), Width = D(50) });
        var sensorTypes = new[]
        {
            CustomSensorTypes.ProcessRunning,
            CustomSensorTypes.ServiceStatus,
            CustomSensorTypes.DiskFree,
            CustomSensorTypes.BuiltInAttribute,
            CustomSensorTypes.Command,
            CustomSensorTypes.CommandPowerShell,
            CustomSensorTypes.CommandPwsh,
            CustomSensorTypes.LibreHardwareMonitor
        }
            .Select(t => new KeyValuePair<string, string>(t, S($"SensorType.{t}")))
            .ToArray();
        // Everything but the three ticks is edited in the editor dialog (Add, Edit, or a
        // double click), where there is room for it; here the row is only shown.
        _customGrid.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "Type", HeaderText = S("Sensors.Type"), Width = D(150),
            DataSource = sensorTypes, ValueMember = "Key", DisplayMember = "Value",
            ReadOnly = true, DisplayStyle = DataGridViewComboBoxDisplayStyle.Nothing
        });
        _customGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = S("Sensors.Name"), Width = D(130), ReadOnly = true });
        _customGrid.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "Profile", HeaderText = S("Sensors.Profile"), Width = D(100),
            DataSource = BuildPollingProfileOptions(), ValueMember = "Key", DisplayMember = "Value",
            ReadOnly = true, DisplayStyle = DataGridViewComboBoxDisplayStyle.Nothing
        });
        _customGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Parameter", HeaderText = S("Sensors.Parameter"),
            Width = D(170), MinimumWidth = D(80), ReadOnly = true
        });
        _customGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Unit", HeaderText = S("Sensors.Unit"), Width = D(60), MinimumWidth = D(45), ReadOnly = true
        });
        _customGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Value", HeaderText = S("Sensors.Value"), AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill,
            MinimumWidth = D(110), ReadOnly = true
        });
    }

    private void SetupCustomCommandGrid()
    {
        StyleGrid(_customCommandGrid);
        _customCommandGrid.MultiSelect = true;
        _customCommandGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Enabled", HeaderText = S("Sensors.Active"), Width = D(50) });
        _customCommandGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "TrayApp", HeaderText = S("Cap.ColTray"), Width = D(50) });
        _customCommandGrid.Columns.Add(new DataGridViewCheckBoxColumn { Name = "Service", HeaderText = S("Cap.ColSvc"), Width = D(50) });
        var commandTypes = CustomCommandTypes.InOrder
            .Select(t => new KeyValuePair<string, string>(t, S($"CmdType.{t}")))
            .ToArray();
        _customCommandGrid.Columns.Add(new DataGridViewComboBoxColumn
        {
            Name = "Type", HeaderText = S("Sensors.Type"), Width = D(110),
            DataSource = commandTypes, ValueMember = "Key", DisplayMember = "Value",
            ReadOnly = true, DisplayStyle = DataGridViewComboBoxDisplayStyle.Nothing
        });
        _customCommandGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Name", HeaderText = S("Sensors.Name"), Width = D(120), ReadOnly = true });
        _customCommandGrid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Command", HeaderText = S("Cap.CommandColumn"), Width = D(150), ReadOnly = true });
        _customCommandGrid.Columns.Add(new DataGridViewTextBoxColumn
        {
            Name = "Arguments", HeaderText = S("Cap.ArgumentsColumn"),
            AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = D(90), ReadOnly = true
        });
        _customCommandGrid.CurrentCellDirtyStateChanged += (_, _) =>
        {
            if (_customCommandGrid.IsCurrentCellDirty)
            {
                _customCommandGrid.CommitEdit(DataGridViewDataErrorContexts.Commit);
            }
        };
    }

    private int AddCustomCommandRow(CustomCommandDefinition command)
    {
        var rowIndex = _customCommandGrid.Rows.Add(
            command.Enabled,
            command.TrayApp,
            command.Service,
            CustomCommandTypes.Normalize(command.Type),
            command.Name,
            command.Command,
            command.Arguments);
        _customCommandGrid.Rows[rowIndex].Tag = command.Id;
        return rowIndex;
    }

    private void EditCustomCommandRow(DataGridViewRow? row)
    {
        if (row is null || row.IsNewRow)
        {
            return;
        }

        _customCommandGrid.EndEdit();
        using var editor = new CustomCommandEditorForm(new CustomCommandDefinition
        {
            Id = Convert.ToString(row.Tag) ?? Guid.NewGuid().ToString("N"),
            Enabled = Convert.ToBoolean(row.Cells["Enabled"].Value ?? true),
            TrayApp = Convert.ToBoolean(row.Cells["TrayApp"].Value ?? false),
            Service = Convert.ToBoolean(row.Cells["Service"].Value ?? false),
            Type = CustomCommandTypes.Normalize(Convert.ToString(row.Cells["Type"].Value) ?? CustomCommandTypes.Process),
            Name = Convert.ToString(row.Cells["Name"].Value) ?? string.Empty,
            Command = Convert.ToString(row.Cells["Command"].Value) ?? string.Empty,
            Arguments = Convert.ToString(row.Cells["Arguments"].Value) ?? string.Empty
        });
        if (editor.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var command = editor.Result;
        row.SetValues(command.Enabled, command.TrayApp, command.Service, command.Type, command.Name, command.Command, command.Arguments);
    }

    private CustomSensorEditorForm NewCustomSensorEditor(CustomSensorDefinition sensor)
    {
        return new CustomSensorEditorForm(
            sensor,
            _settings,
            _log,
            BuildPollingProfileOptions().Select(option => new CustomEditorForm.Option(option.Key, option.Value)));
    }

    private void EditCustomSensorRow(DataGridViewRow? row)
    {
        if (row is null || row.IsNewRow)
        {
            return;
        }

        _customGrid.EndEdit();
        using var editor = NewCustomSensorEditor(BuildCustomSensorFromRow(row, forceEnabled: false));
        if (editor.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var sensor = editor.Result;
        row.SetValues(
            sensor.Enabled,
            sensor.TrayApp,
            sensor.Service,
            sensor.Type,
            sensor.Name,
            SensorPollingProfiles.NormalizeKey(sensor.PollingProfile, SensorPollingProfile.Normal),
            sensor.Parameter,
            sensor.Unit);
        ApplyRoleLocks(row, sensor);
        MarkCustomSensorValueNotTested(row);
    }

    private Panel BuildCustomSensorInfoPanel()
    {
        var panel = new Panel { Dock = DockStyle.Top, Height = D(44), BackColor = Color.FromArgb(239, 246, 255) };
        panel.Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(191, 219, 254));
            e.Graphics.DrawRectangle(pen, 0, 0, panel.Width - 1, panel.Height - 1);
        };

        panel.Controls.Add(new Label
        {
            Text = "i",
            Location = Pt(10, 10),
            Size = Sz(22, 22),
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = BtnBlue,
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 9F, FontStyle.Bold)
        });
        var help = new Label
        {
            Text = S("Sensors.CustomHelp"),
            Location = Pt(40, 6),
            Size = Sz(520, 34),
            ForeColor = TextBody,
            Font = new Font("Segoe UI", 8.5F),
            AutoEllipsis = true
        };
        panel.Controls.Add(help);
        // As wide as the panel allows: a fixed width was cut off in a narrow window, and
        // wasted room in a wide one.
        panel.Layout += (_, _) => help.Width = Math.Max(D(120), panel.ClientSize.Width - D(50));
        return panel;
    }

    private static string GetAttributeDisplayName(string attributePath)
    {
        var lastDot = attributePath.LastIndexOf('.');
        var name = AttributeIndex.Replace(lastDot >= 0 ? attributePath[(lastDot + 1)..] : attributePath, string.Empty);
        var key = $"Attribute.{name}";
        var translated = Strings.GetHa(key);
        var display = translated == key ? name : translated;

        // A drive's sensors are told apart by its letter (drive_space.D.free_gb: "D: Free (GB)").
        var parts = attributePath.Split('.');
        if (parts.Length >= 3 && parts[^2] is [var letter] && char.IsAsciiLetterUpper(letter))
        {
            return $"{letter}: {display}";
        }

        // The second GPU's or display's sensor is told apart from the first one's by a number.
        var index = AttributeIndex.Match(attributePath);
        return index.Success && int.TryParse(index.Groups[1].Value, out var position) && position > 0
            ? $"{display} {position + 1}"
            : display;
    }

    private static readonly System.Text.RegularExpressions.Regex AttributeIndex = new(@"\[(\d+)\]", System.Text.RegularExpressions.RegexOptions.Compiled);

    private KeyValuePair<string, string>[] BuildPollingProfileOptions(bool includePush = false, bool editableOnly = false)
    {
        var options = Enum.GetValues<SensorPollingProfile>()
            // Startup is never a choice for a built-in sensor; it is shown for a locked cell only.
            .Where(profile => !editableOnly || profile != SensorPollingProfile.Startup)
            .Select(profile => new KeyValuePair<string, string>(
                SensorPollingProfiles.ToKey(profile),
                GetPollingProfileDisplayName(profile)));
        if (includePush)
        {
            // Not a choice, only what a push-driven sensor's locked cell shows.
            options = options.Append(new KeyValuePair<string, string>("push", S("PollingProfile.push")));
        }

        return options.ToArray();
    }

    private string GetPollingProfileDisplayName(SensorPollingProfile profile)
    {
        return S($"PollingProfile.{SensorPollingProfiles.ToKey(profile)}");
    }

    private void StyleGrid(DataGridView grid)
    {
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AutoGenerateColumns = false;
        grid.RowHeadersVisible = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.MultiSelect = false;
        grid.ScrollBars = ScrollBars.Both;
        grid.BackgroundColor = CardBg;
        grid.BorderStyle = BorderStyle.None;
        grid.GridColor = BorderClr;
        grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(219, 234, 254);
        grid.DefaultCellStyle.SelectionForeColor = TextDark;
        grid.ColumnHeadersDefaultCellStyle.BackColor = PageBg;
        grid.ColumnHeadersDefaultCellStyle.ForeColor = TextDark;
        grid.ColumnHeadersDefaultCellStyle.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
        grid.EnableHeadersVisualStyles = false;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        grid.RowTemplate.Height = D(24);
    }

    private Panel BuildServicePage()
    {
        var page = MakePage();
        AddPageTitle(page, S("Service.Title"));

        ConfigureStatusLabel(
            _serviceWarning,
            "⚠  " + S("General.ServiceNotInstalledWarning"),
            Color.FromArgb(255, 243, 224),
            Color.FromArgb(180, 60, 0));
        page.Controls.Add(_serviceWarning);
        page.Layout += (_, _) => LayoutServiceStatusMessage();

        var statusLabel = new Label
        {
            Text = CompanionServiceManager.GetStatusText(),
            Location = Pt(20, 44), Size = Sz(540, 64),
            ForeColor = TextBody, Font = new Font("Segoe UI", 9.5F)
        };

        var card1 = MakeCard(page, 28, 56, 600, 160, S("Service.Status"));
        _serviceStatusCard = card1;
        card1.Controls.Add(statusLabel);

        var refreshBtn = MakeSecondaryButton(S("Service.Refresh"), 100, 30);
        refreshBtn.Location = Pt(20, 116);
        refreshBtn.Click += (_, _) =>
        {
            statusLabel.Text = CompanionServiceManager.GetStatusText();
            UpdateGeneralStatusMessages();
            UpdateServiceStatusMessage();
        };
        card1.Controls.Add(refreshBtn);

        var card2 = MakeCard(page, 28, 228, 600, 140, S("Service.Actions"));
        _serviceActionsCard = card2;

        var installBtn = MakePrimaryButton(S("Service.Install"), 170, 36);
        installBtn.Location = Pt(20, 48);
        installBtn.Click += async (_, _) =>
        {
            // Installing keeps only what was approved before; what the settings ask the
            // service to run beyond that is shown and approved separately, right after.
            var (outcome, error) = await ElevatedRun.StartAsync("--install-service");
            if (outcome == ElevatedOutcome.Finished)
            {
                await ServiceApproval.RequestIfNeededAsync(this, _settings, _log);
            }
            else if (outcome == ElevatedOutcome.Busy)
            {
                _log.Warning("The service installation was not started: an earlier administrator run is still going.");
                MessageBox.Show(this, S("Access.Busy"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (outcome == ElevatedOutcome.StillRunning)
            {
                _log.Warning("The service installation has not finished yet.");
                MessageBox.Show(this, S("Access.StillRunning"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else if (outcome == ElevatedOutcome.NotStarted)
            {
                // No administrator run to say anything: this is the only place the user hears it.
                _log.Warning($"The service installation could not be started: {error}");
                MessageBox.Show(this, string.Format(S("Access.Failed"), error), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            else if (outcome == ElevatedOutcome.Failed)
            {
                // The administrator run itself has told the user what went wrong (it runs
                // without --quiet, so it shows its own message); here it goes to the log.
                _log.Warning($"The service installation did not finish as asked: {error ?? "no detail"}.");
            }

            statusLabel.Text = CompanionServiceManager.GetStatusText();
            UpdateGeneralStatusMessages();
            UpdateServiceStatusMessage();
        };
        card2.Controls.Add(installBtn);

        // Each after the one before it: the first one grows with a longer translation.
        var startBtn = MakeSecondaryButton(S("Service.Start"), 100, 36);
        startBtn.Location = new Point(Math.Max(D(200), installBtn.Right + D(10)), installBtn.Top);
        startBtn.Click += (_, _) =>
        {
            CompanionServiceManager.RunElevated("--start-service", _log);
            statusLabel.Text = CompanionServiceManager.GetStatusText();
            UpdateGeneralStatusMessages();
            UpdateServiceStatusMessage();
        };
        card2.Controls.Add(startBtn);

        var stopBtn = MakeSecondaryButton(S("Service.Stop"), 100, 36);
        stopBtn.Location = new Point(startBtn.Right + D(10), installBtn.Top);
        stopBtn.Click += (_, _) =>
        {
            CompanionServiceManager.RunElevated("--stop-service", _log);
            statusLabel.Text = CompanionServiceManager.GetStatusText();
            UpdateGeneralStatusMessages();
            UpdateServiceStatusMessage();
        };
        card2.Controls.Add(stopBtn);

        var uninstallBtn = MakeSecondaryButton(S("Service.Uninstall"), 110, 36);
        uninstallBtn.Location = Pt(20, 96);
        uninstallBtn.ForeColor = Color.FromArgb(185, 28, 28);
        uninstallBtn.Click += (_, _) =>
        {
            if (MessageBox.Show(S("Service.ConfirmUninstall"), AppIdentity.DisplayName,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
            {
                CompanionServiceManager.RunElevated("--uninstall-service", _log);
                statusLabel.Text = CompanionServiceManager.GetStatusText();
                UpdateGeneralStatusMessages();
                UpdateServiceStatusMessage();
            }
        };
        card2.Controls.Add(uninstallBtn);

        // Who may use HASS.Agent on this PC, and the kiosk: settings of the PC, not of one user,
        // which an administrator makes, as the service. They were in the Danger Zone.
        var card3 = MakeCard(page, 28, 380, 600, 140, S("Service.Users"));
        _serviceUsersCard = card3;
        var usersHints = new List<Label>();
        Button AddUsersRow(int row, string textKey, string hintKey)
        {
            var y = 48 + row * 42;
            var button = MakeSecondaryButton(S(textKey), 190, 32);
            button.Location = Pt(20, y);
            card3.Controls.Add(button);
            var hint = new Label
            {
                Text = S(hintKey), Location = Pt(222, y - 1),
                Size = Sz(360, 34), ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F),
                TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
            };
            card3.Controls.Add(hint);
            usersHints.Add(hint);
            return button;
        }

        // The note shown to a user left out and the docs send people to "Service, Users of this PC".
        AddUsersRow(0, "Access.Button", "Danger.UsersHint").Click += (_, _) => SettingsAccessForm.Show(this, _paths, _settings, _log);
        var kioskBtn = AddUsersRow(1, "Kiosk.Button", "Danger.KioskHint");
        kioskBtn.Click += (_, _) => KioskForm.Show(this, _log);
        card3.Layout += (_, _) =>
        {
            foreach (var hint in usersHints)
            {
                hint.Width = Math.Max(D(160), card3.ClientSize.Width - hint.Left - D(20));
            }

            var height = kioskBtn.Bottom + D(20);
            if (card3.Height != height)
            {
                card3.Height = height;
            }
        };

        UpdateServiceStatusMessage();
        return page;
    }

    private Panel BuildAboutPage()
    {
        var page = MakePage();

        var card = MakeCard(page, 28, 56, 600, 286, null);

        var icon = LoadIcon();
        if (icon is not null)
        {
            card.Controls.Add(new PictureBox
            {
                Image = icon.ToBitmap(),
                Location = Pt(28, 26),
                Size = Sz(72, 72),
                SizeMode = PictureBoxSizeMode.Zoom
            });
        }

        card.Controls.Add(new Label
        {
            Text = AppIdentity.DisplayName, Font = new Font("Segoe UI", 18F, FontStyle.Bold),
            ForeColor = TextDark, Location = Pt(120, 24), AutoSize = true
        });
        card.Controls.Add(new Label
        {
            Text = $"{S("About.Version")}: {_settings.SoftwareVersion}",
            ForeColor = TextBody, Location = Pt(122, 62), AutoSize = true
        });
        card.Controls.Add(new Label
        {
            Text = $"{S("About.Developer")}: {_settings.Manufacturer}",
            ForeColor = TextBody, Location = Pt(122, 86), AutoSize = true
        });
        card.Controls.Add(new Label
        {
            Text = S("About.Description"),
            ForeColor = TextMuted, Location = Pt(122, 120), AutoSize = true
        });

        var websiteBtn = MakeSecondaryButton(S("About.Website"), 110, 32);
        websiteBtn.Click += (_, _) => OpenUrl(AppIdentity.WebsiteUrl);

        var githubBtn = MakeSecondaryButton("GitHub", 110, 32);
        githubBtn.Click += (_, _) => OpenUrl(AppIdentity.GitHubRepositoryUrl);

        var issueBtn = MakeSecondaryButton(S("About.ReportIssue"), 150, 32);
        issueBtn.Click += (_, _) => OpenUrl($"{AppIdentity.GitHubRepositoryUrl}/issues/new");

        // Release tags carry a "v" prefix and keep any pre-release suffix (v10.6.2-beta.1).
        var notesBtn = MakeSecondaryButton(S("About.ReleaseNotes"), 140, 32);
        notesBtn.Click += (_, _) => OpenUrl($"{AppIdentity.GitHubRepositoryUrl}/releases/tag/v{_settings.SoftwareVersion}");

        var supportBtn = MakeSecondaryButton(S("About.Support"), 190, 32);
        supportBtn.Click += (_, _) => OpenUrl(AppIdentity.SupportUrl);

        // The star is the one thing the project asks for, here and nowhere else in the app.
        var starBtn = MakeSecondaryButton(S("About.Star"), 170, 32);
        starBtn.Click += (_, _) => OpenUrl(AppIdentity.GitHubRepositoryUrl);

        // The buttons flow and wrap with the card: in a narrow window or a language with
        // longer words the last one ran past the card's edge when each had a fixed place.
        var buttons = new FlowLayoutPanel
        {
            Location = Pt(28, 174), Size = Sz(544, 72),
            FlowDirection = FlowDirection.LeftToRight, WrapContents = true, BackColor = Color.Transparent
        };
        foreach (var button in new[] { websiteBtn, githubBtn, issueBtn, notesBtn, supportBtn, starBtn })
        {
            button.Margin = new Padding(0, 0, D(8), D(8));
            buttons.Controls.Add(button);
        }
        card.Controls.Add(buttons);
        card.Layout += (_, _) =>
        {
            var width = Math.Max(D(200), card.ClientSize.Width - buttons.Left - D(20));
            buttons.Width = width;
            buttons.Height = buttons.GetPreferredSize(new Size(width, 0)).Height;
            card.Height = buttons.Bottom + D(20);
        };

        var updatesCard = BuildUpdatesCard(page);
        page.Layout += (_, _) =>
        {
            var top = card.Bottom + D(20);
            if (updatesCard.Top != top)
            {
                updatesCard.Top = top;
            }
        };

        return page;
    }

    /// <summary>
    /// The About page's Updates card, laid out like the Service page's: Check updates, and the
    /// two dialogs with the update settings (UpdateSettingsForm) and the proxy (UpdateProxyForm).
    /// Each saves what it was closed with at once; the window's Save button is not needed.
    /// </summary>
    private Panel BuildUpdatesCard(Panel page)
    {
        var card = MakeCard(page, 28, 362, 600, 200, S("About.Updates"));
        var hints = new List<Label>();
        Button AddRow(int row, Button button, string hintText)
        {
            var y = 48 + row * 46;
            button.Location = Pt(20, y);
            card.Controls.Add(button);
            var hint = new Label
            {
                Text = hintText, Location = Pt(222, y - 1),
                Size = Sz(360, 34), ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F),
                TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
            };
            card.Controls.Add(hint);
            hints.Add(hint);
            return button;
        }

        var checkBtn = AddRow(0, MakePrimaryButton(S("About.CheckUpdates"), 190, 32), S("About.CheckUpdatesHint"));
        checkBtn.Click += async (_, _) => await CheckForUpdatesAsync(checkBtn);
        var settingsBtn = AddRow(1, MakeSecondaryButton(S("About.UpdateSettings"), 190, 32), S("About.UpdateSettingsHint"));
        settingsBtn.Click += (_, _) => ShowUpdateSettings();
        var proxyBtn = AddRow(2, MakeSecondaryButton(S("About.ProxySettings"), 190, 32), string.Empty);
        proxyBtn.Click += (_, _) => ShowProxySettings();
        _updateSettingsButtons.Clear();
        _updateSettingsButtons.AddRange([settingsBtn, proxyBtn]);
        _proxyHint = hints[^1];
        UpdateProxyHint();

        card.Layout += (_, _) =>
        {
            foreach (var hint in hints)
            {
                hint.Width = Math.Max(D(160), card.ClientSize.Width - hint.Left - D(20));
            }

            var height = proxyBtn.Bottom + D(20);
            if (card.Height != height)
            {
                card.Height = height;
            }
        };

        return card;
    }

    /// <summary>
    /// The Proxy settings row says what the update check goes through now. Also called when
    /// settings taken over at a handover are kept under this window (TrayApplicationContext).
    /// </summary>
    internal void UpdateProxyHint()
    {
        if (_proxyHint is null)
        {
            return;
        }

        var now = !_settings.UpdateProxyCustom
            ? S("About.ProxyWindows")
            : UpdateProxy.TryParseAddress(_settings.UpdateProxyAddress, out var address)
                ? address.GetLeftPart(UriPartial.Authority)
                // A settings file edited or imported by hand: the update check refuses it.
                : S("About.ProxyNotUsable");
        _proxyHint.Text = string.Format(S("About.ProxySettingsHint"), now);
    }

    /// <summary>
    /// The beta channel and "updates only at this PC", saved as the dialog is closed with Save;
    /// Home Assistant hears of the second at once.
    /// </summary>
    private void ShowUpdateSettings()
    {
        var opened = (Beta: _settings.BetaUpdatesEnabled, LocalOnly: _settings.RemoteUpdateInstallBlocked);
        if (UpdateSettingsForm.Ask(this, opened.Beta, opened.LocalOnly) is not { } chosen)
        {
            return;
        }

        // Only what was changed in the dialog is written: another user's app may have ticked
        // "updates only at this PC" while it was open, and a box left as it was must not untick it.
        var betaChanged = chosen.Beta != opened.Beta;
        var localChanged = chosen.LocalOnly != opened.LocalOnly;
        if (!betaChanged && !localChanged)
        {
            return;
        }

        // Both in one save, under the gate as every write from this window: a handover's reload
        // of the settings must not come between the change and its save and put the old value
        // back. A save that fails takes both back, so the app never holds what the file does not say.
        // Without a change of its own the switch is the file's (SettingsStore.Save keeps it).
        Exception? failure;
        lock (SettingsStore.Gate)
        {
            var betaBefore = _settings.BetaUpdatesEnabled;
            if (betaChanged)
            {
                _settings.BetaUpdatesEnabled = chosen.Beta;
            }

            failure = localChanged
                ? _settings.TrySetRemoteUpdateInstallBlocked(
                    chosen.LocalOnly,
                    settings => SettingsStore.Save(_paths, settings, withItsRemoteInstallSwitch: true))
                : TrySaveSettings();
            if (failure is not null)
            {
                _settings.BetaUpdatesEnabled = betaBefore;
            }
        }

        if (failure is not null)
        {
            _log.Warning($"Unable to save the update settings: {failure.Message}");
            MessageBox.Show(string.Format(S("Danger.Error"), failure.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        if (betaChanged)
        {
            _log.Info($"Beta update channel {(chosen.Beta ? "enabled" : "disabled")}.");
        }

        if (localChanged)
        {
            _log.Info($"Update installs asked for from Home Assistant are {(chosen.LocalOnly ? "refused: updates only at this PC" : "allowed again")}.");
        }

        // Home Assistant hears at once: the switch with the state, and for another channel the
        // state is checked anew (the kept result was for the old one).
        if (RemoteInstallSwitchHandler is not null)
        {
            _ = RemoteInstallSwitchHandler();
        }
    }

    /// <summary>The proxy for the updates, saved as the dialog is closed with Save.</summary>
    private void ShowProxySettings()
    {
        // All five from one moment: a handover's reload must not give the dialog one proxy's
        // address and another one's password.
        UpdateProxyChoice current;
        UpdateProxyFields opened;
        bool beta;
        lock (SettingsStore.Gate)
        {
            current = new UpdateProxyChoice(
                _settings.UpdateProxyCustom, _settings.UpdateProxyAddress, _settings.UpdateProxyLogin,
                _settings.UpdateProxyUser, _settings.GetUpdateProxyPassword());
            opened = _settings.UpdateProxyKey();
            beta = _settings.BetaUpdatesEnabled;
        }

        if (UpdateProxyForm.Ask(this, current, _settings.SoftwareVersion, beta) is not { } chosen)
        {
            return;
        }

        Exception? failure = null;
        var changedMeanwhile = false;
        UpdateProxy saved = UpdateProxy.Windows;
        lock (SettingsStore.Gate)
        {
            // Settings taken over at a handover while the dialog was open: what it shows is not
            // what is saved any more, and a password typed for one proxy must not go to another.
            // Nothing is mixed; the dialog opens again with the proxy saved now.
            changedMeanwhile = _settings.UpdateProxyKey() != opened;

            // Protected again only when it was changed: DPAPI makes another text of the same
            // password each time, and the update check takes a new protected text for a new proxy.
            // Before anything is changed: a protection that fails leaves the proxy as it was.
            var passwordProtected = _settings.UpdateProxyPasswordProtected;
            if (!changedMeanwhile && chosen.Password != current.Password)
            {
                try
                {
                    passwordProtected = _settings.ProtectUpdateProxyPassword(chosen.Password);
                }
                catch (System.Security.Cryptography.CryptographicException ex)
                {
                    failure = ex;
                }
            }

            if (!changedMeanwhile && failure is null)
            {
                var before = (_settings.UpdateProxyCustom, _settings.UpdateProxyAddress, _settings.UpdateProxyLogin,
                    _settings.UpdateProxyUser, _settings.UpdateProxyPasswordProtected);
                (_settings.UpdateProxyCustom, _settings.UpdateProxyAddress, _settings.UpdateProxyLogin,
                    _settings.UpdateProxyUser, _settings.UpdateProxyPasswordProtected) =
                    (chosen.Custom, chosen.Address, chosen.Login, chosen.User, passwordProtected);

                failure = TrySaveSettings();
                if (failure is not null)
                {
                    // Not in the file, so not in use either: the next check or save keeps the old one.
                    (_settings.UpdateProxyCustom, _settings.UpdateProxyAddress, _settings.UpdateProxyLogin,
                        _settings.UpdateProxyUser, _settings.UpdateProxyPasswordProtected) = before;
                }
                else
                {
                    saved = UpdateProxy.From(_settings);
                }
            }
        }

        if (changedMeanwhile)
        {
            _log.Info("The proxy for the updates was changed elsewhere while its dialog was open; it opens again.");
            MessageBox.Show(S("About.ProxyChangedMeanwhile"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            if (IsDisposed)
            {
                // Closed by another handover while the notice was open.
                return;
            }

            UpdateProxyHint();
            ShowProxySettings();
            return;
        }

        if (failure is null)
        {
            _log.Info($"The update checks go through {saved}.");
            // Home Assistant hears at once: the state is checked anew through the new proxy.
            if (RemoteInstallSwitchHandler is not null)
            {
                _ = RemoteInstallSwitchHandler();
            }
        }
        else
        {
            _log.Warning($"Unable to save the proxy for the updates: {failure.Message}");
            MessageBox.Show(string.Format(S("Danger.Error"), failure.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        UpdateProxyHint();
    }

    /// <summary>Saves the settings; what went wrong in writing the file, or null.</summary>
    private Exception? TrySaveSettings()
    {
        try
        {
            SettingsStore.Save(_paths, _settings);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return ex;
        }
    }

    // ── Settings load / save ───────────────────────────────────────

    private Panel BuildDangerZonePage()
    {
        var page = MakePage();

        AddPageTitle(page, S("Danger.Title"));

        var warning = new Label();
        ConfigureStatusLabel(
            warning,
            "⚠  " + S("Danger.Warning"),
            Color.FromArgb(153, 27, 27),
            Color.White);
        warning.Location = Pt(28, 56);
        warning.Size = Sz(720, 48);
        page.Controls.Add(warning);

        // Tool picker view — one button per tool, each opening its own sub-view.
        var toolsCard = MakeCard(page, 28, 116, 720, 478, S("Danger.Tools"));
        var subCards = new List<Panel>();

        void ShowView(Panel? sub)
        {
            toolsCard.Visible = sub is null;
            foreach (var item in subCards)
                item.Visible = ReferenceEquals(item, sub);
        }

        Panel AddToolCard(string titleKey, Action? onLeave)
        {
            var card = MakeCard(page, 28, 116, 720, 456, S(titleKey));
            card.Visible = false;
            subCards.Add(card);

            var back = MakeSecondaryButton(S("Danger.Back"), 90, 30);
            back.Location = Pt(20, 44);
            back.Click += (_, _) =>
            {
                onLeave?.Invoke();
                ShowView(null);
            };
            card.Controls.Add(back);
            return card;
        }

        var hintLabels = new List<Label>();

        Button AddToolRow(int row, string textKey, string hintKey)
        {
            var y = 44 + row * 42;
            var btn = MakeSecondaryButton(S(textKey), 230, 32);
            btn.Location = Pt(20, y);
            toolsCard.Controls.Add(btn);
            // Two lines tall, centred on the button: the hints are sentences, and one line
            // of them does not fit next to the button in a window of the default size.
            var hint = new Label
            {
                Text = S(hintKey), Location = Pt(262, y - 1),
                Size = Sz(430, 34), ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F),
                TextAlign = ContentAlignment.MiddleLeft, AutoEllipsis = true
            };
            toolsCard.Controls.Add(hint);
            hintLabels.Add(hint);
            return btn;
        }

        var mqttCard = BuildDangerMqttCard(AddToolCard);
        var debugCard = BuildDangerDebugCard(AddToolCard);
        var monitorCard = BuildDangerMonitorCard(AddToolCard);

        // Only what can do harm or is for finding faults. Backup / restore and the import from the
        // classic app are on the General page now, the users of this PC and the kiosk on the
        // Service page, and the update switches on the About page.
        AddToolRow(0, "Danger.MqttMaintenance", "Danger.MqttMaintenanceHint").Click += (_, _) => ShowView(mqttCard);
        var republishBtn = AddToolRow(1, "Danger.Republish", "Danger.RepublishHint");
        republishBtn.Click += (_, _) => _ = RepublishDiscoveryAsync(republishBtn);
        AddToolRow(2, "Danger.DebugLog", "Danger.DebugLogHint").Click += (_, _) =>
        {
            ShowView(debugCard);
            RefreshDebugLog();
            _debugTimer.Start();
        };
        AddToolRow(3, "Danger.Monitor", "Danger.MonitorHint").Click += (_, _) => ShowView(monitorCard);
        var factoryBtn = AddToolRow(4, "Danger.FactoryReset", "Danger.FactoryResetHint");
        factoryBtn.ForeColor = Color.FromArgb(185, 28, 28);
        factoryBtn.Click += (_, _) => FactoryReset();

        // Fast sensors below 5 seconds — persists immediately too. The text wraps in the box.
        var fastCheck = new CheckBox
        {
            Text = S("Danger.FastSensors"), Location = Pt(20, 254),
            Size = Sz(680, 48), ForeColor = TextBody, Checked = _settings.FastSensorsUnlocked,
            TextAlign = ContentAlignment.TopLeft, CheckAlign = ContentAlignment.TopLeft
        };
        fastCheck.CheckedChanged += (_, _) =>
        {
            if (_settings.FastSensorsUnlocked == fastCheck.Checked)
            {
                return;
            }

            _settings.FastSensorsUnlocked = fastCheck.Checked;
            // Switching it off with 1–4 s set brings the interval back up to the floor.
            _settings.FastSensorIntervalSeconds = Math.Max(_settings.FastSensorIntervalSeconds, _settings.FastSensorIntervalMinimum);
            _fastSensorInterval.Minimum = _settings.FastSensorIntervalMinimum;
            _fastSensorInterval.Value = Math.Max(_fastSensorInterval.Value, _fastSensorInterval.Minimum);
            SettingsStore.Save(_paths, _settings);
            _log.Info($"Fast sensors below 5 seconds {(fastCheck.Checked ? "unlocked" : "locked")}.");
        };
        toolsCard.Controls.Add(fastCheck);

        toolsCard.Layout += (_, _) =>
        {
            var hintWidth = Math.Max(D(200), toolsCard.ClientSize.Width - D(262) - D(20));
            foreach (var hint in hintLabels)
            {
                hint.Width = hintWidth;
            }

            // The sentence wraps at this width: the box is as tall as its text needs and the card
            // grows with it, otherwise a narrow window cut the end of the warning off.
            fastCheck.Width = Math.Max(D(420), toolsCard.ClientSize.Width - D(40));
            var textHeight = TextRenderer.MeasureText(
                fastCheck.Text, fastCheck.Font, new Size(fastCheck.Width - D(24), int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height;
            var height = Math.Max(D(26), textHeight + D(8));
            if (fastCheck.Height != height)
            {
                fastCheck.Height = height;
            }

            var top = factoryBtn.Bottom + D(14);
            if (fastCheck.Top != top)
            {
                fastCheck.Top = top;
            }

            var cardHeight = fastCheck.Bottom + D(16);
            if (toolsCard.Height != cardHeight)
            {
                toolsCard.Height = cardHeight;
            }
        };

        page.Layout += (_, _) =>
        {
            // The warning is as tall as its text needs at this width, and the cards start
            // below it; with a fixed height the end of the sentence was simply not shown.
            var textWidth = Math.Max(D(100), toolsCard.Width - warning.Padding.Horizontal);
            var textHeight = TextRenderer.MeasureText(
                warning.Text, warning.Font, new Size(textWidth, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height;
            warning.Size = new Size(toolsCard.Width, Math.Max(D(48), textHeight + D(16)));
            warning.BringToFront();

            var cardTop = warning.Bottom + D(12);
            toolsCard.Top = cardTop;
            foreach (var sub in subCards)
            {
                sub.Top = cardTop;
                sub.Height = Math.Max(D(320), page.ClientSize.Height - sub.Top - D(12));
            }
        };

        return page;
    }

    private Panel BuildDangerMqttCard(Func<string, Action?, Panel> addToolCard)
    {
        var mqttCard = addToolCard("Danger.RetainedCard", null);

        var loadOwn = MakeSecondaryButton(S("Danger.LoadOwn"), 210, 30);
        loadOwn.Location = Pt(118, 44);
        loadOwn.Click += (_, _) => _ = LoadRetainedAsync(ownOnly: true);
        mqttCard.Controls.Add(loadOwn);

        var loadAll = MakeSecondaryButton(S("Danger.LoadAll"), 210, 30);
        loadAll.Location = Pt(336, 44);
        loadAll.Click += (_, _) => _ = LoadRetainedAsync(ownOnly: false);
        mqttCard.Controls.Add(loadAll);

        _dangerStatus.Location = Pt(20, 82);
        _dangerStatus.Size = Sz(680, 20);
        _dangerStatus.ForeColor = TextMuted;
        mqttCard.Controls.Add(_dangerStatus);

        _dangerList.View = View.Details;
        _dangerList.CheckBoxes = true;
        _dangerList.FullRowSelect = true;
        _dangerList.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _dangerList.Location = Pt(20, 108);
        _dangerList.Size = Sz(680, 290);
        _dangerList.Font = new Font("Consolas", 9F);
        _dangerList.Columns.Add(S("Danger.ColTopic"), D(440));
        _dangerList.Columns.Add(S("Danger.ColSize"), D(80));
        _dangerList.Columns.Add(S("Danger.ColDevice"), D(130));
        mqttCard.Controls.Add(_dangerList);

        var selectAll = new CheckBox
        {
            Text = S("Danger.SelectAll"), Location = Pt(20, 410),
            Size = Sz(220, 26), ForeColor = TextBody
        };
        selectAll.CheckedChanged += (_, _) =>
        {
            foreach (ListViewItem item in _dangerList.Items)
                item.Checked = selectAll.Checked;
        };
        mqttCard.Controls.Add(selectAll);

        var deleteBtn = MakePrimaryButton(S("Danger.DeleteSelected"), 190, 32);
        deleteBtn.BackColor = Color.FromArgb(220, 38, 38);
        deleteBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(185, 28, 28);
        deleteBtn.Location = Pt(510, 406);
        deleteBtn.Click += (_, _) => _ = DeleteRetainedSelectedAsync();
        mqttCard.Controls.Add(deleteBtn);

        mqttCard.Layout += (_, _) =>
        {
            var margin = D(20);
            _dangerStatus.Width = mqttCard.ClientSize.Width - margin * 2;
            _dangerList.Width = mqttCard.ClientSize.Width - margin * 2;
            _dangerList.Height = Math.Max(D(120), mqttCard.ClientSize.Height - _dangerList.Top - D(58));
            selectAll.Top = _dangerList.Bottom + D(14);
            deleteBtn.Top = _dangerList.Bottom + D(10);
            deleteBtn.Left = mqttCard.ClientSize.Width - deleteBtn.Width - margin;

            var topicWidth = _dangerList.ClientSize.Width
                - _dangerList.Columns[1].Width
                - _dangerList.Columns[2].Width
                - D(4);
            if (topicWidth > D(100))
            {
                _dangerList.Columns[0].Width = topicWidth;
            }
        };

        _dangerButtons.AddRange([loadOwn, loadAll, deleteBtn]);
        return mqttCard;
    }

    private Panel BuildDangerDebugCard(Func<string, Action?, Panel> addToolCard)
    {
        var card = addToolCard("Danger.DebugLog", () => _debugTimer.Stop());

        var verbose = new CheckBox
        {
            Text = S("Danger.DebugVerbose"), Location = Pt(118, 47),
            Size = Sz(560, 26), ForeColor = TextBody, Checked = _log.VerboseEnabled
        };
        verbose.CheckedChanged += (_, _) => _log.VerboseEnabled = verbose.Checked;
        card.Controls.Add(verbose);

        _debugFilter.PlaceholderText = S("Danger.DebugFilter");
        _debugFilter.Location = Pt(20, 82);
        _debugFilter.Size = Sz(300, 28);
        _debugFilter.TextChanged += (_, _) => RefreshDebugLog();
        card.Controls.Add(_debugFilter);

        _debugLogBox.ReadOnly = true;
        _debugLogBox.Multiline = true;
        _debugLogBox.ScrollBars = ScrollBars.Both;
        _debugLogBox.WordWrap = false;
        _debugLogBox.Font = new Font("Consolas", 8.5F);
        _debugLogBox.BackColor = Color.FromArgb(15, 23, 42);
        _debugLogBox.ForeColor = Color.FromArgb(226, 232, 240);
        _debugLogBox.Location = Pt(20, 118);
        _debugLogBox.Size = Sz(680, 300);
        card.Controls.Add(_debugLogBox);

        _debugTimer.Tick += (_, _) => RefreshDebugLog();

        card.Layout += (_, _) =>
        {
            var margin = D(20);
            _debugLogBox.Width = card.ClientSize.Width - margin * 2;
            _debugLogBox.Height = Math.Max(D(120), card.ClientSize.Height - _debugLogBox.Top - D(16));
        };

        return card;
    }

    private void RefreshDebugLog()
    {
        try
        {
            using var stream = new FileStream(_paths.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            const int maxBytes = 128 * 1024;
            if (stream.Length > maxBytes)
            {
                stream.Seek(-maxBytes, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();

            var filter = _debugFilter.Text.Trim();
            if (filter.Length > 0)
            {
                text = string.Join(
                    Environment.NewLine,
                    text.Split('\n')
                        .Where(line => line.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        .Select(line => line.TrimEnd('\r')));
            }

            if (text == _debugRendered)
            {
                return;
            }

            _debugRendered = text;
            _debugLogBox.Text = text;
            _debugLogBox.SelectionStart = _debugLogBox.TextLength;
            _debugLogBox.ScrollToCaret();
        }
        catch
        {
            // The log file may be momentarily locked — retry on the next tick.
        }
    }

    private Panel BuildDangerMonitorCard(Func<string, Action?, Panel> addToolCard)
    {
        Button? toggle = null;
        var card = addToolCard("Danger.Monitor", () => _ = StopLiveMonitorAsync(toggle));

        toggle = MakeSecondaryButton(S("Danger.MonitorStart"), 140, 30);
        toggle.Location = Pt(118, 44);
        var toggleButton = toggle;
        toggle.Click += (_, _) => _ = ToggleLiveMonitorAsync(toggleButton);
        card.Controls.Add(toggle);

        _monitorList.View = View.Details;
        _monitorList.FullRowSelect = true;
        _monitorList.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _monitorList.MultiSelect = false;
        _monitorList.Location = Pt(20, 84);
        _monitorList.Size = Sz(680, 220);
        _monitorList.Font = new Font("Consolas", 9F);
        _monitorList.Columns.Add(S("Danger.ColTime"), D(90));
        _monitorList.Columns.Add(S("Danger.ColTopic"), D(440));
        _monitorList.Columns.Add(S("Danger.ColSize"), D(80));
        _monitorList.Columns.Add(S("Danger.ColRetain"), D(36));
        _monitorList.SelectedIndexChanged += (_, _) =>
        {
            _monitorPayload.Text = _monitorList.SelectedItems.Count > 0
                ? (string)(_monitorList.SelectedItems[0].Tag ?? string.Empty)
                : string.Empty;
        };
        card.Controls.Add(_monitorList);

        _monitorPayload.ReadOnly = true;
        _monitorPayload.Multiline = true;
        _monitorPayload.ScrollBars = ScrollBars.Vertical;
        _monitorPayload.Font = new Font("Consolas", 8.5F);
        _monitorPayload.BackColor = PageBg;
        _monitorPayload.Location = Pt(20, 314);
        _monitorPayload.Size = Sz(680, 110);
        card.Controls.Add(_monitorPayload);

        card.Layout += (_, _) =>
        {
            var margin = D(20);
            var width = card.ClientSize.Width - margin * 2;
            _monitorPayload.Width = width;
            _monitorPayload.Top = card.ClientSize.Height - _monitorPayload.Height - D(16);
            _monitorList.Width = width;
            _monitorList.Height = Math.Max(D(100), _monitorPayload.Top - _monitorList.Top - D(10));

            var topicWidth = _monitorList.ClientSize.Width
                - _monitorList.Columns[0].Width
                - _monitorList.Columns[2].Width
                - _monitorList.Columns[3].Width
                - D(4);
            if (topicWidth > D(100))
            {
                _monitorList.Columns[1].Width = topicWidth;
            }
        };

        return card;
    }

    private async Task ToggleLiveMonitorAsync(Button toggle)
    {
        if (_liveMonitor is not null)
        {
            await StopLiveMonitorAsync(toggle);
            return;
        }

        if (!_settings.MqttEnabled || string.IsNullOrWhiteSpace(_settings.MqttHost))
        {
            MessageBox.Show(S("Danger.MqttRequired"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var monitor = new MqttLiveMonitor();
        toggle.Enabled = false;
        try
        {
            await monitor.StartAsync(_settings, OnMonitorMessage, CancellationToken.None);
            _liveMonitor = monitor;
            toggle.Text = S("Danger.MonitorStop");
        }
        catch (Exception ex)
        {
            monitor.Dispose();
            MessageBox.Show(string.Format(S("Danger.Error"), ex.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            toggle.Enabled = true;
        }
    }

    private async Task StopLiveMonitorAsync(Button? toggle)
    {
        var monitor = _liveMonitor;
        _liveMonitor = null;
        if (monitor is not null)
        {
            await monitor.StopAsync();
        }

        if (toggle is not null)
        {
            toggle.Text = S("Danger.MonitorStart");
        }
    }

    private void OnMonitorMessage(string topic, string payload, bool retained)
    {
        if (IsDisposed)
        {
            return;
        }

        try
        {
            BeginInvoke(() =>
            {
                var item = new ListViewItem(DateTime.Now.ToString("HH:mm:ss")) { Tag = payload };
                item.SubItems.Add(topic);
                item.SubItems.Add($"{Encoding.UTF8.GetByteCount(payload)} B");
                item.SubItems.Add(retained ? "R" : string.Empty);
                _monitorList.Items.Add(item);
                while (_monitorList.Items.Count > 500)
                {
                    _monitorList.Items.RemoveAt(0);
                }

                item.EnsureVisible();
            });
        }
        catch
        {
            // The form may be closing.
        }
    }

    private Panel BuildBackupCard(Panel page)
    {
        var card = MakeCard(page, 28, 758, 720, 140, S("Danger.Backup"));

        var note = new Label
        {
            Text = S("Danger.BackupNote"), Location = Pt(20, 44),
            Size = Sz(680, 36), ForeColor = TextMuted, Font = new Font("Segoe UI", 8.5F)
        };
        card.Controls.Add(note);

        var exportBtn = MakeSecondaryButton(S("Danger.Export"), 210, 32);
        exportBtn.Location = Pt(20, 128);
        exportBtn.Click += (_, _) => ExportSettings();
        card.Controls.Add(exportBtn);

        var importBtn = MakeSecondaryButton(S("Danger.Import"), 210, 32);
        importBtn.Location = Pt(238, 128);
        importBtn.Click += async (_, _) => await ImportSettingsAsync();
        card.Controls.Add(importBtn);

        var classicBtn = MakeSecondaryButton(S("Danger.ImportClassic"), 210, 32);
        classicBtn.Location = Pt(456, 128);
        classicBtn.Click += async (_, _) => await ImportClassicAsync(null, confirmed: false);
        card.Controls.Add(classicBtn);

        // The note was a fixed box and the buttons sat side by side whatever the width, so in a
        // narrow window the end of the sentence and the last button were cut off.
        card.Layout += (_, _) =>
        {
            var width = Math.Max(D(200), card.ClientSize.Width - D(40));
            var height = TextRenderer.MeasureText(
                note.Text, note.Font, new Size(width, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height;
            note.Size = new Size(width, Math.Max(D(18), height));

            // The buttons in a row, the next one below when it does not fit.
            var location = new Point(D(20), note.Bottom + D(8));
            foreach (var button in new[] { exportBtn, importBtn, classicBtn })
            {
                if (location.X > D(20) && location.X + button.Width > card.ClientSize.Width - D(20))
                {
                    location = new Point(D(20), location.Y + button.Height + D(8));
                }

                button.Location = location;
                location = new Point(button.Right + D(8), location.Y);
            }

            // As tall as what is in it: the buttons wrap in a narrow window.
            var cardHeight = classicBtn.Bottom + D(20);
            if (card.Height != cardHeight)
            {
                card.Height = cardHeight;
            }
        };

        return card;
    }

    private void ExportSettings()
    {
        using var dialog = new SaveFileDialog
        {
            Filter = "JSON (*.json)|*.json",
            FileName = $"hassagent-settings-{DateTime.Now:yyyyMMdd}.json"
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            SettingsStore.Export(_settings, dialog.FileName);
            _log.Info($"Settings exported to {dialog.FileName}.");
            MessageBox.Show(string.Format(S("Danger.ExportDone"), dialog.FileName), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(string.Format(S("Danger.Error"), ex.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ImportSettingsAsync()
    {
        using var dialog = new OpenFileDialog { Filter = "JSON (*.json)|*.json" };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var confirm = MessageBox.Show(
            S("Danger.ImportConfirm"),
            AppIdentity.DisplayName,
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes)
        {
            return;
        }

        try
        {
            var imported = SettingsStore.Import(dialog.FileName);
            // The imported settings as they are, "updates only at this PC" included.
            SettingsStore.Save(_paths, imported, withItsRemoteInstallSwitch: true);
            await ServiceApproval.RequestIfNeededAsync(this, imported, _log);
            _log.Info("Settings imported from file; restarting.");
            MessageBox.Show(S("Danger.ImportDone"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            RestartApplication();
        }
        catch (Exception ex)
        {
            MessageBox.Show(string.Format(S("Danger.Error"), ex.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// A PC with the classic HASS.Agent's settings and no connection set up here yet: offers,
    /// once, to take them over. Later the General page's button does the same.
    /// </summary>
    /// <returns>Whether the question was asked.</returns>
    private async Task<bool> OfferClassicImportAsync()
    {
        if (_settings.ClassicImportOffered || _settings.MqttEnabled || _settings.HaApiEnabled || IsDisposed)
        {
            return false;
        }

        var install = ClassicImport.Find();
        if (!install.Exists)
        {
            return false;
        }

        // Asked once, whatever the answer. Settings this user cannot write could not take an
        // import either: then not asked at all.
        _settings.ClassicImportOffered = true;
        try
        {
            SettingsStore.Save(_paths, _settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // Not asked, so not "asked once": the next opening tries again.
            _settings.ClassicImportOffered = false;
            _log.Warning($"Not offering the classic HASS.Agent's settings: the settings cannot be saved ({ex.Message}).");
            return false;
        }

        var take = new TaskDialogButton(S("Classic.Import"));
        var skip = new TaskDialogButton(S("Classic.NotNow"));
        var page = new TaskDialogPage
        {
            Caption = AppIdentity.DisplayName,
            Heading = S("Classic.Heading"),
            Text = S("Classic.Offer"),
            Icon = TaskDialogIcon.Information,
            Buttons = { take, skip },
            DefaultButton = take,
        };

        if (TaskDialog.ShowDialog(this, page) == take)
        {
            await ImportClassicAsync(install, confirmed: true);
        }

        return true;
    }

    private async Task ImportClassicAsync(ClassicInstall? install, bool confirmed)
    {
        install ??= ClassicImport.Find();
        if (!install.Exists)
        {
            MessageBox.Show(S("Classic.NotFound"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (!confirmed && MessageBox.Show(
                S("Classic.Confirm"),
                AppIdentity.DisplayName,
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            return;
        }

        try
        {
            var settings = SettingsStore.Clone(_settings);
            var result = ClassicImport.Apply(ClassicImport.Read(install), settings);
            if (!result.Connection && !result.Dashboard && result.Sensors.Count == 0 && result.Commands.Count == 0 && result.Skipped.Count == 0)
            {
                MessageBox.Show(S("Classic.Empty"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            settings.ClassicImportOffered = true;
            SettingsStore.Save(_paths, settings);
            _log.Info($"Took over the classic HASS.Agent's settings: {result.Sensors.Count} sensors, {result.Commands.Count} commands, " +
                $"connection {(result.Connection ? "yes" : "no")}, left out: {(result.Skipped.Count == 0 ? "nothing" : string.Join(", ", result.Skipped))}.");
            await ServiceApproval.RequestIfNeededAsync(this, settings, _log);
            ShowClassicImportResult(result);
            // Back with the window open: what came over is there to see, and a PC on the HA
            // API hears about a user of its own once it is connected.
            RestartApplication(openWindow: true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(string.Format(S("Danger.Error"), ex.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ShowClassicImportResult(ClassicImportResult result)
    {
        var lines = new List<string> { string.Format(S("Classic.Done"), result.Sensors.Count, result.Commands.Count) };
        if (result.Connection)
        {
            var mqtt = result.Mqtt;
            lines.Add(S(mqtt && result.HaApi ? "Classic.DoneBoth" : result.HaApi ? "Classic.DoneHaApi" : "Classic.DoneMqtt"));
            lines.Add(S(mqtt ? "Classic.AddInHaMqtt" : "Classic.AddInHaApi"));
        }

        if (result.Dashboard)
        {
            lines.Add(S("Classic.Dashboard"));
        }

        if (result.WebSocketDropped)
        {
            lines.Add(S("Classic.WebSocket"));
        }

        if (result.CertificatesDropped)
        {
            lines.Add(S("Classic.Certificates"));
        }

        if (ClassicImport.IsRunning())
        {
            lines.Add(S("Classic.StillRunning"));
        }

        lines.Add(S("Classic.Restart"));

        var page = new TaskDialogPage
        {
            Caption = AppIdentity.DisplayName,
            Heading = S("Classic.DoneHeading"),
            Text = string.Join("\n\n", lines),
            Icon = TaskDialogIcon.ShieldSuccessGreenBar,
            Buttons = { TaskDialogButton.OK },
        };

        if (result.Skipped.Count > 0)
        {
            page.Expander = new TaskDialogExpander
            {
                Text = S("Classic.Skipped") + "\n" + string.Join("\n", result.Skipped.Select(item => "• " + item)),
                CollapsedButtonText = string.Format(S("Classic.ShowSkipped"), result.Skipped.Count),
                Position = TaskDialogExpanderPosition.AfterFootnote,
            };
        }

        TaskDialog.ShowDialog(this, page);
    }

    private void FactoryReset()
    {
        var confirm1 = MessageBox.Show(
            S("Danger.FactoryConfirm1"),
            S("Danger.FactoryReset"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm1 != DialogResult.Yes)
        {
            return;
        }

        var confirm2 = MessageBox.Show(
            S("Danger.FactoryConfirm2"),
            S("Danger.FactoryReset"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm2 != DialogResult.Yes)
        {
            return;
        }

        try
        {
            SettingsStore.FactoryReset(_paths, _log);
            _log.Info("Factory reset complete; restarting.");
            RestartApplication();
        }
        catch (Exception ex)
        {
            MessageBox.Show(string.Format(S("Danger.Error"), ex.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    /// <summary>
    /// A PC connected with an administrator's token: offers, once the window opens, to swap it
    /// for a Home Assistant user of the PC's own (not an administrator), made by the integration.
    /// "Not now" asks again the next time; "Don't ask again" is kept in the settings.
    /// </summary>
    /// <returns>Whether the question was asked.</returns>
    private async Task<bool> OfferOwnHaUserAsync()
    {
        var (user, canProvision) = HaTokenProbe?.Invoke() ?? (null, false);
        if (_settings.HaApiOwnUserDeclined || HaUserProvisioner is null || user is not { IsAdmin: true } || !canProvision || IsDisposed)
        {
            return false;
        }

        var create = new TaskDialogButton(S("HaUser.Create"));
        var later = new TaskDialogButton(S("HaUser.Later"));
        var never = new TaskDialogButton(S("HaUser.Never"));
        var page = new TaskDialogPage
        {
            Caption = AppIdentity.DisplayName,
            Heading = S("HaUser.Heading"),
            Text = S("HaUser.Text"),
            Icon = TaskDialogIcon.ShieldWarningYellowBar,
            Buttons = { create, later, never },
            DefaultButton = create,
        };

        var answer = TaskDialog.ShowDialog(this, page);
        if (answer == never)
        {
            _settings.HaApiOwnUserDeclined = true;
            SettingsStore.Save(_paths, _settings);
        }
        else if (answer == create)
        {
            await CreateOwnHaUserAsync();
        }

        return true;
    }

    /// <summary>Has the integration make a Home Assistant user of this PC's own, and switches to its token.</summary>
    private async Task CreateOwnHaUserAsync()
    {
        if (HaUserProvisioner is null)
        {
            return;
        }

        _haApiCreateUser?.Hide();
        try
        {
            var (token, user) = await HaUserProvisioner();
            _settings.SetHaApiToken(token);
            // The field is what a later Save writes: it must hold the new token as well.
            _haApiToken.Text = token;
            SettingsStore.Save(_paths, _settings);
            _log.Info($"The HA API now uses the Home Assistant user {user}, made for this PC.");
            SettingsSaved?.Invoke(this, EventArgs.Empty);
            TaskDialog.ShowDialog(this, new TaskDialogPage
            {
                Caption = AppIdentity.DisplayName,
                Heading = S("HaUser.DoneHeading"),
                Text = string.Format(S("HaUser.DoneText"), user),
                Icon = TaskDialogIcon.ShieldSuccessGreenBar,
            });
            ShowTokenUser();
        }
        catch (Exception ex)
        {
            _log.Warning($"Creating a Home Assistant user for this PC failed: {ex.Message}");
            TaskDialog.ShowDialog(this, new TaskDialogPage
            {
                Caption = AppIdentity.DisplayName,
                Heading = S("HaUser.FailedHeading"),
                Text = string.Format(S("HaUser.FailedText"), ex.Message),
                Icon = TaskDialogIcon.Error,
            });
        }
    }

    private async Task RepublishDiscoveryAsync(Button button)
    {
        if (DiscoveryRepublishHandler is null)
        {
            return;
        }

        button.Enabled = false;
        try
        {
            var published = await DiscoveryRepublishHandler();
            MessageBox.Show(
                published ? S("Danger.RepublishDone") : S("Danger.RepublishNotConnected"),
                AppIdentity.DisplayName,
                MessageBoxButtons.OK,
                published ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(string.Format(S("Danger.Error"), ex.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            button.Enabled = true;
        }
    }

    private static void RestartApplication(bool openWindow = false)
    {
        // The single-instance mutex is still held while this process exits, so relaunch after a
        // short delay from a detached shell; --await-exit has the new instance wait for this one
        // to leave when the delay was not enough (a goodbye to Music Assistant takes a moment).
        var arguments = (openWindow ? " --open-window" : string.Empty) + " --await-exit";
        Process.Start(new ProcessStartInfo
        {
            FileName = SystemTools.InSystem32("cmd.exe"),
            Arguments = $"/c timeout /t 2 /nobreak >nul & start \"\" \"{Application.ExecutablePath}\"{arguments}",
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = true,
            UseShellExecute = false
        });
        // Only once the launcher is on its way: an exit without it is no restart.
        AppRestart.Pending = true;
        Application.Exit();
    }

    private async Task LoadRetainedAsync(bool ownOnly)
    {
        if (!_settings.MqttEnabled || string.IsNullOrWhiteSpace(_settings.MqttHost))
        {
            MessageBox.Show(S("Danger.MqttRequired"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        SetDangerBusy(true);
        _dangerStatus.Text = S("Danger.Loading");
        _dangerList.Items.Clear();

        try
        {
            var messages = await MqttRetainedBrowser.ScanAsync(_settings, CancellationToken.None);
            if (ownOnly)
            {
                messages = messages.Where(m => m.IsOwnDevice).ToList();
            }

            foreach (var message in messages)
            {
                var item = new ListViewItem(message.Topic) { Tag = message.Topic };
                item.SubItems.Add($"{message.PayloadSize} B");
                item.SubItems.Add(message.IsOwnDevice ? S("Danger.ThisDevice") : S("Danger.OtherDevice"));
                _dangerList.Items.Add(item);
            }

            _dangerStatus.Text = messages.Count == 0
                ? S("Danger.NoMessages")
                : string.Format(S("Danger.Found"), messages.Count);
        }
        catch (Exception ex)
        {
            _dangerStatus.Text = string.Empty;
            _log.Warning($"Danger Zone scan failed: {ex.Message}");
            MessageBox.Show(string.Format(S("Danger.Error"), ex.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetDangerBusy(false);
        }
    }

    private async Task DeleteRetainedSelectedAsync()
    {
        var topics = _dangerList.CheckedItems.Cast<ListViewItem>()
            .Select(item => (string)item.Tag!)
            .ToList();
        if (topics.Count == 0)
        {
            return;
        }

        var confirm = MessageBox.Show(
            string.Format(S("Danger.ConfirmDelete"), topics.Count),
            S("Danger.Title"),
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2);
        if (confirm != DialogResult.Yes)
        {
            return;
        }

        SetDangerBusy(true);
        try
        {
            await MqttRetainedBrowser.DeleteAsync(_settings, topics, CancellationToken.None);
            foreach (var item in _dangerList.CheckedItems.Cast<ListViewItem>().ToList())
            {
                _dangerList.Items.Remove(item);
            }

            _dangerStatus.Text = string.Format(S("Danger.Deleted"), topics.Count);
            _log.Info($"Danger Zone: deleted {topics.Count} retained MQTT message(s).");
        }
        catch (Exception ex)
        {
            _log.Warning($"Danger Zone delete failed: {ex.Message}");
            MessageBox.Show(string.Format(S("Danger.Error"), ex.Message), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            SetDangerBusy(false);
        }
    }

    private void SetDangerBusy(bool busy)
    {
        foreach (var button in _dangerButtons)
        {
            button.Enabled = !busy;
        }
    }

    private void LoadSettings()
    {
        _deviceName.Text = _settings.DeviceName;
        _localApiEnabled.Checked = _settings.LocalApiEnabled;
        _bindHost.Text = _settings.BindHost;
        _port.Value = _settings.Port;
        _autoStart.Checked = _settings.AutoStartOnLogin || StartupManager.IsEnabled();
        _showStartup.Checked = _settings.ShowStartupNotification;
        _dangerZoneCheck.Checked = _settings.DangerZoneEnabled;

        var langIdx = Strings.AvailableLanguages.ToList().IndexOf(_settings.Language);
        _langCombo.SelectedIndex = langIdx >= 0 ? langIdx : 0;
        var haLangIdx = Strings.AvailableLanguages.ToList().IndexOf(_settings.HaLanguage);
        _haLangCombo.SelectedIndex = haLangIdx >= 0 ? haLangIdx : 0;

        _mqttEnabled.Checked = _settings.MqttEnabled;
        _mqttHost.Text = _settings.MqttHost;
        _mqttPort.Value = _settings.MqttPort;
        _mqttUser.Text = _settings.MqttUsername;
        _mqttPass.Text = _settings.GetMqttPassword();
        _mqttTls.Checked = _settings.MqttUseTls;
        _mqttRetain.Checked = _settings.MqttRetainDiscovery;

        _haApiEnabled.Checked = _settings.HaApiEnabled;
        _haApiUrl.Text = _settings.HaApiUrl;
        _haApiToken.Text = _settings.GetHaApiToken();

        _webViewUrl.Text = _settings.WebViewUrl;
        _webViewWidth.Value = Math.Clamp(_settings.WebViewWidth, WebViewOptions.MinimumEdge, WebViewOptions.MaximumEdge);
        _webViewHeight.Value = Math.Clamp(_settings.WebViewHeight, WebViewOptions.MinimumEdge, WebViewOptions.MaximumEdge);
        _webViewOnClick.Checked = _settings.WebViewOnTrayClick;
        _webViewKeepLoaded.Checked = _settings.WebViewKeepLoaded;

        _capNotify.Checked = _settings.MqttNotificationsEnabled;
        _notificationStyle.SelectedIndex = Math.Max(0, Array.IndexOf(NotificationStyleValues, _settings.NotificationStyle));
        FillNotificationMonitors(_settings.NotificationMonitor);
        _notificationPosition.SelectedIndex = Math.Max(0, Array.IndexOf(NotificationPositions.All, _settings.NotificationPosition));
        _notificationSize.SelectedIndex = Math.Max(0, Array.IndexOf(NotificationSizes.All, _settings.NotificationSize));
        _customNotificationName.Checked = _settings.CustomNotificationNameEnabled;
        _notificationName.Text = _settings.CustomNotificationName;
        _notificationName.Enabled = _settings.CustomNotificationNameEnabled;
        _capMedia.Checked = _settings.MqttMediaPlayerEnabled;
        _mediaCoverArt.Checked = _settings.MediaPlayerCoverArtEnabled;
        FillVolumeDevices(_settings.VolumeDevice);
        FillLevelDevices(_settings.AudioLevelDevices);
        _announceVolumeEnabled.Checked = _settings.AnnouncementVolumeEnabled;
        _announceVolume.Value = Math.Clamp(_settings.AnnouncementVolume, 1, 100);
        _announceVolume.Enabled = _settings.AnnouncementVolumeEnabled;
        _announcePausesMedia.Checked = _settings.AnnouncementPausesMedia;
        _announcePausesMedia.Enabled = _settings.AnnouncementVolumeEnabled;
        _sendspinEnabled.Checked = _settings.SendspinEnabled;
        _sendspinName.Text = _settings.SendspinPlayerName;
        FillSendspinDevices();
        _sendspinFound.Checked = !_settings.SendspinConnectToServer;
        _sendspinConnect.Checked = _settings.SendspinConnectToServer;
        _sendspinServer.Text = _settings.SendspinServerAddress;
        UpdateSendspinControls();
        RefreshSendspinStatus();
        _capSensorsService.Checked = _settings.MqttServiceSystemSensorsEnabled;
        _capSensorsApp.Checked = _settings.MqttSystemSensorsEnabled;
        // 5 s, or 1 s with the Danger Zone switch; the value is already at or above it.
        _fastSensorInterval.Minimum = _settings.FastSensorIntervalMinimum;
        _fastSensorInterval.Value = Math.Max(_settings.FastSensorIntervalSeconds, _settings.FastSensorIntervalMinimum);
        _normalSensorInterval.Value = _settings.NormalSensorIntervalSeconds;
        _hourlySensorInterval.Value = _settings.HourlySensorIntervalSeconds;

        foreach (var row in _cmdRows)
        {
            row.TrayApp.Checked = _settings.IsTrayAppCommandEnabled(row.Def.Name);
            if (row.Service is not null)
                row.Service.Checked = _settings.IsServiceCommandEnabled(row.Def.Name);
        }
        RefreshPowerCommandsState();

        foreach (var def in BuiltInSensorCatalog.Sensors)
        {
            var s = _settings.BuiltInSensors.FirstOrDefault(x => x.Key == def.Key);
            var ri = _builtInGrid.Rows.Add(
                s?.TrayApp ?? def.SupportsTrayApp,
                s?.Service ?? def.SupportsService,
                S($"Sensor.{def.Key}"),
                def.PushDriven ? "push" : SensorPollingProfiles.ToKey(BuiltInSensorCatalog.EffectiveProfile(def, s)),
                def.HasMultipleValues ? "+" : string.Empty);
            _builtInGrid.Rows[ri].Tag = def.Key;
            if (!BuiltInSensorCatalog.CanChangeProfile(def))
            {
                // A locked cell shows "Startup" or "Push", which the column's own list does not offer.
                var cell = (DataGridViewComboBoxCell)_builtInGrid.Rows[ri].Cells["Profile"];
                cell.DataSource = BuildPollingProfileOptions(includePush: true);
                cell.DisplayMember = "Value";
                cell.ValueMember = "Key";
                cell.ReadOnly = true;
                cell.Style.BackColor = SystemColors.Control;
            }
            if (!def.SupportsTrayApp) { _builtInGrid.Rows[ri].Cells["TrayApp"].ReadOnly = true; _builtInGrid.Rows[ri].Cells["TrayApp"].Style.BackColor = SystemColors.Control; }
            if (!def.SupportsService) { _builtInGrid.Rows[ri].Cells["Service"].ReadOnly = true; _builtInGrid.Rows[ri].Cells["Service"].Style.BackColor = SystemColors.Control; }
            if (def.HasMultipleValues)
            {
                _builtInGrid.Rows[ri].Cells["Attributes"].ToolTipText = S("Sensors.MultiValueTooltip");
                _builtInGrid.Rows[ri].Cells["Attributes"].Style.ForeColor = BtnBlue;
            }
        }

        foreach (var sensor in _settings.CustomSensors)
        {
            AddCustomSensorRow(sensor);
        }
        MarkAllCustomSensorValuesNotTested();

        _customCommandGrid.Rows.Clear();
        foreach (var command in _settings.CustomCommands)
        {
            AddCustomCommandRow(command);
        }

        _hotkeyGrid.Rows.Clear();
        foreach (var hotkey in _settings.Hotkeys)
        {
            AddHotkeyRow(hotkey);
        }
    }

    private int AddCustomSensorRow(CustomSensorDefinition sensor)
    {
        var rowIndex = _customGrid.Rows.Add(
            sensor.Enabled,
            sensor.TrayApp,
            sensor.Service,
            sensor.Type,
            sensor.Name,
            SensorPollingProfiles.NormalizeKey(sensor.PollingProfile, SensorPollingProfile.Normal),
            sensor.Parameter,
            sensor.Unit);
        var row = _customGrid.Rows[rowIndex];
        row.Tag = sensor.Id;
        ApplyRoleLocks(row, sensor);
        return rowIndex;
    }

    // A role that cannot read the built-in sensor behind an attribute sensor cannot be
    // ticked for it: the box is greyed, and a save would clear it anyway. Both boxes are
    // freed first, so that an edit to another path gives the box back.
    private static void ApplyRoleLocks(DataGridViewRow row, CustomSensorDefinition sensor)
    {
        var source = sensor.IsBuiltInAttribute ? BuiltInSensorCatalog.ForAttributePath(sensor.Parameter) : null;
        LockRoleCell(row.Cells["TrayApp"], source is { SupportsTrayApp: false });
        LockRoleCell(row.Cells["Service"], source is { SupportsService: false });
    }

    private static void LockRoleCell(DataGridViewCell cell, bool locked)
    {
        cell.ReadOnly = locked;
        cell.Style.BackColor = locked ? Color.FromArgb(243, 244, 246) : Color.Empty;
        if (locked)
        {
            cell.Value = false;
        }
    }

    // Every selected row at once (Shift or Ctrl picks several). The built-in attribute rows
    // share one metrics read: each would otherwise run a full snapshot of its own, GPU
    // sampling, event log and Windows Update search included.
    private async Task UpdateSelectedCustomSensorValueAsync()
    {
        _customGrid.EndEdit();
        var rows = SelectedRows(_customGrid);
        if (rows.Count == 0 && _customGrid.CurrentRow is { IsNewRow: false } current)
        {
            rows = [current];
        }

        var tasks = new List<Task>();
        var batch = new List<(DataGridViewRow Row, CustomSensorDefinition Sensor)>();
        foreach (var row in rows)
        {
            var sensor = PrepareCustomSensorRowTest(row);
            if (sensor is null)
            {
                continue;
            }

            if (sensor.IsBuiltInAttribute)
            {
                batch.Add((row, sensor));
            }
            else
            {
                tasks.Add(ReadCustomSensorRowValueAsync(row, sensor));
            }
        }

        if (batch.Count > 0)
        {
            tasks.Add(ReadBuiltInAttributeRowsAsync(batch));
        }

        await Task.WhenAll(tasks);
    }

    private async Task ReadBuiltInAttributeRowsAsync(List<(DataGridViewRow Row, CustomSensorDefinition Sensor)> batch)
    {
        try
        {
            var values = await Task.Run(() => SystemMetricsService.TestCustomSensorValues(batch.Select(item => item.Sensor).ToList(), _log));
            foreach (var (row, sensor) in batch)
            {
                if (row.DataGridView is null || row.DataGridView.IsDisposed)
                {
                    return;
                }

                row.Cells["Value"].Value = FormatSensorValue(values.GetValueOrDefault(sensor.Id));
            }
        }
        catch (Exception ex)
        {
            foreach (var (row, _) in batch)
            {
                if (row.DataGridView is null || row.DataGridView.IsDisposed)
                {
                    return;
                }

                row.Cells["Value"].Value = string.Format(S("Sensors.ValueError"), ex.Message);
            }
        }
    }

    private static List<DataGridViewRow> SelectedRows(DataGridView grid) =>
        grid.SelectedRows.Cast<DataGridViewRow>()
            .Where(row => !row.IsNewRow)
            .OrderBy(row => row.Index)
            .ToList();

    // Removes what is selected; more than one row asks first, since a slip with Shift
    // would otherwise take a whole list with it.
    private void RemoveSelectedRows(DataGridView grid)
    {
        grid.EndEdit();
        var rows = SelectedRows(grid);
        if (rows.Count == 0 && grid.CurrentRow is { IsNewRow: false } current)
        {
            rows = [current];
        }

        if (rows.Count > 1 &&
            MessageBox.Show(this, string.Format(S("Sensors.RemoveConfirm"), rows.Count), AppIdentity.DisplayName,
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
        {
            return;
        }

        foreach (var row in rows)
        {
            grid.Rows.Remove(row);
        }
    }

    private void MarkAllCustomSensorValuesNotTested()
    {
        if (!_customGrid.Columns.Contains("Value"))
        {
            return;
        }

        foreach (var row in _customGrid.Rows.Cast<DataGridViewRow>().Where(row => !row.IsNewRow))
        {
            MarkCustomSensorValueNotTested(row);
        }
    }

    private void MarkCustomSensorValueNotTested(DataGridViewRow row)
    {
        if (row.IsNewRow || !_customGrid.Columns.Contains("Value"))
        {
            return;
        }

        var parameter = Convert.ToString(row.Cells["Parameter"].Value) ?? string.Empty;
        row.Cells["Value"].Value = string.IsNullOrWhiteSpace(parameter)
            ? S("Sensors.ValueMissingParameter")
            : S("Sensors.ValueNotTested");
    }

    private async Task UpdateCustomSensorRowValueAsync(DataGridViewRow row)
    {
        var sensor = PrepareCustomSensorRowTest(row);
        if (sensor is not null)
        {
            await ReadCustomSensorRowValueAsync(row, sensor);
        }
    }

    // The row's sensor when there is something to read; otherwise the Value cell already
    // says why not (no parameter, or an attribute only the service can read).
    private CustomSensorDefinition? PrepareCustomSensorRowTest(DataGridViewRow row)
    {
        if (row.IsNewRow || !_customGrid.Columns.Contains("Value"))
        {
            return null;
        }

        var valueCell = row.Cells["Value"];
        var parameter = Convert.ToString(row.Cells["Parameter"].Value) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(parameter))
        {
            valueCell.Value = S("Sensors.ValueMissingParameter");
            return null;
        }

        var sensor = BuildCustomSensorFromRow(row, forceEnabled: true);
        // The rows' ids tell the results apart when several are read at once.
        sensor.Id = Convert.ToString(row.Tag) is { Length: > 0 } id ? id : sensor.Id;

        // An attribute of a sensor only the service reads (drive health): the tray app would
        // only ever show null for it, so it says why instead.
        if (sensor.IsBuiltInAttribute && BuiltInSensorCatalog.ForAttributePath(sensor.Parameter) is { SupportsTrayApp: false })
        {
            valueCell.Value = S("Sensors.ValueServiceOnly");
            return null;
        }

        valueCell.Value = S("Sensors.ValueLoading");
        return sensor;
    }

    private async Task ReadCustomSensorRowValueAsync(DataGridViewRow row, CustomSensorDefinition sensor)
    {
        var valueCell = row.Cells["Value"];
        try
        {
            var value = await Task.Run(() => SystemMetricsService.TestCustomSensorValue(sensor, _log));
            if (row.DataGridView is null || row.DataGridView.IsDisposed)
            {
                return;
            }

            valueCell.Value = FormatSensorValue(value);
        }
        catch (Exception ex)
        {
            if (row.DataGridView is null || row.DataGridView.IsDisposed)
            {
                return;
            }

            valueCell.Value = string.Format(S("Sensors.ValueError"), ex.Message);
        }
    }

    private CustomSensorDefinition BuildCustomSensorFromRow(DataGridViewRow row, bool forceEnabled)
    {
        var type = Convert.ToString(row.Cells["Type"].Value) ?? CustomSensorTypes.ProcessRunning;
        var name = Convert.ToString(row.Cells["Name"].Value) ?? string.Empty;
        var parameter = Convert.ToString(row.Cells["Parameter"].Value) ?? string.Empty;
        var unit = Convert.ToString(row.Cells["Unit"].Value) ?? string.Empty;
        var pollingProfile = Convert.ToString(row.Cells["Profile"].Value) ?? SensorPollingProfiles.ToKey(SensorPollingProfile.Normal);
        return new CustomSensorDefinition
        {
            Id = Convert.ToString(row.Tag) ?? Guid.NewGuid().ToString("N"),
            Enabled = forceEnabled || Convert.ToBoolean(row.Cells["Enabled"].Value ?? true),
            Type = type,
            Name = string.IsNullOrWhiteSpace(name) ? type : name.Trim(),
            Parameter = parameter.Trim(),
            Unit = unit.Trim(),
            PollingProfile = SensorPollingProfiles.NormalizeKey(pollingProfile, SensorPollingProfile.Normal),
            Service = forceEnabled || Convert.ToBoolean(row.Cells["Service"].Value ?? false),
            TrayApp = forceEnabled || Convert.ToBoolean(row.Cells["TrayApp"].Value ?? false)
        };
    }

    internal static string FormatSensorValue(object? value)
    {
        return value switch
        {
            null => "null",
            bool boolValue => boolValue ? "true" : "false",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
        };
    }

    private async Task CheckForUpdatesAsync(Button updateButton)
    {
        var originalText = updateButton.Text;
        updateButton.Enabled = false;
        updateButton.Text = S("About.CheckingUpdates");
        // The channel and the proxy are not changed from here while the check, the offer and the
        // download run: what is offered and installed is what was asked for.
        _updateSettingsButtons.ForEach(button => button.Enabled = false);

        try
        {
            // The proxy that is saved; the Proxy settings dialog has a Test button of its own.
            // Taken with the channel and the proxy's key at one moment: Home Assistant is told
            // which proxy and channel this answer came through, even if they are saved anew meanwhile.
            // Checked again when the channel or the proxy was changed while it ran (settings
            // taken over at a handover): a beta is never offered once the channel is stable.
            UpdateProxy proxy;
            UpdateCheckOrigin origin;
            AppUpdateState update;
            var checks = 0;
            while (true)
            {
                lock (SettingsStore.Gate)
                {
                    proxy = UpdateProxy.From(_settings);
                    origin = _settings.UpdateCheckOrigin();
                }

                if (proxy.Problem is not null)
                {
                    MessageBox.Show(S("About.ProxyInvalid"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                update = await AppUpdateService.CheckAsync(_settings.SoftwareVersion, origin.Beta, proxy);
                if (IsDisposed)
                {
                    return;
                }

                bool changed;
                lock (SettingsStore.Gate)
                {
                    changed = origin.Beta != _settings.BetaUpdatesEnabled || origin.Proxy != _settings.UpdateProxyKey();
                }

                if (!changed || ++checks == 3)
                {
                    break;
                }
            }

            if (checks == 3)
            {
                // The settings kept changing: nothing is offered that may not be theirs.
                MessageBox.Show(S("About.SettingsChangedCheckAgain"), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (!string.IsNullOrWhiteSpace(update.Error))
            {
                _log.Warning($"Update check from the About page failed, through {proxy}: {AppUpdateService.Explain(update.Error)}");
                // Through a proxy set here the reason is shown: it is most likely the proxy's.
                MessageBox.Show(
                    proxy.Address is null
                        ? S("About.UpdateCheckFailed")
                        : string.Format(S("About.UpdateCheckFailedProxy"), proxy.Address.GetLeftPart(UriPartial.Authority), AppUpdateService.Explain(update.Error)),
                    AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Before the dialogs below: Home Assistant should not have to wait for them.
            if (UpdateStateHandler is not null)
            {
                _ = UpdateStateHandler(update, origin);
            }

            if (!update.UpdateAvailable)
            {
                MessageBox.Show(string.Format(S("About.NoUpdates"), update.LatestVersion), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (!UpdatePromptDialog.ShowUpdateAvailable(this, update))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(update.DownloadUrl))
            {
                OpenUrl(update.ReleaseUrl ?? $"{AppIdentity.GitHubRepositoryUrl}/releases/latest");
                return;
            }

            updateButton.Text = S("About.DownloadingUpdate");
            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            var targetPath = await AppUpdateService.DownloadAsync(update, downloads, proxy);

            if (UpdatePromptDialog.ShowDownloaded(this, targetPath))
            {
                // Launch detached from this process tree: the installer closes the running
                // app with `taskkill /IM ... /T`, which would also kill the installer if it
                // were our child. It self-elevates (UAC) and relaunches the app when done.
                if (!DetachedUpdateLauncher.TryLaunchInstaller(targetPath, _log))
                {
                    Process.Start(new ProcessStartInfo(targetPath) { UseShellExecute = true, Verb = "runas" });
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(string.Format(S("About.UpdateError"), AppUpdateService.Reason(ex)), AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            updateButton.Text = originalText;
            updateButton.Enabled = true;
            _updateSettingsButtons.ForEach(button => button.Enabled = true);
        }
    }

    private async Task SaveSettingsAsync()
    {
        bool langChanged;
        bool newHaToken;
        // Under the gate a handover's reload of the settings takes as well: the form's values
        // and the file's are never written mixed.
        lock (SettingsStore.Gate)
        {
            (langChanged, newHaToken) = WriteSettingsFromForm();
        }

        UpdateLocalApiControls();
        SettingsSaved?.Invoke(this, EventArgs.Empty);
        await ServiceApproval.RequestIfNeededAsync(this, _settings, _log);
        UpdateGeneralStatusMessages();
        UpdateServiceStatusMessage();

        var msg = langChanged
            ? $"{S("Msg.SettingsSaved")}\n\n{S("Msg.RestartRequired")}"
            : S("Msg.SettingsSaved");
        MessageBox.Show(msg, AppIdentity.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);

        if (newHaToken)
        {
            await OfferAfterNewTokenAsync();
        }
    }

    /// <summary>The form's values into the settings and the file. Caller holds <see cref="SettingsStore.Gate"/>.</summary>
    private (bool LangChanged, bool NewHaToken) WriteSettingsFromForm()
    {
        _settings.DeviceName = _deviceName.Text.Trim();
        _settings.LocalApiEnabled = _localApiEnabled.Checked;
        _settings.BindHost = _bindHost.Text.Trim();
        _settings.Port = (int)_port.Value;
        _settings.AutoStartOnLogin = _autoStart.Checked;
        StartupManager.SetEnabled(_settings.AutoStartOnLogin);
        _settings.ShowStartupNotification = _showStartup.Checked;
        _settings.DangerZoneEnabled = _dangerZoneCheck.Checked;

        var selectedLang = Strings.AvailableLanguages[_langCombo.SelectedIndex >= 0 ? _langCombo.SelectedIndex : 0];
        var selectedHaLang = Strings.AvailableLanguages[_haLangCombo.SelectedIndex >= 0 ? _haLangCombo.SelectedIndex : 0];
        var langChanged = _settings.Language != selectedLang;
        _settings.Language = selectedLang;
        _settings.HaLanguage = selectedHaLang;
        Strings.Language = selectedLang;
        Strings.HaLanguage = selectedHaLang;

        _settings.MqttEnabled = _mqttEnabled.Checked;
        _settings.MqttHost = _mqttHost.Text.Trim();
        _settings.MqttPort = (int)_mqttPort.Value;
        _settings.MqttUsername = _mqttUser.Text.Trim();
        _settings.SetMqttPassword(_mqttPass.Text);
        _settings.MqttUseTls = _mqttTls.Checked;
        _settings.MqttRetainDiscovery = _mqttRetain.Checked;

        _settings.HaApiEnabled = _haApiEnabled.Checked;
        _settings.HaApiUrl = _haApiUrl.Text.Trim();
        var newHaToken = _settings.HaApiEnabled
            && !string.IsNullOrWhiteSpace(_haApiToken.Text)
            && _haApiToken.Text != _settings.GetHaApiToken();
        _settings.SetHaApiToken(_haApiToken.Text);

        _settings.WebViewUrl = _webViewUrl.Text.Trim();
        _settings.WebViewWidth = (int)_webViewWidth.Value;
        _settings.WebViewHeight = (int)_webViewHeight.Value;
        _settings.WebViewOnTrayClick = _webViewOnClick.Checked;
        _settings.WebViewKeepLoaded = _webViewKeepLoaded.Checked;

        _settings.MqttNotificationsEnabled = _capNotify.Checked;
        _settings.NotificationStyle = NotificationStyleValues[Math.Max(0, _notificationStyle.SelectedIndex)];
        _settings.NotificationMonitor = ChosenMonitor();
        _settings.NotificationPosition = NotificationPositions.All[Math.Max(0, _notificationPosition.SelectedIndex)];
        _settings.NotificationSize = NotificationSizes.All[Math.Max(0, _notificationSize.SelectedIndex)];
        _settings.CustomNotificationNameEnabled = _customNotificationName.Checked;
        _settings.CustomNotificationName = _notificationName.Text.Trim();
        _settings.MqttMediaPlayerEnabled = _capMedia.Checked;
        _settings.MediaPlayerCoverArtEnabled = _mediaCoverArt.Checked;
        // The row's own choice: for the one the settings had, that is the choice as it was read,
        // so a save of something else does not write this device anew.
        _settings.VolumeDevice = (_volumeDevice.SelectedItem as OutputDeviceItem)?.Choice;
        _settings.AudioLevelDevices = AudioLevelDevices.Normalize(AudioLevelDevices.InSavedOrder(_settings.AudioLevelDevices, ChosenLevelDevices()));
        _settings.AnnouncementVolumeEnabled = _announceVolumeEnabled.Checked;
        _settings.AnnouncementVolume = (int)_announceVolume.Value;
        _settings.AnnouncementPausesMedia = _announcePausesMedia.Checked;
        _settings.SendspinEnabled = _sendspinEnabled.Checked;
        _settings.SendspinPlayerName = _sendspinName.Text.Trim();
        _settings.SendspinOutputDevice = _sendspinDevice.SelectedIndex > 0 ? Convert.ToString(_sendspinDevice.SelectedItem) ?? string.Empty : string.Empty;
        _settings.SendspinConnectToServer = _sendspinConnect.Checked;
        _settings.SendspinServerAddress = _sendspinServer.Text.Trim();
        _settings.MqttServiceSystemSensorsEnabled = _capSensorsService.Checked;
        _settings.MqttSystemSensorsEnabled = _capSensorsApp.Checked;
        _settings.FastSensorIntervalSeconds = (int)_fastSensorInterval.Value;
        _settings.NormalSensorIntervalSeconds = (int)_normalSensorInterval.Value;
        _settings.HourlySensorIntervalSeconds = (int)_hourlySensorInterval.Value;

        _settings.TrayAppCommands = _cmdRows
            .Where(r => r.TrayApp.Checked)
            .Select(r => r.Def.Name).ToList();
        _settings.ServiceCommands = _cmdRows
            .Where(r => r.Service is not null && r.Service.Checked && r.Def.SupportsService)
            .Select(r => r.Def.Name).ToList();
        _settings.MqttButtonsEnabled = _settings.TrayAppCommands.Count > 0 || _settings.AudioLevelDevices.Count > 0;

        _builtInGrid.EndEdit();
        _settings.BuiltInSensors = _builtInGrid.Rows.Cast<DataGridViewRow>()
            .Where(r => !r.IsNewRow)
            .Select(r => new BuiltInSensorSetting
            {
                Key = Convert.ToString(r.Tag) ?? string.Empty,
                Service = Convert.ToBoolean(r.Cells["Service"].Value ?? false),
                TrayApp = Convert.ToBoolean(r.Cells["TrayApp"].Value ?? false),
                // Normalize() drops it again when it is the catalog's own or not allowed.
                PollingProfile = r.Cells["Profile"].ReadOnly ? null : Convert.ToString(r.Cells["Profile"].Value)
            }).ToList();

        _customGrid.EndEdit();
        var sensors = new List<CustomSensorDefinition>();
        foreach (DataGridViewRow row in _customGrid.Rows)
        {
            if (row.IsNewRow) continue;
            var param = Convert.ToString(row.Cells["Parameter"].Value) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(param)) continue;
            var type = Convert.ToString(row.Cells["Type"].Value) ?? CustomSensorTypes.ProcessRunning;
            var name = Convert.ToString(row.Cells["Name"].Value) ?? string.Empty;
            var unit = Convert.ToString(row.Cells["Unit"].Value) ?? string.Empty;
            var pollingProfile = Convert.ToString(row.Cells["Profile"].Value) ?? SensorPollingProfiles.ToKey(SensorPollingProfile.Normal);
            sensors.Add(new CustomSensorDefinition
            {
                Id = Convert.ToString(row.Tag) ?? Guid.NewGuid().ToString("N"),
                Enabled = Convert.ToBoolean(row.Cells["Enabled"].Value ?? true),
                Type = type,
                Name = string.IsNullOrWhiteSpace(name) ? type : name.Trim(),
                Parameter = param.Trim(),
                Unit = unit.Trim(),
                PollingProfile = SensorPollingProfiles.NormalizeKey(pollingProfile, SensorPollingProfile.Normal),
                Service = Convert.ToBoolean(row.Cells["Service"].Value ?? false),
                TrayApp = Convert.ToBoolean(row.Cells["TrayApp"].Value ?? false)
            });
        }
        _settings.CustomSensors = sensors;

        _customCommandGrid.EndEdit();
        var customCommands = new List<CustomCommandDefinition>();
        foreach (DataGridViewRow row in _customCommandGrid.Rows)
        {
            if (row.IsNewRow) continue;
            var commandText = Convert.ToString(row.Cells["Command"].Value) ?? string.Empty;
            if (string.IsNullOrWhiteSpace(commandText)) continue;
            var type = CustomCommandTypes.Normalize(Convert.ToString(row.Cells["Type"].Value) ?? CustomCommandTypes.Process);
            var name = Convert.ToString(row.Cells["Name"].Value) ?? string.Empty;
            if (CustomCommandTypes.NeedsUserSession(type))
            {
                // These need the user's desktop; the service cannot run them.
                row.Cells["Service"].Value = false;
            }

            customCommands.Add(new CustomCommandDefinition
            {
                Id = Convert.ToString(row.Tag) ?? Guid.NewGuid().ToString("N"),
                Enabled = Convert.ToBoolean(row.Cells["Enabled"].Value ?? true),
                Type = type,
                Name = string.IsNullOrWhiteSpace(name) ? commandText : name.Trim(),
                Command = commandText.Trim(),
                Arguments = (Convert.ToString(row.Cells["Arguments"].Value) ?? string.Empty).Trim(),
                TrayApp = Convert.ToBoolean(row.Cells["TrayApp"].Value ?? false),
                Service = Convert.ToBoolean(row.Cells["Service"].Value ?? false)
            });
        }
        _settings.CustomCommands = customCommands;

        _hotkeyGrid.EndEdit();
        _settings.Hotkeys = _hotkeyGrid.Rows.Cast<DataGridViewRow>()
            .Where(row => !row.IsNewRow)
            .Select(row => new HotkeyDefinition
            {
                Id = Convert.ToString(row.Tag) ?? Guid.NewGuid().ToString("N"),
                Enabled = Convert.ToBoolean(row.Cells["Enabled"].Value ?? true),
                Name = (Convert.ToString(row.Cells["Name"].Value) ?? string.Empty).Trim(),
                Keys = (Convert.ToString(row.Cells["Keys"].Value) ?? string.Empty).Trim()
            })
            .Where(hotkey => hotkey.Keys.Length > 0)
            .ToList();
        _settings.MqttButtonsEnabled = _settings.TrayAppCommands.Count > 0
            || customCommands.Any(command => command.Enabled)
            || _settings.AudioLevelDevices.Count > 0;

        SettingsStore.Save(_paths, _settings);
        return (langChanged, newHaToken);
    }

    /// <summary>
    /// A token was just put in: the moment to offer a user of the PC's own, if it turns out to be
    /// an administrator's (a new install sets one up right here). Waits a little for the
    /// connection, or the short check of a PC on MQTT, to say whose it is.
    /// </summary>
    private async Task OfferAfterNewTokenAsync()
    {
        for (var attempt = 0; attempt < 15 && !IsDisposed; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            var (user, _) = HaTokenProbe?.Invoke() ?? (null, false);
            if (user is not null)
            {
                await OfferOwnHaUserAsync();
                return;
            }
        }
    }

    // ── Layout helpers ─────────────────────────────────────────────
    // Card/field y-values are in LOGICAL pixels (96 DPI).
    // The helpers convert to device pixels internally.

    private Panel MakePage()
    {
        var page = new Panel { Dock = DockStyle.Fill, BackColor = PageBg, AutoScroll = true, Visible = false };
        page.Layout += (_, _) =>
        {
            var padding = D(56);
            var w = Math.Max(D(400), page.ClientSize.Width - padding);
            foreach (Control c in page.Controls)
            {
                if (c is Label) continue;
                c.Width = w;
            }
        };
        _pages.Add(page);
        return page;
    }

    private void AddPageTitle(Panel page, string text)
    {
        page.Controls.Add(new Label
        {
            Text = text, Font = new Font("Segoe UI", 16F, FontStyle.Bold),
            ForeColor = TextDark, Location = Pt(28, 16), AutoSize = true
        });
    }

    /// <summary>All parameters are in logical (96 DPI) pixels.</summary>
    private Panel MakeCard(Panel page, int x, int y, int width, int height, string? title)
    {
        var card = new Panel
        {
            Location = Pt(x, y), Size = Sz(width, height),
            BackColor = CardBg
        };
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderClr);
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
        };
        if (title is not null)
        {
            card.Controls.Add(new Label
            {
                Text = title, Font = new Font("Segoe UI", 11F, FontStyle.Bold),
                ForeColor = TextDark, Location = Pt(20, 14), AutoSize = true
            });
        }
        page.Controls.Add(card);
        return card;
    }

    /// <summary>y is logical. Returns the next logical y.</summary>
    private int AddField(Panel card, string label, Control input, int y, int labelWidth = 160, int inputWidth = 340)
    {
        card.Controls.Add(new Label
        {
            Text = label, Location = Pt(20, y + 4),
            Size = Sz(labelWidth, 22), ForeColor = TextBody
        });
        input.Location = Pt(28 + labelWidth, y);
        input.Size = Sz(inputWidth, 28);
        card.Controls.Add(input);

        // Shrink with the card on small windows; never grow past the design width.
        var designWidth = D(inputWidth);
        card.Layout += (_, _) =>
        {
            var available = card.ClientSize.Width - input.Left - D(20);
            input.Width = Math.Max(D(80), Math.Min(designWidth, available));
        };

        return y + 34;
    }

    /// <summary>
    /// The address, port and key rows follow the switch. The key box shows the key the settings
    /// hold; one that was just turned on has none until it is saved.
    /// </summary>
    private void UpdateLocalApiControls()
    {
        var on = _localApiEnabled.Checked;
        foreach (var control in _localApiControls)
        {
            control.Enabled = on;
        }

        if (_apiKeyBox is not null)
        {
            _apiKeyBox.Text = !on ? string.Empty
                : string.IsNullOrEmpty(_settings.ApiKey) ? S("General.ApiKeyOnSave")
                : _settings.ApiKey;
        }

        if (_copyKeyButton is not null)
        {
            _copyKeyButton.Enabled = on && !string.IsNullOrEmpty(_settings.ApiKey);
        }
    }

    /// <summary>y is logical. Returns the next logical y.</summary>
    private int AddCheck(Panel card, CheckBox cb, string text, int y)
    {
        cb.Text = text;
        cb.Location = Pt(20, y);
        cb.Size = new Size(Math.Max(D(420), card.ClientSize.Width - D(40)), D(26));
        cb.ForeColor = TextBody;
        card.Controls.Add(cb);
        // As wide as the card, less its margins: a longer text has the room, and the box does
        // not reach over the card's border.
        card.Resize += (_, _) => cb.Width = Math.Max(D(200), card.ClientSize.Width - D(40));

        // A translation can say more than the English label; then it wraps, with the box at its
        // first line, and what follows moves down. One line wide was cut off at the card's edge.
        var textHeight = TextRenderer.MeasureText(
            text, cb.Font, new Size(cb.Width - D(24), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl).Height;
        if (textHeight + D(8) <= cb.Height)
        {
            return y + 30;
        }

        cb.Height = textHeight + D(8);
        cb.TextAlign = ContentAlignment.TopLeft;
        cb.CheckAlign = ContentAlignment.TopLeft;
        return y + 30 + (int)Math.Ceiling((cb.Height - D(26)) * 96f / DeviceDpi);
    }

    /// <summary>w and h are logical (96 DPI) pixels.</summary>
    private Button MakePrimaryButton(string text, int w, int h)
    {
        var btn = new Button
        {
            Text = text, Size = Sz(w, h), FlatStyle = FlatStyle.Flat,
            BackColor = BtnBlue, ForeColor = Color.White, Cursor = Cursors.Hand,
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold)
        };
        btn.FlatAppearance.BorderSize = 0;
        btn.FlatAppearance.MouseOverBackColor = BtnBlueHover;
        FitToText(btn);
        return btn;
    }

    // At least wide enough for its text on one line: a longer translation broke a fixed width
    // into a second line the button cut off ("Installieren / aktualisieren").
    private void FitToText(Button btn)
    {
        var needed = TextRenderer.MeasureText(btn.Text, btn.Font).Width + D(20);
        if (btn.Width < needed)
        {
            btn.Width = needed;
        }
    }

    /// <summary>w and h are logical (96 DPI) pixels.</summary>
    private Button MakeSecondaryButton(string text, int w, int h)
    {
        var btn = new Button
        {
            Text = text, Size = Sz(w, h), FlatStyle = FlatStyle.Flat,
            BackColor = CardBg, ForeColor = TextBody, Cursor = Cursors.Hand,
            Font = new Font("Segoe UI", 9F)
        };
        btn.FlatAppearance.BorderColor = BorderClr;
        btn.FlatAppearance.BorderSize = 1;
        btn.FlatAppearance.MouseOverBackColor = PageBg;
        FitToText(btn);
        return btn;
    }

    private static void OpenFolder(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { }
    }

    private static void OpenUrl(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { }
    }

    private static Icon? LoadIcon()
    {
        var stream = typeof(MainForm).Assembly.GetManifestResourceStream("hassagent.ico");
        return stream is not null ? new Icon(stream) : null;
    }

    private sealed record NavEntry(Panel Panel, Panel Indicator, Label Label);
    private sealed record CmdRow(SystemCommandDefinition Def, CheckBox TrayApp, CheckBox? Service);
}
