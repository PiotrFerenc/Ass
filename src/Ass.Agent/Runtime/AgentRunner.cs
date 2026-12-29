using System.Text.Json;
using System.Threading.Channels;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Runtime;

public sealed class AgentSessionHandle
{
    internal AgentSessionHandle(string id, AgentSession session, string? title) { Id = id; Session = session; Title = title; }
    /// <summary>Lessons already shown to the agent in this live session (not persisted: after /resume they may be offered again).</summary>
    internal HashSet<string> GivenLessons { get; } = new(StringComparer.Ordinal);
    public string Id { get; }
    public string? Title { get; internal set; }
    /// <summary>Replaced when an interrupted turn is repaired (see <see cref="HistoryRepair"/>).</summary>
    internal AgentSession Session { get; set; }
}

public abstract record SessionOpenOutcome;
public sealed record SessionOpened(AgentSessionHandle Handle) : SessionOpenOutcome;
public sealed record SessionNotFound(string Id) : SessionOpenOutcome;
/// <summary>Stored session was created with a different provider/model/config; UI should offer a new session (FR-S2).</summary>
public sealed record SessionIncompatible(SessionMeta Stored, string CurrentProvider, string CurrentModel, string CurrentConfigHash, string Reason) : SessionOpenOutcome;
public sealed record SessionCorrupt(string Id, string Reason) : SessionOpenOutcome;

public interface IAgentRunner
{
    string ConfigHash { get; }
    Task<AgentSessionHandle> NewSessionAsync(CancellationToken ct);
    Task<SessionOpenOutcome> ResumeSessionAsync(string sessionId, CancellationToken ct);
    /// <summary>
    /// Continues the conversation of a stored session that <see cref="ResumeSessionAsync"/> calls incompatible: its messages are copied into a NEW
    /// session of the current model and configuration (plan mode, empty todo list, no standing approvals). The stored session is not changed.
    /// </summary>
    Task<SessionOpenOutcome> ImportSessionAsync(string sessionId, CancellationToken ct);
    /// <summary>Runs one user turn including the approval loop; the session is persisted at the end.</summary>
    IAsyncEnumerable<AgentEvent> RunTurnAsync(AgentSessionHandle session, string input, CancellationToken ct);
    /// <summary>
    /// Sets the harness mode ("plan" / "execute") on the session directly, without involving the model.
    /// Returns false when the harness mode provider is unavailable or rejects the mode (caller falls back to a note to the model).
    /// </summary>
    Task<bool> SetModeAsync(AgentSessionHandle session, string mode, CancellationToken ct);
    /// <summary>The session's conversation as bounded plain text for summarisation (compaction); null when the history cannot be read.</summary>
    string? GetTranscript(AgentSessionHandle session, int maxChars);
    /// <summary>The last requests of the user with the agent's answers, oldest first, without tool traffic and injected notes; empty when the history cannot be read.</summary>
    IReadOnlyList<ConversationExchange> GetRecentExchanges(AgentSessionHandle session, int count);
}

