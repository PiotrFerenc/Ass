using Ass.Application.Models;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;

namespace Ass.Infrastructure.Refactoring.Internal;

internal static class SymbolResolver
{
    /// <summary>Resolves a SymbolRef (1-based line/column, or a qualified name) to a symbol.</summary>
    public static async Task<Result<ISymbol>> ResolveAsync(OperationContext ctx, SymbolRef reference, CancellationToken ct)
    {
        if (reference.Path is not null && reference.Line is int line)
        {
            var docResult = ctx.GetDocument(reference.Path);
            if (docResult.IsFailure) return Result<ISymbol>.Fail(docResult.Error!);
            var doc = docResult.Value;
            var text = await doc.GetTextAsync(ct);
            if (line < 1 || line > text.Lines.Count)
                return Result<ISymbol>.Fail("symbol.invalid_position", $"Line {line} is out of range.");
            var textLine = text.Lines[line - 1];
            var column = Math.Clamp(reference.Column ?? 1, 1, Math.Max(1, textLine.Span.Length + 1));
            var position = Math.Min(textLine.Start + column - 1, text.Length);
            var symbol = await SymbolFinder.FindSymbolAtPositionAsync(doc, position, ct);
            if (symbol is null && position > textLine.Start)
                symbol = await SymbolFinder.FindSymbolAtPositionAsync(doc, position - 1, ct);
            return symbol is null
                ? Result<ISymbol>.Fail("symbol.not_found", "No symbol at the given position.")
                : Result<ISymbol>.Ok(symbol.OriginalDefinition);
        }

        if (!string.IsNullOrWhiteSpace(reference.QualifiedName))
        {
            var name = reference.QualifiedName!.Trim();
            foreach (var project in ctx.Lease.Solution.Projects)
            {
                var compilation = await project.GetCompilationAsync(ct);
                if (compilation is null) continue;
                var type = compilation.GetTypeByMetadataName(name);
                if (type is not null) return Result<ISymbol>.Ok(type);
                var dot = name.LastIndexOf('.');
                if (dot > 0)
                {
                    var owner = compilation.GetTypeByMetadataName(name[..dot]);
                    var members = owner?.GetMembers(name[(dot + 1)..]);
                    if (members is { Length: 1 }) return Result<ISymbol>.Ok(members.Value[0]);
                    if (members is { Length: > 1 })
                        return Result<ISymbol>.Fail("symbol.ambiguous", $"'{name}' has {members.Value.Length} overloads; use path+line+column.");
                }
            }
        }
        return Result<ISymbol>.Fail("symbol.not_found", "Symbol could not be resolved.");
    }
}
