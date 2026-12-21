using System.ComponentModel;
using Ass.Application.Features.Plan;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> PlanVerifyTools() =>
    [
        Fn(ToolNames.PlanVerify, "Deterministically verifies the references of a plan against the workspace (read-only, no approval). files: workspace-relative paths that must exist, or 'new:path' for a file the plan will create; symbols: qualified names or Type.Member; projects: .csproj paths. Returns OK, MISSING (with the closest match) or REJECTED (outside the workspace) per reference and a 'Verified: n/N references' line.", PlanVerify),
    ];

    private async Task<string> PlanVerify([Description("File paths; prefix with 'new:' for files the plan creates.")] string[]? files = null,
        [Description("Qualified symbol names or Type.Member.")] string[]? symbols = null,
        [Description("Project (.csproj) paths.")] string[]? projects = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new PlanVerifyQuery(files, symbols, projects), ct), ToolOutput.PlanVerification);
}
