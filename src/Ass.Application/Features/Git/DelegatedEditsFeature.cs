using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Git;

internal static class ChangeIds
{
    public const int Max = 20;
    public static Error? Validate(IReadOnlyList<string> ids) => Guard.First([Guard.List(ids, "change_ids", Max), .. (ids ?? []).Select(id => Guard.Path(id, "change_ids"))]);
}

/// <summary>The diff of applying changes made by edit sub-agents (for the approval prompt).</summary>
public sealed record PreviewDelegatedEditsQuery(IReadOnlyList<string> ChangeIds) : IRequest<Result<string>>, IValidatableRequest
{
    public Error? Validate() => Git.ChangeIds.Validate(ChangeIds);
}

/// <summary>Merges changes made by edit sub-agents into the workspace, all or none.</summary>
public sealed record ApplyDelegatedEditsCommand(IReadOnlyList<string> ChangeIds) : IRequest<Result<AppliedRefactoring>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Git.ChangeIds.Validate(ChangeIds);
}

internal sealed class PreviewDelegatedEditsHandler(IWorktreeService svc) : IRequestHandler<PreviewDelegatedEditsQuery, Result<string>>
{
    public async ValueTask<Result<string>> Handle(PreviewDelegatedEditsQuery r, CancellationToken ct) => await svc.PreviewAsync(r.ChangeIds, ct);
}

internal sealed class ApplyDelegatedEditsHandler(IWorktreeService svc) : IRequestHandler<ApplyDelegatedEditsCommand, Result<AppliedRefactoring>>
{
    public async ValueTask<Result<AppliedRefactoring>> Handle(ApplyDelegatedEditsCommand r, CancellationToken ct) => await svc.ApplyAsync(r.ChangeIds, ct);
}
