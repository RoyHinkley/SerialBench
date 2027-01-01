using System.Text.Json;

namespace SerialBench.Application;

/// <summary>
/// Persistent application preferences that are independent of any particular serial device.
/// </summary>
public sealed class AppSettings
{
    private const string SettingsFileName = "SerialBench.settings.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// Directory used for automatically captured transport diagnostic logs. Relative paths are
    /// resolved from the application directory so a default installation remains portable.
    /// </summary>
    public string LogFolder { get; set; } = "Logs";

    public string ScriptFolder { get; set; } = "Scripts";
    public string ProfileFolder { get; set; } = "Profiles";
    public string? LastProfileName { get; set; }

    public string LogFilePrefix { get; set; } = "serialbench-";

    public int LogFilesToKeep { get; set; } = 25;

    public static string SettingsPath => Path.Combine(AppContext.BaseDirectory, SettingsFileName);

    public string ResolvedLogFolder => Path.IsPathRooted(LogFolder)
        ? Path.GetFullPath(LogFolder)
        : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, LogFolder));

    public string ResolvedScriptFolder => Path.GetFullPath(ScriptFolder, AppContext.BaseDirectory);
    public string ResolvedProfileFolder => Path.GetFullPath(ProfileFolder, AppContext.BaseDirectory);

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(SettingsPath))
                return new AppSettings();

            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions)
                ?? new AppSettings();
            settings.Normalize();
            return settings;
        }
        catch
        {
            // A malformed or inaccessible settings file must not prevent use of a diagnostic tool.
            return new AppSettings();
        }
    }

    public void Save()
    {
        Normalize();
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
    }

    private void Normalize()
    {
        if (string.IsNullOrWhiteSpace(LogFolder))
            LogFolder = "Logs";
        if (string.IsNullOrWhiteSpace(ScriptFolder)) ScriptFolder = "Scripts";
        if (string.IsNullOrWhiteSpace(ProfileFolder)) ProfileFolder = "Profiles";
        if (string.IsNullOrWhiteSpace(LogFilePrefix))
            LogFilePrefix = "serialbench-";
        LogFilesToKeep = Math.Max(1, LogFilesToKeep);
    }
}
