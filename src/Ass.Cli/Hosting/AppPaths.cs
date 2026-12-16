namespace Ass.Cli.Hosting;

/// <summary>Resolved file-system locations used by the application.</summary>
public sealed record AppPaths(string WorkspaceRoot, string UserConfigDirectory, string UserDataDirectory)
{
    public string UserSettingsFile => Path.Combine(UserConfigDirectory, "settings.json");
    public string ProjectSettingsFile => Path.Combine(WorkspaceRoot, ".ass", "settings.json");
    public string LogDirectory => Path.Combine(UserDataDirectory, "logs");
    public string HistoryFile => Path.Combine(UserDataDirectory, "history.txt");

    /// <summary>The config directory mirrors the one chosen by the persistence layer (settings.json lives there).</summary>
    public static AppPaths Resolve(string workspaceRoot, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string config, data;
        if (OperatingSystem.IsWindows())
        {
            config = Path.Combine(NonEmpty(env("APPDATA")) ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ass");
            data = Path.Combine(NonEmpty(env("LOCALAPPDATA")) ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ass");
        }
        else if (OperatingSystem.IsMacOS())
        {
            config = data = Path.Combine(home, "Library", "Application Support", "ass");
        }
        else
        {
            config = Path.Combine(NonEmpty(env("XDG_CONFIG_HOME")) ?? Path.Combine(home, ".config"), "ass");
            data = Path.Combine(NonEmpty(env("XDG_DATA_HOME")) ?? Path.Combine(home, ".local", "share"), "ass");
        }
        return new AppPaths(Path.GetFullPath(workspaceRoot), config, data);
    }

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
