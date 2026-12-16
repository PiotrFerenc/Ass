namespace Ass.Application.Models;

public sealed record ShellRequest(string Command, string? WorkingDirectory = null, TimeSpan? Timeout = null, int MaxOutputBytes = 64 * 1024);
public sealed record ShellResult(int ExitCode, string Output, bool TimedOut, bool OutputTruncated, TimeSpan Duration);
public enum CommandDecision { Allow, RequireApproval, Deny }
public sealed record CommandEvaluation(CommandDecision Decision, string? Reason = null);
