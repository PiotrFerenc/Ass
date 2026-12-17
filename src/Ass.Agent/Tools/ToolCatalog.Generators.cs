using System.ComponentModel;
using Ass.Application.Features.Refactoring;
using Microsoft.Extensions.AI;

namespace Ass.Agent.Tools;

internal sealed partial class ToolCatalog
{
    private IEnumerable<AIFunction> GeneratorTools() =>
    [
        Fn(ToolNames.PreviewImplementInterface, "Previews adding stub members (bodies throw NotImplementedException) to a class or struct for the not yet implemented members of interface_name (also base interfaces); the interface is added to the type's base list if missing. Target the type by path+line+column or qualified_name; interface_name may be generic ('IComparable<Foo>') or qualified. Set explicit_implementation to generate explicit interface implementations. Limits: not for partial types, records or static abstract members; the result must compile. Read-only; apply with apply_refactoring. " + Pos, PreviewImplementInterface),
        Fn(ToolNames.PreviewGenerateConstructor, "Previews a constructor assigning instance fields and auto-properties of a class/struct (path+line+column or qualified_name). By default all members without initializer; 'members' picks names explicitly. null_checks adds ArgumentNullException.ThrowIfNull for non-nullable reference types. Limits: not for partial types, records or types with a primary constructor; the result must compile (e.g. an existing constructor with the same signature is rejected). Read-only; apply with apply_refactoring. " + Pos, PreviewGenerateConstructor),
        Fn(ToolNames.PreviewAddNullChecks, "Previews ArgumentNullException.ThrowIfNull guards at the start of a method or constructor for its non-nullable reference-type parameters (skips value types, nullable, out and already guarded parameters). Target by path + 1-based line inside the member, or by method_name (constructor: the type name) with optional type_name; expression-bodied members become block bodies. Fails when the name is ambiguous or the member has no body. Read-only; apply with apply_refactoring.", PreviewAddNullChecks),
        Fn(ToolNames.PreviewConvertToPrimaryConstructor, "Previews converting a class to a C# 12 primary constructor. Limits: exactly one public instance constructor without attributes or doc comments whose body only has 'member = parameter;' assignments to own fields/auto-properties (optionally ': base(...)'); no partial types, records or structs; needs LangVersion 12+; parameter names must not clash with visible names. Assigned members are kept and initialised from the parameters ('private readonly IFoo _foo = foo;'). The result must compile or it is rejected with a reason. Read-only; apply with apply_refactoring. " + Pos, PreviewConvertToPrimaryConstructor),
    ];

    private Task<string> PreviewImplementInterface([Description("File path (with line and column) of the class.")] string? path, [Description("1-based line.")] int? line,
        [Description("1-based column.")] int? column, [Description("Interface to implement, e.g. 'IDisposable', 'System.IComparable<Foo>'.")] string interface_name,
        [Description("Generate explicit interface implementations instead of public members. Default false.")] bool explicit_implementation = false,
        [Description("Fully qualified class name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewImplementInterfaceQuery(Sym(path, line, column, qualified_name), interface_name, explicit_implementation), ct);

    private Task<string> PreviewGenerateConstructor([Description("File path (with line and column) of the class.")] string? path, [Description("1-based line.")] int? line,
        [Description("1-based column.")] int? column, [Description("Only these field/property names. Default: all without initializer.")] string[]? members = null,
        [Description("Add ArgumentNullException.ThrowIfNull for non-nullable reference types. Default false.")] bool null_checks = false,
        [Description("Fully qualified class name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewGenerateConstructorQuery(Sym(path, line, column, qualified_name), members, null_checks), ct);

    private Task<string> PreviewAddNullChecks([Description("C# file path.")] string path, [Description("1-based line inside the method or constructor (alternative to method_name).")] int? line = null,
        [Description("Method name, or the type name for a constructor (alternative to line).")] string? method_name = null,
        [Description("Containing type name, to disambiguate method_name.")] string? type_name = null, CancellationToken ct = default) =>
        Preview(new PreviewAddNullChecksQuery(path, line, Blank(method_name), Blank(type_name)), ct);

    private Task<string> PreviewConvertToPrimaryConstructor([Description("File path (with line and column) of the class.")] string? path, [Description("1-based line.")] int? line,
        [Description("1-based column.")] int? column, [Description("Fully qualified class name, alternative to path/line/column.")] string? qualified_name = null, CancellationToken ct = default) =>
        Preview(new PreviewConvertToPrimaryConstructorQuery(Sym(path, line, column, qualified_name)), ct);
}
