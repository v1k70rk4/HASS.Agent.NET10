using System.Drawing;
using System.Windows.Forms;
using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Http;
using HASS.Agent.Companion.Runtime;

namespace HASS.Agent.Companion.Tray;

/// <summary>
/// The app's own notification window: always on top, also while Windows holds its own
/// notifications back (Do not disturb, a full-screen game). Shows the picture, the text
/// fields and the buttons of the notification.
/// </summary>
internal sealed class ActionNotificationForm : Form
{
    private const int WsExTopmost = 0x00000008;
    private const int LogicalWidth = 420;
    private const int SideMargin = 18;

    private static readonly Color SurfaceColor = Color.FromArgb(28, 31, 34);
    private static readonly Color BorderColor = Color.FromArgb(64, 68, 74);
    private static readonly Color PrimaryTextColor = Color.White;
    private static readonly Color SecondaryTextColor = Color.FromArgb(226, 229, 233);
    private static readonly Color ButtonColor = Color.FromArgb(52, 57, 63);
    private static readonly Color ButtonHoverColor = Color.FromArgb(66, 72, 80);
    private static readonly Color ButtonBorderColor = Color.FromArgb(96, 104, 114);
    private static readonly Color InputColor = Color.FromArgb(40, 44, 49);
    private static readonly Color AccentColor = Color.FromArgb(0, 120, 212);

    private readonly Action<string, IReadOnlyDictionary<string, string>> _actionSelected;
    private readonly System.Windows.Forms.Timer _timer = new();
    private readonly List<(string Id, TextBox Box)> _inputs = [];
    private readonly Image? _image;
    private double _zoom;

    // The fonts a change of size made: each is let go when the next change replaces it, and the
    // last ones with the window. Fonts from elsewhere (Windows scales them to a monitor) are not ours.
    private readonly HashSet<Font> _resized = [];
    private Button? _firstAction;

    /// <summary>
    /// The window in the size asked for, or in the biggest smaller one that has room on its
    /// monitor: a big window with a picture and text fields can be taller than a small monitor.
    /// </summary>
    /// <param name="room">The room there is for the window; the working area of its monitor unless the tests give another.</param>
    public static ActionNotificationForm Create(
        NotificationPayload notification,
        string? imageFile,
        Action<string, IReadOnlyDictionary<string, string>> actionSelected,
        Screen screen,
        string? title,
        string? monitorId,
        string size,
        string position,
        Rectangle? room = null)
    {
        ActionNotificationForm? form = null;
        foreach (var candidate in NotificationSizes.FromDownwards(size))
        {
            form?.Dispose();
            form = new ActionNotificationForm(notification, imageFile, actionSelected, screen, title, monitorId, NotificationSizes.Factor(candidate), position);
            if (NotificationSizes.Fits(form.Size, room ?? screen.WorkingArea, form.Edge))
            {
                break;
            }
        }

        return form!;
    }

    /// <param name="zoom">How many times the normal size everything in the window is.</param>
    /// <param name="position">Where on its monitor the window stands (<see cref="NotificationPositions"/>).</param>
    public ActionNotificationForm(
        NotificationPayload notification,
        string? imageFile,
        Action<string, IReadOnlyDictionary<string, string>> actionSelected,
        Screen screen,
        string? title = null,
        string? monitorId = null,
        double zoom = 1.0,
        string position = NotificationPositions.BottomRight)
    {
        _actionSelected = actionSelected;
        _zoom = zoom;
        ScreenName = screen.DeviceName;
        MonitorId = monitorId;
        Position = NotificationPositions.Normalize(position);
        _image = LoadImage(imageFile);

        // The custom notification name, when one is set, as on the Windows notifications.
        Text = string.IsNullOrWhiteSpace(title) ? AppIdentity.DisplayName : title;
        if (LoadAppIcon() is { } icon)
        {
            Icon = icon;
        }

        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        MinimizeBox = false;
        BackColor = SurfaceColor;
        ForeColor = PrimaryTextColor;
        Font = new Font("Segoe UI", Points(9F));
        AutoScaleMode = AutoScaleMode.None;
        Padding = new Padding(0);

        // Made on its monitor before anything is measured: the sizes below are counted with the
        // scale of the monitor the window is on, which a window has only once it is there.
        Location = screen.WorkingArea.Location;
        _ = Handle;

        ClientSize = new Size(D(LogicalWidth), D(200));

        var y = AddTitle(notification, D(16));
        y = AddMessage(notification, y);
        y = AddImage(y);
        y = AddInputs(notification, y);
        y = AddActionButtons(notification, y);
        y = AddDismissButton(y);
        ClientSize = new Size(D(LogicalWidth), y + D(14));

        _timer.Interval = notification.TimeoutMilliseconds;
        _timer.Tick += (_, _) => Close();
        _timer.Start();
    }

