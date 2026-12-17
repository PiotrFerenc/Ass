using System.ComponentModel;
using Ass.Application.Features.Code;
using Mediator;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> NavigationTools() =>
    [
        Fn(ToolNames.FindImplementations, "Finds the implementations of an interface or abstract/virtual member (and the overrides of a virtual/abstract member), or the implementing/derived types of an interface or class, using Roslyn. Symbol is given as path+line+column or a fully qualified name. Results are capped. " + Pos, FindImplementations),
        Fn(ToolNames.GetCallHierarchy, "Shows the callers of a method or property (who calls it) to the given depth (default 1, max 3) and optionally its callees (what it calls). Symbol is given as path+line+column or a fully qualified name. Output is capped; callees are limited to source code. " + Pos, GetCallHierarchy),
        Fn(ToolNames.GetSymbolInfo, "Returns the details of a symbol: kind, signature, accessibility, modifiers, attributes, XML doc summary, containing type, namespace and assembly. Symbol is given as path+line+column or a fully qualified name. " + Pos, GetSymbolInfo),
        Fn(ToolNames.GetTypeMembers, "Lists the public and protected members of a type with signatures, also for types from referenced assemblies/NuGet packages (use the metadata name, e.g. 'System.Text.StringBuilder' or 'System.Collections.Generic.List`1'). Optionally includes inherited members (not from object) and non-public members. Output is capped.", GetTypeMembers),
    ];

    private async Task<string> FindImplementations([Description("File path (with line and column).")] string? path = null, [Description("1-based line.")] int? line = null,
        [Description("1-based column.")] int? column = null, [Description("Fully qualified name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new FindImplementationsQuery(Sym(path, line, column, qualified_name)), ct), ToolOutput.Implementations);

    private async Task<string> GetCallHierarchy([Description("File path (with line and column).")] string? path = null, [Description("1-based line.")] int? line = null,
        [Description("1-based column.")] int? column = null, [Description("Fully qualified name, alternative to path/line/column.")] string? qualified_name = null,
        [Description("How many call levels to follow (default 1, max 3).")] int? depth = null,
        [Description("Also list the methods this method calls.")] bool include_callees = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetCallHierarchyQuery(Sym(path, line, column, qualified_name), depth, include_callees), ct), ToolOutput.CallHierarchy);

    private async Task<string> GetSymbolInfo([Description("File path (with line and column).")] string? path = null, [Description("1-based line.")] int? line = null,
        [Description("1-based column.")] int? column = null, [Description("Fully qualified name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetSymbolInfoQuery(Sym(path, line, column, qualified_name)), ct), ToolOutput.SymbolDetails);

    private async Task<string> GetTypeMembers([Description("Fully qualified (metadata) type name, e.g. 'MyApp.Orders.OrderService'.")] string qualified_name,
        [Description("Include members inherited from base types.")] bool include_inherited = false,
        [Description("Include private/internal members.")] bool include_non_public = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetTypeMembersQuery(qualified_name, include_inherited, include_non_public), ct), ToolOutput.TypeMembers);
}
