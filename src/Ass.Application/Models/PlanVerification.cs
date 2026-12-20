namespace Ass.Application.Models;

public enum PlanRefStatus { Ok, Missing, Rejected }

/// <summary>Outcome of checking one reference named by a plan. Kind = file | new file | symbol | project.</summary>
public sealed record PlanRefCheck(string Kind, string Reference, PlanRefStatus Status, string? Note, string? Suggestion);

public sealed record PlanVerification(IReadOnlyList<PlanRefCheck> Items)
{
    public int OkCount => Items.Count(i => i.Status == PlanRefStatus.Ok);
}
