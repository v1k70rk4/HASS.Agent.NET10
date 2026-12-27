using HASS.Agent.Companion.SystemStatus;

namespace HASS.Agent.Companion.Configuration;

/// <summary>
/// The monitor chosen for the app's own notification window: "pointer", or a monitor by its
/// Windows id, with the name it had. One setting, so that an id never gets another one's name.
/// </summary>
internal sealed record NotificationMonitorChoice(string Id, string Name);

/// <summary>Which monitor the app's own notification window opens on.</summary>
internal static class NotificationMonitors
{
    /// <summary>The primary monitor of Windows.</summary>
    public const string Primary = "primary";

    /// <summary>The monitor the mouse pointer is on when the notification comes.</summary>
    public const string Pointer = "pointer";

    /// <summary>
    /// The choice as it is kept: null for the primary monitor. No id, no choice; a monitor keeps
    /// the name it had, for the window to show while it is not connected.
    /// </summary>
    public static NotificationMonitorChoice? Normalize(NotificationMonitorChoice? choice)
    {
        var id = choice?.Id?.Trim() ?? string.Empty;
        return id.ToLowerInvariant() switch
        {
            "" or Primary => null,
            Pointer => new NotificationMonitorChoice(Pointer, string.Empty),
            _ => new NotificationMonitorChoice(id, choice!.Name?.Trim() ?? string.Empty)
        };
    }

    /// <summary>
    /// The monitor of a setting, or null when it is not connected: the one with its id, else, for
    /// a cable that was put in another socket (which changes the id), the one of its model when
    /// there is just one of that. With a monitor Windows told no model of, there is no knowing
    /// that, and none is found.
    /// </summary>
    public static ConnectedMonitor? Find(NotificationMonitorChoice choice, IReadOnlyList<ConnectedMonitor> monitors)
    {
        if (monitors.FirstOrDefault(monitor => string.Equals(monitor.Id, choice.Id, StringComparison.OrdinalIgnoreCase)) is { } same)
        {
            return same;
        }

        var model = ModelOf(choice.Id);
        var ofItsModel = model is null || monitors.Any(monitor => ModelOf(monitor.Id) is null)
            ? []
            : monitors.Where(monitor => string.Equals(ModelOf(monitor.Id), model, StringComparison.OrdinalIgnoreCase)).ToList();
        return ofItsModel.Count == 1 ? ofItsModel[0] : null;
    }

