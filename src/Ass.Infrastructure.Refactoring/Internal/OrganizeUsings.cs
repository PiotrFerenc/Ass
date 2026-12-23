using Ass.Application.Common;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ass.Infrastructure.Refactoring.Internal;

internal static class OrganizeUsings
{
    /// <summary>
    /// Every file is organized against the loaded solution (its using directives do not depend on those of another file), so the project is
    /// compiled once and not once per file, and the files are analysed side by side. A result that would not compile is refused.
    /// </summary>
    public static async Task<Result<Solution>> RunAsync(OperationContext ctx, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var before = ctx.Lease.Solution;
        var after = before;
        var refusals = new List<(int, Error)>();
        var documents = new List<(int Entry, Document Document)>();
        for (var i = 0; i < paths.Count; i++)
        {
            var doc = ctx.GetDocument(paths[i]);
            if (doc.IsFailure) refusals.Add((i, doc.Error!));
            else if (documents.TrueForAll(d => d.Document.Id != doc.Value.Id)) documents.Add((i, doc.Value));
        }
        var roots = await Bounded.ComputeAsync(documents, Bounded.Files, (d, token) => RunAsync(d.Document, token), ct);
        for (var i = 0; i < roots.Length; i++)
        {
            if (roots[i].IsFailure) refusals.Add((documents[i].Entry, roots[i].Error!));
            else after = after.WithDocumentSyntaxRoot(documents[i].Document.Id, roots[i].Value);
        }
        if (refusals.Count > 0) return Result<Solution>.Fail(Batch.Refused(refusals.OrderBy(r => r.Item1).ToList(), paths.Count));
        if (documents.Count == 1) return after;
        // One project after another: the compiler already uses all cores for one.
        foreach (var project in documents.Select(d => d.Document.Project.Id).Distinct())
        {
            var verified = await GeneratorSupport.VerifyAsync(before.GetProject(project)!, after, ct);
            if (verified.IsFailure) return verified;
        }
        return after;
    }

    private static async Task<Result<SyntaxNode>> RunAsync(Document document, CancellationToken ct)
    {
        var root = await document.GetSyntaxRootAsync(ct);
        var model = await document.GetSemanticModelAsync(ct);
        if (root is not CompilationUnitSyntax unit || model is null)
            return Result<SyntaxNode>.Fail("refactoring.unsupported", "Document is not a C# source file.");

        // CS8019 = "Unnecessary using directive" (hidden compiler diagnostic).
        var unused = model.GetDiagnostics(cancellationToken: ct)
            .Where(d => d.Id == "CS8019")
            .Select(d => d.Location.SourceSpan)
            .ToHashSet();

        return Result<SyntaxNode>.Ok(new Rewriter(unused).Visit(unit)!);
    }

    private sealed class Rewriter(HashSet<Microsoft.CodeAnalysis.Text.TextSpan> unused) : CSharpSyntaxRewriter
    {
        public override SyntaxNode? VisitCompilationUnit(CompilationUnitSyntax node)
        {
            node = (CompilationUnitSyntax)base.VisitCompilationUnit(node)!;
            return node.WithUsings(Organize(node.Usings, originalNode: null));
        }

        public override SyntaxNode? VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
        {
            var original = node;
            node = (NamespaceDeclarationSyntax)base.VisitNamespaceDeclaration(node)!;
            return node.WithUsings(Organize(node.Usings, original));
        }

        public override SyntaxNode? VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
        {
            node = (FileScopedNamespaceDeclarationSyntax)base.VisitFileScopedNamespaceDeclaration(node)!;
            return node.WithUsings(Organize(node.Usings, null));
        }

        private SyntaxList<UsingDirectiveSyntax> Organize(SyntaxList<UsingDirectiveSyntax> usings, NamespaceDeclarationSyntax? originalNode)
        {
            if (usings.Count == 0) return usings;
            // Unused spans refer to the original tree; rewritten children keep their spans only for untouched
            // using directives, which is exactly what we need (usings contain no nested rewrites).
            var kept = usings.Where(u => !unused.Contains(u.Span) && !IsUnusedByOriginal(u, originalNode)).ToList();
            var firstLeading = usings[0].GetLeadingTrivia();

            var sorted = kept
                .Select((u, i) => (u, i))
                .OrderBy(x => x.u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword) ? 1 : x.u.Alias is not null ? 2 : 0)
                .ThenBy(x => IsSystem(x.u) ? 0 : 1)
                .ThenBy(x => x.u.Alias?.Name.ToString() ?? x.u.NamespaceOrType.ToString(), StringComparer.Ordinal)
                .ThenBy(x => x.i)
                .Select(x => x.u)
                .GroupBy(u => u.ToString().Trim())
                .Select(g => g.First())
                .ToList();

            if (sorted.Count == 0) return default;
            // Keep header trivia (license comment) on the new first directive.
            sorted[0] = sorted[0].WithLeadingTrivia(firstLeading);
            for (var i = 1; i < sorted.Count; i++)
                if (ReferenceEquals(sorted[i], usings[0]) || sorted[i].GetLeadingTrivia().ToFullString() == firstLeading.ToFullString())
                    sorted[i] = sorted[i].WithLeadingTrivia(usings.Count > 1 ? usings[1].GetLeadingTrivia() : default);
            return SyntaxFactory.List(sorted);
        }

        // Namespace-level usings are visited after base.Visit, where spans may have shifted; match by text there.
        private bool IsUnusedByOriginal(UsingDirectiveSyntax u, NamespaceDeclarationSyntax? original)
        {
            if (original is null) return false;
            var match = original.Usings.FirstOrDefault(o => o.ToString() == u.ToString());
            return match is not null && unused.Contains(match.Span);
        }

        private static bool IsSystem(UsingDirectiveSyntax u)
        {
            if (u.Alias is not null || u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)) return false;
            var name = u.NamespaceOrType.ToString();
            return name == "System" || name.StartsWith("System.", StringComparison.Ordinal);
        }
    }
}
