using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using Microsoft.CodeAnalysis.Formatting;

namespace Ass.Infrastructure.Refactoring.Internal;

internal static class ExtractMethod
{
    public static async Task<Result<Solution>> RunAsync(Document document, int startLine, int endLine, string methodName, CancellationToken ct)
    {
        if (!SyntaxFacts.IsValidIdentifier(methodName))
            return Result<Solution>.Fail("refactoring.invalid_name", $"'{methodName}' is not a valid identifier.");
        var text = await document.GetTextAsync(ct);
        if (startLine < 1 || endLine < startLine || endLine > text.Lines.Count)
            return Result<Solution>.Fail("refactoring.invalid_range", "Line range is out of bounds.");
        var span = Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(text.Lines[startLine - 1].Start, text.Lines[endLine - 1].End);

        var root = await document.GetSyntaxRootAsync(ct);
        var model = await document.GetSemanticModelAsync(ct);
        if (root is null || model is null) return Result<Solution>.Fail("refactoring.unsupported", "No syntax tree.");

        var covering = root.FindNode(span);
        var block = covering.AncestorsAndSelf().OfType<BlockSyntax>().FirstOrDefault(b => b.Statements.Any(s => span.Contains(s.Span)));
        if (block is null) return Result<Solution>.Fail("refactoring.invalid_range", "The range does not contain whole statements of one block.");
        var statements = block.Statements.Where(s => span.Contains(s.Span)).ToList();
        var firstIdx = block.Statements.IndexOf(statements[0]);
        if (statements.Count != block.Statements.IndexOf(statements[^1]) - firstIdx + 1)
            return Result<Solution>.Fail("refactoring.invalid_range", "Selected statements are not contiguous.");

        var method = block.Ancestors().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (method is null || method.Parent is not TypeDeclarationSyntax type)
            return Result<Solution>.Fail("refactoring.unsupported", "Selection must be inside a method of a type.");
        if (type.Members.OfType<MethodDeclarationSyntax>().Any(m => m.Identifier.Text == methodName))
            return Result<Solution>.Fail("refactoring.name_conflict", $"A method named '{methodName}' already exists in '{type.Identifier.Text}'.");

        foreach (var s in statements)
        {
            if (s.DescendantNodesAndSelf(n => n is not (LambdaExpressionSyntax or LocalFunctionStatementSyntax))
                .Any(n => n is ReturnStatementSyntax or YieldStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax or GotoStatementSyntax or AwaitExpressionSyntax))
                return Result<Solution>.Fail("refactoring.unsupported", "Selection contains return/yield/break/continue/goto/await, which is not supported.");
        }

        var flow = model.AnalyzeDataFlow(statements[0], statements[^1]);
        if (flow is null || !flow.Succeeded) return Result<Solution>.Fail("refactoring.unsupported", "Data flow analysis failed for the selection.");

        var pos = statements[0].SpanStart;
        var inputs = flow.DataFlowsIn.Where(s => s is ILocalSymbol or IParameterSymbol).OrderBy(s => s.Locations[0].SourceSpan.Start).ToList();
        var outputs = flow.DataFlowsOut.Where(s => s is ILocalSymbol or IParameterSymbol).ToList();
        if (outputs.Count > 1) return Result<Solution>.Fail("refactoring.unsupported", "More than one variable is assigned in the selection and used afterwards.");
        if (flow.DataFlowsOut.OfType<IParameterSymbol>().Any(p => p.RefKind != RefKind.None)) { }
        foreach (var v in inputs.Concat(outputs))
        {
            var t = v is ILocalSymbol l ? l.Type : ((IParameterSymbol)v).Type;
            if (t.TypeKind == TypeKind.Error || t.IsAnonymousType) return Result<Solution>.Fail("refactoring.unsupported", $"Type of '{v.Name}' cannot be expressed.");
        }
        static ITypeSymbol TypeOf(ISymbol s) => s is ILocalSymbol l ? l.Type : ((IParameterSymbol)s).Type;

        var paramList = string.Join(", ", inputs.Select(p => $"{TypeOf(p).ToMinimalDisplayString(model, pos)} {p.Name}"));
        var argList = string.Join(", ", inputs.Select(p => p.Name));
        var output = outputs.FirstOrDefault();
        var returnType = output is null ? "void" : TypeOf(output).ToMinimalDisplayString(model, pos);
        var isStatic = method.Modifiers.Any(SyntaxKind.StaticKeyword);

        var header = SyntaxFactory.ParseMemberDeclaration($"private {(isStatic ? "static " : "")}{returnType} {methodName}({paramList}) {{ }}") as MethodDeclarationSyntax;
        if (header is null) return Result<Solution>.Fail("refactoring.failed", "Could not build the extracted method.");
        var bodyStatements = statements.Select(s => s.WithoutLeadingTrivia().WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed)).ToList();
        if (output is not null) bodyStatements.Add(SyntaxFactory.ParseStatement($"return {output.Name};"));
        var newMethod = header.WithBody(SyntaxFactory.Block(bodyStatements))
            .WithLeadingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed)
            .WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed)
            .WithAdditionalAnnotations(Formatter.Annotation);

        var call = $"{methodName}({argList})";
        var declaredInside = output is not null && flow.VariablesDeclared.Contains(output, SymbolEqualityComparer.Default);
        var callText = output is null ? $"{call};" : declaredInside ? $"var {output.Name} = {call};" : $"{output.Name} = {call};";
        var callStatement = SyntaxFactory.ParseStatement(callText)
            .WithLeadingTrivia(statements[0].GetLeadingTrivia())
            .WithTrailingTrivia(statements[^1].GetTrailingTrivia())
            .WithAdditionalAnnotations(Formatter.Annotation);

        var editor = await DocumentEditor.CreateAsync(document, ct);
        editor.InsertAfter(method, newMethod);
        editor.ReplaceNode(statements[0], callStatement);
        foreach (var s in statements.Skip(1)) editor.RemoveNode(s, SyntaxRemoveOptions.KeepNoTrivia);
        var changed = editor.GetChangedDocument();
        var formatted = await Formatter.FormatAsync(changed, Formatter.Annotation, cancellationToken: ct);
        return formatted.Project.Solution;
    }
}
