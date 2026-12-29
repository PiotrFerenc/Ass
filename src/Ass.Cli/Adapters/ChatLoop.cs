using Ass.Agent.Runtime;
using Ass.Application.Abstractions;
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
    StatusLine? statusBar = null,
    SessionUsage? usage = null,
    SlashServices? services = null,
    ISettingsProvider? settings = null,
    SessionJournal? journal = null,
    TerminalNotifier? notifier = null,
    TypeAhead? typeAhead = null)
{
    private bool _gapWritten;

    /// <summary>One dim line above the input: "── model · mode ────". Replaces the old [MODE] > prompt prefix.</summary>
    private void WriteRule()
    {
        // with the pinned status bar the model and mode are shown there; the rule stays a plain separator
        var label = statusBar is { IsEnabled: true } ? " " : $" {session.Model} · {session.Mode.ToString().ToLowerInvariant()} ";
        var width = Math.Max(console.Profile.Width, 20);
        var tail = Math.Max(2, width - label.Length - 2);
        if (!_gapWritten) console.WriteLine();
        _gapWritten = false;
        console.Write(new Text($"{new string(theme.Rule[0], 2)}{label}{new string(theme.Rule[0], tail)}", theme.Dim));
        console.WriteLine();
    }

    /// <summary>Shift+Tab: switches plan/execute immediately and repaints the status bar (runs on the key-reader thread).</summary>
    private void ToggleMode()
    {
        var next = session.Mode == AgentMode.Plan ? AgentMode.Execute : AgentMode.Plan;
        session.SetModeAsync(next, CancellationToken.None).GetAwaiter().GetResult();
        statusBar?.Refresh();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        input.OnToggleMode = ToggleMode;
        if (typeAhead is not null) typeAhead.Changed = () => statusBar?.Refresh();
        using (gate.Enter()) statusBar?.Enable();
        using (gate.Enter()) Banner.Render(console, theme, session.Model, session.Mode, workspaceRoot, settings is null ? default : (await settings.LoadAsync(CancellationToken.None).ConfigureAwait(false)).Banner);
        try
        {
            while (!ct.IsCancellationRequested && !cancellation.ExitToken.IsCancellationRequested)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cancellation.ExitToken);
                if (settings is not null)
                {
                    var current = await settings.LoadAsync(ct).ConfigureAwait(false);
                    usage?.Configure(current);
                    if (notifier is not null) notifier.Enabled = current.Notifications;
                }
                using (gate.Enter()) { WriteRule(); statusBar?.Paint(); }
                var line = NextQueued() ?? await input.ReadAsync(theme.Prompt, linked.Token).ConfigureAwait(false);
                if (line is null) break;                       // EOF (Ctrl+D) or exit requested
                if (string.IsNullOrWhiteSpace(line)) continue;

                // What the turn is run with: the line itself, or the prompt a slash command asked for (/skill). The input history keeps
                // the line as typed either way: the reader recorded it.
                var prompt = line;
                if (line.TrimStart().StartsWith('/'))
                {
                    using var scope = cancellation.BeginTurn(ct);
                    var ctx = new SlashContext(console, theme, session, catalog, undo, registry, scope.Token, services);
                    if (await registry.TryExecuteAsync(line, ctx).ConfigureAwait(false))
                    {
                        if (ctx.ExitRequested) break;
                        if (ctx.PromptToRun is null) continue;
                        prompt = ctx.PromptToRun;   // from here on an ordinary turn: budget, mode, approvals, journal, Ctrl+C
                    }
                }
                if (usage is { Blocked: true })
                {
                    using var _ = gate.Enter();
                    KeyPrompt.Band(console, theme, "Token budget exceeded: turn refused. Use /budget reset, /clear or /resume to continue.");
                    continue;
                }
                typeAhead?.Begin();
                try
                {
                    var finished = await RunTurnAsync(prompt, ct).ConfigureAwait(false);
                    await CheckBudgetAsync(ct).ConfigureAwait(false);
                    await WarnContextAsync(ct).ConfigureAwait(false);
                    HintLearn();
                    if (!finished || usage is { Blocked: true }) typeAhead?.Unqueue();
                }
                finally { if (typeAhead is not null) await typeAhead.EndAsync().ConfigureAwait(false); }
            }
        }
        finally
        {
            input.SaveHistory();
            statusBar?.Disable();
        }
    }

    /// <summary>
    /// The next message queued during a turn, written as if it had been typed at the prompt; null when the user is to be asked. Unsent
    /// text goes into the line editor, and so does a queued command: it may start a program that reads the keyboard (an editor), which
    /// must not happen while a key read of the last turn is still in flight.
    /// </summary>
    private string? NextQueued()
    {
        if (typeAhead is null) return null;
        var next = typeAhead.TakeNext();
        if (next is null || next.StartsWith('/'))
        {
            input.InitialText = next ?? typeAhead.TakeDraft();
            return null;
        }
        input.Remember(next);
        using var _ = gate.Enter();
        console.Write(new Text(theme.Prompt + string.Join("\n... ", next.Split('\n').Select(l => VisibleText.Line(l)))));
        console.WriteLine();
        return next;
    }

    /// <summary>After a turn with several failed or rejected steps: suggest /learn (once per batch of signals).</summary>
    private void HintLearn()
    {
        if (journal?.TakeLearnHint() is not { } hint) return;
        using var _ = gate.Enter();
        KeyPrompt.Band(console, theme, $"{theme.Bullet} learn  {hint}");
    }

    /// <summary>
    /// After a turn: once the context fill passes Ass:CompactionThresholdPercent, offer (y/n) to compact the conversation into a summary and
    /// continue in a fresh session. With the offer disabled (0) only a warning is shown at 75%.
    /// </summary>
    private async Task WarnContextAsync(CancellationToken ct)
    {
        if (usage?.TakeContextWarning() is not { } pct) return;
        using var _ = await gate.EnterPromptAsync(ct).ConfigureAwait(false);
        if (!usage.CompactionEnabled)
        {
            KeyPrompt.Band(console, theme, $"{theme.Bullet} context  about {pct}% of the context window is used; consider /compact or /clear to start a new session");
            return;
        }
        KeyPrompt.Band(console, theme, $"{theme.Bullet} context  about {pct}% of the context window is used");
        if (!await KeyPrompt.ConfirmAsync(console, theme, "Summarise the conversation and continue in a fresh session? (the current session stays saved)", ct).ConfigureAwait(false))
        {
            console.Write(new Text("Not compacted. Use /compact later, or /clear.", theme.Dim));
            console.WriteLine();
            return;
        }
        string message;
        try { message = await session.CompactAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { message = "Compaction cancelled; the session is unchanged."; }
        console.Write(new Text(message, theme.Dim));
        console.WriteLine();
    }

    /// <summary>After a turn: when the session budget is exceeded, warn and ask (y/n) whether to continue. n blocks further turns.</summary>
    private async Task CheckBudgetAsync(CancellationToken ct)
    {
        if (usage is not { OverBudget: true, Budget: { } budget }) return;
        using var _ = await gate.EnterPromptAsync(ct).ConfigureAwait(false);
        KeyPrompt.Band(console, theme, $"{theme.Bullet} budget  {SessionUsage.Compact(usage.BudgetUsed)} of {SessionUsage.Compact(budget)} tokens used");
        if (await KeyPrompt.ConfirmAsync(console, theme, "Token budget exceeded. Continue?", ct).ConfigureAwait(false))
        {
            usage.ResetBudget();
            console.Write(new Text("Continuing; the budget now counts from here.", theme.Dim));
        }
        else
        {
            usage.Block();
            console.Write(new Text("Further turns are refused until /budget reset, /clear or /resume.", theme.Dim));
        }
        console.WriteLine();
    }

    /// <summary>False when the turn was cancelled or failed.</summary>
    private async Task<bool> RunTurnAsync(string prompt, CancellationToken ct)
    {
        using var scope = cancellation.BeginTurn(ct);
        journal?.RecordUser(prompt);
        using (gate.Enter()) console.WriteLine();   // gap between the user's input and the response
        var failed = false;
        events.BeginTurn();                          // also starts the "Thinking…" animation
        try
        {
            try
            {
                await foreach (var ev in turns.RunTurnAsync(prompt, scope.Token).ConfigureAwait(false))
                {
                    journal?.Record(ev);
                    events.Render(ev);
                }
            }
            finally { events.EndTurn(); }   // before anything below writes over the animated line
        }
        catch (OperationCanceledException)
        {
            using var _ = gate.Enter();
            console.Write(new Text("Turn cancelled.", theme.Dim));
            console.WriteLine();
        }
        catch (Exception ex)
        {
            failed = true;
            using var _ = gate.Enter();
            console.Write(new Text($"{theme.Cross} Turn failed: {ex.Message}", theme.Error));
            console.WriteLine();
        }
        using (gate.Enter()) console.WriteLine();   // gap below the response
        _gapWritten = true;
        return !failed && events.LastError is null && !scope.Token.IsCancellationRequested;
    }
}
