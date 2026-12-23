using Ass.Application.Abstractions;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Rename;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>
/// Renames one or more symbols. All of them are looked up in the loaded solution, so the positions of the call stay valid although every rename
/// moves the text behind it; an annotation on the declaration finds a symbol again after the renames before it.
/// </summary>
internal static class RenameSymbols
{
    public static async Task<Result<Solution>> RunAsync(OperationContext ctx, IReadOnlyList<SymbolRename> renames, CancellationToken ct)
    {
        var original = ctx.Lease.Solution;
        var symbols = new List<ISymbol>();
        var refusals = new List<(int, Error)>();
        for (var i = 0; i < renames.Count; i++)
        {
            var symbol = await ResolveAsync(ctx, renames[i], ct);
            if (symbol.IsFailure) refusals.Add((i, symbol.Error!));
            else if (symbols.Find(s => SymbolEqualityComparer.Default.Equals(s, symbol.Value)) is { } twice) refusals.Add((i, Error.Of("refactoring.unsupported", $"'{twice.Name}' is renamed twice.")));
            else symbols.Add(symbol.Value);
        }
        if (refusals.Count > 0) return Result<Solution>.Fail(Batch.Refused(refusals, renames.Count));
        if (renames.Count == 1) return await Renamer.RenameSymbolAsync(original, symbols[0], new SymbolRenameOptions(), renames[0].NewName, ct);

        // ---- mark the declarations
        var solution = original;
        var marks = new List<(DocumentId Document, SyntaxAnnotation Mark)>();
        var nodes = new Dictionary<DocumentId, List<(SyntaxNode Node, SyntaxAnnotation Mark)>>();
        for (var i = 0; i < symbols.Count; i++)
        {
            var declared = symbols[i].DeclaringSyntaxReferences.Select(r => (Reference: r, Document: original.GetDocument(r.SyntaxTree)))
                .FirstOrDefault(d => d.Document is not null and not SourceGeneratedDocument);
            if (declared.Document is null) { refusals.Add((i, Error.Of("refactoring.unsupported", $"'{symbols[i].Name}' is not declared in a source file of the workspace."))); continue; }
            var mark = new SyntaxAnnotation();
            marks.Add((declared.Document.Id, mark));
            if (!nodes.TryGetValue(declared.Document.Id, out var list)) nodes[declared.Document.Id] = list = [];
            list.Add((await declared.Reference.GetSyntaxAsync(ct), mark));
        }
        if (refusals.Count > 0) return Result<Solution>.Fail(Batch.Refused(refusals, renames.Count));
        foreach (var (id, list) in nodes)
        {
            var root = (await original.GetDocument(id)!.GetSyntaxRootAsync(ct))!;
            var byNode = list.ToLookup(x => x.Node, x => x.Mark);
            solution = solution.WithDocumentSyntaxRoot(id, root.ReplaceNodes(byNode.Select(g => g.Key), (old, now) => now.WithAdditionalAnnotations(byNode[old])));
        }

        // ---- a name that another symbol of the call still has is taken last
        var left = Enumerable.Range(0, renames.Count).ToList();
        while (left.Count > 0)
        {
            var next = left.FindIndex(i => !left.Any(o => o != i && symbols[o].Name == renames[i].NewName));
            if (next < 0)
                return Result<Solution>.Fail("refactoring.unsupported", $"{string.Join(", ", left.Select(i => $"'{symbols[i].Name}'"))} swap their names; rename one of them to a temporary name in a call of its own first.");
            var index = left[next];
            left.RemoveAt(next);
            if (await FindAsync(solution, marks[index], symbols[index], ct) is not { } current)
                return Result<Solution>.Fail("refactoring.failed", $"'{symbols[index].Name}' was not found again after the renames before it; rename it in a call of its own.");
            solution = await Renamer.RenameSymbolAsync(solution, current, new SymbolRenameOptions(), renames[index].NewName, ct);
        }
        return await NewErrorAsync(original, solution, ct) is { } error
            ? Result<Solution>.Fail("refactoring.invalid_result", $"These renames together would introduce a compile error ({error.Id}: {error.GetMessage()}); not generated.")
            : solution;
    }

    private static async Task<Result<ISymbol>> ResolveAsync(OperationContext ctx, SymbolRename rename, CancellationToken ct) =>
        SyntaxFacts.IsValidIdentifier(rename.NewName)
            ? await SymbolResolver.ResolveAsync(ctx, rename.Symbol, ct)
            : Result<ISymbol>.Fail("refactoring.invalid_name", $"'{rename.NewName}' is not a valid identifier.");

    private static async Task<ISymbol?> FindAsync(Solution solution, (DocumentId Document, SyntaxAnnotation Mark) mark, ISymbol original, CancellationToken ct)
    {
        var document = solution.GetDocument(mark.Document)!;
        if ((await document.GetSyntaxRootAsync(ct))!.GetAnnotatedNodes(mark.Mark).FirstOrDefault() is not { } node) return null;
        var symbol = (await document.GetSemanticModelAsync(ct))!.GetDeclaredSymbol(node, ct);
        // The parameter of a record declares its property as well.
        if (original is IPropertySymbol && symbol is IParameterSymbol { ContainingSymbol.ContainingType: { } record })
            symbol = record.GetMembers(symbol.Name).OfType<IPropertySymbol>().FirstOrDefault();
        return symbol?.Kind == original.Kind ? symbol : null;
    }

    /// <summary>Compares the number of errors per id: the messages of errors that were there before may contain a renamed symbol.</summary>
    private static async Task<Diagnostic?> NewErrorAsync(Solution before, Solution after, CancellationToken ct)
    {
        foreach (var change in after.GetChanges(before).GetProjectChanges())
        {
            var now = (await change.NewProject.GetCompilationAsync(ct))?.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (now is not { Count: > 0 }) continue;
            var old = (await change.OldProject.GetCompilationAsync(ct))?.GetDiagnostics(ct).Where(d => d.Severity == DiagnosticSeverity.Error).CountBy(d => d.Id).ToDictionary() ?? [];
            if (now.GroupBy(d => d.Id).FirstOrDefault(g => g.Count() > old.GetValueOrDefault(g.Key)) is { } more) return more.Last();
        }
        return null;
    }
}
