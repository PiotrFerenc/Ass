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
    public string Id { get; }
    public string? Title { get; internal set; }
    internal AgentSession Session { get; }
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
    /// <summary>Runs one user turn including the approval loop; the session is persisted at the end.</summary>
    IAsyncEnumerable<AgentEvent> RunTurnAsync(AgentSessionHandle session, string input, CancellationToken ct);
    /// <summary>
    /// Sets the harness mode ("plan" / "execute") on the session directly, without involving the model.
    /// Returns false when the harness mode provider is unavailable or rejects the mode (caller falls back to a note to the model).
    /// </summary>
    Task<bool> SetModeAsync(AgentSessionHandle session, string mode, CancellationToken ct);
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
    Tools.IPlanModeGuard? planGuard = null) : IAgentRunner
{
    // Read-only skill tools of the harness: the skill set was already trusted (FR-H2b), so asking per call is noise.
    // run_skill_script is deliberately NOT here: it executes code and keeps requiring approval (FR-H2c).
    private static readonly HashSet<string> AutoApprovedSkillTools = new(StringComparer.Ordinal) { "load_skill", "read_skill_resource" };
    private static readonly HashSet<string> TodoTools = new(StringComparer.Ordinal) { "todos_add", "todos_complete", "todos_remove" };
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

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
        var channel = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        _ = PumpAsync(session, input, channel.Writer, ct);
        return channel.Reader.ReadAllAsync(CancellationToken.None);
    }

    private async Task PumpAsync(AgentSessionHandle handle, string input, ChannelWriter<AgentEvent> writer, CancellationToken ct)
    {
        var cancelled = false;
        long? inTok = null, outTok = null;
        try
        {
            await hooks.BeginTurnAsync(ct).ConfigureAwait(false);
            if (handle.Title is null)
            {
                // A /mode switch prepends "[Note from the application: ...]\n\n"; the title must come from what the user typed.
                var typed = input.StartsWith("[Note from the application:", StringComparison.Ordinal) && input.IndexOf("]\n\n", StringComparison.Ordinal) is var end and >= 0
                    ? input[(end + 3)..] : input;
                handle.Title = typed.Length <= 60 ? typed : typed[..60];
            }
            var names = new Dictionary<string, string>();
            var messages = new List<ChatMessage> { new(ChatRole.User, input) };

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
                                await writer.WriteAsync(new ToolCallStarted(call.CallId, call.Name, call.Arguments as IReadOnlyDictionary<string, object?>
                                    ?? call.Arguments?.ToDictionary(k => k.Key, k => k.Value)), CancellationToken.None).ConfigureAwait(false);
                                break;
                            case FunctionResultContent res:
                                var name = names.GetValueOrDefault(res.CallId, "?");
                                await writer.WriteAsync(new ToolCallCompleted(res.CallId, name, res.Result?.ToString(), res.Exception is not null), CancellationToken.None).ConfigureAwait(false);
                                await EmitStateEventsAsync(name, handle, writer, ct).ConfigureAwait(false);
                                break;
                            case UsageContent u:
                                inTok = (inTok ?? 0) + (u.Details.InputTokenCount ?? 0);
                                outTok = (outTok ?? 0) + (u.Details.OutputTokenCount ?? 0);
                                break;
                        }
                    }
                }

                if (pending.Count == 0) break;

                var responses = new List<AIContent>();
                foreach (var req in pending)
                {
                    var (toolName, args) = Describe(req);
                    if (AutoApprovedSkillTools.Contains(toolName) || autoResolver?.ShouldSkipPrompt(toolName, args) == true)
                    {
                        // Per-call dynamic approval (e.g. allow-listed shell command): approve silently, no prompt event.
                        responses.Add(req.CreateResponse(true));
                        continue;
                    }
                    if (planGuard?.Reject(toolName, args) is { } blocked && await IsPlanModeAsync(handle, ct).ConfigureAwait(false))
                    {
                        // Plan mode is read-only: no prompt, the model is told why and what to do instead.
                        responses.Add(req.CreateResponse(false, blocked));
                        continue;
                    }
                    var diff = previews is null ? null : await previews.GetDiffAsync(toolName, args, ct).ConfigureAwait(false);
                    var request = new ToolApprovalRequest(req.RequestId, toolName, args, diff);
                    await writer.WriteAsync(new ApprovalRequested(request), CancellationToken.None).ConfigureAwait(false);
                    var decision = await approvals.DecideAsync(request, ct).ConfigureAwait(false);
                    await writer.WriteAsync(new ApprovalResolved(req.RequestId, toolName, decision), CancellationToken.None).ConfigureAwait(false);
                    responses.Add(decision switch
                    {
                        ApprovalDecision.Approve => req.CreateResponse(true),
                        ApprovalDecision.AlwaysApproveTool => req.CreateAlwaysApproveToolResponse(),
                        ApprovalDecision.AlwaysApproveToolWithArguments => req.CreateAlwaysApproveToolWithArgumentsResponse(),
                        _ => req.CreateResponse(false, "Rejected by the user."),
                    });
                }
                messages = [new ChatMessage(ChatRole.User, responses)];
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            await writer.WriteAsync(new TurnError(Error.Of("agent.turn_failed", ex.Message)), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            try { await PersistAsync(handle).ConfigureAwait(false); }
            catch (Exception ex) { await writer.WriteAsync(new TurnError(Error.Of("session.persist_failed", ex.Message)), CancellationToken.None).ConfigureAwait(false); }
            try { await hooks.EndTurnAsync(CancellationToken.None).ConfigureAwait(false); } catch { /* hook failure must not break the stream */ }
            await writer.WriteAsync(new TurnCompleted(cancelled, inTok, outTok), CancellationToken.None).ConfigureAwait(false);
            writer.TryComplete();
        }
    }

    private async Task<bool> IsPlanModeAsync(AgentSessionHandle handle, CancellationToken ct) =>
        agent.GetService<AgentModeProvider>() is { } modes &&
        string.Equals(await modes.GetModeAsync(handle.Session, ct).ConfigureAwait(false), "plan", StringComparison.OrdinalIgnoreCase);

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
