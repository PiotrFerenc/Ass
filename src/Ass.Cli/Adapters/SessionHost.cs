using Ass.Agent.Runtime;
using Ass.Agent.Skills;
using Ass.Application.Abstractions;
using Ass.Cli.Ui;
using Ass.Cli.Ui.Commands;
using Ass.Domain.Common;
using Spectre.Console;

namespace Ass.Cli.Adapters;

/// <summary>Runs one user turn against the current session.</summary>
public interface ITurnRunner
{
    IAsyncEnumerable<AgentEvent> RunTurnAsync(string input, CancellationToken ct);
}

/// <summary>Receives state changes observed in the event stream.</summary>
public interface ISessionStateSink
{
    void TodosChanged(IReadOnlyList<TodoItem> todos);
    void ModeChanged(AgentMode mode);
}

/// <summary>
/// Owns the live agent runner and session and exposes them to the slash commands (<see cref="ISessionControl"/>,
/// <see cref="ISessionCatalog"/>). The runner is bound to provider/model (FR-S2), so /model rebuilds it.
/// </summary>
public sealed class SessionHost(
    IAgentRunnerFactory factory,
    ISessionStore store,
    ISettingsProvider settings,
    IAnsiConsole console,
    Theme theme,
    ConsoleGate gate,
    AgentFeatureOptions features,
    SessionUsage? usage = null,
    SessionJournal? journal = null) : ISessionControl, ISessionCatalog, ITurnRunner, ISessionStateSink
{
    private IAgentRunner? _runner;
    private AgentSessionHandle? _session;
    private AgentMode _mode = AgentMode.Plan;
    private AgentMode? _pendingMode;
    private IReadOnlyList<TodoItem> _todos = [];
    private bool _hasTurns;

    public AgentMode Mode => _mode;
    public string Model { get; private set; } = "?";
    public IReadOnlyList<TodoItem> Todos => _todos;
    public string? CurrentSessionId => _session?.Id;
    public ProjectSkillsStatus SkillsStatus { get; private set; } = ProjectSkillsStatus.NoProjectSkills;

    /// <summary>Creates the runner (may prompt for skill trust) and a fresh session.</summary>
    public async Task<Result> InitializeAsync(CancellationToken ct)
    {
        var s = await settings.LoadAsync(ct).ConfigureAwait(false);
        var runtime = await factory.CreateAsync(ct).ConfigureAwait(false);
        if (runtime.IsFailure) return Result.Fail(runtime.Error!);
        _runner = runtime.Value.Runner;
        SkillsStatus = runtime.Value.SkillsStatus;
        Model = s.Model ?? "?";
        await StartNewSessionAsync(ct).ConfigureAwait(false);
        return Result.Ok();
    }

    private async Task StartNewSessionAsync(CancellationToken ct)
    {
        _session = await Runner.NewSessionAsync(ct).ConfigureAwait(false);
        usage?.Reset();
        journal?.Reset();
        _todos = [];
        _hasTurns = false;
        _pendingMode = null;
        _mode = AgentMode.Plan; // harness default (AgentModeProviderOptions.DefaultMode = "plan")
    }

    private IAgentRunner Runner => _runner ?? throw new InvalidOperationException("Session host is not initialised.");

    public IAsyncEnumerable<AgentEvent> RunTurnAsync(string input, CancellationToken ct)
    {
        if (_session is null) throw new InvalidOperationException("Session host is not initialised.");
        if (_pendingMode is { } m)
        {
            // Fallback only (the mode provider could not set the mode directly): relay the switch as a note.
            input = $"[Note from the application: the user switched the agent mode to '{m.ToString().ToLowerInvariant()}' with /mode. " +
                    $"Call mode_set to switch to '{m.ToString().ToLowerInvariant()}' before continuing.]\n\n{input}";
            _pendingMode = null;
        }
        _hasTurns = true;
        return Runner.RunTurnAsync(_session, input, ct);
    }

    // ---- ISessionStateSink ----
    public void TodosChanged(IReadOnlyList<TodoItem> todos) => _todos = todos;
    public void ModeChanged(AgentMode mode) { _mode = mode; _pendingMode = null; }

    // ---- ISessionControl ----
    public async Task SetModeAsync(AgentMode mode, CancellationToken ct)
    {
        if (mode == _mode) return;
        // Preferred: set the mode on the session directly (immediate, no model involved).
        if (_session is not null && await Runner.SetModeAsync(_session, mode.ToString().ToLowerInvariant(), ct).ConfigureAwait(false))
            _pendingMode = null;
        else
            _pendingMode = mode; // fallback: relay a note to the model on the next turn
        _mode = mode;
    }

    public async Task<ModelChangeResult> SetModelAsync(string model, CancellationToken ct)
    {
        if (string.Equals(model, Model, StringComparison.Ordinal)) return new ModelChangeResult(true);
        string? warning = null;
        if (_hasTurns)
        {
            warning = "The current session was created with another model and cannot be continued with the new one (FR-S2). " +
                      "A new session will be started; the old one stays saved (see /resume).";
            if (!await ConfirmAsync("Switch model and start a new session?", ct).ConfigureAwait(false))
                return new ModelChangeResult(false, "Model change cancelled.");
        }

        var previous = Model;
        await settings.SaveSettingAsync("Model", model, ct).ConfigureAwait(false);
        var effective = await settings.LoadAsync(ct).ConfigureAwait(false);
        if (!string.Equals(effective.Model, model, StringComparison.Ordinal))
        {
            await settings.SaveSettingAsync("Model", previous, ct).ConfigureAwait(false);
            return new ModelChangeResult(false, "The model is pinned by an environment variable (ASS_Ass__Model); change or unset it.");
        }
        var runtime = await factory.CreateAsync(ct).ConfigureAwait(false);
        if (runtime.IsFailure)
        {
            await settings.SaveSettingAsync("Model", previous, ct).ConfigureAwait(false);
            return new ModelChangeResult(false, $"Cannot use model '{model}': {runtime.Error!.Message}");
        }
        _runner = runtime.Value.Runner;
        Model = model;
        await StartNewSessionAsync(ct).ConfigureAwait(false);
        return new ModelChangeResult(true, warning);
    }

    public async Task ClearAsync(CancellationToken ct) => await StartNewSessionAsync(ct).ConfigureAwait(false);

    public Task<string> CompactAsync(CancellationToken ct) => Task.FromResult(features.EnableCompaction
        ? "Compaction runs automatically when the context window fills up; manual compaction is not supported by the harness."
        : "Compaction is disabled in this build (it loses history with the current harness version), so there is nothing to compact.");

    public async Task<bool> ResumeAsync(string sessionId, CancellationToken ct)
    {
        var outcome = await Runner.ResumeSessionAsync(sessionId, ct).ConfigureAwait(false);
        switch (outcome)
        {
            case SessionOpened opened:
                _session = opened.Handle;
                usage?.Reset();
                journal?.Reset();   // what happened in the restored session is unknown
                _todos = [];
                _hasTurns = true;
                _pendingMode = null;
                return true;
            case SessionNotFound:
                return false;
            case SessionIncompatible inc:
                Say($"Session {sessionId} was created with {inc.Stored.Provider}/{inc.Stored.Model} and a different agent configuration; it cannot be resumed with {inc.CurrentProvider}/{inc.CurrentModel}.", theme.Warning);
                if (await ConfirmAsync("Start a new session instead?", ct).ConfigureAwait(false))
                {
                    await StartNewSessionAsync(ct).ConfigureAwait(false);
                    Say("Started a new session.", theme.Dim);
                }
                return false;
            case SessionCorrupt corrupt:
                Say($"Session {sessionId} is unreadable ({corrupt.Reason}).", theme.Error);
                return false;
            default:
                return false;
        }
    }

    // ---- ISessionCatalog ----
    public async Task<IReadOnlyList<SessionSummary>> ListAsync(CancellationToken ct)
    {
        var metas = await store.ListAsync(ct).ConfigureAwait(false);
        return metas.Select(m => new SessionSummary(m.Id, string.IsNullOrWhiteSpace(m.Title) ? m.Id : m.Title!, m.UpdatedAt)).ToList();
    }

    private async Task<bool> ConfirmAsync(string question, CancellationToken ct)
    {
        if (!console.Profile.Capabilities.Interactive) return false;
        using var _ = await gate.EnterAsync(ct).ConfigureAwait(false);
        return await console.ConfirmAsync(question, defaultValue: true, ct).ConfigureAwait(false);
    }

    private void Say(string text, Style style)
    {
        console.Write(new Text(text, style));
        console.WriteLine();
    }
}
