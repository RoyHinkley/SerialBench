using System.Text.Json;
using SerialCommunications.Serial;

namespace SerialBench.Application;

/// <summary>Independent named snapshots. The caller owns the working configuration and replacement policy.</summary>
public sealed class ConfigurationProfiles(AppSettings settings)
{
    public string? SuggestedSaveName => settings.LastProfileName;
    public string? SuggestedLoadName => settings.LastProfileName is { } name &&
        List().Contains(name, StringComparer.Ordinal) ? name : null;

    public string[] List() => Directory.Exists(settings.ResolvedProfileFolder)
        ? Directory.EnumerateFiles(settings.ResolvedProfileFolder, "*.json")
            .Select(p => Path.GetFileNameWithoutExtension(p)).OrderBy(n => n, StringComparer.Ordinal).ToArray()
        : [];

    public TerminalConfiguration Load(string name)
    {
        var candidate = ReadValidated(ProfilePath(name));
        settings.LastProfileName = name;
        return candidate;
    }

    public void Save(string name, TerminalConfiguration configuration, bool overwrite = false)
    {
        var path = ProfilePath(name);
        Validate(configuration);
        Directory.CreateDirectory(settings.ResolvedProfileFolder);
        var temporary = Path.Combine(settings.ResolvedProfileFolder, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            configuration.Save(temporary);
            File.Move(temporary, path, overwrite);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        settings.LastProfileName = name;
    }

    public bool? DiffersFromSaved(TerminalConfiguration working)
    {
        var name = SuggestedLoadName;
        if (name is null) return null;
        return working.SnapshotJson() != ReadValidated(ProfilePath(name)).SnapshotJson();
    }

    private string ProfilePath(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != name.Trim() ||
            name is "." or ".." || name.EndsWith('.') ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException("Invalid profile name.", nameof(name));
        return Path.Combine(settings.ResolvedProfileFolder, name + ".json");
    }

    private static TerminalConfiguration ReadValidated(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("A profile must contain a configuration object.");
        foreach (var property in typeof(TerminalConfiguration).GetProperties()
            .Where(p => p.CanWrite && p.SetMethod?.IsPublic == true))
        {
            if (!root.TryGetProperty(property.Name, out var value))
                throw new InvalidDataException($"Missing profile setting: {property.Name}.");
            if (value.ValueKind == JsonValueKind.Null && property.Name != nameof(TerminalConfiguration.PortName))
                throw new InvalidDataException($"Null profile setting: {property.Name}.");
        }
        foreach (var (name, minimum) in new (string, int)[]
        {
            (nameof(TerminalConfiguration.MillisecondsBetweenMessages), -1),
            (nameof(TerminalConfiguration.MillisecondsBetweenBytes), -1),
            (nameof(TerminalConfiguration.MaximumMillisecondsSilenceInMessage), 0),
            (nameof(TerminalConfiguration.CommandHistoryDepth), 0)
        })
            if (root.GetProperty(name).GetInt32() < minimum)
                throw new InvalidDataException($"Invalid profile setting: {name}.");
        var candidate = TerminalConfiguration.Load(path);
        Validate(candidate);
        return candidate;
    }

    private static void Validate(TerminalConfiguration candidate)
    {
        // An unselected or currently unavailable port is permitted in a reusable profile.
        if (candidate.BaudRate <= 0 || candidate.DataBits is < 5 or > 8 ||
            candidate.RtsEnable is null ||
            !Enum.IsDefined(candidate.Parity) || !Enum.IsDefined(candidate.StopBits) ||
            (int)candidate.StopBits == 0 ||
            !Enum.IsDefined(candidate.Handshake) || !Enum.IsDefined(candidate.FrameLayout) ||
            !Enum.IsDefined(candidate.CheckKind) || !Enum.IsDefined(candidate.ReceivedDataFormat))
            throw new InvalidDataException("Invalid physical or enumerated configuration setting.");
        if (!candidate.TryCreateProtocolSettings(out _, out var error))
            throw new InvalidDataException(error);
    }
}
