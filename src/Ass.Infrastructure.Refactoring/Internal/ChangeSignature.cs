using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>
/// Changes a method signature and updates call sites. Parameters are matched by name; new parameters must
/// declare a default value (call sites then rely on it); removed parameters drop their arguments.
/// </summary>
internal static class ChangeSignature
{
    public static async Task<Result<Solution>> RunAsync(OperationContext ctx, SymbolRef reference, string newSignature, CancellationToken ct)
    {
        var resolved = await SymbolResolver.ResolveAsync(ctx, reference, ct);
        if (resolved.IsFailure) return Result<Solution>.Fail(resolved.Error!);
        if (resolved.Value is not IMethodSymbol method || method.MethodKind != MethodKind.Ordinary)
            return Result<Solution>.Fail("refactoring.unsupported", "Symbol is not an ordinary method.");
        if (method.IsExtensionMethod)
            return Result<Solution>.Fail("refactoring.unsupported", "Extension methods are not supported: instance-style calls omit the 'this' argument, so call sites cannot be rewritten safely.");

        var parsed = SyntaxFactory.ParseMemberDeclaration(newSignature.TrimEnd().TrimEnd(';') + " { }") as MethodDeclarationSyntax;
        if (parsed is null || parsed.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
            return Result<Solution>.Fail("refactoring.invalid_signature", "New signature could not be parsed as a method declaration.");
        if (parsed.Identifier.Text != method.Name)
            return Result<Solution>.Fail("refactoring.unsupported", "Renaming is done with the rename refactoring; keep the method name.");

        var oldNames = method.Parameters.Select(p => p.Name).ToList();
        var newParams = parsed.ParameterList.Parameters;
        foreach (var p in newParams)
            if (!oldNames.Contains(p.Identifier.Text) && p.Default is null)
                return Result<Solution>.Fail("refactoring.invalid_signature", $"New parameter '{p.Identifier.Text}' needs a default value.");
        var newNames = newParams.Select(p => p.Identifier.Text).ToList();
        if (newNames.Distinct().Count() != newNames.Count)
            return Result<Solution>.Fail("refactoring.invalid_signature", "Duplicate parameter names.");

        var solution = ctx.Lease.Solution;
        var references = await SymbolFinder.FindReferencesAsync(method, solution, ct);
        var spansByDoc = new Dictionary<DocumentId, List<Microsoft.CodeAnalysis.Text.TextSpan>>();
        foreach (var r in references)
            foreach (var loc in r.Locations)
                if (!loc.IsImplicit)
                {
                    if (!spansByDoc.TryGetValue(loc.Document.Id, out var l)) spansByDoc[loc.Document.Id] = l = [];
                    l.Add(loc.Location.SourceSpan);
                }

        var declSyntax = method.DeclaringSyntaxReferences.Select(r => r).ToList();
        if (declSyntax.Count != 1) return Result<Solution>.Fail("refactoring.unsupported", "Method must have exactly one declaration.");
        var declDoc = solution.GetDocument(declSyntax[0].SyntaxTree);
        if (declDoc is null) return Result<Solution>.Fail("refactoring.unsupported", "Declaration is outside the workspace.");

        // Declaration first.
        var declRoot = await declSyntax[0].GetSyntaxAsync(ct) as MethodDeclarationSyntax;
        if (declRoot is null) return Result<Solution>.Fail("refactoring.unsupported", "Declaration is not a method declaration.");
        var current = solution;
        var problems = new List<string>();
        var treeRoot = await declDoc.GetSyntaxRootAsync(ct);
        if (treeRoot is null) return Result<Solution>.Fail("refactoring.unsupported", "No syntax tree.");
        var newDecl = declRoot.WithReturnType(parsed.ReturnType.WithTriviaFrom(declRoot.ReturnType))
            .WithParameterList(parsed.ParameterList.WithTriviaFrom(declRoot.ParameterList));
        var rewrittenRoot = treeRoot;
        // Call sites inside the declaring document: apply on the modified root by matching text spans of the original.
        rewrittenRoot = RewriteCallSites(rewrittenRoot, treeRoot, spansByDoc.GetValueOrDefault(declDoc.Id), declRoot, newDecl, oldNames, newNames, problems, declDoc.FilePath);
        current = current.WithDocumentSyntaxRoot(declDoc.Id, rewrittenRoot);

        foreach (var (docId, spans) in spansByDoc)
        {
            if (docId == declDoc.Id) continue;
            var doc = solution.GetDocument(docId)!;
            var root = await doc.GetSyntaxRootAsync(ct);
            if (root is null) continue;
            current = current.WithDocumentSyntaxRoot(docId, RewriteCallSites(root, root, spans, null, null, oldNames, newNames, problems, doc.FilePath));
        }
        if (problems.Count > 0)
            return Result<Solution>.Fail("refactoring.unsupported",
                $"{problems.Count} reference(s) cannot be rewritten safely (method group, delegate, or unusual argument list), e.g. {string.Join("; ", problems.Take(3))}. Nothing was changed.");
        return current;
    }

    private static SyntaxNode RewriteCallSites(SyntaxNode newRoot, SyntaxNode originalRoot, List<Microsoft.CodeAnalysis.Text.TextSpan>? spans,
        MethodDeclarationSyntax? oldDecl, MethodDeclarationSyntax? newDecl, List<string> oldNames, List<string> newNames, List<string> problems, string? filePath)
    {
        if (spans is null || spans.Count == 0) return oldDecl is null ? newRoot : originalRoot.ReplaceNode(oldDecl, newDecl!);
        var invocations = new Dictionary<SyntaxNode, SyntaxNode>();
        foreach (var span in spans)
        {
            var node = originalRoot.FindNode(span, getInnermostNodeForTie: true);
            var inv = node.AncestorsAndSelf().OfType<InvocationExpressionSyntax>()
                .FirstOrDefault(i => i.Expression.Span.End >= span.End && i.Expression.Span.Contains(span));
            if (inv is null)
            {
                // cref in doc comments and nameof(...) do not depend on the parameter list; anything else (method group,
                // delegate creation) would be left pointing at a signature that no longer matches.
                var harmless = node.AncestorsAndSelf().Any(n => n is CrefSyntax or XmlCrefAttributeSyntax)
                    || node.AncestorsAndSelf().OfType<InvocationExpressionSyntax>().Any(i => i.Expression is IdentifierNameSyntax { Identifier.Text: "nameof" });
                if (!harmless) problems.Add($"{Path.GetFileName(filePath)}:{node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}");
                continue;
            }
            var rewritten = Rewrite(inv.ArgumentList, oldNames, newNames);
            if (rewritten is null) { problems.Add($"{Path.GetFileName(filePath)}:{inv.GetLocation().GetLineSpan().StartLinePosition.Line + 1}"); continue; }
            invocations[inv] = inv.WithArgumentList(rewritten);
        }
        if (invocations.Count == 0) return oldDecl is null ? newRoot : originalRoot.ReplaceNode(oldDecl, newDecl!);
        if (oldDecl is null) return originalRoot.ReplaceNodes(invocations.Keys, (o, _) => invocations[o]);
        // Declaring document: invocations (e.g. recursion) are tracked via the original tree.
        var tracked = originalRoot.TrackNodes(invocations.Keys.Append(oldDecl));
        var result = tracked.ReplaceNodes(invocations.Keys.Select(k => tracked.GetCurrentNode(k)!), (o, _) => 
        {
            var orig = invocations.Keys.First(k => tracked.GetCurrentNode(k) == o);
            return invocations[orig];
        });
        var decl = result.GetCurrentNode(oldDecl)!;
        return result.ReplaceNode(decl, newDecl!);
    }

    private static ArgumentListSyntax? Rewrite(ArgumentListSyntax args, List<string> oldNames, List<string> newNames)
    {
        // Map every argument to the old parameter name it binds to.
        var bound = new Dictionary<string, ArgumentSyntax>();
        var seenNamed = false;
        for (var i = 0; i < args.Arguments.Count; i++)
        {
            var a = args.Arguments[i];
            string name;
            if (a.NameColon is not null) { name = a.NameColon.Name.Identifier.Text; seenNamed = true; }
            else
            {
                if (seenNamed || i >= oldNames.Count) return null;
                name = oldNames[i];
            }
            bound[name] = a;
        }
        var result = new List<ArgumentSyntax>();
        var canBePositional = true;
        foreach (var n in newNames)
        {
            if (!bound.TryGetValue(n, out var a)) { canBePositional = false; continue; }
            if (canBePositional) result.Add(a.WithNameColon(null).WithoutTrivia());
            else result.Add(a.WithNameColon(SyntaxFactory.NameColon(n)).WithoutTrivia());
        }
        return args.WithArguments(SyntaxFactory.SeparatedList(result,
            Enumerable.Repeat(SyntaxFactory.Token(SyntaxKind.CommaToken).WithTrailingTrivia(SyntaxFactory.Space), Math.Max(0, result.Count - 1))));
    }
}
