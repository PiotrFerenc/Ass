using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Ass.Application.Abstractions;
using Ass.Application.Models;

namespace Ass.Infrastructure.Environment;

/// <summary>
/// SEC-2. Deny wins over allow; unknown commands require approval. Compound command lines are split into segments
/// and EVERY segment (and every substitution) must be allowed; chaining, substitution, redirections and subshells
/// can never be auto-allowed. This is a guard-rail: the approval prompt remains the real boundary.
/// </summary>
internal sealed class CommandPolicy : ICommandPolicy, IBuiltInCommandCheck
{
    private const int MaxDepth = 5;

    public static readonly IReadOnlyList<string> DefaultAllowed =
    [
        "dotnet build", "dotnet test", "dotnet format --verify-no-changes", "dotnet --version", "dotnet --info", "dotnet list", "dotnet package search",
        "dotnet ef migrations list", "dotnet ef migrations script", "dotnet ef dbcontext info",
        "git status", "git diff", "git log", "git show", "ls", "pwd",
    ];

    private static readonly HashSet<string> AlwaysDeniedCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "sudo", "su", "doas", "pkexec", "shutdown", "reboot", "halt", "poweroff", "init", "mkfs", "fdisk", "parted", "wipefs",
        "format", "diskpart", "shred",
    };

    private static readonly HashSet<string> ShellWrappers = new(StringComparer.OrdinalIgnoreCase)
        { "bash", "sh", "zsh", "dash", "ksh", "fish", "eval", "pwsh", "powershell", "cmd", "cmd.exe", "powershell.exe" };

    private static readonly HashSet<string> Downloaders = new(StringComparer.OrdinalIgnoreCase) { "curl", "wget", "iwr", "invoke-webrequest", "fetch" };

    private static readonly Regex ForkBomb = new(@":\s*\(\s*\)\s*\{", RegexOptions.Compiled);
    private static readonly Regex DiskWrite = new(@"(>|of=)\s*/dev/(sd|hd|nvme|vd|disk)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly bool _useBuiltIn;
    private readonly string[] _allowed;
    private readonly string[] _denied;

    private readonly AssSettings _settings;
    private CommandPolicy? _builtInOnly;

    public bool IsAllowedByBuiltInList(string command) =>
        _useBuiltIn && (_builtInOnly ??= new CommandPolicy(_settings with { AllowedCommands = [] })).Evaluate(command).Decision == CommandDecision.Allow;

    public CommandPolicy(AssSettings settings, bool useBuiltInAllowList = true)
    {
        _settings = settings;
        _useBuiltIn = useBuiltInAllowList;
        _allowed = [.. (useBuiltInAllowList ? DefaultAllowed : []), .. settings.AllowedCommands.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Normalize)];
        _denied = [.. settings.DeniedCommands.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Normalize)];
    }

    private static string Normalize(string s) => Regex.Replace(s.Trim(), @"\s+", " ");

    /// <summary>Last evaluated command and its result. One command is evaluated two or three times in a row (approval resolver,
    /// pipeline behavior, handler); the checks stay where they are, only the parsing is not repeated. The policy is immutable,
    /// so the result for a given text never changes. One immutable object, swapped atomically: safe for concurrent callers.</summary>
    private sealed record Memo(string Command, CommandEvaluation Evaluation);
    private volatile Memo? _last;

    public CommandEvaluation Evaluate(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return new(CommandDecision.Deny, "Empty command.");
        if (command.Contains('\0')) return new(CommandDecision.Deny, "Command contains a NUL character.");
        if (_last is { } memo && string.Equals(memo.Command, command, StringComparison.Ordinal)) return memo.Evaluation;
        var evaluation = Evaluate(command, 0);
        _last = new Memo(command, evaluation);
        return evaluation;
    }

    private CommandEvaluation Evaluate(string command, int depth)
    {
        if (depth > MaxDepth) return new(CommandDecision.Deny, "Command nesting is too deep.");
        if (ForkBomb.IsMatch(command)) return new(CommandDecision.Deny, "Fork bomb pattern.");
        if (DiskWrite.IsMatch(command)) return new(CommandDecision.Deny, "Writes to a raw disk device.");

        var parsed = ShellCommandParser.Parse(command);
        if (parsed.Segments.Count == 0 && parsed.Substitutions.Count == 0) return new(CommandDecision.RequireApproval, "No command found.");

        if (parsed.Segments.Any(sg => ShellWrappers.Contains(BaseName(sg.Tokens[0])))
            && parsed.Substitutions.Any(sub => Regex.IsMatch(sub, @"\b(curl|wget)\b", RegexOptions.IgnoreCase)))
            return new(CommandDecision.Deny, "Shell executes downloaded content.");

        // 1. Deny pass over everything (segments, wrapped shell strings, substitutions).
        CommandSegment? previous = null;
        foreach (var seg in parsed.Segments)
        {
            var deny = DenyReason(seg, previous, depth);
            if (deny is not null) return new(CommandDecision.Deny, deny);
            previous = seg;
        }
        foreach (var sub in parsed.Substitutions)
        {
            var inner = Evaluate(sub, depth + 1);
            if (inner.Decision == CommandDecision.Deny) return inner;
        }

        // 2. Allow only if nothing exotic is present and every segment matches an allow pattern.
        if (parsed.HasUnsafeConstruct) return new(CommandDecision.RequireApproval, "Contains redirections, subshells or unbalanced quoting.");
        if (parsed.HasSubstitution) return new(CommandDecision.RequireApproval, "Contains command substitution.");
        foreach (var seg in parsed.Segments)
        {
            if (!IsAllowed(seg)) return new(CommandDecision.RequireApproval, $"'{Truncate(seg.Text)}' is not on the allow list.");
        }
        return new(CommandDecision.Allow);
    }

    private string? DenyReason(CommandSegment seg, CommandSegment? previous, int depth)
    {
        var first = seg.Tokens[0];
        var name = BaseName(first);
        var texts = new[] { seg.Text, name + (seg.Tokens.Count > 1 ? " " + string.Join(' ', seg.Tokens.Skip(1)) : string.Empty) };

        foreach (var pattern in _denied)
            foreach (var t in texts)
                if (Matches(pattern, t, ignoreCase: true)) return $"Matches deny pattern '{pattern}'.";

        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        if (AlwaysDeniedCommands.Contains(bare) || bare.StartsWith("mkfs.", StringComparison.OrdinalIgnoreCase))
            return $"'{bare}' is blocked by the built-in deny list.";
        if (bare.Equals("rm", StringComparison.OrdinalIgnoreCase) && IsDangerousRm(seg.Tokens)) return "Recursive removal of a system or home directory.";
        if (bare.Equals("dd", StringComparison.OrdinalIgnoreCase) && seg.Tokens.Any(t => t.StartsWith("of=/dev/"))) return "dd to a device.";
        if ((bare.Equals("chmod", StringComparison.OrdinalIgnoreCase) || bare.Equals("chown", StringComparison.OrdinalIgnoreCase))
            && seg.Tokens.Any(t => t is "-R" or "-r" or "--recursive") && seg.Tokens.Any(t => t is "/" or "/*" or "~"))
            return "Recursive permission change on a system directory.";
        if (bare.Equals("del", StringComparison.OrdinalIgnoreCase) && seg.Tokens.Any(t => t.Equals("/s", StringComparison.OrdinalIgnoreCase)) && seg.Tokens.Any(IsWindowsRoot))
            return "Recursive deletion of a drive root.";
        if (bare.Equals("remove-item", StringComparison.OrdinalIgnoreCase) && seg.Tokens.Any(t => t.StartsWith("-r", StringComparison.OrdinalIgnoreCase)) && seg.Tokens.Any(IsWindowsRoot))
            return "Recursive deletion of a drive root.";

        // curl ... | sh  /  wget -O- | bash
        if (previous is not null && seg.PrecededBy == "|" && ShellWrappers.Contains(bare) && Downloaders.Contains(BaseName(previous.Tokens[0])))
            return "Piping a download into a shell.";

        // bash -c "<inner>" / eval "<inner>": evaluate the wrapped command.
        if (ShellWrappers.Contains(bare))
        {
            var inner = ExtractWrapped(seg.Tokens, bare);
            if (inner is not null)
            {
                if (Regex.IsMatch(inner, @"\b(curl|wget)\b", RegexOptions.IgnoreCase)) return "Shell executes downloaded content.";
                var e = Evaluate(inner, depth + 1);
                if (e.Decision == CommandDecision.Deny) return e.Reason;
            }
        }
        return null;
    }

    private static string? ExtractWrapped(List<string> tokens, string name)
    {
        if (name.Equals("eval", StringComparison.OrdinalIgnoreCase)) return string.Join(' ', tokens.Skip(1));
        for (var i = 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.StartsWith('-') && !t.StartsWith("--") && (t.Contains('c') || t.Equals("-Command", StringComparison.OrdinalIgnoreCase)) && i + 1 < tokens.Count)
                return string.Join(' ', tokens.Skip(i + 1));
            if (t.Equals("-Command", StringComparison.OrdinalIgnoreCase) || t.Equals("/c", StringComparison.OrdinalIgnoreCase) || t.Equals("/k", StringComparison.OrdinalIgnoreCase))
                return string.Join(' ', tokens.Skip(i + 1));
        }
        return null;
    }

    private static bool IsWindowsRoot(string t) => Regex.IsMatch(t, @"^[A-Za-z]:[\\/]?\*?$");

    private static bool IsDangerousRm(List<string> tokens)
    {
        var recursive = tokens.Skip(1).Any(t => t is "--recursive" || (t.StartsWith('-') && !t.StartsWith("--") && (t.Contains('r') || t.Contains('R'))));
        if (!recursive) return false;
        foreach (var t in tokens.Skip(1).Where(t => !t.StartsWith('-') || t == "-"))
        {
            var p = t.TrimEnd('/');
            if (t is "/" or "/*" or "~" or "~/" or "~/*" or "*" or ".." or "../*" or "$HOME" or "${HOME}" or "$SUBST") return true;
            if (t.StartsWith('/') && t.Count(c => c == '/') <= 1 + (t.EndsWith("/*") ? 1 : 0) && p.Length >= 0 && !t.StartsWith("/tmp/")) return true;
            if (t.StartsWith("~/") && t.Count(c => c == '/') == 1) return true;
        }
        return false;
    }

    private bool IsAllowed(CommandSegment seg)
    {
        var first = seg.Tokens[0];
        // Never auto-allow commands whose name is computed or addressed by path/expansion.
        if (first.IndexOfAny(['$', '*', '?', '[', '{', '~', '=', '\\', '/']) >= 0) return false;
        if (seg.Tokens.Any(t => t.Contains("$SUBST"))) return false;
        var text = seg.Text;
        // Built-in entries only match a command prefix, so their arguments are checked for paths outside the
        // workspace and for flags that write files or run other programs (SEC-1/SEC-2).
        foreach (var p in DefaultAllowed) if (_useBuiltIn && Matches(p, text, ignoreCase: false)) return !HasRiskyArguments(seg);
        foreach (var p in _allowed) if (Matches(p, text, ignoreCase: false)) return true;
        return false;
    }

    // git: read files outside the repo, write files, run external programs, redirect the repository.
    private static readonly HashSet<string> RiskyGitFlags = new(StringComparer.OrdinalIgnoreCase)
        { "no-index", "output", "o", "ext-diff", "textconv", "open-files-in-pager", "exec-path", "git-dir", "work-tree", "upload-pack" };

    // dotnet/MSBuild: arbitrary properties and targets, loggers and diagnostics that write files, custom settings/adapters.
    private static readonly HashSet<string> RiskyDotnetFlags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "property", "t", "target", "l", "logger", "fl", "filelogger", "flp", "fileloggerparameters", "bl", "binarylogger",
        "s", "settings", "test-adapter-path", "diag", "d", "results-directory", "pp", "preprocess", "report", "binarylog", "getproperty", "getitem", "gettargetresult",
    };

    // dotnet ef (read-only subcommands only): --output writes a file, --connection targets an arbitrary database.
    private static readonly HashSet<string> RiskyEfFlags = new(RiskyDotnetFlags.Concat(["o", "output", "connection", "msbuildprojectextensionspath"]), StringComparer.OrdinalIgnoreCase);

    private static bool HasRiskyArguments(CommandSegment seg)
    {
        var isEf = seg.Tokens.Count > 1 && seg.Tokens[1].Equals("ef", StringComparison.OrdinalIgnoreCase);
        var risky = BaseName(seg.Tokens[0]).Equals("git", StringComparison.OrdinalIgnoreCase) ? RiskyGitFlags
            : BaseName(seg.Tokens[0]).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? (isEf ? RiskyEfFlags : RiskyDotnetFlags) : [];
        for (var idx = 1; idx < seg.Tokens.Count; idx++)
        {
            var t = seg.Tokens[idx];
            if (t.Length == 0) continue;
            if (t[0] is '/' or '~' or '\\') return true;                       // absolute path, home, or a /flag
            if (t.Contains('$') || t.Contains('`')) return true;                // expansion we cannot see
            if (t.Length > 1 && char.IsLetter(t[0]) && t[1] == ':' ) return true; // Windows drive path
            if (t.Split('/', '\\').Contains("..")) return true;                 // leaves the workspace
            var eq = t.IndexOfAny([':', '=']);
            if (eq > 0 && eq + 1 < t.Length && (t[eq + 1] is '/' or '\\' or '~')) return true; // --flag=/abs/path
            if (t[0] == '-')
            {
                var name = t.TrimStart('-');
                var end = name.IndexOfAny([':', '=']);
                if (end >= 0) name = name[..end];
                if (name is "l" or "logger" && BaseName(seg.Tokens[0]).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                {
                    // the console logger writes nothing to disk; any other logger may take a file path or load a DLL
                    var value = end >= 0 ? t[(t.IndexOfAny([':', '=']) + 1)..] : idx + 1 < seg.Tokens.Count ? seg.Tokens[idx + 1] : "";
                    if (!value.StartsWith("console", StringComparison.OrdinalIgnoreCase)) return true;
                    continue;
                }
                if (risky.Contains(name)) return true;
                // single-dash short options with an attached value (-O<pager>, -ofile, -pFoo=bar)
                if (!t.StartsWith("--") && name.Length > 1 && risky.Contains(name[..1])) return true;
            }
        }
        return false;
    }

    private static string BaseName(string token)
    {
        var t = token.TrimStart('\\');
        var idx = t.LastIndexOfAny(['/', '\\']);
        return idx >= 0 ? t[(idx + 1)..] : t;
    }

    internal static bool Matches(string pattern, string text, bool ignoreCase)
    {
        var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!pattern.Contains('*'))
            return text.Equals(pattern, cmp) || text.StartsWith(pattern + " ", cmp);
        return WildcardRegex(pattern, ignoreCase).IsMatch(text);
    }

    private const int WildcardCacheCapacity = 512;
    private static readonly ConcurrentDictionary<(string Pattern, bool IgnoreCase), Regex> WildcardCache = new();

    /// <summary>Patterns come from settings, so the same few are evaluated for every command: build each regex once.</summary>
    private static Regex WildcardRegex(string pattern, bool ignoreCase)
    {
        if (WildcardCache.TryGetValue((pattern, ignoreCase), out var cached)) return cached;
        var source = "^" + string.Join(".*", pattern.Split('*').Select(Regex.Escape)) + "$";
        var rx = new Regex(source, (ignoreCase ? RegexOptions.IgnoreCase : 0) | RegexOptions.Singleline, TimeSpan.FromSeconds(1));
        if (WildcardCache.Count >= WildcardCacheCapacity) WildcardCache.Clear();
        WildcardCache[(pattern, ignoreCase)] = rx;
        return rx;
    }

    private static string Truncate(string s) => s.Length <= 80 ? s : s[..80] + "...";
}
