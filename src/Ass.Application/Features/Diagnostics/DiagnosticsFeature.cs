using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Diagnostics;

/// <summary>Path = file, project or null for the whole solution.</summary>
public sealed record GetDiagnosticsQuery(string? Path = null) : IRequest<Result<IReadOnlyList<DiagnosticInfo>>>, IValidatableRequest
{
    public Error? Validate() => Guard.NoNul(Path, nameof(Path));
}

internal sealed class GetDiagnosticsHandler(IDiagnosticsService svc) : IRequestHandler<GetDiagnosticsQuery, Result<IReadOnlyList<DiagnosticInfo>>>
{
    public async ValueTask<Result<IReadOnlyList<DiagnosticInfo>>> Handle(GetDiagnosticsQuery r, CancellationToken ct) => await svc.GetDiagnosticsAsync(r.Path, ct);
}
