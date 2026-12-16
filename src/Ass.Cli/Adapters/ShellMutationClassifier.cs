namespace Ass.Cli.Adapters;

/// <summary>
/// AR-3f: decides whether a shell command may have changed source or project files, i.e. whether the Roslyn workspace must be
/// invalidated afterwards. Deliberately conservative and simple: only a short allow-list of well-known read-only commands (and
/// <c>dotnet build|test</c>, which only touch bin/obj and generated files) is exempt; anything with shell operators,
/// redirection or substitution is treated as mutating.
/// </summary>
public static class ShellMutationClassifier
{
    private static readonly HashSet<string> ReadOnlyPrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        "ls", "dir", "cat", "type", "head", "tail", "wc", "pwd", "echo", "which", "where", "whoami", "grep", "rg", "tree", "stat", "file", "du", "df", "env", "printenv", "date", "uname",
    };

    private static readonly HashSet<string> ReadOnlyGit = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "diff", "log", "show", "blame", "ls-files", "rev-parse", "describe", "shortlog", "remote", "config",
    };

    private static readonly HashSet<string> ReadOnlyDotnet = new(StringComparer.OrdinalIgnoreCase)
    {
        "build", "test", "--info", "--version", "--list-sdks", "--list-runtimes", "list",
    };

    private static readonly string[] Operators = [";", "&&", "||", "|", ">", "<", "`", "$(", "&", "\n"];

    public static bool MayMutateSources(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        var c = command.Trim();
        if (Operators.Any(c.Contains)) return true;
        var parts = c.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var program = Path.GetFileNameWithoutExtension(parts[0]);
        if (ReadOnlyPrograms.Contains(program)) return false;
        if (parts.Length > 1 && program.Equals("git", StringComparison.OrdinalIgnoreCase))
            return !(ReadOnlyGit.Contains(parts[1]) && !(parts[1] == "config" && parts.Length > 3));
        if (parts.Length > 1 && program.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return !ReadOnlyDotnet.Contains(parts[1]);
        return true;
    }
}
