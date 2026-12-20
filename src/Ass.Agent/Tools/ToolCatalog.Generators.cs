using System.ComponentModel;
using Ass.Application.Features.Refactoring;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> GeneratorTools() =>
    [
        Fn(ToolNames.PreviewImplementInterface, "Previews adding stub members (bodies throw NotImplementedException) to a class or struct for the not yet implemented members of interface_name (generic or qualified names allowed, base interfaces included); adds the interface to the base list if missing. Target: path+line+column or qualified_name. Read-only; apply with apply_refactoring.", PreviewImplementInterface),
        Fn(ToolNames.PreviewGenerateConstructor, "Previews a constructor assigning the instance fields and auto-properties of a class/struct (path+line+column or qualified_name): by default all members without initializer, or the names in 'members'; null_checks adds ArgumentNullException.ThrowIfNull for non-nullable reference types. Read-only; apply with apply_refactoring.", PreviewGenerateConstructor),
        Fn(ToolNames.PreviewAddNullChecks, "Previews ArgumentNullException.ThrowIfNull guards at the start of a method or constructor for its non-nullable reference-type parameters (already guarded ones are skipped). Target by path + 1-based line inside the member, or by method_name (constructor: the type name) with optional type_name. Read-only; apply with apply_refactoring.", PreviewAddNullChecks),
        Fn(ToolNames.PreviewConvertToPrimaryConstructor, "Previews converting a class to a C# 12 primary constructor; assigned members are kept and initialised from the parameters. Target: path+line+column or qualified_name. Read-only; apply with apply_refactoring.", PreviewConvertToPrimaryConstructor),
    ];

    private Task<string> PreviewImplementInterface([Description(SymPath)] string? path, [Description(SymLine)] int? line,
        [Description(SymColumn)] int? column, [Description("Interface to implement, e.g. 'IDisposable', 'System.IComparable<Foo>'.")] string interface_name,
        [Description("Generate explicit interface implementations instead of public members. Default false.")] bool explicit_implementation = false,
        [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewImplementInterfaceQuery(Sym(path, line, column, qualified_name), interface_name, explicit_implementation), ct, ToolNames.PreviewImplementInterface);

    private Task<string> PreviewGenerateConstructor([Description(SymPath)] string? path, [Description(SymLine)] int? line,
        [Description(SymColumn)] int? column, [Description("Only these field/property names. Default: all without initializer.")] string[]? members = null,
        [Description("Add ArgumentNullException.ThrowIfNull for non-nullable reference types. Default false.")] bool null_checks = false,
        [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewGenerateConstructorQuery(Sym(path, line, column, qualified_name), members, null_checks), ct, ToolNames.PreviewGenerateConstructor);

    private Task<string> PreviewAddNullChecks([Description("C# file path.")] string path, [Description("1-based line inside the method or constructor (alternative to method_name).")] int? line = null,
        [Description("Method name, or the type name for a constructor (alternative to line).")] string? method_name = null,
        [Description("Containing type name, to disambiguate method_name.")] string? type_name = null, CancellationToken ct = default) =>
        Preview(new PreviewAddNullChecksQuery(path, line, Blank(method_name), Blank(type_name)), ct, ToolNames.PreviewAddNullChecks);

    private Task<string> PreviewConvertToPrimaryConstructor([Description(SymPath)] string? path, [Description(SymLine)] int? line,
        [Description(SymColumn)] int? column, [Description(SymName)] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewConvertToPrimaryConstructorQuery(Sym(path, line, column, qualified_name)), ct, ToolNames.PreviewConvertToPrimaryConstructor);
}
