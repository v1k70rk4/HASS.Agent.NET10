using System.Runtime.InteropServices;

namespace HASS.Agent.Companion.SystemStatus;

/// <summary>A monitor that is connected and switched on.</summary>
/// <param name="Id">Windows' own id of it (its device path): the model, and where it is connected. Empty when Windows did not tell.</param>
/// <param name="Name">What the monitor calls itself; empty for the panel of a laptop.</param>
/// <param name="Screen">The Windows name of the screen it shows, such as \\.\DISPLAY2. Empty when Windows did not tell.</param>
internal sealed record ConnectedMonitor(string Id, string Name, string Screen)
{
    /// <summary>The screen's name as people write it: DISPLAY2.</summary>
    public string ShortScreen => Screen.StartsWith(@"\\.\", StringComparison.Ordinal) ? Screen[4..] : Screen;

    /// <summary>With the screen's name in it, so that five monitors of one model are told apart.</summary>
    public string Label => Name.Length == 0 ? ShortScreen : $"{Name} ({ShortScreen})";
}

/// <summary>The monitors of this PC, from Windows' display configuration.</summary>
internal static class ConnectedMonitors
{
    private const uint ActivePathsOnly = 2;
    private const int GetSourceName = 1;
    private const int GetTargetName = 2;
    private const int Success = 0;

    /// <summary>The monitors there are now, by their screens' names. Empty when Windows does not tell.</summary>
    public static IReadOnlyList<ConnectedMonitor> Read() => Read(ReadOnce);

    /// <summary>
    /// The configuration can change between the questions of one reading (a monitor that is just
    /// coming): asked again, a few times, until there is an answer to all of them. The last
    /// answer counts, also when something is missing from it.
    /// </summary>
    internal static IReadOnlyList<ConnectedMonitor> Read(Func<IReadOnlyList<ConnectedMonitor>?> once)
    {
        IReadOnlyList<ConnectedMonitor>? monitors = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            monitors = once() ?? monitors;
            if (monitors is not null && monitors.All(monitor => monitor.Id.Length > 0 && monitor.Screen.Length > 0))
            {
                break;
            }
        }

        return monitors ?? [];
    }

    // Null: no answer, or one that no longer fits.
    private static IReadOnlyList<ConnectedMonitor>? ReadOnce()
    {
        if (GetDisplayConfigBufferSizes(ActivePathsOnly, out var pathCount, out var modeCount) != Success)
        {
            return null;
        }

        var paths = new PathInfo[pathCount];
        var modes = new ModeInfo[modeCount];
        if (QueryDisplayConfig(ActivePathsOnly, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != Success)
        {
            return null;
        }

        var monitors = new List<ConnectedMonitor>();
        foreach (var path in paths.Take((int)pathCount))
        {
            var source = new SourceName { Header = Header<SourceName>(GetSourceName, path.SourceAdapter, path.SourceId) };
            var target = new TargetName { Header = Header<TargetName>(GetTargetName, path.TargetAdapter, path.TargetId) };
            // One that Windows does not tell everything of is in the list all the same: whoever
            // asks for the only monitor of a model must know that there is another.
            var screen = DisplayConfigGetDeviceInfo(ref source) == Success ? source.Name ?? string.Empty : string.Empty;
            var known = DisplayConfigGetDeviceInfo(ref target) == Success;
            monitors.Add(new ConnectedMonitor(
                known ? target.DevicePath ?? string.Empty : string.Empty,
                known ? target.Name?.Trim() ?? string.Empty : string.Empty,
                screen));
        }

        return monitors.OrderBy(monitor => monitor.Screen.Length).ThenBy(monitor => monitor.Screen, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static InfoHeader Header<T>(int type, Luid adapter, uint id) where T : struct =>
        new() { Type = type, Size = Marshal.SizeOf<T>(), Adapter = adapter, Id = id };

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint pathCount, out uint modeCount);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] PathInfo[] paths, ref uint modeCount, [Out] ModeInfo[] modes, IntPtr topology);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref SourceName info);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int DisplayConfigGetDeviceInfo(ref TargetName info);

    // wingdi.h. What is not read keeps its room only.
    [StructLayout(LayoutKind.Sequential)]
    private struct Luid
    {
        public uint Low;
        public int High;
    }

    [StructLayout(LayoutKind.Explicit, Size = 72)]
    private struct PathInfo
    {
        [FieldOffset(0)] public Luid SourceAdapter;
        [FieldOffset(8)] public uint SourceId;
        [FieldOffset(20)] public Luid TargetAdapter;
        [FieldOffset(28)] public uint TargetId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct ModeInfo
    {
        [FieldOffset(0)] public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InfoHeader
    {
        public int Type;
        public int Size;
        public Luid Adapter;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SourceName
    {
        public InfoHeader Header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        public InfoHeader Header;
        public uint Flags;
        public uint OutputTechnology;
        public ushort ManufacturerId;
        public ushort ProductId;
        public uint ConnectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }
}
