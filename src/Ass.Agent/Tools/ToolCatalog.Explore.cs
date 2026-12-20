using System.ComponentModel;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Explore group: the read-only investigation sub-agent.</summary>
internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> ExploreTools() =>
    [
        Fn(ToolNames.Explore, "Delegates a broad read-only investigation to a separate short-lived agent (fresh context, only read/search/navigation tools) and returns a concise answer (<= ~1500 chars) with file:line references, so your own context stays small. Use it for questions spanning many files ('where is X handled?', 'how does feature Y work?'); read files yourself when you need exact text. Never changes anything.", Explore),
    ];

    private async Task<string> Explore([Description("The question to investigate. Be specific about what you want to know.")] string question,
        [Description("Optional comma-separated paths or globs to start from.")] string? paths = null, CancellationToken ct = default) =>
        explore is null ? "ERROR [explore.failed]: explore is not available in this host." : await explore.RunAsync(question, Blank(paths), ct).ConfigureAwait(false);
}
