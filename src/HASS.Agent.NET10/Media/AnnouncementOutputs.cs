namespace HASS.Agent.Companion.Media;

/// <summary>
/// The outputs an announcement was made heard on, each with the setting the user had on it.
/// The sound plays on the Windows default output, and that can be another device before the
/// announcement is over (a headset switched on): what was the speakers' must go back on the
/// speakers, and not land on the headset.
/// </summary>
internal sealed class AnnouncementOutputs
{
    private readonly Func<int, AudioEndpointService.OutputLevel?> _raise;
    private readonly Func<AudioEndpointService.OutputLevel, bool> _restore;
    private readonly List<AudioEndpointService.OutputLevel> _raised = [];

    /// <param name="raise">Makes the default output heard at a volume, and tells what it had before; null when there is none.</param>
    /// <param name="restore">Puts a setting back on its device; false when the device is not there.</param>
    public AnnouncementOutputs(
        Func<int, AudioEndpointService.OutputLevel?> raise,
        Func<AudioEndpointService.OutputLevel, bool> restore)
    {
        _raise = raise;
        _restore = restore;
    }

    /// <summary>
    /// Makes the default output heard. The first reading of a device is the user's own setting
    /// and stays: a later one, of an announcement that follows before the first is over, is the
    /// raised one.
    /// </summary>
    public void Raise(int volume)
    {
        var before = _raise(volume);
        if (before is not null && !_raised.Any(output => string.Equals(output.DeviceId, before.DeviceId, StringComparison.OrdinalIgnoreCase)))
        {
            _raised.Add(before);
        }
    }

    /// <summary>
    /// Puts back what each raised output had, once, and tells how many of them were not there
    /// any more. One that is gone does not keep the others from getting theirs.
    /// </summary>
    public int PutBack()
    {
        var gone = 0;
        foreach (var output in _raised)
        {
            if (!_restore(output))
            {
                gone++;
            }
        }

        _raised.Clear();
        return gone;
    }
}
