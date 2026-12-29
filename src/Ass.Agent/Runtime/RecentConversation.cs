using Microsoft.Extensions.AI;

namespace Ass.Agent.Runtime;

/// <summary>One request of the user and the agent's last text for it; null when the turn ended without any.</summary>
public sealed record ConversationExchange(string Request, string? Answer);

/// <summary>Finds what the user would recognise as the conversation in a stored history: tool traffic and injected messages are left out.</summary>
internal static class RecentConversation
{
    /// <summary>
    /// How messages start that the harness adds to the history in the user's role (the todo list and mode changes made with /mode). They are
    /// told apart by their text: a session continued with another model no longer has the marks of their origin.
    /// </summary>
    private static readonly string[] HarnessMessages = ["### Current todo list", "[Mode changed:"];

    public static IReadOnlyList<ConversationExchange> Extract(IEnumerable<ChatMessage> messages, int count)
    {
        var exchanges = new List<ConversationExchange>();
        foreach (var m in messages)
        {
            if (string.IsNullOrWhiteSpace(m.Text)) continue;
            if (m.Role == ChatRole.User && Typed(m.Text) is { } request) exchanges.Add(new ConversationExchange(request, null));
            // The texts between tool calls are progress notes; the last one is the answer.
            else if (m.Role == ChatRole.Assistant && exchanges.Count > 0) exchanges[^1] = exchanges[^1] with { Answer = m.Text.Trim() };
        }
        return exchanges.TakeLast(count).ToList();
    }

    /// <summary>The user's own words of a message in the user's role; null when the application or the harness wrote all of it.</summary>
    private static string? Typed(string text)
    {
        if (text.StartsWith(LessonRecall.Header, StringComparison.Ordinal) || HarnessMessages.Any(p => text.StartsWith(p, StringComparison.Ordinal))) return null;
        var typed = AgentRunner.WithoutNote(text).Trim();
        return typed.Length == 0 || typed.StartsWith(AgentRunner.NotePrefix, StringComparison.Ordinal) ? null : typed;
    }
}
