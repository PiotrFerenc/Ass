using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Text;

namespace Ass.Infrastructure.Roslyn.Navigation;

internal static class SymbolResolver
{
    private static readonly SymbolDisplayFormat Qualified = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType);

    public static WorkspaceScope ScopeFor(SymbolRef r) =>
        string.IsNullOrWhiteSpace(r.Path) ? WorkspaceScope.WholeSolution : WorkspaceScope.ProjectContaining(r.Path);

    public static async Task<Result<ISymbol>> ResolveAsync(SymbolRef r, IWorkspaceLease lease, IWorkspaceRoot root, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(r.Path) && r.Line is not null)
        {
            var resolved = root.Resolve(r.Path);
            if (resolved.IsFailure) { return Result<ISymbol>.Fail(resolved.Error!); }
            var doc = lease.FindDocument(resolved.Value);
            if (doc is null) { return Result<ISymbol>.Fail("symbol.file_not_in_workspace", $"'{r.Path}' is not part of the loaded workspace."); }
            var text = await doc.GetTextAsync(ct).ConfigureAwait(false);
            if (r.Line < 1 || r.Line > text.Lines.Count) { return Result<ISymbol>.Fail("symbol.bad_position", $"Line {r.Line} is out of range (1..{text.Lines.Count})."); }
            var line = text.Lines[r.Line.Value - 1];
            if (r.Column is not null)
            {
                var pos = line.Start + Math.Clamp(r.Column.Value - 1, 0, Math.Max(0, line.Span.Length));
                var s = await SymbolFinder.FindSymbolAtPositionAsync(doc, pos, ct).ConfigureAwait(false);
                return s is null ? Result<ISymbol>.Fail("symbol.not_found", $"No symbol at {r.Path}:{r.Line}:{r.Column}.") : Result<ISymbol>.Ok(s);
            }
            // No column: first identifier on the line that resolves to a symbol.
            var tree = await doc.GetSyntaxTreeAsync(ct).ConfigureAwait(false);
            var rootNode = await tree!.GetRootAsync(ct).ConfigureAwait(false);
            foreach (var token in rootNode.DescendantTokens(line.Span).Where(t => t.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.IdentifierToken)))
            {
                var s = await SymbolFinder.FindSymbolAtPositionAsync(doc, token.SpanStart, ct).ConfigureAwait(false);
                if (s is not null) { return Result<ISymbol>.Ok(s); }
            }
            return Result<ISymbol>.Fail("symbol.not_found", $"No symbol on {r.Path}:{r.Line}.");
        }

        if (!string.IsNullOrWhiteSpace(r.QualifiedName))
        {
            return await ResolveByNameCachedAsync(r.QualifiedName.Trim(), lease.Solution, ct).ConfigureAwait(false);
        }
        return Result<ISymbol>.Fail("symbol.bad_reference", "Provide either path+line(+column) or a qualified name.");
    }

    /// <summary>
    /// Answers per solution snapshot. A <see cref="Solution"/> never changes, so what a name resolved to (or that it
    /// resolved to nothing) holds for as long as that instance is the current one; the workspace hands out the same
    /// instance until a file changes. The table drops a snapshot's answers together with the snapshot.
    /// </summary>
    private static readonly ConditionalWeakTable<Solution, NameCache> Caches = new();

    /// <summary>Test seam: how many names were actually looked up (not answered from the cache) in this snapshot.</summary>
    internal static int LookupsIn(Solution solution) => Caches.TryGetValue(solution, out var cache) ? cache.Lookups : 0;

    private static async Task<Result<ISymbol>> ResolveByNameCachedAsync(string name, Solution solution, CancellationToken ct)
    {
        var cache = Caches.GetValue(solution, static _ => new NameCache());
        if (cache.TryGet(name, out var known)) { return known; }
        // A cancelled lookup throws and leaves nothing behind; two concurrent lookups of one name both compute the same answer.
        var result = await ResolveByNameAsync(name, solution, ct).ConfigureAwait(false);
        cache.Add(name, result);
        return result;
    }

    /// <summary>
    /// Looks a qualified name up in the whole solution. Overloads: the first declaration is returned (the trailing
    /// "(…)" of a name is ignored), because navigation only needs a place to start from. The refactoring resolver
    /// (Ass.Infrastructure.Refactoring.Internal.SymbolResolver) fails with symbol.ambiguous instead, since it is about
    /// to change exactly one symbol. The difference is deliberate; do not unify them.
    /// </summary>
    private static async Task<Result<ISymbol>> ResolveByNameAsync(string name, Solution solution, CancellationToken ct)
    {
        var bare = name.Contains('(') ? name[..name.IndexOf('(')] : name;
        // Source declarations first: the finder consults the declaration index and compiles only the projects that
        // declare the last segment at all. Looking the name up as a metadata type in every project (below) compiles them all.
        var last = bare[(bare.LastIndexOf('.') + 1)..];
        var matches = new List<ISymbol>();
        foreach (var project in solution.Projects)
        {
            ct.ThrowIfCancellationRequested();
            var found = await SymbolFinder.FindSourceDeclarationsAsync(project, n => n == last, SymbolFilter.TypeAndMember, ct).ConfigureAwait(false);
            matches.AddRange(found.Where(s => s.ToDisplayString(Qualified) == bare));
        }
        var distinct = matches.GroupBy(s => s.OriginalDefinition, SymbolEqualityComparer.Default).Select(g => g.First()).ToList();
        if (distinct.Count > 0)
        {
            // a type wins over a member of the same name, as the metadata lookup used to; overloads: first declaration
            return Result<ISymbol>.Ok(distinct.FirstOrDefault(s => s is INamedTypeSymbol) ?? distinct[0]);
        }

        // Not declared in source under that spelling: a type from a referenced assembly, or a metadata-style name (A+B, A`1).
        // The first project that knows the type wins, so a hit stops there. A miss has to ask every project, and there is
        // no sound way around the compilations: a type may be declared by a source generator (every SDK project has
        // some), which no document and therefore no declaration index shows, and whether a referenced assembly's type
        // is returned depends on the ambiguity rules of GetTypeByMetadataName. Roslyn keeps the compilations of a
        // snapshot, so only the first miss pays for them; after an edit only the changed project and its dependents do.
        foreach (var project in solution.Projects)
        {
            ct.ThrowIfCancellationRequested();
            var comp = await project.GetCompilationAsync(ct).ConfigureAwait(false);
            var type = comp?.GetTypeByMetadataName(bare);
            if (type is not null) { return Result<ISymbol>.Ok(type); }
        }
        return Result<ISymbol>.Fail("symbol.not_found", $"Symbol '{name}' not found.");
    }

    /// <summary>Bounded: a turn asks for a handful of names; past the limit the answers are simply looked up again.</summary>
    private sealed class NameCache
    {
        private const int Capacity = 256;
        private readonly ConcurrentDictionary<string, Result<ISymbol>> _answers = new(StringComparer.Ordinal);
        private int _lookups;

        public int Lookups => Volatile.Read(ref _lookups);

        public bool TryGet(string name, out Result<ISymbol> answer) => _answers.TryGetValue(name, out answer);

        public void Add(string name, Result<ISymbol> answer)
        {
            Interlocked.Increment(ref _lookups);
            if (_answers.Count >= Capacity) { _answers.Clear(); }
            _answers[name] = answer;
        }
    }
}
