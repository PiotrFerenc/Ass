using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.OpenSpec;

public sealed record ListOpenSpecQuery : IRequest<Result<OpenSpecOverview>>;

/// <summary>Validates one active change, or all of them when <paramref name="ChangeId"/> is null.</summary>
public sealed record ValidateOpenSpecQuery(string? ChangeId = null) : IRequest<Result<IReadOnlyList<OpenSpecValidation>>>, IValidatableRequest
{
    public Error? Validate() => Guard.NoNul(ChangeId, nameof(ChangeId));
}

/// <summary>Merges the spec deltas of a change into openspec/specs and moves the change to openspec/changes/archive.</summary>
public sealed record ArchiveOpenSpecChangeCommand(string ChangeId, bool AllowOpenTasks = false) : IRequest<Result<OpenSpecArchiveResult>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(ChangeId, nameof(ChangeId)), Guard.NoNul(ChangeId, nameof(ChangeId)));
}

internal sealed class ListOpenSpecHandler(IOpenSpec spec) : IRequestHandler<ListOpenSpecQuery, Result<OpenSpecOverview>>
{
    public async ValueTask<Result<OpenSpecOverview>> Handle(ListOpenSpecQuery r, CancellationToken ct) => await spec.ListAsync(ct);
}

internal sealed class ValidateOpenSpecHandler(IOpenSpec spec) : IRequestHandler<ValidateOpenSpecQuery, Result<IReadOnlyList<OpenSpecValidation>>>
{
    public async ValueTask<Result<IReadOnlyList<OpenSpecValidation>>> Handle(ValidateOpenSpecQuery r, CancellationToken ct) =>
        await spec.ValidateAsync(string.IsNullOrWhiteSpace(r.ChangeId) ? null : r.ChangeId, ct);
}

internal sealed class ArchiveOpenSpecChangeHandler(IOpenSpec spec) : IRequestHandler<ArchiveOpenSpecChangeCommand, Result<OpenSpecArchiveResult>>
{
    public async ValueTask<Result<OpenSpecArchiveResult>> Handle(ArchiveOpenSpecChangeCommand r, CancellationToken ct) =>
        await spec.ArchiveAsync(r.ChangeId, r.AllowOpenTasks, ct);
}
