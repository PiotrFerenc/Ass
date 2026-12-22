using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Files;

public sealed record PreviewPathOperationQuery(PathOperation Operation) : IRequest<Result<PathChange>>, IValidatableRequest
{
    public Error? Validate() => PathOperationValidation.Validate(Operation);
}

public sealed record ApplyPathOperationCommand(PathOperation Operation) : IRequest<Result<PathChange>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => PathOperationValidation.Validate(Operation);
}

/// <summary>Direct content of a directory; no path means the workspace root.</summary>
public sealed record ListDirectoryQuery(string? Path = null) : IRequest<Result<DirectoryListing>>, IValidatableRequest
{
    public Error? Validate() => Guard.NoNul(Path, nameof(Path));
}

internal static class PathOperationValidation
{
    public static Error? Validate(PathOperation? o) => o is null
        ? Error.Of(Guard.InvalidCode, "'Operation' is required.")
        : Guard.First(Guard.Path(o.Source, HasDestination(o) ? "Source" : "Path"),
            HasDestination(o) ? Guard.Path(o.Destination, "Destination") : null);

    private static bool HasDestination(PathOperation o) => o.Kind is PathOperationKind.Copy or PathOperationKind.Move;
}

internal sealed class PreviewPathOperationHandler(IPathOperations paths) : IRequestHandler<PreviewPathOperationQuery, Result<PathChange>>
{
    public async ValueTask<Result<PathChange>> Handle(PreviewPathOperationQuery r, CancellationToken ct) => await paths.PreviewAsync(r.Operation, ct);
}

internal sealed class ApplyPathOperationHandler(IPathOperations paths) : IRequestHandler<ApplyPathOperationCommand, Result<PathChange>>
{
    public async ValueTask<Result<PathChange>> Handle(ApplyPathOperationCommand r, CancellationToken ct) => await paths.ApplyAsync(r.Operation, ct);
}

internal sealed class ListDirectoryHandler(IPathOperations paths) : IRequestHandler<ListDirectoryQuery, Result<DirectoryListing>>
{
    public async ValueTask<Result<DirectoryListing>> Handle(ListDirectoryQuery r, CancellationToken ct) => await paths.ListAsync(r.Path, ct);
}
