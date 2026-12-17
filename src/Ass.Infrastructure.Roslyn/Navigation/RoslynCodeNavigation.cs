using SymbolInfo = Ass.Application.Models.SymbolInfo;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Roslyn.Navigation;

internal sealed partial class RoslynCodeNavigation(IWorkspaceService workspace, IWorkspaceRoot root, ILogger<RoslynCodeNavigation> log) : ICodeNavigation
{
    public async Task<Result<IReadOnlyList<SymbolInfo>>> FindSymbolsAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query)) { return Result<IReadOnlyList<SymbolInfo>>.Fail("symbol.empty_query", "Query must not be empty."); }
        try
        {
            await using var lease = await workspace.AcquireAsync(WorkspaceScope.WholeSolution, ct).ConfigureAwait(false);
            var q = query.Trim();
            var found = await SymbolFinder.FindSourceDeclarationsWithPatternAsync(lease.Solution, q, SymbolFilter.TypeAndMember, ct).ConfigureAwait(false);
            var ordered = found
                .Where(s => !s.IsImplicitlyDeclared)
                .OrderBy(s => string.Equals(s.Name, q, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(s => s is INamedTypeSymbol ? 0 : 1)
                .ThenBy(s => s.ToDisplayString(), StringComparer.Ordinal)
                .ToList();
            var list = ordered.Take(Mapping.MaxSymbols).Select(s => Mapping.ToSymbolInfo(s, root)).ToList();
            if (ordered.Count > list.Count) { list.Add(Mapping.TruncatedSymbol(list.Count, ordered.Count)); }
            return Result<IReadOnlyList<SymbolInfo>>.Ok(list);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("FindSymbols failed: {Message}", ex.Message); return Mapping.FromException<IReadOnlyList<SymbolInfo>>(ex); }
    }

    public async Task<Result<SymbolInfo>> GoToDefinitionAsync(SymbolRef symbol, CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.AcquireAsync(SymbolResolver.ScopeFor(symbol), ct).ConfigureAwait(false);
            var resolved = await SymbolResolver.ResolveAsync(symbol, lease, root, ct).ConfigureAwait(false);
            return resolved.IsFailure ? Result<SymbolInfo>.Fail(resolved.Error!) : Mapping.ToSymbolInfo(resolved.Value.OriginalDefinition, root);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("GoToDefinition failed: {Message}", ex.Message); return Mapping.FromException<SymbolInfo>(ex); }
    }

    public async Task<Result<IReadOnlyList<ReferenceInfo>>> FindReferencesAsync(SymbolRef symbol, CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.AcquireAsync(WorkspaceScope.WholeSolution, ct).ConfigureAwait(false);
            var resolved = await SymbolResolver.ResolveAsync(symbol, lease, root, ct).ConfigureAwait(false);
            if (resolved.IsFailure) { return Result<IReadOnlyList<ReferenceInfo>>.Fail(resolved.Error!); }
            var refs = await SymbolFinder.FindReferencesAsync(resolved.Value, lease.Solution, ct).ConfigureAwait(false);
            var all = refs.SelectMany(r => r.Locations).Where(l => l.Location.IsInSource).ToList();
            var list = new List<ReferenceInfo>();
            foreach (var l in all.Take(Mapping.MaxReferences))
            {
                var loc = Mapping.ToLocation(l.Location, root)!;
                var text = await l.Document.GetTextAsync(ct).ConfigureAwait(false);
                var lineText = text.Lines[l.Location.GetLineSpan().StartLinePosition.Line].ToString().Trim();
                list.Add(new ReferenceInfo(loc, lineText.Length > 300 ? lineText[..300] : lineText));
            }
            if (all.Count > list.Count)
            {
                list.Add(new ReferenceInfo(new SourceLocation("", 0, 0, 0, 0), TruncationMarker.Message(list.Count, all.Count)));
            }
            return Result<IReadOnlyList<ReferenceInfo>>.Ok(list);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("FindReferences failed: {Message}", ex.Message); return Mapping.FromException<IReadOnlyList<ReferenceInfo>>(ex); }
    }

    public async Task<Result<IReadOnlyList<OutlineNode>>> GetOutlineAsync(string path, CancellationToken ct)
    {
        try
        {
            var resolved = root.Resolve(path);
            if (resolved.IsFailure) { return Result<IReadOnlyList<OutlineNode>>.Fail(resolved.Error!); }
            if (!File.Exists(resolved.Value)) { return Result<IReadOnlyList<OutlineNode>>.Fail("file.not_found", $"File '{path}' does not exist."); }
            var source = await File.ReadAllTextAsync(resolved.Value, ct).ConfigureAwait(false);
            return Result<IReadOnlyList<OutlineNode>>.Ok(OutlineBuilder.Build(source, ct));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return Mapping.FromException<IReadOnlyList<OutlineNode>>(ex); }
    }

    public async Task<Result<IReadOnlyList<SymbolInfo>>> GetTypeHierarchyAsync(SymbolRef type, CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.AcquireAsync(WorkspaceScope.WholeSolution, ct).ConfigureAwait(false);
            var resolved = await SymbolResolver.ResolveAsync(type, lease, root, ct).ConfigureAwait(false);
            if (resolved.IsFailure) { return Result<IReadOnlyList<SymbolInfo>>.Fail(resolved.Error!); }
            var sym = resolved.Value;
            var named = sym as INamedTypeSymbol ?? sym.ContainingType;
            if (named is null) { return Result<IReadOnlyList<SymbolInfo>>.Fail("symbol.not_a_type", $"'{sym.Name}' is not a type."); }

            var items = new List<SymbolInfo> { Mapping.ToSymbolInfo(named, root, "self") };
            for (var b = named.BaseType; b is not null && b.SpecialType != SpecialType.System_Object; b = b.BaseType)
            {
                items.Add(Mapping.ToSymbolInfo(b, root, "base"));
            }
            items.AddRange(named.AllInterfaces.Select(i => Mapping.ToSymbolInfo(i, root, "interface")));

            var derived = new List<ISymbol>();
            if (named.TypeKind == TypeKind.Interface)
            {
                derived.AddRange(await SymbolFinder.FindDerivedInterfacesAsync(named, lease.Solution, true, null, ct).ConfigureAwait(false));
                derived.AddRange(await SymbolFinder.FindImplementationsAsync(named, lease.Solution, null, ct).ConfigureAwait(false));
            }
            else
            {
                derived.AddRange(await SymbolFinder.FindDerivedClassesAsync(named, lease.Solution, true, null, ct).ConfigureAwait(false));
            }
            var derivedItems = derived.GroupBy(d => d.OriginalDefinition, SymbolEqualityComparer.Default).Select(g => g.First())
                .OrderBy(d => d.ToDisplayString(), StringComparer.Ordinal).ToList();
            items.AddRange(derivedItems.Take(Mapping.MaxSymbols).Select(d => Mapping.ToSymbolInfo(d, root, "derived")));
            if (derivedItems.Count > Mapping.MaxSymbols) { items.Add(Mapping.TruncatedSymbol(Mapping.MaxSymbols, derivedItems.Count)); }
            return Result<IReadOnlyList<SymbolInfo>>.Ok(items);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("TypeHierarchy failed: {Message}", ex.Message); return Mapping.FromException<IReadOnlyList<SymbolInfo>>(ex); }
    }
}
