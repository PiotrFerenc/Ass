using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Checkpoints;

public sealed record CreateCheckpointCommand(string Label) : IRequest<Result<Checkpoint>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(Label, nameof(Label)), Guard.NoNul(Label, nameof(Label)));
}

public sealed record ListCheckpointsQuery : IRequest<Result<IReadOnlyList<Checkpoint>>>;

public sealed record RestoreCheckpointCommand(string CheckpointId) : IRequest<Result<RestoreReport>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(CheckpointId, nameof(CheckpointId)), Guard.NoNul(CheckpointId, nameof(CheckpointId)));
}

internal sealed class CreateCheckpointHandler(ICheckpointService svc) : IRequestHandler<CreateCheckpointCommand, Result<Checkpoint>>
{
    public async ValueTask<Result<Checkpoint>> Handle(CreateCheckpointCommand r, CancellationToken ct) => await svc.CreateAsync(r.Label, ct);
}

internal sealed class ListCheckpointsHandler(ICheckpointService svc) : IRequestHandler<ListCheckpointsQuery, Result<IReadOnlyList<Checkpoint>>>
{
    public async ValueTask<Result<IReadOnlyList<Checkpoint>>> Handle(ListCheckpointsQuery r, CancellationToken ct) => await svc.ListAsync(ct);
}

internal sealed class RestoreCheckpointHandler(ICheckpointService svc) : IRequestHandler<RestoreCheckpointCommand, Result<RestoreReport>>
{
    public async ValueTask<Result<RestoreReport>> Handle(RestoreCheckpointCommand r, CancellationToken ct) => await svc.RestoreAsync(r.CheckpointId, ct);
}
