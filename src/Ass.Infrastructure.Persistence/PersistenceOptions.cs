namespace Ass.Infrastructure.Persistence;

/// <summary>Overridable locations and environment access (primarily for tests).</summary>
public sealed class PersistenceOptions
{
    public const string UserFileName = "appsettings.user.json";
    public const string ProgramFileName = "appsettings.json";
    public const string EnvironmentPrefix = "ASS_";

    /// <summary>Directory holding appsettings.json (read-only source). Null = <see cref="AppContext.BaseDirectory"/>.</summary>
    public string? AppSettingsDirectory { get; set; }

    /// <summary>Directory holding the writable appsettings.user.json. Null = OS default (<c>.../ass</c>).</summary>
    public string? UserConfigDirectory { get; set; }

    /// <summary>Replacement for the process environment (tests). Null = real environment variables.</summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; set; }

    public string ResolveAppSettingsFile() => Path.Combine(
        string.IsNullOrWhiteSpace(AppSettingsDirectory) ? AppContext.BaseDirectory : AppSettingsDirectory, ProgramFileName);

    public string ResolveUserSettingsFile() => Path.Combine(ResolveUserConfigDirectory(), UserFileName);

    internal string ResolveUserConfigDirectory()
    {
        if (!string.IsNullOrWhiteSpace(UserConfigDirectory)) return UserConfigDirectory;
        string baseDir;
        if (OperatingSystem.IsWindows())
            baseDir = ReadEnv("APPDATA") is { Length: > 0 } a ? a : System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
        else if (OperatingSystem.IsMacOS())
            baseDir = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "Library", "Application Support");
        else
            baseDir = ReadEnv("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "ass");
    }

    internal string? ReadEnv(string name) =>
        Environment is null ? System.Environment.GetEnvironmentVariable(name) : Environment.GetValueOrDefault(name);
}
