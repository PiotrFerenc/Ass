using System.Diagnostics;
using Ass.Application.Features.Git;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Cli.Adapters;

/// <summary>The git operations the slash commands need, routed through Mediator (AR-1).</summary>
public interface IGitOperations
{
    Task<Result<GitStatus>> StatusAsync(CancellationToken ct);
    Task<Result<string>> DiffAsync(bool staged, CancellationToken ct);
    /// <summary>
    /// Staged and unstaged tracked changes together (what a commit of everything records). The default joins the two separate diffs;
    /// the real adapter gets it from one git process.
    /// </summary>
    async Task<Result<string>> DiffAllAsync(CancellationToken ct)
    {
        var unstaged = await DiffAsync(false, ct).ConfigureAwait(false);
        if (unstaged.IsFailure) return unstaged;
        var staged = await DiffAsync(true, ct).ConfigureAwait(false);
        if (staged.IsFailure) return staged;
        if (staged.Value.Length == 0) return unstaged;
        return unstaged.Value.Length == 0 ? staged : unstaged.Value + "\n" + staged.Value;
    }
    /// <summary>Commits with the existing command (it stages what <c>git add -A</c> stages today).</summary>
    Task<Result<string>> CommitAsync(string message, CancellationToken ct);
}

public sealed class MediatorGitOperations(IMediator mediator) : IGitOperations
{
    public async Task<Result<GitStatus>> StatusAsync(CancellationToken ct) => await mediator.Send(new GetGitStatusQuery(), ct).ConfigureAwait(false);
    public async Task<Result<string>> DiffAsync(bool staged, CancellationToken ct) => await mediator.Send(new GetGitDiffQuery(null, staged), ct).ConfigureAwait(false);
    public async Task<Result<string>> DiffAllAsync(CancellationToken ct) => await mediator.Send(new GetGitAllChangesDiffQuery(), ct).ConfigureAwait(false);
    public async Task<Result<string>> CommitAsync(string message, CancellationToken ct) => await mediator.Send(new GitCommitCommand(message), ct).ConfigureAwait(false);
}

/// <summary>Opens a file in the user's editor.</summary>
public interface IEditorLauncher
{
    /// <summary>Runs $VISUAL/$EDITOR on the file and waits. Returns false when no editor is configured or it could not be started.</summary>
    Task<bool> OpenAsync(string path, CancellationToken ct);
}

/// <param name="gate">Held while the editor runs, so that the status bar is not drawn into the editor's screen.</param>
public sealed class EnvironmentEditorLauncher(ConsoleGate? gate = null) : IEditorLauncher
{
    public async Task<bool> OpenAsync(string path, CancellationToken ct)
    {
        var editor = Environment.GetEnvironmentVariable("VISUAL");
        if (string.IsNullOrWhiteSpace(editor)) editor = Environment.GetEnvironmentVariable("EDITOR");
        if (string.IsNullOrWhiteSpace(editor)) return false;
        var parts = Ui.Commands.SlashCommandParser.Tokenize(editor);
        if (parts.Count == 0) return false;
        try
        {
            var psi = new ProcessStartInfo(parts[0]) { UseShellExecute = false };
            foreach (var a in parts.Skip(1)) psi.ArgumentList.Add(a);
            psi.ArgumentList.Add(path);
            using var screen = gate is null ? null : await gate.EnterAsync(ct).ConfigureAwait(false);
            using var p = Process.Start(psi);
            if (p is null) return false;
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return false; }
    }
}
