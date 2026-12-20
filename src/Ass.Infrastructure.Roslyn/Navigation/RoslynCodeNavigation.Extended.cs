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
        .AddParameterOptions(SymbolDisplayParameterOptions.IncludeDefaultValue);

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

            var entries = new List<CallEntry>();
            var total = 0;
            void Add(CallEntry e) { total++; if (entries.Count < MaxCallEntries) { entries.Add(e); } }
            // Every further target costs a solution-wide search whose results could not be reported any more.
            bool Full() => entries.Count >= MaxCallEntries;
            var cutShort = false;

            var visited = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { sym.OriginalDefinition };
            var frontier = new List<ISymbol> { sym };
            for (var d = 1; d <= depth && frontier.Count > 0; d++)
            {
                var next = new List<ISymbol>();
                foreach (var target in frontier)
                {
                    if (Full()) { cutShort = true; break; }
                    var callers = await SymbolFinder.FindCallersAsync(target, lease.Solution, ct).ConfigureAwait(false);
                    foreach (var c in callers.OrderBy(c => c.CallingSymbol.ToDisplayString(), StringComparer.Ordinal))
                    {
                        var loc = c.Locations.Select(l => Mapping.ToLocation(l, root)).FirstOrDefault(l => l is not null);
                        Add(new CallEntry(d, "caller", c.CallingSymbol.ToDisplayString(), loc));
                        if (visited.Add(c.CallingSymbol.OriginalDefinition)) { next.Add(c.CallingSymbol); }
                    }
                }
                frontier = next;
            }

            if (includeCallees)
            {
                var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default) { sym.OriginalDefinition };
                var level = new List<ISymbol> { sym };
                for (var d = 1; d <= depth && level.Count > 0; d++)
                {
                    var next = new List<ISymbol>();
                    foreach (var owner in level)
                    {
                        if (Full()) { cutShort = true; break; }
                        foreach (var (callee, location) in await CalleesAsync(owner, lease.Solution, ct).ConfigureAwait(false))
                        {
                            Add(new CallEntry(d, "callee", callee.ToDisplayString(), location));
                            if (seen.Add(callee.OriginalDefinition)) { next.Add(callee); }
                        }
                    }
                    level = next;
                }
            }

            // Stopped early: the real total is unknown, but it must still say that the list is incomplete.
            if (cutShort && total <= entries.Count) { total = entries.Count + 1; }
            return Result<CallHierarchy>.Ok(new CallHierarchy(sym.ToDisplayString(), entries, total));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("CallHierarchy failed: {Message}", ex.Message); return Mapping.FromException<CallHierarchy>(ex); }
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
