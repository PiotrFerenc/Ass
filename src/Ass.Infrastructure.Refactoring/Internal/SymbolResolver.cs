using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Navigation;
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
            return await Names.ResolveAsync(reference.QualifiedName!.Trim(), ctx.Lease.Solution, ct);
        }
        return NotFound();
    }

    private static Result<ISymbol> NotFound() => Result<ISymbol>.Fail("symbol.not_found", "Symbol could not be resolved.");

    private static readonly SymbolNameCache Names = new(ResolveByNameAsync);

    /// <summary>Test seam, see <see cref="SymbolNameCache.LookupsIn"/>.</summary>
    internal static int LookupsIn(Solution solution) => Names.LookupsIn(solution);

    /// <summary>
    /// Looks a metadata name ("Ns.Type", "Ns.Outer+Inner", "Ns.Type`1") or "Ns.Type.Member" up, project by project.
    /// Projects that declare something with the name's last segment (or, for "Type.Member", the type's name) are
    /// tried first, in solution order, then the others in solution order: the name may be a type from a referenced
    /// assembly. The first project that knows the name decides.
    ///
    /// Whether a project declares the name is asked only when its turn comes, and it is tried at once. The finder
    /// compiles every project that merely mentions one of the two identifiers (a namespace segment is mentioned almost
    /// everywhere), so asking all projects before trying any compiled nearly the whole solution even when the first
    /// declaring project had the answer. The sequence of projects tried is the same either way.
    ///
    /// A miss still has to ask every project, and there is no sound way around the compilations: a type may be
    /// declared by a source generator (every SDK project has some), which no document and therefore no declaration
    /// index shows, and whether a referenced assembly's type is returned depends on the ambiguity rules of
    /// GetTypeByMetadataName. Roslyn keeps the compilations of a snapshot, so only the first miss pays for them.
    ///
    /// Overloads: a member name with several overloads fails with symbol.ambiguous, because a refactoring is about to
    /// change exactly one symbol. The navigation resolver (Ass.Infrastructure.Roslyn.Navigation.SymbolResolver)
    /// returns the first declaration instead, since it only needs a place to start from. The difference is deliberate;
    /// do not unify them.
    /// </summary>
    private static async Task<Result<ISymbol>> ResolveByNameAsync(string name, Solution solution, CancellationToken ct)
    {
        var segments = name.Split('.', '+').Select(s => s.Split('`')[0]).Where(s => s.Length > 0).ToArray();
        var candidates = segments.Length <= 1 ? segments : segments[^2..];
        var rest = new List<Project>();
        foreach (var project in solution.Projects)
        {
            ct.ThrowIfCancellationRequested();
            if (!await DeclaresAnyAsync(project, candidates, ct)) { rest.Add(project); continue; }
            if (await LookUpInAsync(project, name, ct) is { } answer) return answer;
        }
        foreach (var project in rest)
        {
            ct.ThrowIfCancellationRequested();
            if (await LookUpInAsync(project, name, ct) is { } answer) return answer;
        }
        return NotFound();
    }

    private static async Task<bool> DeclaresAnyAsync(Project project, string[] candidates, CancellationToken ct)
    {
        foreach (var candidate in candidates)
        {
            if ((await SymbolFinder.FindSourceDeclarationsAsync(project, candidate, ignoreCase: false, SymbolFilter.TypeAndMember, ct)).Any()) return true;
        }
        return false;
    }

    /// <summary>The answer of one project: a symbol, an ambiguity, or null when the project does not know the name.</summary>
    private static async Task<Result<ISymbol>?> LookUpInAsync(Project project, string name, CancellationToken ct)
    {
        var compilation = await project.GetCompilationAsync(ct);
        if (compilation is null) return null;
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
        return null;
    }
}
