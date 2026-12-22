using System.Runtime.InteropServices;
using HASS.Agent.Companion.Logging;

namespace HASS.Agent.Companion.SystemStatus;

/// <summary>
/// The processes streaming from a camera right now, from the Media Foundation sensor
/// activity monitor (Windows 10 2004 and later). Windows sends a report whenever a camera
/// starts or stops; the latest one is kept and read on each sensor cycle.
/// </summary>
internal sealed class CameraActivityMonitor : IDisposable
{
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupLite = 1;
    private static readonly TimeSpan FirstReportTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// A stop that hung and was not waited for. While it goes on, no monitor of this process is
    /// started: "Test value" in the settings window makes one each time, and they would pile up.
    /// </summary>
    internal static Task? HangingStop { get; set; }

    private readonly FileLog _log;
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _cameraInUseReported = new();
    private IMFSensorActivityMonitor? _monitor;
    private ReportCallback? _callback;
    private bool _mfStarted;
    private bool _unavailable;
    private bool _disposed;
    // Null while the last report could not be read.
    private volatile IReadOnlyList<int>? _streaming = [];

    public CameraActivityMonitor(FileLog log)
    {
        _log = log;
    }

    /// <summary>
    /// The streaming process ids, or null when the monitor can't run on this PC or its last
    /// report could not be read (the caller falls back to the older source). Starts the
    /// monitor on first use.
    /// </summary>
    public IReadOnlyList<int>? GetStreamingProcessIds()
    {
        lock (_gate)
        {
            if (_disposed || _unavailable)
            {
                return null;
            }

            if (_monitor is null)
            {
                if (HangingStop is { IsCompleted: false })
                {
                    return null;
                }

                // The tray app's sensor cycle may run on an STA thread; the monitor and its
                // callbacks live in the MTA, so it is created there.
                var error = Task.Run(Start).GetAwaiter().GetResult();
                if (error is not null)
                {
                    _unavailable = true;
                    _log.Warning($"Camera activity monitor unavailable, using the privacy record instead: {error}");
                    Stop();
                    return null;
                }

                // The reports follow the start by a moment, and the first one can be empty even
                // with a camera in use. Waiting a little (once) keeps a camera that is already
                // in use from reading as free for a cycle.
                _cameraInUseReported.Wait(FirstReportTimeout);
            }

            return _streaming;
        }
    }

    private string? Start()
    {
        try
        {
            var hr = MFStartup(MfVersion, MfStartupLite);
            if (hr < 0)
            {
                return $"MFStartup 0x{hr:X8}";
            }

            _mfStarted = true;
            _callback = new ReportCallback(this);
            hr = MFCreateSensorActivityMonitor(_callback, out var monitor);
            if (hr < 0)
            {
                return $"MFCreateSensorActivityMonitor 0x{hr:X8}";
            }

            _monitor = monitor;
            hr = monitor.Start();
            return hr < 0 ? $"Start 0x{hr:X8}" : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or COMException or InvalidCastException)
        {
            return ex.Message;
        }
    }

    // Caller holds _gate. In the MTA, where the monitor was made: called from the thread of the
    // window, which is where the app lets go of it at its exit, Windows' object cannot be reached
    // and .NET throws an InvalidCastException. Neither a failure nor a stop that hangs may keep
    // the app from leaving.
    private void Stop()
    {
        var (monitor, callback, mfStarted) = (_monitor, _callback, _mfStarted);
        _monitor = null;
        _callback = null;
        _mfStarted = false;
        _streaming = [];
        if (monitor is null && !mfStarted)
        {
            return;
        }

        var stopping = Task.Run(() =>
        {
            var failures = RunEach(
                () => monitor?.Stop(),
                () =>
                {
                    if (monitor is not null)
                    {
                        Marshal.ReleaseComObject(monitor);
                    }
                },
                () =>
                {
                    if (mfStarted)
                    {
                        _ = MFShutdown();
                    }
                });

            // Windows may call it until the monitor has stopped.
            GC.KeepAlive(callback);

            // Written last: a log that hangs must not keep anything from being let go.
            foreach (var failure in failures)
            {
                _log.Warning($"The camera activity monitor did not stop cleanly: {failure.Message}");
            }
        });
        if (!stopping.Wait(StopTimeout))
        {
            HangingStop = stopping;
            // Not written from here: the log may be what the stop hangs on.
            _ = Task.Run(() => _log.Warning($"The camera activity monitor did not stop in {StopTimeout.TotalSeconds:0} s; going on without waiting for it."));
        }
    }

