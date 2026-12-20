using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>Source of the repository map (Roslyn workspace). Implementations cache per workspace version.</summary>
public interface IRepoMapSource
{
    Task<Result<RepoMap>> GetAsync(CancellationToken ct);
}
