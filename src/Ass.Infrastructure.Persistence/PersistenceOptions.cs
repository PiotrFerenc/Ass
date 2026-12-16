namespace Ass.Infrastructure.Persistence;

/// <summary>Overridable locations and environment access (primarily for tests).</summary>
public sealed class PersistenceOptions
{
    public const string ProgramFileName = "appsettings.json";
    public const string EnvironmentPrefix = "ASS_";

    /// <summary>Directory holding the one and only configuration file, appsettings.json. Null = <see cref="AppContext.BaseDirectory"/>.</summary>
    public string? AppSettingsDirectory { get; set; }

    /// <summary>Replacement for the process environment (tests). Null = real environment variables.</summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; set; }

    /// <summary>Receives the one-line warning (shown once per process) when appsettings.json cannot be written and a change is kept in memory only.</summary>
    public Action<string>? WriteWarning { get; set; }

    public string ResolveAppSettingsFile() => Path.Combine(
        string.IsNullOrWhiteSpace(AppSettingsDirectory) ? AppContext.BaseDirectory : AppSettingsDirectory, ProgramFileName);

    internal string? ReadEnv(string name) =>
        Environment is null ? System.Environment.GetEnvironmentVariable(name) : Environment.GetValueOrDefault(name);
}
