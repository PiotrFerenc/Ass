using System.ComponentModel;
using Ass.Application.Features.Plan;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> PlanVerifyTools() =>
    [
        Fn(ToolNames.PlanVerify, "Deterministically verifies the references of a plan against the workspace (read-only, no approval, no LLM). Files: workspace-relative paths that must exist, or 'new:path' for a file the plan will create (its directory must exist). Symbols: qualified names or Type.Member that must resolve. Projects: .csproj paths. Each list holds at most 100 items. Returns 'OK' or 'MISSING' per reference with a suggestion (closest path / symbol), 'REJECTED' for paths outside the workspace, and a 'Verified: n/N references' summary line.", PlanVerify),
    ];

    private async Task<string> PlanVerify([Description("File paths; prefix with 'new:' for files the plan creates.")] string[]? files = null,
        [Description("Qualified symbol names or Type.Member.")] string[]? symbols = null,
        [Description("Project (.csproj) paths.")] string[]? projects = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new PlanVerifyQuery(files, symbols, projects), ct), ToolOutput.PlanVerification);
}
