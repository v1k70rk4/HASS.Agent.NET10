using System.Text.Json.Serialization;

namespace HASS.Agent.Companion.Media;

/// <summary>
/// An audio device whose volume and mute Home Assistant gets entities of their own for: an output
/// or a microphone, by its Windows id, with the name it had. The id alone is the device: the
/// name is what the entities are called, and never picks another device. So a list brought
/// from another PC names devices that are not there, until they are ticked again.
/// </summary>
internal sealed record AudioLevelDevice(string Id, string Name, string Kind)
{
    public const string Output = "output";
    public const string Input = "input";

    [JsonIgnore]
    public bool IsInput => string.Equals(Kind, Input, StringComparison.OrdinalIgnoreCase);
}

/// <summary>What one of those devices is at now. A device that is not there has none.</summary>
internal sealed record AudioDeviceLevel(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("volume")] int Volume,
    [property: JsonPropertyName("muted")] bool Muted);

/// <summary>One of those devices as Home Assistant is told of it, to make its entities from.</summary>
internal sealed record AudioDeviceDescriptor(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("kind")] string Kind);

/// <summary>An audio device of the PC that is there now.</summary>
internal sealed record AudioEndpoint(string Id, string Name);

internal static class AudioLevelDevices
{
    /// <summary>More than anybody has; a settings file written by hand does not get further.</summary>
    public const int Most = 32;

    private const int LongestName = 200;

    /// <summary>
    /// The list as it is kept: no device without an id, each id once, an output unless it says
    /// it is a microphone, in the order given.
    /// </summary>
    public static List<AudioLevelDevice> Normalize(IEnumerable<AudioLevelDevice?>? devices)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<AudioLevelDevice>();
        foreach (var device in devices ?? [])
        {
            var id = device?.Id?.Trim() ?? string.Empty;
            if (id.Length == 0 || kept.Count >= Most || !seen.Add(id))
            {
                continue;
            }

            var name = device!.Name?.Trim() ?? string.Empty;
            kept.Add(new AudioLevelDevice(
                id,
                name.Length > LongestName ? name[..LongestName] : name,
                device.IsInput ? AudioLevelDevice.Input : AudioLevelDevice.Output));
        }

        return kept;
    }

    /// <summary>The chosen device a command names by its id, or null: only a chosen one is ever set.</summary>
    public static AudioLevelDevice? Chosen(IReadOnlyList<AudioLevelDevice> devices, string? id)
    {
        var wanted = id?.Trim();
        return string.IsNullOrEmpty(wanted)
            ? null
            : devices.FirstOrDefault(device => string.Equals(device.Id, wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// What the settings window saves: the devices that were saved and are still ticked, in the
    /// order they were saved in, then the newly ticked ones. A window in which nothing was
    /// ticked or unticked so saves the list as it was, whatever order it shows the devices in,
    /// and the save does not count as a change of the list.
    /// </summary>
    public static List<AudioLevelDevice> InSavedOrder(IReadOnlyList<AudioLevelDevice> saved, IReadOnlyList<AudioLevelDevice> ticked)
    {
        var kept = saved.Where(device => Chosen(ticked, device.Id) is not null).ToList();
        kept.AddRange(ticked.Where(device => Chosen(saved, device.Id) is null));
        return kept;
    }

    /// <summary>A row of the list in the settings window.</summary>
    internal sealed record Row(AudioLevelDevice Device, string Label, bool Ticked);

    /// <summary>
    /// The rows of the settings window: the outputs that are there, then the microphones, then
    /// the chosen devices that are not there now, which stay ticked with a note. A chosen device
    /// is the one of its id and of nothing else, whatever another device is called.
    /// </summary>
    /// <param name="outputText">"Output: {0}"</param>
    /// <param name="inputText">"Microphone: {0}"</param>
    /// <param name="awayText">"(not connected)"</param>
    public static List<Row> Rows(
        IReadOnlyList<AudioEndpoint> outputs,
        IReadOnlyList<AudioEndpoint> inputs,
        IReadOnlyList<AudioLevelDevice> chosen,
        string outputText,
        string inputText,
        string awayText)
    {
        var rows = new List<Row>();
        var found = new HashSet<AudioLevelDevice>();
        void Add(IReadOnlyList<AudioEndpoint> endpoints, string kind, string text)
        {
            foreach (var endpoint in endpoints)
            {
                var match = chosen.FirstOrDefault(device =>
                    device.Kind == kind && string.Equals(device.Id, endpoint.Id, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    found.Add(match);
                }

                // Kept as it was chosen, so that saving the window changes nothing by itself.
                rows.Add(new Row(match ?? new AudioLevelDevice(endpoint.Id, endpoint.Name, kind), string.Format(text, endpoint.Name), match is not null));
            }
        }

        Add(outputs, AudioLevelDevice.Output, outputText);
        Add(inputs, AudioLevelDevice.Input, inputText);
        foreach (var device in chosen.Where(device => !found.Contains(device)))
        {
            rows.Add(new Row(device, $"{string.Format(device.IsInput ? inputText : outputText, device.Name)} {awayText}", true));
        }

        return rows;
    }
}
