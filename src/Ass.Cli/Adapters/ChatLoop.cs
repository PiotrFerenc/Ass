using Ass.Agent.Runtime;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Spectre.Console;

namespace Ass.Cli.Adapters;

/// <summary>The interactive loop: banner, input, slash commands vs prompts, turn execution with Ctrl+C handling.</summary>
public sealed class ChatLoop(
    IAnsiConsole console,
    Theme theme,
    ILineReader input,
    SlashCommandRegistry registry,
    ISessionControl session,
    ISessionCatalog catalog,
    IUndoAction undo,
    ITurnRunner turns,
    AgentEventRenderer events,
    TurnCancellation cancellation,
    ConsoleGate gate,
    string workspaceRoot,
    StatusBar? statusBar = null)
{
    /// <summary>One dim line above the input: "── model · mode ────". Replaces the old [MODE] > prompt prefix.</summary>
    private void WriteRule()
    {
        // with the pinned status bar the model and mode are shown there; the rule stays a plain separator
        var label = statusBar is { IsEnabled: true } ? " " : $" {session.Model} · {session.Mode.ToString().ToLowerInvariant()} ";
        var width = Math.Clamp(console.Profile.Width - 2, 20, 100);
        var tail = Math.Max(2, width - label.Length - 2);
        console.WriteLine();
        console.Write(new Text($"{new string(theme.Rule[0], 2)}{label}{new string(theme.Rule[0], tail)}", theme.Dim));
        console.WriteLine();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using (gate.Enter()) statusBar?.Enable();
        using (gate.Enter()) Banner.Render(console, theme, session.Model, session.Mode, workspaceRoot);
        try
        {
            while (!ct.IsCancellationRequested && !cancellation.ExitToken.IsCancellationRequested)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellation.ExitToken);
                using (gate.Enter()) { WriteRule(); statusBar?.Render(session.Model, session.Mode, workspaceRoot); }
                var line = await input.ReadAsync(theme.Prompt, linked.Token).ConfigureAwait(false);
                if (line is null) break;                       // EOF (Ctrl+D) or exit requested
                if (string.IsNullOrWhiteSpace(line)) continue;

                if (line.TrimStart().StartsWith('/'))
                {
                    using var scope = cancellation.BeginTurn(ct);
                    var ctx = new SlashContext(console, theme, session, catalog, undo, registry, scope.Token);
                    if (await registry.TryExecuteAsync(line, ctx).ConfigureAwait(false))
                    {
                        if (ctx.ExitRequested) break;
                        continue;
                    }
                }
                await RunTurnAsync(line, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            input.SaveHistory();
            statusBar?.Disable();
        }
    }

    private async Task RunTurnAsync(string prompt, CancellationToken ct)
    {
        using var scope = cancellation.BeginTurn(ct);
        events.BeginTurn();
        try
        {
            await foreach (var ev in turns.RunTurnAsync(prompt, scope.Token).ConfigureAwait(false))
                events.Render(ev);
        }
        catch (OperationCanceledException)
        {
            using var _ = gate.Enter();
            console.Write(new Text("Turn cancelled.", theme.Dim));
            console.WriteLine();
        }
        catch (Exception ex)
        {
            using var _ = gate.Enter();
            console.Write(new Text($"{theme.Cross} Turn failed: {ex.Message}", theme.Error));
            console.WriteLine();
        }
    }
}