    /// <summary>
    /// Shown without taking the focus: whoever is typing somewhere else keeps typing there,
    /// and a stray Enter does not press a button of a window that has just appeared.
    /// </summary>
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            // Always on top through the window style: the TopMost property would activate
            // the window when it is shown.
            var parameters = base.CreateParams;
            parameters.ExStyle |= WsExTopmost;
            return parameters;
        }
    }

    /// <summary>
    /// The monitor the window was opened on, by its Windows name. It stays there when the windows
    /// are arranged again, wherever the mouse pointer has gone since.
    /// </summary>
    public string ScreenName { get; }

    /// <summary>
    /// The same monitor by its Windows id, when that is known: Windows can give the screens other
    /// names when a monitor comes or goes.
    /// </summary>
    public string? MonitorId { get; }

    /// <summary>Where on its monitor the window stands, as it was asked for when it opened.</summary>
    public string Position { get; }

    /// <summary>
    /// The window came to a monitor of another scale (its own was unplugged): everything in it
    /// takes that monitor's scale. The fonts follow by themselves.
    /// </summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        var height = ClientSize.Height;
        var bounds = Controls.Cast<Control>().Select(control => control.Bounds).ToList();
        base.OnDpiChanged(e);

        var factor = (double)e.DeviceDpiNew / e.DeviceDpiOld;
        int Scaled(int value) => (int)Math.Round(value * factor);
        for (var index = 0; index < bounds.Count; index++)
        {
            var was = bounds[index];
            Controls[index].Bounds = new Rectangle(Scaled(was.X), Scaled(was.Y), Scaled(was.Width), Scaled(was.Height));
        }

        ClientSize = new Size((int)Math.Round(LogicalWidth * _zoom * e.DeviceDpiNew / 96.0), Scaled(height));
        Invalidate();
    }

    /// <summary>
    /// The window is on a monitor it has no room on in its size (its own was unplugged, or the
    /// taskbar took room): it shrinks to the next smaller size that has room, as a new window
    /// would open in. The same window with what was typed into it; it never grows back.
    /// </summary>
    /// <returns>Whether the window changed its size.</returns>
    public bool FitInto(Rectangle area)
    {
        var changed = false;
        while (!NotificationSizes.Fits(Size, area, Edge) && NotificationSizes.NextSmaller(_zoom) is { } smaller)
        {
            Rescale(smaller / _zoom);
            _zoom = smaller;
            ClientSize = new Size(D(LogicalWidth), ClientSize.Height);
            changed = true;
        }

        return changed;
    }

    // Everything in the window, with its letters, this many times its size now. The sizes the
    // fonts have now are what is multiplied: Windows may have scaled them to the monitor already.
    private void Rescale(double factor)
    {
        int Scaled(int value) => (int)Math.Round(value * factor);
        Font Sized(Font font, double by)
        {
            var sized = new Font(font.FontFamily, (float)(font.Size * by), font.Style, font.Unit);
            _resized.Add(sized);
            return sized;
        }

        // Only once nothing shows it any more.
        void LetGo(Font replaced)
        {
            if (_resized.Remove(replaced))
            {
                replaced.Dispose();
            }
        }

        var height = ClientSize.Height;
        var controls = Controls.Cast<Control>().ToList();
        var bounds = controls.Select(control => control.Bounds).ToList();
        // Those with a font of their own; the others follow the window's.
        var own = controls.Where(control => !ReferenceEquals(control.Font, Font)).ToList();

        SuspendLayout();
        var before = Font;
        Font = Sized(before, factor);
        LetGo(before);
        foreach (var control in own)
        {
            before = control.Font;
            control.Font = Sized(before, factor);
            LetGo(before);
        }

        for (var index = 0; index < controls.Count; index++)
        {
            var was = bounds[index];
            controls[index].Bounds = new Rectangle(Scaled(was.X), Scaled(was.Y), Scaled(was.Width), Scaled(was.Height));
        }

        ClientSize = new Size(Scaled(ClientSize.Width), Scaled(height));
        ResumeLayout(false);
        Invalidate();
    }

    /// <summary>The window's distance from the side edge of its monitor: the same for every size of the window.</summary>
    public int Edge => (int)Math.Round(16 * DeviceDpi / 96.0);

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var border = new Pen(BorderColor);
        e.Graphics.DrawRectangle(border, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);

        using var accent = new SolidBrush(AccentColor);
        e.Graphics.FillRectangle(accent, 0, 0, D(4), ClientSize.Height);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _image?.Dispose();
        }

        base.Dispose(disposing);
        if (disposing)
        {
            foreach (var font in _resized)
            {
                font.Dispose();
            }

            _resized.Clear();
        }
    }

    /// <summary>Logical (96 DPI) pixels of the normal window to the pixels of this one, on the screen it is on.</summary>
    private int D(int value) => (int)Math.Round(value * _zoom * DeviceDpi / 96.0);

    /// <summary>A font size of the normal window in this one. The monitor's scale is not in it: the fonts take that by themselves.</summary>
    private float Points(float size) => (float)(size * _zoom);

    // From the design, not from ClientSize: while the window is being made on a monitor of another
    // scale, that still answers with the width at the primary monitor's scale.
    private int ContentWidth => D(LogicalWidth) - D(SideMargin) * 2;

    private int AddTitle(NotificationPayload notification, int y)
    {
        Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(D(SideMargin), y),
            Size = new Size(ContentWidth, D(24)),
            Text = string.IsNullOrWhiteSpace(notification.Title) ? "Home Assistant" : notification.Title.Trim(),
            // Not made from Font: that one is scaled to the monitor already, and would be again.
            Font = new Font("Segoe UI", Points(9F), FontStyle.Bold),
            ForeColor = PrimaryTextColor,
            BackColor = BackColor,
            AutoEllipsis = true,
            UseMnemonic = false
        });

        return y + D(30);
    }

    private int AddMessage(NotificationPayload notification, int y)
    {
        var text = notification.Message?.Trim() ?? string.Empty;
        var measured = TextRenderer.MeasureText(
            text,
            Font,
            new Size(ContentWidth, int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);

        // As tall as the text needs, up to a point; the rest is cut with an ellipsis.
        var height = Math.Clamp(measured.Height + D(4), D(22), D(150));
        Controls.Add(new Label
        {
            AutoSize = false,
            Location = new Point(D(SideMargin), y),
            Size = new Size(ContentWidth, height),
            Text = text,
            ForeColor = SecondaryTextColor,
            BackColor = BackColor,
            AutoEllipsis = true,
            UseMnemonic = false
        });

        return y + height + D(14);
    }

    private int AddImage(int y)
    {
        if (_image is null)
        {
            return y;
        }

        var scale = Math.Min((double)ContentWidth / _image.Width, (double)D(220) / _image.Height);
        scale = Math.Min(scale, _zoom * DeviceDpi / 96.0);
        var size = new Size(
            Math.Max(1, (int)Math.Round(_image.Width * scale)),
            Math.Max(1, (int)Math.Round(_image.Height * scale)));

        Controls.Add(new PictureBox
        {
            Image = _image,
            SizeMode = PictureBoxSizeMode.Zoom,
            Location = new Point(D(SideMargin) + (ContentWidth - size.Width) / 2, y),
            Size = size,
            BackColor = BackColor
        });

        return y + size.Height + D(12);
    }

    private int AddInputs(NotificationPayload notification, int y)
    {
        foreach (var input in notification.Inputs)
        {
            // The hint stands above the field, not in it: a placeholder disappears the
            // moment the field has the focus, and with several fields nobody could tell
            // which is which any more.
            if (!string.IsNullOrWhiteSpace(input.Title))
            {
                var caption = new Label
                {
                    AutoSize = false,
                    Location = new Point(D(SideMargin), y),
                    Size = new Size(ContentWidth, D(18)),
                    Text = input.Title,
                    Font = new Font("Segoe UI", Points(8.5F)),
                    ForeColor = SecondaryTextColor,
                    BackColor = BackColor,
                    AutoEllipsis = true,
                    UseMnemonic = false
                };
                Controls.Add(caption);
                y += caption.Height + D(2);
            }

            var box = new TextBox
            {
                Location = new Point(D(SideMargin), y),
                Width = ContentWidth,
                BackColor = InputColor,
                ForeColor = PrimaryTextColor,
                BorderStyle = BorderStyle.FixedSingle
            };

            // Somebody is answering: the window must not close under their hands.
            box.Enter += (_, _) => _timer.Stop();
            box.KeyDown += (_, e) =>
            {
                if (e.KeyCode == Keys.Enter && _firstAction is not null)
                {
                    e.SuppressKeyPress = true;
                    _firstAction.PerformClick();
                }
            };

            _inputs.Add((input.Id!, box));
            Controls.Add(box);
            y += box.Height + D(8);
        }

        return _inputs.Count > 0 ? y + D(4) : y;
    }

    private int AddActionButtons(NotificationPayload notification, int y)
    {
        var actions = notification.Actions.ToList();
        if (actions.Count == 0 && _inputs.Count > 0)
        {
            // Text fields need a button to send them with.
            actions.Add(new NotificationActionPayload
            {
                Action = NotificationPayload.ReplyAction,
                Title = Localization.Strings.Get("Btn.Send")
            });
        }

        if (actions.Count == 0)
        {
            return y;
        }

        var x = D(SideMargin);
        foreach (var action in actions)
        {
            var button = CreateActionButton(action);
            if (x > D(SideMargin) && x + button.Width > D(LogicalWidth) - D(SideMargin))
            {
                x = D(SideMargin);
                y += D(42);
            }

            button.Location = new Point(x, y);
            Controls.Add(button);
            _firstAction ??= button;

            x += button.Width + D(8);
        }

        return y + D(42);
    }

    private int AddDismissButton(int y)
    {
        var dismiss = new Button
        {
            Text = Localization.Strings.Get("Btn.Close"),
            Size = new Size(D(92), D(32)),
            Location = new Point(D(SideMargin), y + D(4))
        };
        StyleButton(dismiss, isPrimary: false);
        dismiss.Click += (_, _) => Close();
        Controls.Add(dismiss);

        return dismiss.Bottom;
    }

    private Button CreateActionButton(NotificationActionPayload action)
    {
        var actionName = action.Action!.Trim();
        var title = string.IsNullOrWhiteSpace(action.Title) ? actionName : action.Title.Trim();

        var button = new Button
        {
            Text = title,
            UseMnemonic = false,
            AutoEllipsis = true,
            Size = new Size(
                Math.Clamp(TextRenderer.MeasureText(title, Font).Width + D(34), D(92), D(170)),
                D(34))
        };
        StyleButton(button, isPrimary: true);

        button.Click += (_, _) =>
        {
            _timer.Stop();
            _actionSelected(actionName, _inputs.ToDictionary(input => input.Id, input => input.Box.Text));
            Close();
        };

        return button;
    }

    private void StyleButton(Button button, bool isPrimary)
    {
        button.FlatStyle = FlatStyle.Flat;
        button.UseVisualStyleBackColor = false;
        button.BackColor = isPrimary ? ButtonColor : Color.FromArgb(40, 44, 49);
        button.ForeColor = PrimaryTextColor;
        button.FlatAppearance.BorderColor = isPrimary ? ButtonBorderColor : Color.FromArgb(72, 78, 86);
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.MouseOverBackColor = isPrimary ? ButtonHoverColor : Color.FromArgb(52, 57, 63);
        button.FlatAppearance.MouseDownBackColor = AccentColor;
        button.Font = new Font("Segoe UI", Points(9F), isPrimary ? FontStyle.Bold : FontStyle.Regular);
        button.Cursor = Cursors.Hand;
    }

    private static Icon? LoadAppIcon()
    {
        // The icon is decoration: without it the window keeps the default one and shows all the same.
        try
        {
            using var stream = typeof(ActionNotificationForm).Assembly.GetManifestResourceStream("hassagent.ico");
            return stream is not null ? new Icon(stream) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The picture from the cache file, read into memory so that the file is not kept
    /// open. Null when there is none or it cannot be read.
    /// </summary>
    private static Image? LoadImage(string? file)
    {
        if (file is null)
        {
            return null;
        }

        try
        {
            using var stream = new MemoryStream(File.ReadAllBytes(file));
            using var loaded = Image.FromStream(stream);
            return new Bitmap(loaded);
        }
        catch
        {
            return null;
        }
    }
}
