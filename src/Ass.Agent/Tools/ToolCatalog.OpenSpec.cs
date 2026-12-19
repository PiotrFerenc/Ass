using System.ComponentModel;
using System.Text;
using Ass.Application.Features.OpenSpec;
using Ass.Application.Models;
using Mediator;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>OpenSpec group: openspec_list, openspec_validate, openspec_archive over the workspace's openspec/ directory.</summary>
internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> OpenSpecTools() =>
    [
        Fn(ToolNames.OpenSpecList, "Lists the OpenSpec specs (capabilities with their requirement count) and the active changes (task progress, proposal present, capabilities touched) of the workspace's openspec/ directory. Read-only. Call it first when working spec-driven.", OpenSpecList),
        Fn(ToolNames.OpenSpecValidate, "Validates an active OpenSpec change (or all active changes when change_id is omitted): proposal.md exists, every spec delta has ADDED/MODIFIED/REMOVED/RENAMED requirements, each added or modified requirement uses SHALL/MUST and has at least one '#### Scenario:', and the deltas apply cleanly to the current specs (dry run, nothing is written). Returns the issues with file paths. Read-only.", OpenSpecValidate),
        Fn(ToolNames.OpenSpecArchive, "Archives a finished OpenSpec change: validates it, merges its spec deltas into openspec/specs/<capability>/spec.md and moves the change to openspec/changes/archive/<date>-<id>. Nothing is changed if validation fails. Refuses while tasks.md has open tasks unless allow_open_tasks is true. Requires user approval.", OpenSpecArchive),
    ];

    private async Task<string> OpenSpecList(CancellationToken ct = default) =>
        Render(await mediator.Send(new ListOpenSpecQuery(), ct), OpenSpecToolOutput.Overview);

    private async Task<string> OpenSpecValidate([Description("Change id (kebab-case folder name under openspec/changes). Omit to validate all active changes.")] string? change_id = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new ValidateOpenSpecQuery(Blank(change_id)), ct), OpenSpecToolOutput.Validation);

    private async Task<string> OpenSpecArchive([Description("Change id (kebab-case folder name under openspec/changes).")] string change_id,
        [Description("Archive even though tasks.md still has open tasks. Only with the user's agreement. Default false.")] bool allow_open_tasks = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new ArchiveOpenSpecChangeCommand(change_id, allow_open_tasks), ct), OpenSpecToolOutput.Archived);
}

internal static class OpenSpecToolOutput
{
    public static string Overview(OpenSpecOverview o)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Specs ({o.Specs.Count}):");
        foreach (var s in o.Specs) sb.AppendLine($"  {s.Capability}: {s.Requirements} requirement(s)");
        if (o.Specs.Count == 0) sb.AppendLine("  (none)");
        sb.AppendLine($"Active changes ({o.Changes.Count}):");
        foreach (var c in o.Changes)
            sb.AppendLine($"  {c.Id}: tasks {c.TasksDone}/{c.TasksTotal}{(c.HasProposal ? "" : ", NO proposal.md")}, specs: {(c.Capabilities.Count == 0 ? "(no deltas)" : string.Join(", ", c.Capabilities))}");
        if (o.Changes.Count == 0) sb.AppendLine("  (none)");
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    public static string Validation(IReadOnlyList<OpenSpecValidation> results)
    {
        if (results.Count == 0) return "There are no active changes.";
        var sb = new StringBuilder();
        foreach (var r in results)
        {
            sb.AppendLine(r.Valid ? $"{r.ChangeId}: valid" : $"{r.ChangeId}: {r.Issues.Count} issue(s)");
            foreach (var i in r.Issues) sb.AppendLine($"  {i.Path}: {i.Message}");
        }
        return ToolOutput.Bound(sb.ToString().TrimEnd());
    }

    public static string Archived(OpenSpecArchiveResult a) =>
        $"Archived to {a.ArchivedTo}. Requirements: {a.Added} added, {a.Modified} modified, {a.Removed} removed, {a.Renamed} renamed. Updated specs: {string.Join(", ", a.UpdatedSpecs)}";
}
