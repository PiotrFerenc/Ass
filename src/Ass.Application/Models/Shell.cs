namespace Ass.Application.Models;

public sealed record ShellRequest(string Command, string? WorkingDirectory = null, TimeSpan? Timeout = null, int MaxOutputBytes = 64 * 1024)
{
    /// <summary>Save the whole output to a file when it is longer than this many bytes (or than the cap); null = never.</summary>
    public int? SaveOutputOver { get; init; }
}

public sealed record ShellResult(int ExitCode, string Output, bool TimedOut, bool OutputTruncated, TimeSpan Duration)
{
    /// <summary>Workspace-relative file with the whole output, when it was saved.</summary>
    public string? OutputFile { get; init; }
}
/// <summary>A command that keeps running between tool calls.</summary>
public sealed record BackgroundProcess(string Id, string Command, bool Running, int? ExitCode, DateTimeOffset StartedAt);
/// <summary>Output since the last read. SkippedChars = older output dropped unread; Found = whether the awaited text is in it (null: none was awaited).</summary>
public sealed record BackgroundOutput(BackgroundProcess Process, string Text, long SkippedChars = 0, bool? Found = null);
public enum CommandDecision { Allow, RequireApproval, Deny }
public sealed record CommandEvaluation(CommandDecision Decision, string? Reason = null);
