using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Session;

/// <summary>Project memory (CLAUDE.md-style); success with null when the project has none.</summary>
public sealed record LoadProjectMemoryQuery : IRequest<Result<string?>>;

public sealed record ListSessionsQuery : IRequest<Result<IReadOnlyList<SessionMeta>>>;

internal sealed class LoadProjectMemoryHandler(IProjectMemory memory) : IRequestHandler<LoadProjectMemoryQuery, Result<string?>>
{
    public async ValueTask<Result<string?>> Handle(LoadProjectMemoryQuery r, CancellationToken ct) =>
        Result<string?>.Ok(await memory.LoadAsync(ct));
}

internal sealed class ListSessionsHandler(ISessionStore store) : IRequestHandler<ListSessionsQuery, Result<IReadOnlyList<SessionMeta>>>
{
    public async ValueTask<Result<IReadOnlyList<SessionMeta>>> Handle(ListSessionsQuery r, CancellationToken ct) =>
        Result<IReadOnlyList<SessionMeta>>.Ok(await store.ListAsync(ct));
}
