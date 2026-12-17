using System.Text;
using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>Generates a constructor that assigns instance fields/properties from parameters.</summary>
internal static class ConstructorGenerator
{
    private sealed record Candidate(string Name, ITypeSymbol Type, bool HasInitializer);

    private static readonly SymbolDisplayFormat Format = SymbolDisplayFormat.MinimallyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier | SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    public static async Task<Result<Solution>> RunAsync(OperationContext ctx, SymbolRef typeRef, IReadOnlyList<string>? filter, bool nullChecks, CancellationToken ct)
    {
        var target = await GeneratorSupport.ResolveTypeAsync(ctx, typeRef, allowStruct: true, ct);
        if (target.IsFailure) return Result<Solution>.Fail(target.Error!);
        var (type, decl, doc) = target.Value;
        if (decl.ParameterList is not null)
            return Result<Solution>.Fail("refactoring.unsupported", $"'{type.Name}' already has a primary constructor.");
        var model = (await doc.GetSemanticModelAsync(ct))!;

        var candidates = new List<Candidate>();
        foreach (var member in decl.Members)
        {
            switch (member)
            {
                case FieldDeclarationSyntax f when !f.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword) || m.IsKind(SyntaxKind.ConstKeyword)):
                    foreach (var v in f.Declaration.Variables)
                        if (model.GetDeclaredSymbol(v, ct) is IFieldSymbol fs)
                            candidates.Add(new Candidate(fs.Name, fs.Type, v.Initializer is not null));
                    break;
                case PropertyDeclarationSyntax p when !p.Modifiers.Any(m => m.IsKind(SyntaxKind.StaticKeyword) || m.IsKind(SyntaxKind.AbstractKeyword) || m.IsKind(SyntaxKind.RequiredKeyword))
                    && p.ExpressionBody is null && p.ExplicitInterfaceSpecifier is null
                    && p.AccessorList is { } al && al.Accessors.All(a => a.Body is null && a.ExpressionBody is null):
                    if (model.GetDeclaredSymbol(p, ct) is IPropertySymbol ps)
                        candidates.Add(new Candidate(ps.Name, ps.Type, p.Initializer is not null));
                    break;
            }
        }

        List<Candidate> chosen;
        if (filter is { Count: > 0 })
        {
            var names = filter.Select(f => f.Trim()).ToList();
            var unknown = names.Where(n => candidates.All(c => c.Name != n)).ToList();
            if (unknown.Count > 0)
                return Result<Solution>.Fail("refactoring.member_not_found",
                    $"Not instance fields or auto-properties of '{type.Name}': {string.Join(", ", unknown)}. Available: {string.Join(", ", candidates.Select(c => c.Name))}.");
            chosen = names.Distinct().Select(n => candidates.First(c => c.Name == n)).ToList();
        }
        else chosen = candidates.Where(c => !c.HasInitializer).ToList();
        if (chosen.Count == 0)
            return Result<Solution>.Fail("refactoring.no_members", $"'{type.Name}' has no uninitialized instance fields or properties; name members explicitly with 'members'.");

        var names2 = chosen.Select(c => GeneratorSupport.ParamName(c.Name)).ToList();
        if (names2.Distinct().Count() != names2.Count)
            return Result<Solution>.Fail("refactoring.name_conflict", "Two members map to the same parameter name; pick a subset with 'members'.");

        var position = decl.CloseBraceToken.SpanStart;
        var access = type.IsAbstract ? "protected" : "public";
        var sb = new StringBuilder();
        var ps2 = string.Join(", ", chosen.Select((c, i) => $"{c.Type.ToMinimalDisplayString(model, position, Format)} {names2[i]}"));
        sb.Append($"{access} {type.Name}({ps2})\n{{\n");
        if (nullChecks)
        {
            var ane = GeneratorSupport.TypeNameAt(model, position, "System.ArgumentNullException");
            for (var i = 0; i < chosen.Count; i++)
                if (GeneratorSupport.IsNullCheckable(chosen[i].Type)) sb.Append($"{ane}.ThrowIfNull({names2[i]});\n");
        }
        for (var i = 0; i < chosen.Count; i++)
            sb.Append(names2[i] == chosen[i].Name ? $"this.{chosen[i].Name} = {names2[i]};\n" : $"{chosen[i].Name} = {names2[i]};\n");
        sb.Append("}\n");

        var ctor = SyntaxFactory.ParseMemberDeclaration(sb.ToString());
        if (ctor is null || ctor.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            return Result<Solution>.Fail("refactoring.failed", "Could not generate the constructor.");

        var lastField = decl.Members.ToList().FindLastIndex(m => m is FieldDeclarationSyntax);
        var index = lastField + 1;
        ctor = ctor.WithLeadingTrivia(index > 0 ? SyntaxFactory.TriviaList(GeneratorSupport.Eol) : SyntaxFactory.TriviaList())
            .WithTrailingTrivia(index == 0 && decl.Members.Count > 0 ? SyntaxFactory.TriviaList(GeneratorSupport.Eol, GeneratorSupport.Eol) : SyntaxFactory.TriviaList(GeneratorSupport.Eol))
            .WithAdditionalAnnotations(Formatter.Annotation);
        var newDecl = decl.WithMembers(decl.Members.Insert(index, ctor));
        var root = await decl.SyntaxTree.GetRootAsync(ct);
        return await GeneratorSupport.FinishAsync(doc, root.ReplaceNode(decl, newDecl), ct);
    }
}
