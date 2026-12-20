using Ass.Application.Abstractions;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Spectre.Console;

namespace Ass.Cli.Adapters;

/// <summary>/undo: restores the latest checkpoint (SEC-4) after confirmation.</summary>
public sealed class UndoAdapter(IGitService git, ICheckpointService checkpoints, IAnsiConsole console, ConsoleGate gate, SessionJournal? journal = null) : IUndoAction
{
    public async Task<UndoResult> UndoAsync(CancellationToken ct)
    {
        if (!await git.IsRepositoryAsync(ct).ConfigureAwait(false))
            return new UndoResult(false, "/undo is unavailable: this directory is not a git repository (no checkpoints are taken).");

        var list = await checkpoints.ListAsync(ct).ConfigureAwait(false);
        if (list.IsFailure) return new UndoResult(false, $"Cannot list checkpoints: {list.Error!.Message}");
        var latest = list.Value.OrderByDescending(c => c.CreatedAt).FirstOrDefault();
        if (latest is null) return new UndoResult(false, "Nothing to undo: no checkpoints yet.");

        if (!console.Profile.Capabilities.Interactive)
            return new UndoResult(false, "Non-interactive console: /undo needs confirmation.");
        using (await gate.EnterAsync(ct).ConfigureAwait(false))
        {
            var ok = await console.ConfirmAsync(
                $"Restore the working tree to checkpoint '{latest.Label}' ({latest.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm:ss})? Later changes to tracked files will be lost.",
                defaultValue: false, ct).ConfigureAwait(false);
            if (!ok) return new UndoResult(false, "Undo cancelled.");
        }

        var restored = await checkpoints.RestoreAsync(latest.Id, ct).ConfigureAwait(false);
        if (restored.IsFailure) return new UndoResult(false, $"Undo failed: {restored.Error!.Message}");
        var r = restored.Value;
        journal?.RecordUndo(true);
        var summary = $"Restored checkpoint '{latest.Label}': {r.Written} file(s) written, {r.Deleted} deleted.";
        return r.Errors.Count == 0
            ? new UndoResult(true, summary)
            : new UndoResult(false, $"{summary} {r.Errors.Count} file(s) could not be restored:\n  " + string.Join("\n  ", r.Errors));
    }
}
