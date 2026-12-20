namespace Ass.Cli.Adapters;

/// <summary>What a shell command may have done to the files the Roslyn workspace was built from.</summary>
public enum ShellEffect
{
    /// <summary>Read-only: the workspace is still valid.</summary>
    None,
    /// <summary>Sources are untouched, but the command restores packages (<c>dotnet build|test</c>), which changes how
    /// references resolve. The workspace must be checked against the disk; it reloads only if restore output changed.</summary>
    BuildOutputs,
    /// <summary>Source or project files may have changed.</summary>
    Sources,
}

/// <summary>
/// AR-3f: decides whether a shell command may have changed source or project files, i.e. whether the Roslyn workspace must be
/// invalidated afterwards. Deliberately conservative and simple: only a short allow-list of well-known read-only commands is
/// exempt, optionally piped into read-only filters (<c>| tail</c>, <c>| grep</c>...) and with output streams merged or
/// discarded (<c>2&gt;&amp;1</c>, <c>2&gt;/dev/null</c>). Anything else with shell operators, redirection or substitution is
/// treated as mutating.
/// </summary>
public static class ShellMutationClassifier
{
    private static readonly HashSet<string> ReadOnlyPrograms = new(StringComparer.OrdinalIgnoreCase)
    {
        "ls", "dir", "cat", "type", "head", "tail", "wc", "pwd", "echo", "which", "where", "whoami", "grep", "rg", "tree", "stat", "file", "du", "df", "printenv", "date", "uname",
    };

    /// <summary>Programs that only transform stdin to stdout, so a pipe into them writes nothing.</summary>
    private static readonly HashSet<string> ReadOnlyFilters = new(StringComparer.OrdinalIgnoreCase)
    {
        "tail", "head", "grep", "egrep", "fgrep", "rg", "wc", "cat", "cut", "tr", "nl", "sort", "uniq",
    };

    private static readonly HashSet<string> ReadOnlyGit = new(StringComparer.OrdinalIgnoreCase)
    {
        "status", "diff", "log", "show", "blame", "ls-files", "rev-parse", "describe", "shortlog", "remote", "config",
    };

    private static readonly HashSet<string> ReadOnlyDotnet = new(StringComparer.OrdinalIgnoreCase)
    {
        "--info", "--version", "--list-sdks", "--list-runtimes", "list",
    };

    /// <summary>Leave sources alone but run an implicit restore.</summary>
    private static readonly HashSet<string> RestoringDotnet = new(StringComparer.OrdinalIgnoreCase) { "build", "test" };

    /// <summary>Stream plumbing that writes no file: <c>2&gt;&amp;1</c>, <c>&gt;&amp;2</c>, <c>2&gt;/dev/null</c>, <c>&amp;&gt;/dev/null</c>.</summary>
    private static readonly HashSet<string> HarmlessRedirections = new(StringComparer.Ordinal)
    {
        "2>&1", "1>&2", ">&2", ">/dev/null", "1>/dev/null", "2>/dev/null", "&>/dev/null",
    };

    private static readonly string[] Operators = [";", "&", "||", ">", "<", "`", "$(", "\n", "\r"];

    /// <summary>True when source or project files may have changed (the caller tells the user the workspace is being refreshed).</summary>
    public static bool MayMutateSources(string? command) => Classify(command) == ShellEffect.Sources;

    public static ShellEffect Classify(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return ShellEffect.None;
        // Tokens are split on whitespace only (no quote handling): a quoted operator makes the command look more
        // dangerous than it is, never less.
        var tokens = command.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !HarmlessRedirections.Contains(t)).ToList();
        if (tokens.Count == 0) return ShellEffect.Sources;

        var segments = new List<List<string>> { new() };
        foreach (var token in tokens)
        {
            if (token == "|") { segments.Add([]); continue; }
            if (token.Contains('|') || Operators.Any(token.Contains)) return ShellEffect.Sources;
            segments[^1].Add(token);
        }
        if (segments.Any(s => s.Count == 0)) return ShellEffect.Sources;
        if (segments.Skip(1).Any(s => !IsReadOnlyFilter(s))) return ShellEffect.Sources;
        return ClassifySimple(segments[0]);
    }

    private static ShellEffect ClassifySimple(List<string> parts)
    {
        var program = Path.GetFileNameWithoutExtension(parts[0]);
        if (ReadOnlyPrograms.Contains(program)) return ShellEffect.None;
        if (program.Equals("env", StringComparison.OrdinalIgnoreCase)) return parts.Count == 1 ? ShellEffect.None : ShellEffect.Sources; // "env X=1 cmd" runs cmd
        if (parts.Count > 1 && program.Equals("git", StringComparison.OrdinalIgnoreCase))
            return ReadOnlyGit.Contains(parts[1]) && !(parts[1] == "config" && parts.Count > 3) ? ShellEffect.None : ShellEffect.Sources;
        if (parts.Count > 1 && program.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return ReadOnlyDotnet.Contains(parts[1]) ? ShellEffect.None
                : RestoringDotnet.Contains(parts[1]) ? ShellEffect.BuildOutputs
                : ShellEffect.Sources;
        return ShellEffect.Sources;
    }

    private static bool IsReadOnlyFilter(List<string> parts)
    {
        var program = Path.GetFileNameWithoutExtension(parts[0]);
        if (!ReadOnlyFilters.Contains(program)) return false;
        // "sort -o out" and "uniq in out" write a file.
        if (program.Equals("sort", StringComparison.OrdinalIgnoreCase)) return !parts.Skip(1).Any(a => a.StartsWith("--output", StringComparison.Ordinal) || (a.StartsWith('-') && !a.StartsWith("--", StringComparison.Ordinal) && a.Contains('o')));
        if (program.Equals("uniq", StringComparison.OrdinalIgnoreCase)) return parts.Skip(1).All(a => a.StartsWith('-'));
        return true;
    }
}
