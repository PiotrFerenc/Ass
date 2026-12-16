namespace Ass.Infrastructure.Persistence;

/// <summary>Overridable locations and environment access (primarily for tests).</summary>
public sealed class PersistenceOptions
{
    /// <summary>Directory holding the user-level settings.json. Null = OS default (<c>.../ass</c>).</summary>
    public string? UserConfigDirectory { get; set; }

    /// <summary>Environment variable reader. Null = <see cref="Environment.GetEnvironmentVariable(string)"/>.</summary>
    public Func<string, string?>? EnvironmentReader { get; set; }

    internal string ResolveUserConfigDirectory()
    {
        if (!string.IsNullOrWhiteSpace(UserConfigDirectory)) return UserConfigDirectory;
        string? Env(string n) => (EnvironmentReader ?? Environment.GetEnvironmentVariable)(n);
        string baseDir;
        if (OperatingSystem.IsWindows())
            baseDir = Env("APPDATA") is { Length: > 0 } a ? a : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        else if (OperatingSystem.IsMacOS())
            baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support");
        else
            baseDir = Env("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
        return Path.Combine(baseDir, "ass");
    }

    internal string? ReadEnv(string name) => (EnvironmentReader ?? Environment.GetEnvironmentVariable)(name);
}
