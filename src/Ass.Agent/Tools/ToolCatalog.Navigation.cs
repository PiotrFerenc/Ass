using System.ComponentModel;
using Ass.Application.Features.Code;
using Mediator;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> NavigationTools() =>
    [
        Fn(ToolNames.FindImplementations, "Finds the implementations of an interface or abstract/virtual member (and overrides), or the implementing/derived types of an interface or class (path+line+column or qualified_name). Results are capped.", FindImplementations),
        Fn(ToolNames.GetCallHierarchy, "Shows the callers of a method or property to the given depth (default 1, max 3) and optionally its callees (source code only). Symbol: path+line+column or qualified_name. Output is capped.", GetCallHierarchy),
        Fn(ToolNames.GetSymbolInfo, "Returns the details of a symbol (path+line+column or qualified_name): kind, signature, accessibility, modifiers, attributes, XML doc summary, containing type, namespace and assembly.", GetSymbolInfo),
        Fn(ToolNames.GetTypeMembers, "Lists the public and protected members of a type with signatures, also for types from referenced assemblies/NuGet packages (use the metadata name, e.g. 'System.Collections.Generic.List`1'). Optionally includes inherited and non-public members. Output is capped.", GetTypeMembers),
    ];

    private async Task<string> FindImplementations([Description(SymPath)] string? path = null, [Description(SymLine)] int? line = null,
        [Description(SymColumn)] int? column = null, [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new FindImplementationsQuery(Sym(path, line, column, qualified_name)), ct), ToolOutput.Implementations);

    private async Task<string> GetCallHierarchy([Description(SymPath)] string? path = null, [Description(SymLine)] int? line = null,
        [Description(SymColumn)] int? column = null, [Description(SymName)] string? qualified_name = null,
        [Description("How many call levels to follow (default 1, max 3).")] int? depth = null,
        [Description("Also list the methods this method calls.")] bool include_callees = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetCallHierarchyQuery(Sym(path, line, column, qualified_name), depth, include_callees), ct), ToolOutput.CallHierarchy);

    private async Task<string> GetSymbolInfo([Description(SymPath)] string? path = null, [Description(SymLine)] int? line = null,
        [Description(SymColumn)] int? column = null, [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetSymbolInfoQuery(Sym(path, line, column, qualified_name)), ct), ToolOutput.SymbolDetails);

    private async Task<string> GetTypeMembers([Description("Fully qualified (metadata) type name, e.g. 'MyApp.Orders.OrderService'.")] string qualified_name,
        [Description("Include members inherited from base types.")] bool include_inherited = false,
        [Description("Include private/internal members.")] bool include_non_public = false, CancellationToken ct = default) =>
        Render(await mediator.Send(new GetTypeMembersQuery(qualified_name, include_inherited, include_non_public), ct), ToolOutput.TypeMembers);
}
