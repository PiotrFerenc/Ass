using System.Text.Json.Serialization;

namespace Ass.Agent.Tools;

/// <summary>One entry of delegate_edits; the names are those of the delegate parameters.</summary>
internal sealed record EditTaskItem(
    [property: JsonPropertyName("task")] string Task,
    [property: JsonPropertyName("context")] string? Context = null,
    [property: JsonPropertyName("instructions")] string? Instructions = null,
    [property: JsonPropertyName("effort")] string? Effort = null,
    [property: JsonPropertyName("continue_change")] string? ContinueChange = null)
{
    public static IReadOnlyList<SubAgentTask> ToTasks(IEnumerable<EditTaskItem?>? items) =>
        (items ?? []).Select(t => new SubAgentTask(t?.Task ?? "", Blank(t?.Context), Instructions: Blank(t?.Instructions), Effort: Blank(t?.Effort), ContinueChange: Blank(t?.ContinueChange)?.Trim())).ToList();

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;
}
