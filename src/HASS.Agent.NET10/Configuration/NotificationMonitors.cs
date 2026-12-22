namespace HASS.Agent.Companion.Configuration;

/// <summary>Which monitor the app's own notification window opens on.</summary>
internal static class NotificationMonitors
{
    /// <summary>The primary monitor of Windows.</summary>
    public const string Primary = "primary";

    /// <summary>The monitor the mouse pointer is on when the notification comes.</summary>
    public const string Pointer = "pointer";

    public static string Normalize(string? value, string fallback = Primary)
    {
        return value?.Trim().ToLowerInvariant() switch
        {
            Primary => Primary,
            Pointer => Pointer,
            _ => fallback
        };
    }

    /// <summary>
    /// Where each open window stands, in the order given: in the bottom right corner of its own
    /// monitor, above the windows before it on that monitor. A window whose monitor is gone (a
    /// cable pulled out) stands on the primary one.
    /// </summary>
    /// <param name="windows">The windows' monitors by their Windows name, their sizes, and their distance from the right edge.</param>
    /// <param name="screens">The monitors there are now, with their working areas; one is the primary.</param>
    /// <param name="bottom">The distance of the lowest window from the bottom.</param>
    /// <param name="gap">The distance between two windows.</param>
    public static IReadOnlyList<Point> Arrange(
        IReadOnlyList<(string Screen, Size Size, int Right)> windows,
        IReadOnlyList<(string Name, Rectangle Area, bool Primary)> screens,
        int bottom = 16,
        int gap = 12)
    {
        var taken = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var places = new List<Point>(windows.Count);
        foreach (var (wanted, size, right) in windows)
        {
            var screen = screens.FirstOrDefault(screen => string.Equals(screen.Name, wanted, StringComparison.OrdinalIgnoreCase));
            if (screen.Name is null)
            {
                screen = screens.FirstOrDefault(screen => screen.Primary);
            }

            var name = screen.Name ?? string.Empty;
            var offset = taken.GetValueOrDefault(name, bottom);
            places.Add(new Point(screen.Area.Right - size.Width - right, screen.Area.Bottom - size.Height - offset));
            taken[name] = offset + size.Height + gap;
        }

        return places;
    }
}
