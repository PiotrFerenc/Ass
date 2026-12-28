using Ass.Application.Common;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Roslyn.Search;

/// <summary>
/// Call sites and implementations of the best hits. An extra: it uses a solution that is loaded anyway, never waits for one, and gives
/// back what it has when the time is up.
/// </summary>
internal sealed class UsageLookup(IWorkspaceService workspace, IWorkspaceRoot root, ILogger log)
{
    private const int MaxReferences = 3;
    private const int MaxImplementations = 5;

    /// <summary>One entry per hit, null where nothing could be found out in time.</summary>
    public async Task<CodeSearchUsage?[]> FindAsync(IReadOnlyList<RankedHit> hits, TimeSpan budget, CancellationToken ct)
    {
        var found = new CodeSearchUsage?[hits.Count];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(budget);
        var token = limit.Token;
        // Not awaited past the budget: compiling a project notices a cancellation late. The lease is released when the work does stop.
        var work = Task.Run(() => FillAsync(hits, found, token), CancellationToken.None);
        try { await work.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
        return [.. found];
    }

    private async Task FillAsync(IReadOnlyList<RankedHit> hits, CodeSearchUsage?[] found, CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.TryAcquireLoadedAsync(ct).ConfigureAwait(false);
            if (lease is null) return;
            for (var i = 0; i < hits.Count; i++)
                if (await SymbolAsync(lease, hits[i], ct).ConfigureAwait(false) is { } symbol) found[i] = await UsageAsync(symbol, lease.Solution, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { log.LogDebug("Usages of code search hits failed: {Message}", ex.Message); }
    }

    /// <summary>The symbol declared at the hit's name; null when the loaded text differs there.</summary>
    private async Task<ISymbol?> SymbolAsync(IWorkspaceLease lease, RankedHit hit, CancellationToken ct)
    {
        var document = lease.FindDocument(Path.GetFullPath(Path.Combine(root.RootPath, hit.File.Path)));
        if (document is null) return null;
        var text = await document.GetTextAsync(ct).ConfigureAwait(false);
        var d = hit.Declaration;
        if (d.NameLine > text.Lines.Count || d.NameColumn > text.Lines[d.NameLine - 1].Span.Length) return null;
        var tree = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var token = tree!.FindToken(text.Lines[d.NameLine - 1].Start + d.NameColumn - 1);
        if (!token.IsKind(SyntaxKind.IdentifierToken) || token.ValueText != d.Name) return null;
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        return token.Parent is null ? null : model!.GetDeclaredSymbol(token.Parent, ct);
    }

    private async Task<CodeSearchUsage> UsageAsync(ISymbol symbol, Solution solution, CancellationToken ct)
    {
        var implementations = new List<ISymbol>();
        if (symbol is INamedTypeSymbol { TypeKind: TypeKind.Interface } contract)
            implementations.AddRange(await SymbolFinder.FindImplementationsAsync(contract, solution, true, null, ct).ConfigureAwait(false));
        else if (symbol is INamedTypeSymbol { TypeKind: TypeKind.Class, IsSealed: false, IsStatic: false } type)
            implementations.AddRange(await SymbolFinder.FindDerivedClassesAsync(type, solution, true, null, ct).ConfigureAwait(false));
        else if (symbol is not INamedTypeSymbol && symbol.ContainingType?.TypeKind == TypeKind.Interface)
            implementations.AddRange(await SymbolFinder.FindImplementationsAsync(symbol, solution, null, ct).ConfigureAwait(false));
        else if (symbol.IsAbstract || symbol.IsVirtual || symbol.IsOverride)
            implementations.AddRange(await SymbolFinder.FindOverridesAsync(symbol, solution, null, ct).ConfigureAwait(false));
        var places = implementations.Select(s => (Symbol: s, Location: s.Locations.FirstOrDefault(l => l.IsInSource))).Where(x => x.Location is not null)
            .Select(x => new CodeSearchSite(Mapping.RelativePath(x.Location!.SourceTree!.FilePath, root), x.Location.GetLineSpan().StartLinePosition.Line + 1, x.Symbol.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)))
            .Distinct().OrderBy(s => TestCode.IsTest(s.Path)).ThenBy(s => s.Path, StringComparer.Ordinal).ThenBy(s => s.Line).ToList();

        // A project with several target frameworks has every document, and so every reference, several times.
        var references = (await SymbolFinder.FindReferencesAsync(symbol, solution, ct).ConfigureAwait(false)).SelectMany(r => r.Locations).Where(l => !l.IsImplicit && l.Document.FilePath is not null)
            .DistinctBy(l => (l.Document.FilePath, l.Location.SourceSpan))
            .Select(l => (l.Document, Path: Mapping.RelativePath(l.Document.FilePath!, root), l.Location.GetLineSpan().StartLinePosition.Line))
            .OrderBy(l => TestCode.IsTest(l.Path)).ThenBy(l => l.Path, StringComparer.Ordinal).ThenBy(l => l.Line).ToList();
        var shown = new List<CodeSearchSite>();
        // One per file first: callers in different places say more than three lines of the same method.
        foreach (var l in references.DistinctBy(l => l.Path).Concat(references).DistinctBy(l => (l.Path, l.Line)).Take(MaxReferences))
        {
            var text = await l.Document.GetTextAsync(ct).ConfigureAwait(false);
            shown.Add(new CodeSearchSite(l.Path, l.Line + 1, text.Lines[l.Line].ToString().Trim()));
        }
        return new CodeSearchUsage(references.Count, shown, places.Count, places.Take(MaxImplementations).ToList());
    }
}
