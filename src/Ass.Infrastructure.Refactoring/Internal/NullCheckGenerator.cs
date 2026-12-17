using System.Text.RegularExpressions;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>Adds ArgumentNullException.ThrowIfNull guards for non-nullable reference-type parameters at the start of a method or constructor.</summary>
internal static class NullCheckGenerator
{
    public static async Task<Result<Solution>> RunAsync(Document doc, int? line, string? methodName, string? typeName, CancellationToken ct)
    {
        var root = (await doc.GetSyntaxRootAsync(ct))!;
        var text = await doc.GetTextAsync(ct);
        var found = Find(root, text, line, methodName?.Trim(), typeName?.Trim());
        if (found.IsFailure) return Result<Solution>.Fail(found.Error!);
        var method = found.Value;
        var original = method;

        var model = (await doc.GetSemanticModelAsync(ct))!;
        if (method.Body is null && method.ExpressionBody is null)
            return Result<Solution>.Fail("refactoring.unsupported", "The member has no body (abstract, extern or partial declaration).");
        var bodyText = (method.Body?.ToString() ?? method.ExpressionBody!.ToString());
        var targets = new List<IParameterSymbol>();
        foreach (var p in method.ParameterList.Parameters)
        {
            if (model.GetDeclaredSymbol(p, ct) is not IParameterSymbol ps) continue;
            if (ps.RefKind == RefKind.Out || !GeneratorSupport.IsNullCheckable(ps.Type) || ps.Type is ITypeParameterSymbol { HasReferenceTypeConstraint: false }) continue;
            if (AlreadyChecked(bodyText, ps.Name)) continue;
            targets.Add(ps);
        }
        if (targets.Count == 0)
            return Result<Solution>.Fail("refactoring.no_changes", "No non-nullable reference-type parameters need a null check (already guarded, nullable, value types or out parameters).");

        var ane = GeneratorSupport.TypeNameAt(model, method.SpanStart, "System.ArgumentNullException");
        var guards = targets.Select(t => SyntaxFactory.ParseStatement($"{ane}.ThrowIfNull({(SyntaxFacts.GetKeywordKind(t.Name) != SyntaxKind.None ? "@" : "")}{t.Name});")
            .WithTrailingTrivia(GeneratorSupport.Eol).WithAdditionalAnnotations(Formatter.Annotation)).ToList();

        BlockSyntax body;
        if (method.Body is { } b)
        {
            var existing = b.Statements;
            var first = existing.FirstOrDefault();
            // Blank line between the guards and the original code.
            if (first is not null)
                guards[^1] = guards[^1].WithTrailingTrivia(GeneratorSupport.Eol, GeneratorSupport.Eol);
            body = b.WithStatements(existing.InsertRange(0, guards));
        }
        else
        {
            var expr = method.ExpressionBody!.Expression;
            var returnsVoid = model.GetDeclaredSymbol(method, ct) is IMethodSymbol { ReturnsVoid: true } ;
            StatementSyntax stmt = returnsVoid
                ? SyntaxFactory.ExpressionStatement(expr.WithoutTrivia())
                : SyntaxFactory.ReturnStatement(expr.WithoutTrivia());
            body = SyntaxFactory.Block(guards.Append(stmt.WithLeadingTrivia(GeneratorSupport.Eol).WithTrailingTrivia(GeneratorSupport.Eol)));
        }
        body = body.WithAdditionalAnnotations(Formatter.Annotation);

        if (method.Body is null)
        {
            var prev = method.ExpressionBody!.ArrowToken.GetPreviousToken();
            method = method.ReplaceToken(prev, prev.WithTrailingTrivia(SyntaxTriviaList.Empty));
        }
        BaseMethodDeclarationSyntax updated = method switch
        {
            MethodDeclarationSyntax m when m.Body is null => m.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body),
            ConstructorDeclarationSyntax c when c.Body is null => c.WithExpressionBody(null).WithSemicolonToken(default).WithBody(body),
            MethodDeclarationSyntax m => m.WithBody(body),
            ConstructorDeclarationSyntax c => c.WithBody(body),
            _ => method,
        };
        return await GeneratorSupport.FinishAsync(doc, root.ReplaceNode(original, updated), ct);
    }

    private static bool AlreadyChecked(string body, string name)
    {
        var n = Regex.Escape(name);
        return Regex.IsMatch(body, $@"ThrowIfNull(OrEmpty|OrWhiteSpace)?\(\s*{n}\s*[,)]|\b{n}\s*(==|is)\s*null|\bnull\s*==\s*{n}\b|\b{n}\s*\?\?\s*throw|\b{n}\s+is\s+not\s+null|\b{n}\s*!=\s*null");
    }

    private static Result<BaseMethodDeclarationSyntax> Find(SyntaxNode root, Microsoft.CodeAnalysis.Text.SourceText text, int? line, string? name, string? typeName)
    {
        var all = root.DescendantNodes().OfType<BaseMethodDeclarationSyntax>().Where(m => m is MethodDeclarationSyntax or ConstructorDeclarationSyntax).ToList();
        if (line is int l)
        {
            if (l < 1 || l > text.Lines.Count) return Result<BaseMethodDeclarationSyntax>.Fail("symbol.invalid_position", $"Line {l} is out of range.");
            var hit = all.Where(m => { var ls = text.Lines.GetLinePositionSpan(m.Span); return ls.Start.Line <= l - 1 && l - 1 <= ls.End.Line; });
            var best = hit.OrderByDescending(m => m.SpanStart).FirstOrDefault();
            return best is null
                ? Result<BaseMethodDeclarationSyntax>.Fail("symbol.not_found", $"No method or constructor on line {l}.")
                : Result<BaseMethodDeclarationSyntax>.Ok(best);
        }
        if (string.IsNullOrWhiteSpace(name)) return Result<BaseMethodDeclarationSyntax>.Fail("refactoring.invalid_target", "Give a line or a method name.");
        var matches = all.Where(m => (m is MethodDeclarationSyntax md ? md.Identifier.Text : ((ConstructorDeclarationSyntax)m).Identifier.Text) == name
            && (typeName is null || (m.Parent as TypeDeclarationSyntax)?.Identifier.Text == typeName)).ToList();
        if (matches.Count == 0)
            return Result<BaseMethodDeclarationSyntax>.Fail("symbol.not_found", $"No method or constructor named '{name}' in the file (for a constructor use the type name).");
        if (matches.Count > 1)
            return Result<BaseMethodDeclarationSyntax>.Fail("symbol.ambiguous",
                $"'{name}' matches {matches.Count} members (lines {string.Join(", ", matches.Select(m => text.Lines.GetLineFromPosition(m.SpanStart).LineNumber + 1))}); pass 'line' or 'type_name'.");
        return Result<BaseMethodDeclarationSyntax>.Ok(matches[0]);
    }
}