    /// <summary>
    /// Runs every step, also after one that failed: a stop that throws must not keep the rest from
    /// being let go. Answers with the failures.
    /// </summary>
    internal static IReadOnlyList<Exception> RunEach(params Action[] steps)
    {
        var failures = new List<Exception>();
        foreach (var step in steps)
        {
            try
            {
                step();
            }
            catch (Exception ex) when (ex is COMException or InvalidCastException)
            {
                failures.Add(ex);
            }
        }

        return failures;
    }

    private void OnReport(IMFSensorActivitiesReport report)
    {
        // Every report lists each camera in use and the processes that hold it; one that
        // only opened the camera without streaming does not count.
        var processIds = new HashSet<int>();
        try
        {
            report.GetCount(out var deviceCount);
            for (uint device = 0; device < deviceCount; device++)
            {
                report.GetActivityReport(device, out var activity);
                try
                {
                    activity.GetProcessCount(out var processCount);
                    for (uint index = 0; index < processCount; index++)
                    {
                        activity.GetProcessActivity(index, out var process);
                        try
                        {
                            process.GetProcessId(out var processId);
                            process.GetStreamingState(out var streaming);
                            if (streaming != 0 && processId > 0)
                            {
                                processIds.Add((int)processId);
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(process);
                        }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(activity);
                }
            }
        }
        catch (COMException ex)
        {
            // The last good report may no longer be true: until the next one is read, the
            // sensor falls back to the privacy record rather than keep a stale answer.
            _log.Warning($"Unable to read a camera activity report: {ex.Message}");
            _streaming = null;
            return;
        }

        _streaming = processIds.ToList();
        if (processIds.Count > 0)
        {
            _cameraInUseReported.Set();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            // The event is not disposed: a report already on its way may still set it.
            Stop();
        }
    }

    private sealed class ReportCallback(CameraActivityMonitor owner) : IMFSensorActivitiesReportCallback
    {
        public int OnActivitiesReport(IMFSensorActivitiesReport report)
        {
            owner.OnReport(report);
            return 0;
        }
    }

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfsensorgroup.dll", ExactSpelling = true)]
    private static extern int MFCreateSensorActivityMonitor(
        IMFSensorActivitiesReportCallback callback,
        out IMFSensorActivityMonitor monitor);

    // mfidl.h. Only the slots that are called have real signatures; the others keep the vtable order.
    [ComImport]
    [Guid("DE5072EE-DBE3-46DC-8A87-B6F631194751")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSensorActivitiesReportCallback
    {
        [PreserveSig] int OnActivitiesReport(IMFSensorActivitiesReport report);
    }

    [ComImport]
    [Guid("D0CEF145-B3F4-4340-A2E5-7A5080CA05CB")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSensorActivityMonitor
    {
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
    }

    [ComImport]
    [Guid("683F7A5E-4A19-43CD-B1A9-DBF4AB3F7777")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSensorActivitiesReport
    {
        void GetCount(out uint count);
        void GetActivityReport(uint index, out IMFSensorActivityReport report);
    }

    [ComImport]
    [Guid("3E8C4BE1-A8C2-4528-90DE-2851BDE5FEAD")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSensorActivityReport
    {
        void GetFriendlyName();
        void GetSymbolicLink();
        void GetProcessCount(out uint count);
        void GetProcessActivity(uint index, out IMFSensorProcessActivity activity);
    }

    [ComImport]
    [Guid("39DC7F4A-B141-4719-813C-A7F46162A2B8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMFSensorProcessActivity
    {
        void GetProcessId(out uint processId);
        void GetStreamingState(out int streaming);
    }
}
