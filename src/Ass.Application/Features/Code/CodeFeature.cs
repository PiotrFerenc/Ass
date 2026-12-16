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

public sealed record FindSymbolsQuery(string Query) : IRequest<Result<IReadOnlyList<SymbolInfo>>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(Query, nameof(Query)), Guard.NoNul(Query, nameof(Query)));
}

public sealed record GoToDefinitionQuery(SymbolRef Symbol) : IRequest<Result<SymbolInfo>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Symbol);
}

public sealed record FindReferencesQuery(SymbolRef Symbol) : IRequest<Result<IReadOnlyList<ReferenceInfo>>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Symbol);
}

public sealed record GetOutlineQuery(string Path) : IRequest<Result<IReadOnlyList<OutlineNode>>>, IValidatableRequest
{
    public Error? Validate() => Guard.Path(Path, nameof(Path));
}

public sealed record GetTypeHierarchyQuery(SymbolRef Type) : IRequest<Result<IReadOnlyList<SymbolInfo>>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Type);
}

internal sealed class FindSymbolsHandler(ICodeNavigation nav) : IRequestHandler<FindSymbolsQuery, Result<IReadOnlyList<SymbolInfo>>>
{
    public async ValueTask<Result<IReadOnlyList<SymbolInfo>>> Handle(FindSymbolsQuery r, CancellationToken ct) => await nav.FindSymbolsAsync(r.Query, ct);
}

internal sealed class GoToDefinitionHandler(ICodeNavigation nav) : IRequestHandler<GoToDefinitionQuery, Result<SymbolInfo>>
{
    public async ValueTask<Result<SymbolInfo>> Handle(GoToDefinitionQuery r, CancellationToken ct) => await nav.GoToDefinitionAsync(r.Symbol, ct);
}

internal sealed class FindReferencesHandler(ICodeNavigation nav) : IRequestHandler<FindReferencesQuery, Result<IReadOnlyList<ReferenceInfo>>>
{
    public async ValueTask<Result<IReadOnlyList<ReferenceInfo>>> Handle(FindReferencesQuery r, CancellationToken ct) => await nav.FindReferencesAsync(r.Symbol, ct);
}

internal sealed class GetOutlineHandler(ICodeNavigation nav) : IRequestHandler<GetOutlineQuery, Result<IReadOnlyList<OutlineNode>>>
{
    public async ValueTask<Result<IReadOnlyList<OutlineNode>>> Handle(GetOutlineQuery r, CancellationToken ct) => await nav.GetOutlineAsync(r.Path, ct);
}

internal sealed class GetTypeHierarchyHandler(ICodeNavigation nav) : IRequestHandler<GetTypeHierarchyQuery, Result<IReadOnlyList<SymbolInfo>>>
{
    public async ValueTask<Result<IReadOnlyList<SymbolInfo>>> Handle(GetTypeHierarchyQuery r, CancellationToken ct) => await nav.GetTypeHierarchyAsync(r.Type, ct);
}
