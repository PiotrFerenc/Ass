namespace Ass.Cli.Hosting;

/// <summary>Resolved file-system locations used by the application.</summary>
public sealed record AppPaths(string WorkspaceRoot, string UserConfigDirectory, string UserDataDirectory, string? ProgramDirectory = null)
{
    /// <summary>Directory of the program (AppContext.BaseDirectory unless overridden).</summary>
    public string ResolvedProgramDirectory => string.IsNullOrWhiteSpace(ProgramDirectory) ? AppContext.BaseDirectory : ProgramDirectory;
    /// <summary>appsettings.json beside the program (read-only source).</summary>
    public string AppSettingsFile => Path.Combine(ResolvedProgramDirectory, "appsettings.json");
    /// <summary>Writable user override file (appsettings.user.json); receives /model and other runtime writes.</summary>
    public string UserSettingsFile => Path.Combine(UserConfigDirectory, "appsettings.user.json");
    public string LogDirectory => Path.Combine(UserDataDirectory, "logs");
    public string HistoryFile => Path.Combine(UserDataDirectory, "history.txt");

    /// <summary>The config directory mirrors the one chosen by the persistence layer (appsettings.user.json lives there).</summary>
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
