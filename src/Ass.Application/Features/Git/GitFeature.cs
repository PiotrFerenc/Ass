using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Git;

public sealed record GetGitStatusQuery : IRequest<Result<GitStatus>>;

public sealed record GetGitDiffQuery(string? Path = null, bool Staged = false) : IRequest<Result<string>>, IValidatableRequest
{
    public Error? Validate() => Guard.NoNul(Path, nameof(Path));
}

/// <summary>All tracked changes, staged or not, against the last commit (see <see cref="IGitService.DiffAllAsync"/>).</summary>
public sealed record GetGitAllChangesDiffQuery : IRequest<Result<string>>;

/// <summary>Creates the repository and baseline commit. Deliberately NOT IMutatingRequest: it must not trigger a checkpoint.</summary>
public sealed record InitGitRepositoryCommand : IRequest<Result<GitInitResult>>;

public sealed record GitCommitCommand(string Message, IReadOnlyList<string>? Paths = null) : IRequest<Result<string>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(Message, nameof(Message)), Guard.NoNul(Message, nameof(Message)),
        Paths?.Select(p => Guard.Path(p, "Paths")).FirstOrDefault(e => e is not null));
}

public sealed record GitCreateBranchCommand(string Name) : IRequest<Result<Unit>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(Name, nameof(Name)), Guard.NoNul(Name, nameof(Name)),
        Name is not null && (Name.StartsWith('-') || Name.Any(char.IsWhiteSpace)) ? Error.Of(Guard.InvalidCode, "'Name' is not a valid branch name.") : null);
}

internal sealed class GetGitStatusHandler(IGitService git) : IRequestHandler<GetGitStatusQuery, Result<GitStatus>>
{
    public async ValueTask<Result<GitStatus>> Handle(GetGitStatusQuery r, CancellationToken ct) => await git.StatusAsync(ct);
}

internal sealed class GetGitDiffHandler(IGitService git) : IRequestHandler<GetGitDiffQuery, Result<string>>
{
    public async ValueTask<Result<string>> Handle(GetGitDiffQuery r, CancellationToken ct) => await git.DiffAsync(r.Path, r.Staged, ct);
}

internal sealed class GetGitAllChangesDiffHandler(IGitService git) : IRequestHandler<GetGitAllChangesDiffQuery, Result<string>>
{
    public async ValueTask<Result<string>> Handle(GetGitAllChangesDiffQuery r, CancellationToken ct) => await git.DiffAllAsync(ct);
}

internal sealed class InitGitRepositoryHandler(IGitService git) : IRequestHandler<InitGitRepositoryCommand, Result<GitInitResult>>
{
    public async ValueTask<Result<GitInitResult>> Handle(InitGitRepositoryCommand r, CancellationToken ct) => await git.InitAsync(ct);
}

internal sealed class GitCommitHandler(IGitService git) : IRequestHandler<GitCommitCommand, Result<string>>
{
    public async ValueTask<Result<string>> Handle(GitCommitCommand r, CancellationToken ct) => await git.CommitAsync(r.Message, r.Paths, ct);
}

internal sealed class GitCreateBranchHandler(IGitService git) : IRequestHandler<GitCreateBranchCommand, Result<Unit>>
{
    public async ValueTask<Result<Unit>> Handle(GitCreateBranchCommand r, CancellationToken ct)
    {
        var result = await git.CreateBranchAsync(r.Name, ct);
        return result.IsSuccess ? Result<Unit>.Ok(Unit.Value) : Result<Unit>.Fail(result.Error!);
    }
}
