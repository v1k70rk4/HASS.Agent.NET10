using System.Drawing;

namespace HASS.Agent.Companion.Configuration;

/// <summary>Where on its monitor the app's own notification window stands: the setting, and the per-notification override.</summary>
internal static class NotificationPositions
{
    public const string BottomRight = "bottom_right";
    public const string BottomLeft = "bottom_left";
    public const string TopRight = "top_right";
    public const string TopLeft = "top_left";
    public const string Center = "center";

    /// <summary>In the order the settings window lists them.</summary>
    public static readonly string[] All = [BottomRight, BottomLeft, TopRight, TopLeft, Center];

    /// <summary>The position a text names, or null when it names none: "Top Left", "top-left" and "top_left" are one.</summary>
    public static string? Parse(string? value)
    {
        return NotificationPlacementText.Key(value) switch
        {
            BottomRight => BottomRight,
            BottomLeft => BottomLeft,
            TopRight => TopRight,
            TopLeft => TopLeft,
            Center or "centre" or "middle" => Center,
            _ => null
        };
    }

    public static string Normalize(string? value, string fallback = BottomRight) => Parse(value) ?? fallback;
}

/// <summary>How big the app's own notification window is: the setting, and the per-notification override.</summary>
internal static class NotificationSizes
{
    public const string Normal = "normal";
    public const string Large = "large";
    public const string ExtraLarge = "extra_large";

    /// <summary>In the order the settings window lists them, the smallest first.</summary>
    public static readonly string[] All = [Normal, Large, ExtraLarge];

    /// <summary>The size a text names, or null when it names none.</summary>
    public static string? Parse(string? value)
    {
        return NotificationPlacementText.Key(value) switch
        {
            Normal => Normal,
            Large => Large,
            ExtraLarge or "extralarge" or "xl" or "x_large" or "xlarge" => ExtraLarge,
            _ => null
        };
    }

    public static string Normalize(string? value, string fallback = Normal) => Parse(value) ?? fallback;

    /// <summary>How many times the normal window a size is: the frame, the text and the buttons alike.</summary>
    public static double Factor(string? size) => Normalize(size) switch
    {
        Large => 1.5,
        ExtraLarge => 2.0,
        _ => 1.0
    };

    /// <summary>
    /// The sizes to try for a window that was asked for in one, that one first and then each
    /// smaller one: a big window with a picture and text fields can be taller than a small monitor.
    /// </summary>
    public static IReadOnlyList<string> FromDownwards(string? size)
    {
        var index = Array.IndexOf(All, Normalize(size));
        return All.Take(index + 1).Reverse().ToList();
    }

    /// <summary>The next smaller size's factor for a window that is this many times the normal one, or null for the normal one.</summary>
    public static double? NextSmaller(double factor)
    {
        var smaller = All.Select(Factor).Where(other => other < factor - 0.001).ToList();
        return smaller.Count == 0 ? null : smaller.Max();
    }

    /// <summary>Whether a window of this size has room on a monitor, with the gap it keeps from the edges.</summary>
    public static bool Fits(Size window, Rectangle area, int edge) =>
        window.Width + (2 * edge) <= area.Width && window.Height + (2 * edge) <= area.Height;
}

internal static class NotificationPlacementText
{
    /// <summary>A value as it is compared: lower case, with one underscore where a space or a hyphen stood.</summary>
    public static string Key(string? value) =>
        string.Join('_', (value ?? string.Empty).Trim().ToLowerInvariant().Split([' ', '-', '_'], StringSplitOptions.RemoveEmptyEntries));
}