internal sealed class AgentRunner(
    AIAgent agent,
    string provider,
    string model,
    string configHash,
    ISessionStore store,
    IApprovalHandler approvals,
    IAgentTurnHooks hooks,
    IApprovalPreviewProvider? previews = null,
    TimeProvider? clock = null,
    Tools.IApprovalAutoResolver? autoResolver = null,
    Tools.IPlanModeGuard? planGuard = null,
    ILessonStore? lessons = null,
    HistoryPruningOptions? pruning = null,
    Tools.SubAgentUsage? subAgentUsage = null,
    Tools.SubAgentProgress? subAgentProgress = null,
    ContextGuard? contextGuard = null) : IAgentRunner
{
    // Read-only skill tools of the harness: the skill set was already trusted (FR-H2b), so asking per call is noise.
    // run_skill_script is deliberately NOT here: it executes code and keeps requiring approval (FR-H2c).
    private static readonly HashSet<string> AutoApprovedSkillTools = new(StringComparer.Ordinal) { "load_skill", "read_skill_resource" };
    private static readonly HashSet<string> TodoTools = new(StringComparer.Ordinal) { "todos_add", "todos_complete", "todos_remove" };
    // Tools that change the workspace (files, project files, packages) and the tools that verify the result.
    private static readonly HashSet<string> MutatingTools = new(StringComparer.Ordinal)
    {
        Tools.ToolNames.WriteFile, Tools.ToolNames.EditFile, Tools.ToolNames.EditFiles, Tools.ToolNames.CopyPath, Tools.ToolNames.MovePath, Tools.ToolNames.DeletePath,
        Tools.ToolNames.CopyPaths, Tools.ToolNames.MovePaths, Tools.ToolNames.DeletePaths,
        Tools.ToolNames.ApplyRefactoring, Tools.ToolNames.ApplySyntaxEdit,
        Tools.ToolNames.ApplyProjectEdit, Tools.ToolNames.ApplyFormatCode, Tools.ToolNames.NuGetAdd, Tools.ToolNames.ApplyDelegatedEdits,
    };
    private static readonly HashSet<string> VerifyingTools = new(StringComparer.Ordinal)
    {
        Tools.ToolNames.BuildProject, Tools.ToolNames.RunTests, Tools.ToolNames.RunAffectedTests,
    };
    internal const string VerificationReminder = "[Note from the application: You changed files but did not build. Run build_project (and the relevant tests) before finishing, or state explicitly why that is not possible.]";

    private static bool Succeeded(FunctionResultContent res, string? text) =>
        res.Exception is null && !(text ?? "").StartsWith("ERROR", StringComparison.Ordinal);

    private static bool VerificationPassed(FunctionResultContent res, string? resultText)
    {
        if (!Succeeded(res, resultText)) return false;
        var text = resultText ?? "";
        return text.StartsWith("Build succeeded", StringComparison.Ordinal) || text.StartsWith("All tests passed", StringComparison.Ordinal)
            || text.StartsWith("Tests succeeded", StringComparison.Ordinal);
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Same tool + identical arguments + failing/identical result this many times in a row aborts the turn (the "5 fix rounds" rule of the prompt, enforced).</summary>
    internal const int LoopThreshold = 4;
    /// <summary>
    /// Limit for a read-only query that keeps SUCCEEDING with the same answer (git_status on a clean tree, re-reading an unchanged file):
    /// that is legitimate a few times, so it only counts as a loop much later. Failing calls always use <see cref="LoopThreshold"/>.
    /// </summary>
    internal const int ReadOnlyLoopThreshold = 10;

    /// <summary>Catalog tools that only read state and need no approval; build/test runs are excluded (an identical failing build IS the loop to stop).</summary>
    private static readonly HashSet<string> ReadOnlyQueryTools = Tools.ToolNames.All
        .Where(n => !Tools.ToolNames.AlwaysApproval.Contains(n) && n != Tools.ToolNames.RunShell && !VerifyingTools.Contains(n) && !Tools.ToolNames.DelegateAll.Contains(n))
        .ToHashSet(StringComparer.Ordinal);

    internal static int LoopLimit(string toolName, bool failed) => !failed && ReadOnlyQueryTools.Contains(toolName) ? ReadOnlyLoopThreshold : LoopThreshold;
    private sealed class LoopDetectedException(string message) : Exception(message);

    public string ConfigHash => configHash;

    public async Task<AgentSessionHandle> NewSessionAsync(CancellationToken ct) =>
        new(Guid.NewGuid().ToString("N"), await agent.CreateSessionAsync(ct).ConfigureAwait(false), null);

    public async Task<SessionOpenOutcome> ResumeSessionAsync(string sessionId, CancellationToken ct)
    {
        var loaded = await store.LoadAsync(sessionId, ct).ConfigureAwait(false);
        if (loaded is null) return new SessionNotFound(sessionId);
        var (meta, serialized) = loaded.Value;
        if (!string.Equals(meta.Provider, provider, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(meta.Model, model, StringComparison.Ordinal) ||
            !string.Equals(meta.ConfigHash, configHash, StringComparison.Ordinal))
            return new SessionIncompatible(meta, provider, model, configHash, "Session was created with a different provider, model or agent configuration.");
        try
        {
            using var doc = JsonDocument.Parse(serialized);
            var session = await agent.DeserializeSessionAsync(doc.RootElement.Clone(), null, ct).ConfigureAwait(false);
            return new SessionOpened(new AgentSessionHandle(meta.Id, session, meta.Title));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return new SessionCorrupt(sessionId, ex.Message);
        }
    }

    public async Task<SessionOpenOutcome> ImportSessionAsync(string sessionId, CancellationToken ct)
    {
        var loaded = await store.LoadAsync(sessionId, ct).ConfigureAwait(false);
        if (loaded is null) return new SessionNotFound(sessionId);
        var (meta, serialized) = loaded.Value;
        try
        {
            using var doc = JsonDocument.Parse(serialized);
            var stored = await agent.DeserializeSessionAsync(doc.RootElement.Clone(), null, ct).ConfigureAwait(false);
            if (!stored.TryGetInMemoryChatHistory(out var messages) || messages is not { Count: > 0 })
                return new SessionCorrupt(sessionId, "it has no readable conversation");
            var history = new List<ChatMessage>();
            foreach (var message in messages)
            {
                // Text, calls and results mean the same to every model; anything else (reasoning, for example) can be bound to the model that wrote it.
                var contents = message.Contents.Where(c => c is TextContent or FunctionCallContent or FunctionResultContent).ToList();
                if (contents.Count > 0) history.Add(new ChatMessage(message.Role, contents));
            }
            HistoryRepair.Complete(history, _ => HistoryRepair.UnknownOutcome);
            var session = await agent.CreateSessionAsync(ct).ConfigureAwait(false);
            session.SetInMemoryChatHistory(history);
            return new SessionOpened(new AgentSessionHandle(Guid.NewGuid().ToString("N"), session, meta.Title));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return new SessionCorrupt(sessionId, ex.Message);
        }
    }

    public string? GetTranscript(AgentSessionHandle session, int maxChars) =>
        session.Session.TryGetInMemoryChatHistory(out var messages) && messages is { Count: > 0 } ? TranscriptRenderer.Render(messages, maxChars) : null;

    public IReadOnlyList<ConversationExchange> GetRecentExchanges(AgentSessionHandle session, int count) =>
        session.Session.TryGetInMemoryChatHistory(out var messages) && messages is { Count: > 0 } ? RecentConversation.Extract(messages, count) : [];

    public async Task<bool> SetModeAsync(AgentSessionHandle session, string mode, CancellationToken ct)
    {
        if (agent.GetService<AgentModeProvider>() is not { } modes) return false;
        try
        {
            // Notification stays on: the model is told about the user-made switch on its next invocation.
            await modes.SetModeAsync(session.Session, mode, false, ct).ConfigureAwait(false);
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    public IAsyncEnumerable<AgentEvent> RunTurnAsync(AgentSessionHandle session, string input, CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });   // sub-agents report progress from their tool call
        _ = PumpAsync(session, input, channel.Writer, ct);
        return channel.Reader.ReadAllAsync(CancellationToken.None);
    }

    private async Task PumpAsync(AgentSessionHandle handle, string input, ChannelWriter<AgentEvent> writer, CancellationToken ct)
    {
        var cancelled = false;
        long? inTok = null, outTok = null, lastInTok = null, cachedTok = null;
        var modelCalls = 0;
        IReadOnlyList<string>? usedLessons = null;
        using var progress = subAgentProgress?.Subscribe(a => writer.TryWrite(a));   // refused once the turn is complete
        if (contextGuard is not null) contextGuard.Trimmed = (results, characters) => writer.TryWrite(new HistoryPruned(results, characters));
        // What the turn learned about its tool calls: an interruption loses the results the model has not been sent yet (see HistoryRepair).
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        var undecided = false;
        var completed = false;
        try
        {
            await RepairAsync(handle, _ => HistoryRepair.UnknownOutcome, null).ConfigureAwait(false);   // a session saved by an interrupted turn of an older version
            await hooks.BeginTurnAsync(ct).ConfigureAwait(false);
            if (PruneHistory(handle) is { Results: > 0 } pruned)
                await writer.WriteAsync(new HistoryPruned(pruned.Results, pruned.Characters), CancellationToken.None).ConfigureAwait(false);
            if (handle.Title is null)
            {
                // A /mode switch prepends "[Note from the application: ...]\n\n"; the title must come from what the user typed.
                var typed = WithoutNote(input);
                handle.Title = typed.Length <= 60 ? typed : typed[..60];
            }
            var names = new Dictionary<string, string>();
            var callKeys = new Dictionary<string, string>();
            var modeBefore = new Dictionary<string, string?>();
            string? lastKey = null, lastResult = null;
            var repeats = 0;
            var unverified = new List<string>();
            var nudged = false;
            var rejected = new HashSet<string>(StringComparer.Ordinal);
            var messages = new List<ChatMessage>();
            if (lessons is not null && await IsPlanModeAsync(handle, ct).ConfigureAwait(false))
            {
                var (note, recalled) = await LessonRecall.RecallAsync(lessons, WithoutNote(input), handle.GivenLessons, ct).ConfigureAwait(false);
                if (note is not null)
                {
                    messages.Add(new ChatMessage(ChatRole.User, note));
                    var ids = recalled.Select(l => l.Id).ToList();
                    foreach (var id in ids) handle.GivenLessons.Add(id);
                    usedLessons = ids;   // usage counters are written after the turn: they must not delay the first model request
                    await writer.WriteAsync(new LessonsRecalled(recalled.Select(l => l.Title).ToList(), ids), CancellationToken.None).ConfigureAwait(false);
                }
            }
            messages.Add(new ChatMessage(ChatRole.User, input));

            while (true)
            {
                var pending = new List<ToolApprovalRequestContent>();
                await foreach (var update in agent.RunStreamingAsync(messages, handle.Session, null, ct).ConfigureAwait(false))
                {
                    foreach (var content in update.Contents)
                    {
                        switch (content)
                        {
                            case TextContent { Text.Length: > 0 } t:
                                await writer.WriteAsync(new TextDelta(t.Text), CancellationToken.None).ConfigureAwait(false);
                                break;
                            case ToolApprovalRequestContent req:
                                pending.Add(req);
                                break;
                            case FunctionCallContent call:
                                names[call.CallId] = call.Name;
                                callKeys[call.CallId] = CallKey(call);
                                if (call.Name == ModeSetTool) modeBefore[call.CallId] = await GetModeAsync(handle, ct).ConfigureAwait(false);
                                await writer.WriteAsync(new ToolCallStarted(call.CallId, call.Name, call.Arguments as IReadOnlyDictionary<string, object?>
                                    ?? call.Arguments?.ToDictionary(k => k.Key, k => k.Value)), CancellationToken.None).ConfigureAwait(false);
                                break;
                            case FunctionResultContent res:
                                var name = names.GetValueOrDefault(res.CallId, "?");
                                var resultText = res.Result?.ToString();
                                outcomes[res.CallId] = resultText ?? (res.Exception is { } failure ? $"ERROR: {failure.Message}" : "");
                                await writer.WriteAsync(new ToolCallCompleted(res.CallId, name, resultText, res.Exception is not null), CancellationToken.None).ConfigureAwait(false);
                                if (name == ModeSetTool)
                                    await GateModeSwitchAsync(res.CallId, modeBefore.GetValueOrDefault(res.CallId), handle, writer, ct).ConfigureAwait(false);
                                var succeeded = Succeeded(res, resultText);
                                if (MutatingTools.Contains(name) && succeeded && !rejected.Contains(res.CallId)) { if (!unverified.Contains(name)) unverified.Add(name); }
                                else if (VerifyingTools.Contains(name) && VerificationPassed(res, resultText)) unverified.Clear();
                                await EmitStateEventsAsync(name, handle, writer, ct).ConfigureAwait(false);
                                if (callKeys.Remove(res.CallId, out var key))
                                {
                                    var same = key == lastKey && (res.Exception is not null || resultText == lastResult);
                                    repeats = same ? repeats + 1 : 1;
                                    lastKey = key; lastResult = resultText;
                                    // A read-only query that keeps succeeding with the same answer is not a loop yet (see ReadOnlyLoopThreshold).
                                    if (repeats >= LoopLimit(name, !succeeded))
                                        throw new LoopDetectedException($"Stopped: '{name}' was called {repeats} times in a row with identical arguments and the same failing/identical result. " +
                                            "Change the approach or ask the user for guidance.");
                                }
                                break;
                            case UsageContent u:
                                inTok = (inTok ?? 0) + (u.Details.InputTokenCount ?? 0);
                                if (u.Details.InputTokenCount is > 0) lastInTok = u.Details.InputTokenCount; // last model call = current context size
                                outTok = (outTok ?? 0) + (u.Details.OutputTokenCount ?? 0);
                                cachedTok = (cachedTok ?? 0) + TokenUsage.CachedInput(u.Details);   // measurement only: tells whether the endpoint caches the prompt prefix
                                modelCalls++;
                                break;
                        }
                    }
                }

                if (pending.Count == 0)
                {
                    // Hard rule (execute mode only, at most once per turn): do not accept a final answer after unverified edits.
                    if (unverified.Count == 0 || nudged || !string.Equals(await GetModeAsync(handle, ct).ConfigureAwait(false), "execute", StringComparison.OrdinalIgnoreCase)) { completed = true; break; }
                    nudged = true;
                    await writer.WriteAsync(new VerificationRequested(unverified.ToList()), CancellationToken.None).ConfigureAwait(false);
                    messages = [new ChatMessage(ChatRole.User, VerificationReminder)];
                    continue;
                }

                undecided = true;   // nothing of this batch runs before all of it is decided and sent back
                var responses = new List<AIContent>();
                // The mode cannot change while the pending approvals of one model response are being resolved: read it once per batch.
                var plan = await IsPlanModeAsync(handle, ct).ConfigureAwait(false);
                foreach (var req in pending)
                {
                    var (toolName, args) = Describe(req);
                    // Plan mode is checked BEFORE the silent shell allow-list: user-added AllowedCommands may mutate the workspace,
                    // so in plan mode only the built-in read-only allow-list is auto-approved.
                    var skip = autoResolver is not null && (plan ? autoResolver.ShouldSkipPromptInPlanMode(toolName, args) : autoResolver.ShouldSkipPrompt(toolName, args));
                    if (AutoApprovedSkillTools.Contains(toolName) || skip)
                    {
                        // Per-call dynamic approval (e.g. allow-listed shell command): approve silently, no prompt event.
                        responses.Add(req.CreateResponse(true));
                        continue;
                    }
                    if (plan && planGuard?.Reject(toolName, args) is { } blocked)
                    {
                        // Plan mode is read-only: no prompt, the model is told why and what to do instead.
                        rejected.Add(req.ToolCall.CallId);
                        responses.Add(req.CreateResponse(false, blocked));
                        continue;
                    }
                    var diff = previews is null ? null : await previews.GetDiffAsync(toolName, args, ct).ConfigureAwait(false);
                    var request = new ToolApprovalRequest(req.RequestId, toolName, args, diff);
                    await writer.WriteAsync(new ApprovalRequested(request), CancellationToken.None).ConfigureAwait(false);
                    // Enforced here, where standing rules are created, not only in the prompt: no approval handler can make a destructive call permanent.
                    var answer = await approvals.AnswerAsync(request, ct).ConfigureAwait(false);
                    var decision = Tools.StandingApproval.Narrow(answer.Decision, toolName);
                    var comment = RejectionComment(answer);
                    await writer.WriteAsync(new ApprovalResolved(req.RequestId, toolName, decision, comment), CancellationToken.None).ConfigureAwait(false);
                    if (decision == ApprovalDecision.Reject) rejected.Add(req.ToolCall.CallId);
                    responses.Add(decision switch
                    {
                        ApprovalDecision.Approve => req.CreateResponse(true),
                        ApprovalDecision.AlwaysApproveTool => req.CreateAlwaysApproveToolResponse(),
                        ApprovalDecision.AlwaysApproveToolWithArguments => req.CreateAlwaysApproveToolWithArgumentsResponse(),
                        _ => req.CreateResponse(false, RejectionReason(comment)),
                    });
                }
                messages = [new ChatMessage(ChatRole.User, responses)];
                undecided = false;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (LoopDetectedException ex)
        {
            await writer.WriteAsync(new TurnError(Error.Of("agent.loop_detected", ex.Message)), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await writer.WriteAsync(new TurnError(Error.Of("agent.turn_failed", ex.Message)), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (contextGuard is not null) contextGuard.Trimmed = null;
            if (!completed)
            {
                var fallback = undecided ? HistoryRepair.NotRun : HistoryRepair.UnknownOutcome;
                await RepairAsync(handle, id => outcomes.GetValueOrDefault(id) ?? fallback, input).ConfigureAwait(false);
            }
            try { await PersistAsync(handle).ConfigureAwait(false); }
            catch (Exception ex) { await writer.WriteAsync(new TurnError(Error.Of("session.persist_failed", ex.Message)), CancellationToken.None).ConfigureAwait(false); }
            try { await hooks.EndTurnAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* hook failure must not break the stream */ }
            if (usedLessons is not null && lessons is not null)
            {
                try { await lessons.MarkUsedAsync(usedLessons, CancellationToken.None).ConfigureAwait(false); } catch { /* usage stats are best effort */ }
            }
            // Sub-agent calls (delegate) are not part of the main agent's response stream: add what they spent so that totals, cost and the
            // budget see it. lastInTok is deliberately left alone: the context fill is about the main conversation only.
            // Take() closes the turn in the accumulator: a sub-agent call that is still in flight now (the turn was cancelled under it)
            // reports as late usage to the session totals, never as work of the next turn.
            long? subTok = null;
            if (subAgentUsage?.Take() is { Calls: > 0 } sub)
            {
                inTok = (inTok ?? 0) + sub.InputTokens;
                outTok = (outTok ?? 0) + sub.OutputTokens;
                subTok = sub.InputTokens + sub.OutputTokens;
                cachedTok = (cachedTok ?? 0) + sub.CachedInputTokens;
                modelCalls += sub.Calls;
            }
            await writer.WriteAsync(new TurnCompleted(cancelled, inTok, outTok, lastInTok, subTok, cachedTok, modelCalls), CancellationToken.None).ConfigureAwait(false);
            writer.TryComplete();
        }
    }

    /// <summary>
    /// Before the turn's first model request: replaces superseded and old tool results of earlier turns by markers (see <see cref="HistoryPruner"/>).
    /// Only between turns, never while a response is in flight; a failure leaves the history as it was and never breaks the turn.
    /// </summary>
    private HistoryPruneResult PruneHistory(AgentSessionHandle handle)
    {
        var options = pruning ?? HistoryPruningOptions.Default;
        if (!options.Enabled) return HistoryPruneResult.Nothing;
        try
        {
            if (!handle.Session.TryGetInMemoryChatHistory(out var history) || history is not { Count: > 0 }) return HistoryPruneResult.Nothing;
            var result = HistoryPruner.Prune(history, options);
            if (result.Results > 0) handle.Session.SetInMemoryChatHistory(history);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return HistoryPruneResult.Nothing;
        }
    }

    /// <summary>
    /// After an interrupted turn: gives every tool call a result, drops approvals nobody will answer and keeps the user's request even when the
    /// turn failed before the first response was stored. A failure leaves the session as it was; the next turn tries again.
    /// </summary>
    private async Task RepairAsync(AgentSessionHandle handle, Func<string, string> outcome, string? request)
    {
        try
        {
            var stored = handle.Session.TryGetInMemoryChatHistory(out var history) && history is not null ? history : [];
            var unanswered = HistoryRepair.HasUnanswered(stored);
            var missing = request is not null && !stored.Any(m => m.Role == ChatRole.User && string.Equals(m.Text, request, StringComparison.Ordinal));
            if (!unanswered && !missing) return;
            var messages = stored.ToList();
            if (unanswered)
            {
                HistoryRepair.Complete(messages, outcome);
                handle.Session = await HistoryRepair.DropPendingApprovalsAsync(agent, handle.Session, CancellationToken.None).ConfigureAwait(false);
            }
            if (missing) messages.Add(new ChatMessage(ChatRole.User, request));
            handle.Session.SetInMemoryChatHistory(messages);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException or ArgumentException) { }
    }

    /// <summary>How every note starts that the application puts before, or sends instead of, the user's own text.</summary>
    internal const string NotePrefix = "[Note from the application:";

    /// <summary>What the user typed: a /mode switch prepends "[Note from the application: ...]\n\n" that is not part of the request.</summary>
    internal static string WithoutNote(string input)
    {
        // A compaction summary note (SessionHost) is followed by a marker line; strip it first, then a /mode switch note.
        var source = input;
        if (source.StartsWith(NotePrefix, StringComparison.Ordinal) && source.IndexOf(CompactionNote.End, StringComparison.Ordinal) is var cEnd and >= 0)
            source = source[(cEnd + CompactionNote.End.Length)..];
        return source.StartsWith(NotePrefix, StringComparison.Ordinal) && source.IndexOf("]\n\n", StringComparison.Ordinal) is var end and >= 0
            ? source[(end + 3)..] : source;
    }

    private const string ModeSetTool = "mode_set";

    private async Task<bool> IsPlanModeAsync(AgentSessionHandle handle, CancellationToken ct) =>
        string.Equals(await GetModeAsync(handle, ct).ConfigureAwait(false), "plan", StringComparison.OrdinalIgnoreCase);

    private async Task<string?> GetModeAsync(AgentSessionHandle handle, CancellationToken ct) =>
        agent.GetService<AgentModeProvider>() is { } modes ? await modes.GetModeAsync(handle.Session, ct).ConfigureAwait(false) : null;

    /// <summary>Identity of a call for loop detection: tool name plus a hash of the arguments (never the arguments themselves: write_file carries whole files).</summary>
    internal static string CallKey(FunctionCallContent call)
    {
        if (call.Arguments is null or { Count: 0 }) return call.Name + "\n";
        try
        {
            var args = JsonSerializer.SerializeToUtf8Bytes(call.Arguments.OrderBy(k => k.Key, StringComparer.Ordinal).ToDictionary(k => k.Key, k => k.Value));
            return call.Name + "\n" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(args));
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException) { return call.Name + "\n" + call.Arguments.Count; }
    }

    /// <summary>
    /// The harness' own mode_set tool is injected per invocation and cannot be wrapped in an approval-required function, so the switch is
    /// gated here: a model-initiated change away from plan mode must be confirmed by the user, otherwise it is reverted (the model gets the
    /// harness' mode-change notification). The user's /mode command goes through SetModeAsync and is never gated.
    /// </summary>
    private async Task GateModeSwitchAsync(string callId, string? before, AgentSessionHandle handle, ChannelWriter<AgentEvent> writer, CancellationToken ct)
    {
        if (before is null || agent.GetService<AgentModeProvider>() is not { } modes) return;
        var after = await modes.GetModeAsync(handle.Session, ct).ConfigureAwait(false);
        if (string.Equals(before, after, StringComparison.OrdinalIgnoreCase) || string.Equals(after, "plan", StringComparison.OrdinalIgnoreCase)) return;
        var request = new ToolApprovalRequest(callId, ModeSetTool, new Dictionary<string, object?> { ["mode"] = after }, $"Switch the agent from '{before}' to '{after}' mode (allows changing files and running commands).");
        await writer.WriteAsync(new ApprovalRequested(request), CancellationToken.None).ConfigureAwait(false);
        var answer = await approvals.AnswerAsync(request, ct).ConfigureAwait(false);
        var comment = RejectionComment(answer);
        await writer.WriteAsync(new ApprovalResolved(callId, ModeSetTool, answer.Decision, comment), CancellationToken.None).ConfigureAwait(false);
        if (answer.Decision != ApprovalDecision.Reject) return;
        await modes.SetModeAsync(handle.Session, before, false, ct).ConfigureAwait(false);
        // The call has already returned its result, so the comment cannot be its rejection reason: it follows as a message before the next model call.
        if (comment is not null && agent.GetService<MessageInjectingChatClient>() is { } inject)
            await inject.EnqueueMessagesAsync(handle.Session, [new ChatMessage(ChatRole.User, $"The switch to '{after}' mode: {RejectionReason(comment)}")], ct).ConfigureAwait(false);
    }

    private static string? RejectionComment(ApprovalAnswer answer) =>
        answer.Decision == ApprovalDecision.Reject && !string.IsNullOrWhiteSpace(answer.Comment) ? answer.Comment.Trim() : null;

    /// <summary>The rejected call's result. It starts the same with and without a comment: the evals recognise a rejection by it.</summary>
    internal static string RejectionReason(string? comment) =>
        comment is null ? "Rejected by the user." : $"Rejected by the user. The user wrote what to do instead: {comment}";

    private async Task EmitStateEventsAsync(string toolName, AgentSessionHandle handle, ChannelWriter<AgentEvent> writer, CancellationToken ct)
    {
        if (TodoTools.Contains(toolName) && agent.GetService<TodoProvider>() is { } todos)
        {
            var items = await todos.GetAllTodosAsync(handle.Session, ct).ConfigureAwait(false);
            await writer.WriteAsync(new TodoUpdated(items.Select(i => new TodoItemInfo(i.Id, i.Title, i.IsComplete)).ToList()), CancellationToken.None).ConfigureAwait(false);
        }
        else if (toolName == "mode_set" && agent.GetService<AgentModeProvider>() is { } modes)
        {
            await writer.WriteAsync(new ModeChanged(await modes.GetModeAsync(handle.Session, ct).ConfigureAwait(false)), CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static (string Name, IReadOnlyDictionary<string, object?>? Args) Describe(ToolApprovalRequestContent req)
    {
        var call = req.ToolCall as FunctionCallContent;
        return (call?.Name ?? req.ToolCall.GetType().Name, call?.Arguments is null ? null : call.Arguments.ToDictionary(k => k.Key, k => k.Value));
    }

    private async Task PersistAsync(AgentSessionHandle handle)
    {
        var json = await agent.SerializeSessionAsync(handle.Session, null, CancellationToken.None).ConfigureAwait(false);
        var meta = new SessionMeta(handle.Id, _clock.GetUtcNow(), provider, model, configHash, handle.Title);
        await store.SaveAsync(meta, json.GetRawText(), CancellationToken.None).ConfigureAwait(false);
    }
}
