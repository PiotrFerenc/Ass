using System.ComponentModel;
using Ass.Application.Features.Plan;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> PlanVerifyTools() =>
    [
        Fn(ToolNames.PlanVerify, "Deterministically checks that the files, symbols and projects a plan refers to exist in the workspace (read-only, no approval). Returns OK, MISSING (with the closest match) or REJECTED (outside the workspace) per reference and a 'Verified: n/N references' line.", PlanVerify),
    ];

    private async Task<string> PlanVerify([Description("Workspace-relative paths that must exist; 'new:path' for a file the plan will create.")] string[]? files = null,
        [Description("Qualified symbol names or Type.Member.")] string[]? symbols = null,
        [Description("Project (.csproj) paths.")] string[]? projects = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new PlanVerifyQuery(files, symbols, projects), ct), ToolOutput.PlanVerification);
}
