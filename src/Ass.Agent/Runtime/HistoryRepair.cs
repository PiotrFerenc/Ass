using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Runtime;

/// <summary>
/// Makes the history of an interrupted turn (Ctrl+C, network error, loop stop) valid again. The harness stores a model response at once, but the
/// results of its tool calls only with the next successful model call, so an interruption leaves calls without results, which endpoints reject.
/// The harness also keeps the approvals of that response and would replay them in the next turn: it would report an edit that was carried out as
/// "rejected" and run the calls that need no approval a second time.
/// </summary>
internal static class HistoryRepair
{
    internal const string UnknownOutcome =
        "[Interrupted by the application: the turn stopped before this call reported a result. It may or may not have taken effect; check the current state before repeating it.]";
    internal const string NotRun = "[Not run: the turn stopped before this call was carried out.]";

    /// <summary>State of the harness about approvals that belong to the interrupted response (keys of Microsoft.Agents.AI 1.29.0).</summary>
    private static readonly string[] PendingKeys = ["_pendingApprovalRequests", "_autoApprovedFunctionCalls"];
    private const string ApprovalStateKey = "toolApprovalState";
    /// <summary>Lists inside the approval state; its "rules" (the user's "always allow") stay.</summary>
    private static readonly string[] PendingApprovalLists = ["collectedApprovalResponses", "queuedApprovalRequests"];

    public static bool HasUnanswered(IEnumerable<ChatMessage> messages)
    {
        var open = new HashSet<string>(StringComparer.Ordinal);
        foreach (var content in messages.SelectMany(m => m.Contents))
        {
            if (content is FunctionCallContent call) open.Add(call.CallId);
            else if (content is FunctionResultContent result) open.Remove(result.CallId);
        }
        return open.Count > 0;
    }

    /// <summary>
    /// Adds a result for every call without one, right behind the message that made the call (and the results already there).
    /// <paramref name="outcome"/> gives the text for a call id. Returns how many were added.
    /// </summary>
    public static int Complete(List<ChatMessage> messages, Func<string, string> outcome)
    {
        var added = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            var open = messages[i].Contents.OfType<FunctionCallContent>().Select(c => c.CallId).Distinct(StringComparer.Ordinal).ToList();
            if (open.Count == 0) continue;
            // Only up to the next message that makes calls: some endpoints number the calls of every response from the start.
            var end = i + 1;
            for (var j = i + 1; j < messages.Count && !messages[j].Contents.Any(c => c is FunctionCallContent); j++)
            {
                foreach (var result in messages[j].Contents.OfType<FunctionResultContent>()) open.Remove(result.CallId);
                if (j == end && messages[j].Role == ChatRole.Tool) end++;
            }
            if (open.Count == 0) continue;
            messages.Insert(end, new ChatMessage(ChatRole.Tool, open.Select(id => (AIContent)new FunctionResultContent(id, outcome(id))).ToList()));
            added += open.Count;
        }
        return added;
    }

    /// <summary>The session without approvals that wait for an answer nobody will give any more; the same session when there are none.</summary>
    public static async Task<AgentSession> DropPendingApprovalsAsync(AIAgent agent, AgentSession session, CancellationToken ct)
    {
        var json = await agent.SerializeSessionAsync(session, null, ct).ConfigureAwait(false);
        if (JsonNode.Parse(json.GetRawText()) is not JsonObject root || root["stateBag"] is not JsonObject bag) return session;
        var changed = false;
        foreach (var key in PendingKeys) changed |= bag.Remove(key);
        if (bag[ApprovalStateKey] is JsonObject approvals)
        {
            foreach (var list in PendingApprovalLists)
                if (approvals[list] is JsonArray { Count: > 0 } waiting) { waiting.Clear(); changed = true; }
            if (approvals["surfacedApprovalRequests"] is JsonObject { Count: > 0 } surfaced) { surfaced.Clear(); changed = true; }
        }
        if (!changed) return session;
        using var doc = JsonDocument.Parse(root.ToJsonString());
        return await agent.DeserializeSessionAsync(doc.RootElement.Clone(), null, ct).ConfigureAwait(false);
    }
}
