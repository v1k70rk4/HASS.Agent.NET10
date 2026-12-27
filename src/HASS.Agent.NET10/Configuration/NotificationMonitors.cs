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
    /// monitor has a pile of its own, and a window that would stand on one of another pile stands
    /// beside it instead, while the monitor has room for that. A window whose monitor is gone (a
    /// cable pulled out) stands on the primary one.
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
        var piles = new Dictionary<(string Screen, string Position), Pile>();
        var placed = new List<(string Screen, string Position, Rectangle Place)>(windows.Count);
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
            var key = ((screen.Name ?? string.Empty).ToUpperInvariant(), position);
            if (!piles.TryGetValue(key, out var pile))
            {
                // In the middle the first window is the one in the middle; the others hang below it.
                var start = position == NotificationPositions.Center ? Math.Max(0, (area.Height - size.Height) / 2) : bottom;
                pile = new Pile { Offset = start, Start = start, Right = area.Left };
            }

            if (pile.Width > 0 && size.Height + pile.Offset > area.Height)
            {
                pile.NextColumn(gap);
            }

            // Never outside the monitor, whatever the number of windows: the last ones overlap then.
            Rectangle On(Point spot) => new(
                Math.Max(area.Left, Math.Min(spot.X, area.Right - size.Width)),
                Math.Max(area.Top, Math.Min(spot.Y, area.Bottom - size.Height)),
                size.Width,
                size.Height);
            // The windows of the other piles of the monitor; of the window's own pile too once it
            // has left its place in it, since a column beside another pile can meet its own.
            Rectangle? InTheWay(Point spot, bool ownToo)
            {
                var here = On(spot);
                foreach (var other in placed)
                {
                    if (other.Screen == key.Item1 && (ownToo || other.Position != position) && other.Place.IntersectsWith(here))
                    {
                        return other.Place;
                    }
                }

                return null;
            }

            // A window of another position's pile is there already: on in a column beside what is
            // in the way, as far as the monitor reaches. Null when that does not get it clear.
            (Pile Pile, Point Spot)? Clear(bool leftwards)
            {
                var trial = pile.Copy();
                var at = trial.Spot(area, size, edge, position);
                for (var tries = 0; InTheWay(at, ownToo: tries > 0) is { } blocker; tries++)
                {
                    trial.ColumnBeside(blocker, area, size, edge, position, gap, leftwards);
                    var beside = trial.Spot(area, size, edge, position);
                    if (tries >= placed.Count || On(beside).Location == On(at).Location)
                    {
                        return null;
                    }

                    at = beside;
                }

                return (trial, at);
            }

            // Further in from its edge; from the middle to the right, and to the left when the
            // right has no room. With no clear place the window stands where its own pile has it,
            // over the other.
            var clear = Clear(leftwards: false)
                ?? (position == NotificationPositions.Center ? Clear(leftwards: true) : null);
            if (clear is { } found)
            {
                pile = found.Pile;
            }

            var spot = clear?.Spot ?? pile.Spot(area, size, edge, position);
            var place = On(spot);
            places.Add(place.Location);
            placed.Add((key.Item1, position, place));
            pile.Offset += size.Height + gap;
            pile.Width = Math.Max(pile.Width, size.Width);
            pile.Right = Math.Max(pile.Right, spot.X + size.Width);
            piles[key] = pile;
        }

        return places;
    }

    /// <summary>The windows of one position on one monitor, as far as they have been placed.</summary>
    private sealed class Pile
    {
        /// <summary>How far the last column has got from where the columns start.</summary>
        public int Offset;

        /// <summary>Where the columns start: the gap from the top or the bottom, or what puts the first window in the middle.</summary>
        public int Start;

        /// <summary>How far the last column is from the first one's place at the side edge.</summary>
        public int Shift;

        /// <summary>The widest window of the last column.</summary>
        public int Width;

        /// <summary>In the middle: where a column after the first one begins. The first one's windows stand in the middle each.</summary>
        public int? Left;

        /// <summary>In the middle: where the widest window of the last column ends.</summary>
        public int Right;

        public Pile Copy() => (Pile)MemberwiseClone();

        public Point Spot(Rectangle area, Size size, int edge, string position)
        {
            var x = position switch
            {
                NotificationPositions.BottomLeft or NotificationPositions.TopLeft => area.Left + edge + Shift,
                NotificationPositions.Center => Left ?? area.Left + ((area.Width - size.Width) / 2),
                _ => area.Right - size.Width - edge - Shift
            };
            var y = position is NotificationPositions.BottomRight or NotificationPositions.BottomLeft
                ? area.Bottom - size.Height - Offset
                : area.Top + Offset;
            return new Point(x, y);
        }

        /// <summary>The column is full: the next one, further from the edge, or to the right of it in the middle.</summary>
        public void NextColumn(int gap)
        {
            // Past the widest window of the column, however wide the next one is.
            Left = Right + gap;
            Shift += Width + gap;
            Begin();
        }

        /// <summary>
        /// A column beside a window that stands in the way: further from the pile's edge, and in
        /// the middle to the right of it, or to its left when asked so.
        /// </summary>
        public void ColumnBeside(Rectangle blocker, Rectangle area, Size size, int edge, string position, int gap, bool leftwards)
        {
            switch (position)
            {
                case NotificationPositions.BottomLeft or NotificationPositions.TopLeft:
                    Shift = blocker.Right + gap - (area.Left + edge);
                    break;
                case NotificationPositions.Center:
                    Left = leftwards ? blocker.Left - gap - size.Width : blocker.Right + gap;
                    break;
                default:
                    Shift = area.Right - edge - blocker.Left + gap;
                    break;
            }

            Begin();
        }

        private void Begin()
        {
            Offset = Start;
            Width = 0;
            Right = Left ?? Right;
        }
    }
}
