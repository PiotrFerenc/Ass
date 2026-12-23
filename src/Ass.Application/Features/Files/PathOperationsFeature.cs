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

public sealed record PreviewPathBatchQuery(IReadOnlyList<PathOperation> Operations) : IRequest<Result<PathBatchChange>>, IValidatableRequest
{
    public Error? Validate() => PathOperationValidation.Validate(Operations);
}

/// <summary>Several path operations under one approval and one checkpoint.</summary>
public sealed record ApplyPathBatchCommand(IReadOnlyList<PathOperation> Operations) : IRequest<Result<PathBatchChange>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => PathOperationValidation.Validate(Operations);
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

    /// <summary>Upper bound of one batch: the user has to be able to read what they approve.</summary>
    internal const int MaxBatch = 100;

    public static Error? Validate(IReadOnlyList<PathOperation>? operations) => operations switch
    {
        null or { Count: 0 } => Error.Of(Guard.InvalidCode, "The list of paths must not be empty."),
        { Count: > MaxBatch } => Error.Of(Guard.InvalidCode, $"At most {MaxBatch} entries per call, got {operations.Count}; split the list or name a whole directory."),
        _ => operations.Select(Validate).FirstOrDefault(e => e is not null),
    };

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

internal sealed class PreviewPathBatchHandler(IPathOperations paths) : IRequestHandler<PreviewPathBatchQuery, Result<PathBatchChange>>
{
    public async ValueTask<Result<PathBatchChange>> Handle(PreviewPathBatchQuery r, CancellationToken ct) => await paths.PreviewBatchAsync(r.Operations, ct);
}

internal sealed class ApplyPathBatchHandler(IPathOperations paths) : IRequestHandler<ApplyPathBatchCommand, Result<PathBatchChange>>
{
    public async ValueTask<Result<PathBatchChange>> Handle(ApplyPathBatchCommand r, CancellationToken ct) => await paths.ApplyBatchAsync(r.Operations, ct);
}

internal sealed class ListDirectoryHandler(IPathOperations paths) : IRequestHandler<ListDirectoryQuery, Result<DirectoryListing>>
{
    public async ValueTask<Result<DirectoryListing>> Handle(ListDirectoryQuery r, CancellationToken ct) => await paths.ListAsync(r.Path, ct);
}