    /// <summary>
    /// The monitor a notification names, or null when none is called so: by the monitor's own name
    /// (LG IPS FULLHD), by its screen's (DISPLAY2, as the Active displays sensor has it) or by the
    /// number of that (2), or as the settings window shows it.
    /// </summary>
    public static ConnectedMonitor? Named(string? name, IReadOnlyList<ConnectedMonitor> monitors)
    {
        var wanted = name?.Trim();
        if (string.IsNullOrEmpty(wanted))
        {
            return null;
        }

        bool Is(string text) => string.Equals(text, wanted, StringComparison.OrdinalIgnoreCase);
        monitors = monitors.Where(monitor => monitor.Screen.Length > 0).ToList();
        return monitors.FirstOrDefault(monitor => Is(monitor.Screen) || Is(monitor.ShortScreen) || Is(monitor.Label))
            ?? monitors.FirstOrDefault(monitor => Is(monitor.Name))
            ?? monitors.FirstOrDefault(monitor => Is(monitor.ShortScreen.Replace("DISPLAY", string.Empty, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// The screen a notification's window opens on, by its Windows name: the notification's own
    /// monitor when it names one that is there, else the one of the setting, else the primary.
    /// </summary>
    /// <param name="pointer">The screen with the mouse pointer.</param>
    public static string ScreenFor(string? asked, NotificationMonitorChoice? setting, IReadOnlyList<ConnectedMonitor> monitors, string primary, Func<string> pointer)
    {
        var wanted = asked?.Trim().ToLowerInvariant();
        if (wanted == Primary)
        {
            return primary;
        }

        if (wanted == Pointer)
        {
            return pointer();
        }

        if (!string.IsNullOrEmpty(wanted) && Named(wanted, monitors) is { } named)
        {
            return named.Screen;
        }

        return setting switch
        {
            null => primary,
            { Id: Pointer } => pointer(),
            _ => Find(setting, monitors) is { Screen.Length: > 0 } found ? found.Screen : primary
        };
    }

    /// <summary>
    /// The screen an open window's monitor shows now, by its Windows name: empty when the monitor
    /// is gone. Without an id, or with no word from Windows, it is the screen it was opened on.
    /// </summary>
    public static string ScreenNow(string? monitorId, string openedOn, IReadOnlyList<ConnectedMonitor> monitors)
    {
        if (monitorId is null || monitors.Count == 0)
        {
            return openedOn;
        }

        return monitors.FirstOrDefault(monitor => string.Equals(monitor.Id, monitorId, StringComparison.OrdinalIgnoreCase))?.Screen ?? string.Empty;
    }

    // \\?\DISPLAY#GSM5AB7#5&19f98165&0&UID28929#{...}: the second part.
    private static string? ModelOf(string? id)
    {
        var parts = id?.Split('#') ?? [];
        return parts.Length >= 3 && parts[1].Length > 0 ? parts[1] : null;
    }

    /// <summary>
    /// Where each open window stands, in the order given: at its position on its own monitor, the
    /// first one in the corner (or in the middle), the next ones further in: above it at the
    /// bottom, below it at the top and in the middle. A pile that is as high as the monitor goes on
    /// in a new column, further from the edge (to the right in the middle). Every position of a
    /// monitor has a pile of its own. A window whose monitor is gone (a cable pulled out) stands on
    /// the primary one.
    /// </summary>
    /// <param name="windows">The windows' monitors by their Windows name, their sizes, their distance from the side edge, and their positions (<see cref="NotificationPositions"/>).</param>
    /// <param name="screens">The monitors there are now, with their working areas; one is the primary.</param>
    /// <param name="bottom">The distance of the first window from the bottom, or from the top.</param>
    /// <param name="gap">The distance between two windows.</param>
    public static IReadOnlyList<Point> Arrange(
        IReadOnlyList<(string Screen, Size Size, int Edge, string Position)> windows,
        IReadOnlyList<(string Name, Rectangle Area, bool Primary)> screens,
        int bottom = 16,
        int gap = 12)
    {
        // For each pile: how far its last column has got from where it starts, how far that column
        // is from the first one, how wide its widest window is, and where the columns start.
        var piles = new Dictionary<(string Screen, string Position), (int Offset, int Shift, int Width, int Start)>();
        var places = new List<Point>(windows.Count);
        foreach (var (wanted, size, edge, asked) in windows)
        {
            var screen = screens.FirstOrDefault(screen => string.Equals(screen.Name, wanted, StringComparison.OrdinalIgnoreCase));
            if (screen.Name is null)
            {
                screen = screens.FirstOrDefault(screen => screen.Primary);
            }

            var area = screen.Area;
            var position = NotificationPositions.Normalize(asked);
            var centered = position == NotificationPositions.Center;
            var key = ((screen.Name ?? string.Empty).ToUpperInvariant(), position);
            if (!piles.TryGetValue(key, out var pile))
            {
                // In the middle the first window is the one in the middle; the others hang below it.
                var start = centered ? Math.Max(0, (area.Height - size.Height) / 2) : bottom;
                pile = (start, 0, 0, start);
            }

            if (pile.Width > 0 && size.Height + pile.Offset > area.Height)
            {
                pile = (pile.Start, pile.Shift + pile.Width + gap, 0, pile.Start);
            }

            var x = position switch
            {
                NotificationPositions.BottomLeft or NotificationPositions.TopLeft => area.Left + edge + pile.Shift,
                NotificationPositions.Center => area.Left + ((area.Width - size.Width) / 2) + pile.Shift,
                _ => area.Right - size.Width - edge - pile.Shift
            };
            var y = position is NotificationPositions.BottomRight or NotificationPositions.BottomLeft
                ? area.Bottom - size.Height - pile.Offset
                : area.Top + pile.Offset;

            // Never outside the monitor, whatever the number of windows: the last ones overlap then.
            places.Add(new Point(
                Math.Max(area.Left, Math.Min(x, area.Right - size.Width)),
                Math.Max(area.Top, Math.Min(y, area.Bottom - size.Height))));
            piles[key] = (pile.Offset + size.Height + gap, pile.Shift, Math.Max(pile.Width, size.Width), pile.Start);
        }

        return places;
    }
}
