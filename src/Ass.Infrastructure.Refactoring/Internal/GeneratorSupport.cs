using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>A class/struct resolved from a SymbolRef, with its (single) declaration.</summary>
internal sealed record TypeTarget(INamedTypeSymbol Symbol, TypeDeclarationSyntax Decl, Document Doc);

internal static class GeneratorSupport
{
    public static async Task<Result<TypeTarget>> ResolveTypeAsync(OperationContext ctx, SymbolRef reference, bool allowStruct, CancellationToken ct)
    {
        var resolved = await SymbolResolver.ResolveAsync(ctx, reference, ct);
        if (resolved.IsFailure) return Result<TypeTarget>.Fail(resolved.Error!);
        var type = resolved.Value as INamedTypeSymbol ?? resolved.Value.ContainingType;
        if (type is null || !(type.TypeKind == TypeKind.Class || (allowStruct && type.TypeKind == TypeKind.Struct)))
            return Result<TypeTarget>.Fail("refactoring.unsupported", allowStruct ? "The target must be a class or struct." : "The target must be a class.");
        if (type.IsStatic) return Result<TypeTarget>.Fail("refactoring.unsupported", "Static classes are not supported.");
        if (type.IsRecord) return Result<TypeTarget>.Fail("refactoring.unsupported", "Records are not supported.");
        if (type.DeclaringSyntaxReferences.Length != 1)
            return Result<TypeTarget>.Fail("refactoring.unsupported", "Partial types are not supported.");
        if (await type.DeclaringSyntaxReferences[0].GetSyntaxAsync(ct) is not TypeDeclarationSyntax decl || decl.OpenBraceToken.IsKind(SyntaxKind.None))
            return Result<TypeTarget>.Fail("refactoring.unsupported", "The type has no body.");
        var doc = ctx.Lease.Solution.GetDocument(decl.SyntaxTree);
        if (doc?.FilePath is null) return Result<TypeTarget>.Fail("file.not_in_workspace", "The type's file is not part of the loaded workspace.");
        return new TypeTarget(type, decl, doc);
    }

    /// <summary>Formats annotated nodes, then compiles: new compile errors (compared with the original project) reject the result.</summary>
    public static async Task<Result<Solution>> FinishAsync(Document doc, SyntaxNode newRoot, CancellationToken ct)
    {
        var formatted = await Formatter.FormatAsync(doc.WithSyntaxRoot(newRoot), Formatter.Annotation, cancellationToken: ct);
        return await VerifyAsync(doc.Project, formatted.Project.Solution, ct);
    }

    public static async Task<Result<Solution>> VerifyAsync(Project before, Solution after, CancellationToken ct)
    {
        var now = await after.GetProject(before.Id)!.GetCompilationAsync(ct);
        if (now is null) return after;
        var fresh = await FirstNewErrorAsync(before, now, ct);
        return fresh is null ? after
            : Result<Solution>.Fail("refactoring.invalid_result", $"The generated code would not compile ({fresh.Id}: {fresh.GetMessage()}); nothing generated.");
    }

    /// <summary>
    /// First compile error of <paramref name="after"/> that the project did not already have. The original project is
    /// only bound (a second full pass over every method body) when the result has errors at all, which is the rare case.
    /// </summary>
    public static async Task<Diagnostic?> FirstNewErrorAsync(Project before, Compilation after, CancellationToken ct)
    {
        var errors = after.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (errors.Count == 0) return null;
        var old = await before.GetCompilationAsync(ct);
        if (old is null) return null;
        var existing = old.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id + "|" + d.GetMessage()).ToHashSet(StringComparer.Ordinal);
        return errors.FirstOrDefault(d => !existing.Contains(d.Id + "|" + d.GetMessage()));
    }

    /// <summary>Name of a well-known type as it should be written at <paramref name="position"/> (honours usings in scope).</summary>
    public static string TypeNameAt(SemanticModel model, int position, string metadataName) =>
        model.Compilation.GetTypeByMetadataName(metadataName)?.ToMinimalDisplayString(model, position) ?? "global::" + metadataName;

    public static string ParamName(string memberName)
    {
        var n = memberName.TrimStart('_');
        if (n.Length == 0) n = memberName;
        n = char.ToLowerInvariant(n[0]) + n[1..];
        return SyntaxFacts.GetKeywordKind(n) != SyntaxKind.None ? "@" + n : n;
    }

    public static bool IsNullCheckable(ITypeSymbol t) =>
        t.IsReferenceType && t.NullableAnnotation != NullableAnnotation.Annotated && t.TypeKind != TypeKind.Error;

    public static SyntaxTrivia Eol => SyntaxFactory.EndOfLine("\n");
}
