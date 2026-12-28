using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.Extensions.Logging;
using SymbolInfo = Ass.Application.Models.SymbolInfo;

namespace Ass.Infrastructure.Roslyn.Navigation;

/// <summary>The two searches that can return far more than anyone wants to read: declarations by name and references of a symbol.</summary>
internal sealed partial class RoslynCodeNavigation
{
    internal const int MaxSnippets = 5;
    internal const int MaxSnippetLines = 40;
    private const int MaxSnippetLineChars = 200;
    private const int MaxLineChars = 300;

    public async Task<Result<IReadOnlyList<SymbolInfo>>> FindSymbolsAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) { return Result<IReadOnlyList<SymbolInfo>>.Fail("symbol.empty_query", "Query must not be empty."); }
        var found = await SearchSymbolsAsync(new SymbolSearch([query]), ct).ConfigureAwait(false);
        if (found.IsFailure) { return Result<IReadOnlyList<SymbolInfo>>.Fail(found.Error!); }
        var matches = found.Value[0];
        var list = matches.Hits.Select(h => h.Symbol).ToList();
        if (matches.Total > list.Count) { list.Add(Mapping.TruncatedSymbol(list.Count, matches.Total)); }
        return Result<IReadOnlyList<SymbolInfo>>.Ok(list);
    }

    public async Task<Result<IReadOnlyList<SymbolMatches>>> SearchSymbolsAsync(SymbolSearch search, CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.AcquireAsync(WorkspaceScope.WholeSolution, ct).ConfigureAwait(false);
            var places = new SolutionPlaces(lease.Solution, root);
            var filter = places.Filter(search.Path);
            if (filter.IsFailure) { return Result<IReadOnlyList<SymbolMatches>>.Fail(filter.Error!); }

            var groups = new List<(string Name, int Unfiltered, List<Declaration> Matches, Distribution Where)>();
            foreach (var name in search.Names.Select(n => n.Trim()))
            {
                var all = await DeclarationsAsync(lease.Solution, name, places, filter.Value, ct).ConfigureAwait(false);
                var matches = all.Where(d => filter.Value(d.Place) && IsKind(d.Symbol, search.Kind)).ToList();
                groups.Add((name, all.Count, matches, SolutionPlaces.Distribute((matches.Count > 0 ? matches : all).Select(d => d.Place).ToList())));
            }

            var code = search.IncludeCode ? await SnippetsAsync(groups.Select(g => g.Matches).ToList(), ct).ConfigureAwait(false) : [];
            return Result<IReadOnlyList<SymbolMatches>>.Ok(groups.Select(g => new SymbolMatches(g.Name, g.Matches.Count, g.Unfiltered,
                g.Matches.Take(Mapping.MaxSymbols).Select(d => new SymbolHit(
                    Mapping.ToSymbolInfo(d.Symbol, root) with { Location = Mapping.ToLocation(d.Location, root) }, code.GetValueOrDefault(d))).ToList(),
                g.Where)).ToList());
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("FindSymbols failed: {Message}", ex.Message); return Mapping.FromException<IReadOnlyList<SymbolMatches>>(ex); }
    }

    /// <summary>A found declaration; of a partial type the part that suits the search best. <paramref name="Exact"/>: the name itself, not just something similar.</summary>
    private sealed record Declaration(ISymbol Symbol, Location Location, Place Place, bool Exact);

    /// <summary>All declarations matching a name pattern, each once, best first.</summary>
    private static async Task<List<Declaration>> DeclarationsAsync(Solution solution, string name, SolutionPlaces places, Func<Place, bool> inScope, CancellationToken ct)
    {
        var last = name[(name.LastIndexOf('.') + 1)..];   // "OrderService.Place" matches the member; its type is only a condition
        var found = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(solution, name, SymbolFilter.TypeAndMember, ct).ConfigureAwait(false);

        // A multi-targeted project is in the solution once per target framework, so the finder returns each of its declarations once per
        // target; a file linked into several projects likewise. Same source position = same declaration. A partial type may start in
        // another file for another target, hence the second key; it only applies between targets, never inside one compilation.
        var positions = new HashSet<(string, int, string)>();
        var ids = new Dictionary<(string Project, string Id), IAssemblySymbol?>();
        var result = new List<Declaration>();
        foreach (var s in found.Where(s => !s.IsImplicitlyDeclared))
        {
            var best = s.Locations.Where(l => l.IsInSource).Select(l => (Location: l, Place: places.Of(l, s)))
                .OrderBy(x => inScope(x.Place) ? 0 : 1).ThenBy(x => x.Place.Generated ? 1 : 0).ThenBy(x => x.Place.Path, StringComparer.Ordinal).FirstOrDefault();
            if (best.Location is null) { continue; }
            var id = (best.Place.Project, s.GetDocumentationCommentId() ?? s.ToDisplayString());
            if (ids.TryGetValue(id, out var target) && !SymbolEqualityComparer.Default.Equals(target, s.ContainingAssembly)) { continue; }
            if (!positions.Add((best.Place.Path, best.Location.SourceSpan.Start, s.Name))) { continue; }
            ids.TryAdd(id, s.ContainingAssembly);
            result.Add(new Declaration(s, best.Location, best.Place, s.Name.Equals(last, StringComparison.OrdinalIgnoreCase)));
        }
        return result
            .OrderBy(d => d.Exact ? 0 : d.Symbol.Name.StartsWith(last, StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(d => d.Place.Generated ? 1 : 0)
            .ThenBy(d => d.Symbol is INamedTypeSymbol ? 0 : 1)
            .ThenBy(d => d.Place.Test ? 1 : 0)
            .ThenBy(d => d.Symbol.ToDisplayString(), StringComparer.Ordinal)
            .ThenBy(d => d.Place.Path, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsKind(ISymbol s, string? kind) => kind switch
    {
        null => true,
        "type" => s is INamedTypeSymbol,
        "method" => s is IMethodSymbol,
        "property" => s is IPropertySymbol,
        "field" => s is IFieldSymbol,
        "event" => s is IEventSymbol,
        _ => s is INamedTypeSymbol t && t.TypeKind.ToString().Equals(kind, StringComparison.OrdinalIgnoreCase),
    };

    /// <summary>
    /// Source of the best few declarations, in turns over the names so that each gets its best one. Declarations that only resemble the
    /// name get none, unless nothing is called exactly that: then the best guess does.
    /// </summary>
    private async Task<Dictionary<Declaration, SourceSnippet>> SnippetsAsync(IReadOnlyList<List<Declaration>> groups, CancellationToken ct)
    {
        var wanted = groups.Select(g => g.Count > 0 && !g[0].Exact ? g.Take(1).ToList() : g.Where(d => d.Exact).Take(MaxSnippets).ToList()).ToList();
        var result = new Dictionary<Declaration, SourceSnippet>(ReferenceEqualityComparer.Instance);
        foreach (var d in Enumerable.Range(0, MaxSnippets).SelectMany(i => wanted.Where(w => i < w.Count).Select(w => w[i])))
        {
            if (result.Count == MaxSnippets) { break; }
            var snippet = await SnippetAsync(d, ct).ConfigureAwait(false);
            // A constructor or nested declaration inside something already shown would only repeat it.
            if (!result.Values.Any(r => r.Path == snippet.Path && r.StartLine <= snippet.StartLine && snippet.EndLine < r.StartLine + r.Lines.Count)) { result[d] = snippet; }
        }
        return result;
    }

    private static async Task<SourceSnippet> SnippetAsync(Declaration d, CancellationToken ct)
    {
        var tree = d.Location.SourceTree!;
        var node = (await tree.GetRootAsync(ct).ConfigureAwait(false)).FindNode(d.Location.SourceSpan);
        // A field or event is declared by its declarator; the type and the modifiers are on the statement around it.
        var declaration = node.AncestorsAndSelf().FirstOrDefault(n => n is MemberDeclarationSyntax or ParameterSyntax) ?? node;
        var text = await tree.GetTextAsync(ct).ConfigureAwait(false);
        var first = text.Lines.GetLineFromPosition(declaration.SpanStart).LineNumber;
        var last = text.Lines.GetLineFromPosition(declaration.Span.End).LineNumber;
        var lines = Enumerable.Range(first, Math.Min(MaxSnippetLines, last - first + 1)).Select(i => Clip(text.Lines[i].ToString().TrimEnd(), MaxSnippetLineChars)).ToList();
        return new SourceSnippet(d.Place.Path, first + 1, last + 1, lines);
    }

    public async Task<Result<ReferenceList>> FindReferencesAsync(SymbolRef symbol, string? within, CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.AcquireAsync(WorkspaceScope.WholeSolution, ct).ConfigureAwait(false);
            var places = new SolutionPlaces(lease.Solution, root);
            var filter = places.Filter(within);
            if (filter.IsFailure) { return Result<ReferenceList>.Fail(filter.Error!); }
            var resolved = await SymbolResolver.ResolveAsync(symbol, lease, root, ct).ConfigureAwait(false);
            if (resolved.IsFailure) { return Result<ReferenceList>.Fail(resolved.Error!); }

            var refs = await SymbolFinder.FindReferencesAsync(resolved.Value, lease.Solution, ct).ConfigureAwait(false);
            // One entry per source position: a multi-targeted project reports each reference once per target framework, and a type and its
            // constructor are both referenced by the same "new T()".
            var all = refs.SelectMany(r => r.Locations).Where(l => l.Location.IsInSource)
                .Select(l => (l.Location, Place: places.Of(l.Location)))
                .DistinctBy(x => (x.Place.Path, x.Location.SourceSpan)).ToList();
            var matches = all.Where(x => filter.Value(x.Place)).ToList();

            var items = new List<ReferenceInfo>();
            foreach (var (location, _) in Spread(matches).Take(Mapping.MaxReferences))
            {
                var text = await location.SourceTree!.GetTextAsync(ct).ConfigureAwait(false);
                items.Add(new ReferenceInfo(Mapping.ToLocation(location, root)!, Clip(text.Lines[location.GetLineSpan().StartLinePosition.Line].ToString().Trim(), MaxLineChars)));
            }
            return new ReferenceList(resolved.Value.ToDisplayString(), matches.Count, all.Count, items,
                SolutionPlaces.Distribute((matches.Count > 0 ? matches : all).Select(x => x.Place).ToList()));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("FindReferences failed: {Message}", ex.Message); return Mapping.FromException<ReferenceList>(ex); }
    }

    /// <summary>
    /// Orders references so that every prefix is a fair sample: the projects take turns (production code before tests, generated code
    /// last, then the project with the most references), and inside a project its files do.
    /// </summary>
    private static IEnumerable<(Location Location, Place Place)> Spread(IReadOnlyCollection<(Location Location, Place Place)> references) =>
        references.GroupBy(x => (x.Place.Project, x.Place.Generated))
            .OrderBy(g => g.Key.Generated ? 1 : 0).ThenBy(g => g.First().Place.Test ? 1 : 0).ThenByDescending(g => g.Count()).ThenBy(g => g.Key.Project, StringComparer.Ordinal)
            .SelectMany((project, rank) => project
                .GroupBy(x => x.Place.Path).OrderBy(f => f.Key, StringComparer.Ordinal)
                .SelectMany(file => file.OrderBy(x => x.Location.SourceSpan.Start).Select((x, turn) => (x, turn)))
                .OrderBy(x => x.turn)                                  // stable: files stay in path order inside a turn
                .Select((x, turn) => (x.x, turn, rank)))
            .OrderBy(x => x.x.Place.Generated ? 1 : 0).ThenBy(x => x.turn).ThenBy(x => x.rank).Select(x => x.x);

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max] + "...";
}
