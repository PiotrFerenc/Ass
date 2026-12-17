using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Code;

public sealed record FindImplementationsQuery(SymbolRef Symbol) : IRequest<Result<IReadOnlyList<SymbolInfo>>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Symbol);
}

public sealed record GetCallHierarchyQuery(SymbolRef Symbol, int? Depth, bool IncludeCallees) : IRequest<Result<CallHierarchy>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(SymbolRefValidation.Validate(Symbol), Guard.Positive(Depth, nameof(Depth)));
}

public sealed record GetSymbolInfoQuery(SymbolRef Symbol) : IRequest<Result<SymbolDetails>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Symbol);
}

public sealed record GetTypeMembersQuery(string TypeName, bool IncludeInherited, bool IncludeNonPublic) : IRequest<Result<TypeMembers>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(TypeName, nameof(TypeName)), Guard.NoNul(TypeName, nameof(TypeName)));
}

internal sealed class FindImplementationsHandler(ICodeNavigation nav) : IRequestHandler<FindImplementationsQuery, Result<IReadOnlyList<SymbolInfo>>>
{
    public async ValueTask<Result<IReadOnlyList<SymbolInfo>>> Handle(FindImplementationsQuery r, CancellationToken ct) => await nav.FindImplementationsAsync(r.Symbol, ct);
}

internal sealed class GetCallHierarchyHandler(ICodeNavigation nav) : IRequestHandler<GetCallHierarchyQuery, Result<CallHierarchy>>
{
    public async ValueTask<Result<CallHierarchy>> Handle(GetCallHierarchyQuery r, CancellationToken ct) =>
        await nav.GetCallHierarchyAsync(r.Symbol, Math.Clamp(r.Depth ?? 1, 1, 3), r.IncludeCallees, ct);
}

internal sealed class GetSymbolInfoHandler(ICodeNavigation nav) : IRequestHandler<GetSymbolInfoQuery, Result<SymbolDetails>>
{
    public async ValueTask<Result<SymbolDetails>> Handle(GetSymbolInfoQuery r, CancellationToken ct) => await nav.GetSymbolDetailsAsync(r.Symbol, ct);
}

internal sealed class GetTypeMembersHandler(ICodeNavigation nav) : IRequestHandler<GetTypeMembersQuery, Result<TypeMembers>>
{
    public async ValueTask<Result<TypeMembers>> Handle(GetTypeMembersQuery r, CancellationToken ct) =>
        await nav.GetTypeMembersAsync(r.TypeName.Trim(), r.IncludeInherited, r.IncludeNonPublic, ct);
}
