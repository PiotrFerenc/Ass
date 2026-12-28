using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Common;

/// <summary>A shell command built by a handler, and the rules it runs under. The defaults are the strict ones.</summary>
internal sealed record CommandSpec(string Command)
{
    /// <summary>User-supplied paths that must resolve inside the workspace; blank ones are ignored.</summary>
    public IReadOnlyList<string?> Paths { get; init; } = [];

    /// <summary>False: the policy must allow the command by itself. True: the user approved the tool call, so only a deny stops it.</summary>
    public bool Approved { get; init; }

    public string? WorkingDirectory { get; init; }

    /// <summary>Null = Ass:ShellTimeout. Never more than <see cref="CommandExecutor.MaxTimeout"/>.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>Null = Ass:ShellMaxOutputBytes. The default is larger, because parsers need the whole output.</summary>
    public int? MaxOutputBytes { get; init; } = 1024 * 1024;

    /// <summary>Save the whole output to a file when it is longer than this many bytes; null = never.</summary>
    public int? SaveOutputOver { get; init; }
}

/// <summary>A finished command. Root = the workspace root, for making paths in the output relative.</summary>
internal sealed record CommandRun(ShellResult Shell, string? Root)
{
    private const int TailChars = 2000;

    public bool Succeeded => Shell.ExitCode == 0 && !Shell.TimedOut;

    /// <summary>The end of the output, or null when there was none.</summary>
    public string? Tail()
    {
        var t = Shell.Output.Trim();
        return t.Length == 0 ? null : t.Length <= TailChars ? t : "..." + t[^TailChars..];
    }
}

/// <summary>The one way handlers run shell commands: workspace paths, command policy, timeout and output cap, then the shell.</summary>
internal sealed class CommandExecutor(IShellRunner runner, ICommandPolicy policy, ISettingsProvider settingsProvider, IWorkspaceRoot? workspace = null)
{
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Why the command must not run, or null. <see cref="RunAsync"/> checks it too; callers of several commands ask before the first one runs.</summary>
    public Error? Refusal(CommandSpec spec)
    {
        if (workspace is not null)
            foreach (var path in spec.Paths)
                if (!string.IsNullOrWhiteSpace(path) && workspace.Resolve(path.Trim()) is { IsFailure: true } outside)
                    return outside.Error;

        var evaluation = policy.Evaluate(spec.Command);
        if (evaluation.Decision != CommandDecision.Allow && !(spec.Approved && evaluation.Decision == CommandDecision.RequireApproval))
            return Error.Of("command.denied", evaluation.Reason ?? "The command is not allowed by policy.");
        return null;
    }

    public async Task<Result<CommandRun>> RunAsync(CommandSpec spec, CancellationToken ct)
    {
        if (Refusal(spec) is { } refused) return Result<CommandRun>.Fail(refused);

        var settings = await settingsProvider.LoadAsync(ct).ConfigureAwait(false);
        var timeout = spec.Timeout ?? settings.ShellTimeout;
        if (timeout > MaxTimeout) timeout = MaxTimeout;
        var run = await runner.RunAsync(new ShellRequest(spec.Command, spec.WorkingDirectory, timeout, spec.MaxOutputBytes ?? settings.ShellMaxOutputBytes) { SaveOutputOver = spec.SaveOutputOver }, ct).ConfigureAwait(false);
        return run.IsFailure ? Result<CommandRun>.Fail(run.Error!) : new CommandRun(run.Value, workspace?.RootPath);
    }
}
