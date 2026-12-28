using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Code;

internal static class SymbolRefValidation
{
    public static Error? Validate(SymbolRef? s) => s is null
        ? Error.Of(Guard.InvalidCode, "'Symbol' is required.")
        : string.IsNullOrWhiteSpace(s.QualifiedName) && (string.IsNullOrWhiteSpace(s.Path) || s.Line is null || s.Column is null)
            ? Error.Of(Guard.InvalidCode, "Symbol needs either a qualified name or path+line+column.")
            : Guard.First(Guard.NoNul(s.Path, "Symbol.Path"), Guard.NoNul(s.QualifiedName, "Symbol.QualifiedName"),
                Guard.Positive(s.Line, "Symbol.Line"), Guard.Positive(s.Column, "Symbol.Column"));
}

/// <summary>Finds declarations by name. <paramref name="Query"/> is one name or several separated by commas.</summary>
public sealed record FindSymbolsQuery(string Query, string? Kind = null, string? Path = null, bool IncludeCode = false)
    : IRequest<Result<IReadOnlyList<SymbolMatches>>>, IValidatableRequest
{
    public const int MaxNames = 10;

    public Error? Validate()
    {
        var error = Guard.First(Guard.NotBlank(Query, nameof(Query)), Guard.NoNul(Query, nameof(Query)), Guard.NoNul(Path, nameof(Path)),
            Kind is not null && !SymbolKinds.All.Contains(Kind, StringComparer.OrdinalIgnoreCase)
                ? Error.Of(Guard.InvalidCode, $"Unknown kind '{Kind}'. Use one of: {string.Join(", ", SymbolKinds.All)}.") : null);
        if (error is not null) return error;
        return SplitNames(Query).Count switch
        {
            0 => Error.Of(Guard.InvalidCode, "'Query' contains no name."),
            > MaxNames => Error.Of(Guard.InvalidCode, $"'Query' may contain at most {MaxNames} names."),
            _ => null,
        };
    }

    /// <summary>
    /// The distinct names of a query. Parameter and type argument lists are dropped ("Place(Order, int)" and "Map&lt;K, V&gt;" are one
    /// name each): declarations are found by their bare name.
    /// </summary>
    internal static IReadOnlyList<string> SplitNames(string query)
    {
        var bare = new System.Text.StringBuilder();
        var depth = 0;
        foreach (var c in query)
        {
            if (c is '(' or '<') depth++;
            else if (c is ')' or '>') depth = Math.Max(0, depth - 1);
            else if (depth == 0) bare.Append(c);
        }
        return bare.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
    }
}

public sealed record GoToDefinitionQuery(SymbolRef Symbol) : IRequest<Result<SymbolInfo>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Symbol);
}

public sealed record FindReferencesQuery(SymbolRef Symbol, string? Within = null) : IRequest<Result<ReferenceList>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(SymbolRefValidation.Validate(Symbol), Guard.NoNul(Within, nameof(Within)));
}

public sealed record GetOutlineQuery(string Path) : IRequest<Result<IReadOnlyList<OutlineNode>>>, IValidatableRequest
{
    public Error? Validate() => Guard.Path(Path, nameof(Path));
}

public sealed record GetTypeHierarchyQuery(SymbolRef Type) : IRequest<Result<IReadOnlyList<SymbolInfo>>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Type);
}

internal sealed class FindSymbolsHandler(ICodeNavigation nav) : IRequestHandler<FindSymbolsQuery, Result<IReadOnlyList<SymbolMatches>>>
{
    public async ValueTask<Result<IReadOnlyList<SymbolMatches>>> Handle(FindSymbolsQuery r, CancellationToken ct) =>
        await nav.SearchSymbolsAsync(new SymbolSearch(FindSymbolsQuery.SplitNames(r.Query), r.Kind?.ToLowerInvariant(), r.Path, r.IncludeCode), ct);
}

internal sealed class GoToDefinitionHandler(ICodeNavigation nav) : IRequestHandler<GoToDefinitionQuery, Result<SymbolInfo>>
{
    public async ValueTask<Result<SymbolInfo>> Handle(GoToDefinitionQuery r, CancellationToken ct) => await nav.GoToDefinitionAsync(r.Symbol, ct);
}

internal sealed class FindReferencesHandler(ICodeNavigation nav) : IRequestHandler<FindReferencesQuery, Result<ReferenceList>>
{
    public async ValueTask<Result<ReferenceList>> Handle(FindReferencesQuery r, CancellationToken ct) => await nav.FindReferencesAsync(r.Symbol, r.Within, ct);
}

internal sealed class GetOutlineHandler(ICodeNavigation nav) : IRequestHandler<GetOutlineQuery, Result<IReadOnlyList<OutlineNode>>>
{
    public async ValueTask<Result<IReadOnlyList<OutlineNode>>> Handle(GetOutlineQuery r, CancellationToken ct) => await nav.GetOutlineAsync(r.Path, ct);
}

internal sealed class GetTypeHierarchyHandler(ICodeNavigation nav) : IRequestHandler<GetTypeHierarchyQuery, Result<IReadOnlyList<SymbolInfo>>>
{
    public async ValueTask<Result<IReadOnlyList<SymbolInfo>>> Handle(GetTypeHierarchyQuery r, CancellationToken ct) => await nav.GetTypeHierarchyAsync(r.Type, ct);
}
