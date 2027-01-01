using SerialBench.Application;

namespace SerialBench.Tests;

public sealed class ConfigurationProfilesTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private AppSettings Settings() => new() { ProfileFolder = folder };

    [Fact]
    public void SnapshotsAreIndependentAndOverwriteIsExplicit()
    {
        var settings = Settings();
        var profiles = new ConfigurationProfiles(settings);
        var working = new TerminalConfiguration { BaudRate = 9600 };
        profiles.Save("Device", working);
        working.BaudRate = 19200;
        Assert.True(profiles.DiffersFromSaved(working));
        Assert.Throws<IOException>(() => profiles.Save("Device", working));
        Assert.Equal(9600, profiles.Load("Device").BaudRate);
        profiles.Save("Device", working, overwrite: true);
        Assert.False(profiles.DiffersFromSaved(working));
        Assert.Equal(19200, profiles.Load("Device").BaudRate);
    }

    [Fact]
    public void MissingProfileDoesNotEraseSaveSuggestion()
    {
        var settings = Settings();
        settings.LastProfileName = "Missing";
        var profiles = new ConfigurationProfiles(settings);
        Assert.Null(profiles.SuggestedLoadName);
        Assert.Equal("Missing", profiles.SuggestedSaveName);
        Assert.Null(profiles.DiffersFromSaved(new TerminalConfiguration()));
    }

    [Fact]
    public void FailedLoadPreservesAssociation()
    {
        var settings = Settings();
        var profiles = new ConfigurationProfiles(settings);
        profiles.Save("Good", new TerminalConfiguration());
        File.WriteAllText(Path.Combine(folder, "Bad.json"), "{}");
        Assert.Throws<InvalidDataException>(() => profiles.Load("Bad"));
        Assert.Equal("Good", settings.LastProfileName);
    }

    [Fact]
    public void InvalidCandidateCannotOverwriteSnapshot()
    {
        var profiles = new ConfigurationProfiles(Settings());
        profiles.Save("Good", new TerminalConfiguration());
        Assert.Throws<InvalidDataException>(() => profiles.Save("Good",
            new TerminalConfiguration { BaudRate = 0 }, overwrite: true));
        Assert.Equal(115200, profiles.Load("Good").BaudRate);
    }

    public void Dispose() { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
}
