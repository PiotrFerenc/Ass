using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Git;

/// <summary>
/// Argument rules of the worktree requests. They are deliberately stricter than git's own: a value that passes can neither be read
/// by git as an option (no leading '-') nor name a location (no separators, no '..'), so nothing here depends on quoting.
/// </summary>
public static class GitWorktreeRules
{
    public const int MaxNameLength = 64;
    public const int MaxRefLength = 200;

    /// <summary>
    /// The worktree name is one directory name chosen by the model, and the name of the new branch when none is given: letters, digits,
    /// '.', '_' and '-', starting with a letter or digit. No '/', so it cannot leave the directory Ass chose; no '..', which git
    /// refuses in a branch name and which reads like a parent directory.
    /// </summary>
    public static Error? Name(string? value, string name)
    {
        if (Guard.NotBlank(value, name) is { } blank) return blank;
        var ok = value!.Length <= MaxNameLength && char.IsAsciiLetterOrDigit(value[0])
            && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            && !value.Contains("..", StringComparison.Ordinal) && !value.EndsWith('.') && !value.EndsWith(".lock", StringComparison.OrdinalIgnoreCase);
        return ok ? null : Error.Of(Guard.InvalidCode,
            $"'{name}' must be a plain name of at most {MaxNameLength} characters: letters, digits, '.', '_' and '-', starting with a letter or digit (no '/', no '..').");
    }

    /// <summary>
    /// A branch or start point named by the model. Conservative subset of git's ref syntax: no leading '-', no whitespace or control
    /// characters, no '..', none of <c>~ ^ : ? * [ \</c>, no <c>@{</c>. Null means "not given" and is valid.
    /// </summary>
    public static Error? Ref(string? value, string name)
    {
        if (value is null) return null;
        var ok = value.Length is > 0 and <= MaxRefLength && value[0] != '-'
            && !value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '~' or '^' or ':' or '?' or '*' or '[' or '\\')
            && !value.Contains("..", StringComparison.Ordinal) && !value.Contains("@{", StringComparison.Ordinal);
        return ok ? null : Error.Of(Guard.InvalidCode,
            $"'{name}' is not a valid branch or commit name (no leading '-', no spaces, no '..', none of ~ ^ : ? * [ \\).");
    }
}

/// <summary>Read-only: the worktrees of the repository, with the ones Ass manages marked.</summary>
public sealed record ListGitWorktreesQuery : IRequest<Result<GitWorktreeList>>;

/// <summary>
/// Creates a worktree in the directory Ass manages. Deliberately NOT <see cref="IMutatingRequest"/>: it changes no file of the current
/// workspace, so there is nothing a checkpoint of this working tree could bring back.
/// </summary>
/// <param name="Name">Directory name, and the name of the new branch unless <paramref name="Branch"/> is given.</param>
/// <param name="Branch">An existing local branch to check out instead of creating one.</param>
/// <param name="Base">Start point of the new branch (default HEAD); not allowed together with <paramref name="Branch"/>.</param>
public sealed record GitWorktreeAddCommand(string Name, string? Branch = null, string? Base = null) : IRequest<Result<GitWorktreeAdded>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(GitWorktreeRules.Name(Name, nameof(Name)), GitWorktreeRules.Ref(Branch, nameof(Branch)), GitWorktreeRules.Ref(Base, nameof(Base)),
        Branch is not null && Base is not null ? Error.Of(Guard.InvalidCode, "'Base' is the start point of a NEW branch; it cannot be combined with 'Branch' (an existing one).") : null);
}

/// <summary>
/// Removes a worktree Ass manages (never the branch). Not <see cref="IMutatingRequest"/> for the same reason as the add command:
/// a checkpoint covers the current working tree only, so it could not restore what <paramref name="DiscardChanges"/> deletes.
/// </summary>
public sealed record GitWorktreeRemoveCommand(string Name, bool DiscardChanges = false) : IRequest<Result<GitWorktreeRemoved>>, IValidatableRequest
{
    public Error? Validate() => GitWorktreeRules.Name(Name, nameof(Name));
}

internal sealed class ListGitWorktreesHandler(IGitService git) : IRequestHandler<ListGitWorktreesQuery, Result<GitWorktreeList>>
{
    public async ValueTask<Result<GitWorktreeList>> Handle(ListGitWorktreesQuery r, CancellationToken ct) => await git.ListWorktreesAsync(ct);
}

internal sealed class GitWorktreeAddHandler(IGitService git) : IRequestHandler<GitWorktreeAddCommand, Result<GitWorktreeAdded>>
{
    public async ValueTask<Result<GitWorktreeAdded>> Handle(GitWorktreeAddCommand r, CancellationToken ct) => await git.AddWorktreeAsync(r.Name, r.Branch, r.Base, ct);
}

internal sealed class GitWorktreeRemoveHandler(IGitService git) : IRequestHandler<GitWorktreeRemoveCommand, Result<GitWorktreeRemoved>>
{
    public async ValueTask<Result<GitWorktreeRemoved>> Handle(GitWorktreeRemoveCommand r, CancellationToken ct) => await git.RemoveWorktreeAsync(r.Name, r.DiscardChanges, ct);
}
