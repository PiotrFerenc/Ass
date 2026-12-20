namespace Ass.Application.Common;

/// <summary>
/// Deliberately narrow list of shell command lines that cannot change the workspace, so they do not need a checkpoint.
/// Independent of the command policy: user-added allow patterns and the built-in "dotnet build"/"dotnet test" entries
/// (which write bin/obj and run arbitrary test code) never qualify. Anything not recognised counts as mutating.
/// </summary>
internal static class ReadOnlyShellCommands
{
    private const int MaxLength = 2000;

    // Redirection, chaining, substitution, expansion, subshells, escapes, line breaks: never read-only for our purposes.
    private static readonly char[] Unsafe = [';', '&', '<', '>', '$', '`', '(', ')', '{', '}', '\\', '\n', '\r', '\0', '!'];

    // Commands without any option that writes a file or runs another program.
    private static readonly HashSet<string> Plain = new(StringComparer.Ordinal) { "ls", "pwd", "cat", "head", "tail", "wc", "grep", "stat", "which", "du" };

    private static readonly HashSet<string> GitSubcommands = new(StringComparer.Ordinal) { "status", "log", "diff", "show", "blame", "ls-files", "rev-parse" };

    // git options that write a file or start an external program.
    private static readonly string[] RiskyGitOptions = ["--output", "-o", "--ext-diff", "--textconv", "--open-files-in-pager", "-O"];

    public static bool IsReadOnly(string? command)
    {
        if (string.IsNullOrWhiteSpace(command) || command.Length > MaxLength) return false;
        if (command.AsSpan().IndexOfAny(Unsafe) >= 0) return false;
        // A pipeline is read-only when every stage is. A '|' inside quotes only makes this stricter, never looser.
        foreach (var stage in command.Split('|'))
            if (!IsReadOnlyStage(stage)) return false;
        return true;
    }

    private static bool IsReadOnlyStage(string stage)
    {
        var tokens = stage.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return false;   // empty stage: "a || b", trailing pipe
        if (Plain.Contains(tokens[0])) return true;
        if (tokens[0] != "git" || tokens.Length < 2 || !GitSubcommands.Contains(tokens[1])) return false;
        for (var i = 2; i < tokens.Length; i++)
            foreach (var risky in RiskyGitOptions)
                if (tokens[i].StartsWith(risky, StringComparison.Ordinal)) return false;
        return true;
    }
}
