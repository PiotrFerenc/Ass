using System.ComponentModel;
using Ass.Application.Features.Code;
using Mediator;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

/// <summary>Code search group: search_code, which finds C# code by what it is about when the exact name is not known.</summary>
internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> SearchTools() =>
    [
        Fn(ToolNames.SearchCode, "Finds C# code by concept when the exact name is unknown: ranks types and members by names, comments, strings and bodies. Returns the source of the top 3 and path:lines of the rest.", SearchCode),
    ];

    private async Task<string> SearchCode([Description("Words, identifiers or synonyms, e.g. 'retry backoff, resilience'.")] string query,
        [Description("Workspace-relative directory, file or .csproj.")] string? path = null,
        [Description("type, class, interface, struct, record, enum, delegate, method, constructor, property, field or event.")] string? kind = null,
        [Description("1..50, default 15.")] int max_results = SearchCodeQuery.DefaultMaxResults, CancellationToken ct = default) =>
        Render(await mediator.Send(new SearchCodeQuery(query, Blank(path), Blank(kind)?.Trim(), max_results), ct), ToolOutput.CodeSearch);
}
