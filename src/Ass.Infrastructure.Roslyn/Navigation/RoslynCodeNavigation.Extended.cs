using System.Xml.Linq;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.Extensions.Logging;
using SymbolInfo = Ass.Application.Models.SymbolInfo;

namespace Ass.Infrastructure.Roslyn.Navigation;

internal sealed partial class RoslynCodeNavigation
{
    private const int MaxCallEntries = 150;
    private const int MaxMembers = 300;

    private static readonly SymbolDisplayFormat MemberFormat = SymbolDisplayFormat.CSharpShortErrorMessageFormat
        .AddMemberOptions(SymbolDisplayMemberOptions.IncludeAccessibility | SymbolDisplayMemberOptions.IncludeType
            | SymbolDisplayMemberOptions.IncludeParameters | SymbolDisplayMemberOptions.IncludeModifiers
            | SymbolDisplayMemberOptions.IncludeConstantValue)
        // IncludeName is needed for the default value too: Roslyn prints "= value" only next to a parameter name.
        .AddParameterOptions(SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeDefaultValue);

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.CSharpErrorMessageFormat;

    public async Task<Result<IReadOnlyList<SymbolInfo>>> FindImplementationsAsync(SymbolRef symbol, CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.AcquireAsync(WorkspaceScope.WholeSolution, ct).ConfigureAwait(false);
            var resolved = await SymbolResolver.ResolveAsync(symbol, lease, root, ct).ConfigureAwait(false);
            if (resolved.IsFailure) { return Result<IReadOnlyList<SymbolInfo>>.Fail(resolved.Error!); }
            var sym = resolved.Value;
            var found = new List<ISymbol>();

            if (sym is INamedTypeSymbol type)
            {
                if (type.TypeKind == TypeKind.Interface)
                {
                    found.AddRange(await SymbolFinder.FindImplementationsAsync(type, lease.Solution, null, ct).ConfigureAwait(false));
                    found.AddRange(await SymbolFinder.FindDerivedInterfacesAsync(type, lease.Solution, true, null, ct).ConfigureAwait(false));
                }
                else if (type.IsAbstract || !type.IsSealed)
                {
                    found.AddRange(await SymbolFinder.FindDerivedClassesAsync(type, lease.Solution, true, null, ct).ConfigureAwait(false));
                }
            }
            else if (sym is IMethodSymbol or IPropertySymbol or IEventSymbol)
            {
                var isAbstractOrVirtual = sym.IsAbstract || sym.IsVirtual || sym.IsOverride || sym.ContainingType?.TypeKind == TypeKind.Interface;
                if (!isAbstractOrVirtual)
                {
                    return Result<IReadOnlyList<SymbolInfo>>.Fail("symbol.not_overridable",
                        $"'{sym.Name}' is not an interface, abstract or virtual member, so it has no implementations or overrides.");
                }
                found.AddRange(await SymbolFinder.FindImplementationsAsync(sym, lease.Solution, null, ct).ConfigureAwait(false));
                found.AddRange(await SymbolFinder.FindOverridesAsync(sym, lease.Solution, null, ct).ConfigureAwait(false));
            }
            else
            {
                return Result<IReadOnlyList<SymbolInfo>>.Fail("symbol.not_overridable", $"'{sym.Name}' ({sym.Kind}) cannot have implementations.");
            }

            var items = found.Where(f => !f.IsImplicitlyDeclared && !SymbolEqualityComparer.Default.Equals(f.OriginalDefinition, sym.OriginalDefinition))
                .GroupBy(f => f.OriginalDefinition, SymbolEqualityComparer.Default).Select(g => g.First())
                .OrderBy(f => f.ToDisplayString(), StringComparer.Ordinal).ToList();
            var list = items.Take(Mapping.MaxSymbols).Select(f => Mapping.ToSymbolInfo(f, root)).ToList();
            if (items.Count > list.Count) { list.Add(Mapping.TruncatedSymbol(list.Count, items.Count)); }
            return Result<IReadOnlyList<SymbolInfo>>.Ok(list);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("FindImplementations failed: {Message}", ex.Message); return Mapping.FromException<IReadOnlyList<SymbolInfo>>(ex); }
    }

    public async Task<Result<CallHierarchy>> GetCallHierarchyAsync(SymbolRef method, int depth, bool includeCallees, CancellationToken ct)
    {
        try
        {
            depth = Math.Clamp(depth, 1, 3);
            await using var lease = await workspace.AcquireAsync(WorkspaceScope.WholeSolution, ct).ConfigureAwait(false);
            var resolved = await SymbolResolver.ResolveAsync(method, lease, root, ct).ConfigureAwait(false);
            if (resolved.IsFailure) { return Result<CallHierarchy>.Fail(resolved.Error!); }
            var sym = resolved.Value;
            if (sym is not (IMethodSymbol or IPropertySymbol))
            {
                return Result<CallHierarchy>.Fail("symbol.not_a_method", $"'{sym.Name}' ({sym.Kind}) is not a method or property.");
            }

            // Callees first although they are listed second: they cost no solution-wide search, and how many there are
            // decides how much of the limit the callers may use (and so how many caller searches are worth running).
            var callees = new CallDirection("callee", MaxCallEntries);
            if (includeCallees)
            {
                var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { sym.OriginalDefinition };
                var level = new List<ISymbol> { sym };
                for (var d = 1; d <= depth && level.Count > 0; d++)
                {
                    var next = new List<ISymbol>();
                    foreach (var owner in level)
                    {
                        if (callees.Full) { callees.CutShort = true; break; }
                        foreach (var (callee, location) in await CalleesAsync(owner, lease.Solution, ct).ConfigureAwait(false))
                        {
                            callees.Add(new CallEntry(d, callees.Name, callee.ToDisplayString(), location));
                            if (seen.Add(callee.OriginalDefinition)) { next.Add(callee); }
                        }
                    }
                    level = next;
                }
            }

            // Every further target costs a solution-wide search, so the callers stop at what can still be reported.
            var callers = new CallDirection("caller", CallerShare(MaxCallEntries, includeCallees, callees.Entries.Count));
            var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { sym.OriginalDefinition };
            var frontier = new List<ISymbol> { sym };
            for (var d = 1; d <= depth && frontier.Count > 0; d++)
            {
                var next = new List<ISymbol>();
                foreach (var target in frontier)
                {
                    if (callers.Full) { callers.CutShort = true; break; }
                    var found = await SymbolFinder.FindCallersAsync(target, lease.Solution, ct).ConfigureAwait(false);
                    foreach (var c in found.OrderBy(c => c.CallingSymbol.ToDisplayString(), StringComparer.Ordinal))
                    {
                        var loc = c.Locations.Select(l => Mapping.ToLocation(l, root)).FirstOrDefault(l => l is not null);
                        callers.Add(new CallEntry(d, callers.Name, c.CallingSymbol.ToDisplayString(), loc));
                        if (visited.Add(c.CallingSymbol.OriginalDefinition)) { next.Add(c.CallingSymbol); }
                    }
                }
                frontier = next;
            }

            var entries = new List<CallEntry>();
            var total = 0;
            var left = MaxCallEntries;
            foreach (var direction in new[] { callers, callees })
            {
                var shown = Math.Min(direction.Entries.Count, left);
                left -= shown;
                entries.AddRange(direction.Entries.Take(shown));
                total += direction.Found;
                if (direction.Marker(shown) is { } marker) { entries.Add(marker); total++; }
            }
            // The markers are counted on both sides, so total - entries.Count is the number of calls found but not listed.
            return Result<CallHierarchy>.Ok(new CallHierarchy(sym.ToDisplayString(), entries, total));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("CallHierarchy failed: {Message}", ex.Message); return Mapping.FromException<CallHierarchy>(ex); }
    }

    /// <summary>
    /// How many of the <paramref name="limit"/> entries the callers may take: all of them when no callees are listed,
    /// otherwise half plus whatever the callees leave unused. The callees then get what the callers did not need, so
    /// neither direction can crowd the other out and nothing of the limit is wasted.
    /// </summary>
    internal static int CallerShare(int limit, bool includeCallees, int calleeCount) =>
        includeCallees ? Math.Max(limit - limit / 2, limit - calleeCount) : limit;

    /// <summary>The calls found in one direction; holds at most <paramref name="capacity"/> of them but counts all.</summary>
    private sealed class CallDirection(string name, int capacity)
    {
        public string Name => name;
        public List<CallEntry> Entries { get; } = [];
        /// <summary>Everything the searches that did run returned, listed or not.</summary>
        public int Found { get; private set; }
        /// <summary>Deeper levels were not searched at all, so <see cref="Found"/> is only a lower bound.</summary>
        public bool CutShort { get; set; }
        public bool Full => Entries.Count >= capacity;

        public void Add(CallEntry e) { Found++; if (!Full) { Entries.Add(e); } }

        /// <summary>
        /// The entry that closes an incomplete direction (depth 0, no location; real entries start at depth 1), so the
        /// reader sees which of the two lists was cut and not just that the output as a whole was.
        /// </summary>
        public CallEntry? Marker(int shown)
        {
            if (shown >= Found && !CutShort) { return null; }
            var found = CutShort ? $"at least {Found}" : Found.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var why = CutShort ? "; deeper levels were not searched" : "";
            return new CallEntry(0, name, $"[{name}s truncated: showing {shown} of {found}{why}; reduce depth or query a more specific symbol]", null);
        }
    }

    private async Task<List<(ISymbol Callee, SourceLocation? Location)>> CalleesAsync(ISymbol owner, Solution solution, CancellationToken ct)
    {
        var result = new List<(ISymbol, SourceLocation?)>();
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        foreach (var syntaxRef in owner.DeclaringSyntaxReferences)
        {
            var doc = solution.GetDocument(syntaxRef.SyntaxTree);
            if (doc is null) { continue; }
            var model = await doc.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (model is null) { continue; }
            var node = await syntaxRef.GetSyntaxAsync(ct).ConfigureAwait(false);
            foreach (var n in node.DescendantNodes().Where(n => n is InvocationExpressionSyntax or ObjectCreationExpressionSyntax or ImplicitObjectCreationExpressionSyntax))
            {
                var callee = model.GetSymbolInfo(n, ct).Symbol;
                if (callee is IMethodSymbol { MethodKind: not MethodKind.LocalFunction } m && seen.Add(m.OriginalDefinition))
                {
                    result.Add((m, Mapping.ToLocation(n.GetLocation(), root)));
                }
            }
        }
        return result;
    }

    public async Task<Result<SymbolDetails>> GetSymbolDetailsAsync(SymbolRef symbol, CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.AcquireAsync(SymbolResolver.ScopeFor(symbol), ct).ConfigureAwait(false);
            var resolved = await SymbolResolver.ResolveAsync(symbol, lease, root, ct).ConfigureAwait(false);
            if (resolved.IsFailure) { return Result<SymbolDetails>.Fail(resolved.Error!); }
            var s = resolved.Value;
            var kind = s is INamedTypeSymbol t ? t.TypeKind.ToString() : s.Kind.ToString();
            var ns = s.ContainingNamespace is { IsGlobalNamespace: false } cn ? cn.ToDisplayString() : null;
            var attrs = s.GetAttributes().Select(a => a.ToString() ?? a.AttributeClass?.Name ?? "?").ToList();
            var details = new SymbolDetails(s.Name, kind, s.ToDisplayString(MemberFormat), s.DeclaredAccessibility.ToString(), Modifiers(s), attrs,
                Summary(s), s.ContainingType?.ToDisplayString(TypeFormat), ns, s.ContainingAssembly?.Name,
                Mapping.ToLocation(s.Locations.FirstOrDefault(l => l.IsInSource), root));
            return Result<SymbolDetails>.Ok(details);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("GetSymbolInfo failed: {Message}", ex.Message); return Mapping.FromException<SymbolDetails>(ex); }
    }

    public async Task<Result<TypeMembers>> GetTypeMembersAsync(string qualifiedTypeName, bool includeInherited, bool includeNonPublic, CancellationToken ct)
    {
        try
        {
            await using var lease = await workspace.AcquireAsync(WorkspaceScope.WholeSolution, ct).ConfigureAwait(false);
            var resolved = await SymbolResolver.ResolveAsync(new SymbolRef(null, null, null, qualifiedTypeName), lease, root, ct).ConfigureAwait(false);
            if (resolved.IsFailure) { return Result<TypeMembers>.Fail(resolved.Error!); }
            if (resolved.Value is not INamedTypeSymbol type)
            {
                return Result<TypeMembers>.Fail("symbol.not_a_type", $"'{qualifiedTypeName}' is not a type.");
            }

            var members = new List<ISymbol>();
            var chain = new List<INamedTypeSymbol> { type };
            if (includeInherited)
            {
                for (var b = type.BaseType; b is not null && b.SpecialType != SpecialType.System_Object; b = b.BaseType) { chain.Add(b); }
                if (type.TypeKind == TypeKind.Interface) { chain.AddRange(type.AllInterfaces); }
            }
            foreach (var t in chain)
            {
                members.AddRange(t.GetMembers().Where(m => Visible(m, includeNonPublic, ReferenceEquals(t, type))));
            }

            var ordered = members
                .OrderBy(m => KindOrder(m)).ThenBy(m => m.Name, StringComparer.Ordinal)
                .ThenBy(m => m.ToDisplayString(MemberFormat), StringComparer.Ordinal).ToList();
            var entries = ordered.Take(MaxMembers).Select(m => new MemberEntry(
                m is IMethodSymbol { MethodKind: MethodKind.Constructor } ? "Constructor" : m.Kind.ToString(),
                m.ToDisplayString(MemberFormat), m.DeclaredAccessibility.ToString(), m.ContainingType.ToDisplayString(TypeFormat))).ToList();
            return Result<TypeMembers>.Ok(new TypeMembers(type.ToDisplayString(TypeFormat), type.TypeKind.ToString(), type.ContainingAssembly?.Name, entries, ordered.Count));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("GetTypeMembers failed: {Message}", ex.Message); return Mapping.FromException<TypeMembers>(ex); }
    }

    private static bool Visible(ISymbol m, bool includeNonPublic, bool declaredOnRoot)
    {
        if (m.IsImplicitlyDeclared && m is not IMethodSymbol { MethodKind: MethodKind.Constructor }) { return false; }
        if (m is IMethodSymbol ms && (ms.MethodKind is MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove
            or MethodKind.EventRaise or MethodKind.Destructor or MethodKind.StaticConstructor)) { return false; }
        if (m is IMethodSymbol { MethodKind: MethodKind.Constructor } && !declaredOnRoot) { return false; }
        if (m is INamedTypeSymbol { IsImplicitlyDeclared: true }) { return false; }
        if (m.Name.StartsWith('<')) { return false; }
        if (includeNonPublic) { return true; }
        return m.DeclaredAccessibility is Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal;
    }

    private static int KindOrder(ISymbol m) => m switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor } => 0,
        IFieldSymbol => 1,
        IPropertySymbol => 2,
        IEventSymbol => 3,
        IMethodSymbol => 4,
        _ => 5
    };

    private static List<string> Modifiers(ISymbol s)
    {
        var list = new List<string>();
        if (s.IsStatic) { list.Add("static"); }
        if (s.IsAbstract) { list.Add("abstract"); }
        if (s.IsSealed && !(s is INamedTypeSymbol { TypeKind: TypeKind.Struct or TypeKind.Enum or TypeKind.Delegate })) { list.Add("sealed"); }
        if (s.IsVirtual) { list.Add("virtual"); }
        if (s.IsOverride) { list.Add("override"); }
        if (s.IsExtern) { list.Add("extern"); }
        switch (s)
        {
            case IFieldSymbol f:
                if (f.IsReadOnly) { list.Add("readonly"); }
                if (f.IsConst) { list.Add("const"); }
                break;
            case IMethodSymbol m:
                if (m.IsAsync) { list.Add("async"); }
                break;
            case INamedTypeSymbol t:
                if (t.IsReadOnly) { list.Add("readonly"); }
                if (t.IsRecord) { list.Add("record"); }
                break;
        }
        return list;
    }

    private static string? Summary(ISymbol s)
    {
        string? xml;
        try { xml = s.GetDocumentationCommentXml(expandIncludes: false); } catch (Exception) { return null; }
        if (string.IsNullOrWhiteSpace(xml)) { return null; }
        try
        {
            var el = XDocument.Parse("<root>" + xml.Replace("<?xml version=\"1.0\"?>", "") + "</root>").Descendants("summary").FirstOrDefault();
            if (el is null) { return null; }
            var text = string.Concat(el.Nodes().Select(n => n switch
            {
                XElement x when x.Attribute("cref") is { } c => c.Value[(c.Value.IndexOf(':') + 1)..],
                XElement x when x.Attribute("langword") is { } l => l.Value,
                XElement x when x.Attribute("name") is { } nm => nm.Value,
                XElement x => x.Value,
                _ => n.ToString()
            }));
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
            return text.Length == 0 ? null : text.Length > 600 ? text[..600] + "..." : text;
        }
        catch (Exception) { return null; }
    }
}
