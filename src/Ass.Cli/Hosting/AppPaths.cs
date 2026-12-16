namespace Ass.Cli.Hosting;

/// <summary>Resolved file-system locations used by the application.</summary>
public sealed record AppPaths(string WorkspaceRoot, string UserDataDirectory, string? ProgramDirectory = null)
{
    /// <summary>Directory of the program (AppContext.BaseDirectory unless overridden).</summary>
    public string ResolvedProgramDirectory => string.IsNullOrWhiteSpace(ProgramDirectory) ? AppContext.BaseDirectory : ProgramDirectory;
    /// <summary>The one and only configuration file: appsettings.json beside the program. Also receives runtime writes (/model etc.).</summary>
    public string AppSettingsFile => Path.Combine(ResolvedProgramDirectory, "appsettings.json");
    public string LogDirectory => Path.Combine(UserDataDirectory, "logs");
    public string HistoryFile => Path.Combine(UserDataDirectory, "history.txt");

    /// <summary>Resolves the per-user DATA directory (logs, input history). This is not configuration.</summary>
    public static AppPaths Resolve(string workspaceRoot, Func<string, string?>? env = null)
    {
        env ??= Environment.GetEnvironmentVariable;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string data;
        if (OperatingSystem.IsWindows())
        {
            data = Path.Combine(NonEmpty(env("LOCALAPPDATA")) ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ass");
        }
        else if (OperatingSystem.IsMacOS())
        {
            data = Path.Combine(home, "Library", "Application Support", "ass");
        }
        else
        {
            data = Path.Combine(NonEmpty(env("XDG_DATA_HOME")) ?? Path.Combine(home, ".local", "share"), "ass");
        }
        return new AppPaths(Path.GetFullPath(workspaceRoot), data);
    }

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
