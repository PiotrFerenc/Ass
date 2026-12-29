using System.Text.Json.Serialization;

namespace Ass.Agent.Tools;

/// <summary>One entry of delegate_tasks; the names are those of the delegate parameters.</summary>
internal sealed record DelegateItem(
    [property: JsonPropertyName("task")] string Task,
    [property: JsonPropertyName("context")] string? Context = null,
    [property: JsonPropertyName("profile")] string? Profile = null,
    [property: JsonPropertyName("expected_output")] string? ExpectedOutput = null);
