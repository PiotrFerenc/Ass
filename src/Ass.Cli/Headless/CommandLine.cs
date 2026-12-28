using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;

namespace Ass.Cli.Headless;

/// <summary>What a run without a user may do beyond reading, building and testing.</summary>
public enum HeadlessApproval { None, Edits, All }

/// <summary>The parsed command line. Without <see cref="Prompt"/> Ass is interactive.</summary>
public sealed record CommandLine
{
    public string? Path { get; init; }
    /// <summary>The request of a non-interactive run; "-" reads it from standard input.</summary>
    public string? Prompt { get; init; }
    public AgentMode Mode { get; init; } = AgentMode.Execute;
    public HeadlessApproval Approve { get; init; } = HeadlessApproval.None;
    public bool Json { get; init; }
    public bool Help { get; init; }

    public const string Usage = """
        Usage: ass [path]
               ass [path] -p <prompt> [--mode plan|execute] [--approve none|edits|all] [--json]
          path              directory of the solution to work in (default: current directory).
          -p, --prompt      run this one request without interaction and print the answer to standard output;
                            "-" reads the request from standard input. Progress goes to standard error.
          --mode            plan (read-only) or execute (default).
          --approve         what is approved without asking: none (default; reading, building, testing and allow-listed commands
                            still work), edits (also changing, moving and creating files), all (also deletions, shell, git, packages).
          --json            print one JSON object with the answer, the outcome and the token usage.
        Exit codes: 0 done, 1 failed, 2 not configured, 3 finished but something was not approved, 64 usage, 66 no such directory, 130 cancelled.
        """;

    /// <summary>Null with an <paramref name="error"/> when the arguments make no sense. Asking for help is never an error.</summary>
    public static CommandLine? Parse(IReadOnlyList<string> args, out string? error)
    {
        error = null;
        if (args.Any(a => a is "-h" or "--help")) return new CommandLine { Help = true };
        var line = new CommandLine();
        var headlessOnly = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!arg.StartsWith('-'))
            {
                if (line.Path is not null) { error = $"Unexpected argument: {arg}"; return null; }
                line = line with { Path = arg };
                continue;
            }
            if (arg is not ("-p" or "--prompt")) headlessOnly.Add(arg);
            if (arg == "--json") { line = line with { Json = true }; continue; }
            if (arg is not ("-p" or "--prompt" or "--mode" or "--approve")) { error = $"Unknown option: {arg}"; return null; }
            if (++i >= args.Count) { error = $"{arg} needs a value."; return null; }
            var value = args[i];
            switch (arg)
            {
                case "--mode" when value is "plan" or "execute": line = line with { Mode = value == "plan" ? AgentMode.Plan : AgentMode.Execute }; break;
                case "--approve" when value is "none" or "edits" or "all": line = line with { Approve = Enum.Parse<HeadlessApproval>(value, ignoreCase: true) }; break;
                case "-p" or "--prompt" when !string.IsNullOrWhiteSpace(value): line = line with { Prompt = value }; break;
                default: error = $"Invalid value for {arg}: '{value}'"; return null;
            }
        }
        if (line.Prompt is null && headlessOnly.Count > 0) { error = $"{headlessOnly[0]} needs -p."; return null; }
        return line;
    }
}
