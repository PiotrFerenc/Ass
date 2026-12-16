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
    string workspaceRoot)
{
    public async Task RunAsync(CancellationToken ct)
    {
        using (gate.Enter()) Banner.Render(console, theme, session.Model, session.Mode, workspaceRoot);
        try
        {
            while (!ct.IsCancellationRequested && !cancellation.ExitToken.IsCancellationRequested)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellation.ExitToken);
                var line = await input.ReadAsync($"{StreamingRenderer.ModeBadge(session.Mode)} > ", linked.Token).ConfigureAwait(false);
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
