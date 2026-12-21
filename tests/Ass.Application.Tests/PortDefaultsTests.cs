using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

/// <summary>Default interface methods of the ports, exercised through implementations that do not override them.</summary>
public class PortDefaultsTests
{
    private static readonly Error Boom = Error.Of("git.failed", "boom");

    /// <summary>Implements only what the interface forces: DiffAllAsync is the interface's own fallback.</summary>
    private sealed class TwoDiffGit(Result<string> unstaged, Result<string> staged) : IGitService
    {
        public List<string> Asked { get; } = [];
        public Task<Result<string>> DiffAsync(string? path, bool staged1, CancellationToken ct)
        {
            Asked.Add($"{path ?? "(all)"}:{(staged1 ? "staged" : "unstaged")}");
            return Task.FromResult(staged1 ? staged : unstaged);
        }
        public Task<bool> IsRepositoryAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitInitResult>> InitAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitStatus>> StatusAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<string>> DiffPathsAsync(IReadOnlyList<string> paths, bool staged1, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<string>> CommitAsync(string message, IReadOnlyList<string>? paths, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result> CreateBranchAsync(string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitWorktreeList>> ListWorktreesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitWorktreeAdded>> AddWorktreeAsync(string name, string? branch, string? baseRef, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<GitWorktreeRemoved>> RemoveWorktreeAsync(string name, bool discardChanges, CancellationToken ct) => throw new NotSupportedException();
    }

    private static Result<string> Ok(string s) => Result<string>.Ok(s);

    [Fact]
    public async Task Diff_all_joins_the_unstaged_and_the_staged_diff_of_the_whole_tree()
    {
        var git = new TwoDiffGit(Ok("UNSTAGED"), Ok("STAGED"));
        var r = await ((IGitService)git).DiffAllAsync(default);
        Assert.Equal("UNSTAGED\nSTAGED", r.Value);
        Assert.Equal(["(all):unstaged", "(all):staged"], git.Asked);
    }

    [Theory]
    [InlineData("UNSTAGED", "", "UNSTAGED")]
    [InlineData("", "STAGED", "STAGED")]
    [InlineData("", "", "")]
    public async Task Diff_all_does_not_add_a_separator_when_one_side_is_empty(string unstaged, string staged, string expected)
    {
        IGitService git = new TwoDiffGit(Ok(unstaged), Ok(staged));
        Assert.Equal(expected, (await git.DiffAllAsync(default)).Value);
    }

    [Fact]
    public async Task Diff_all_stops_at_a_failing_unstaged_diff()
    {
        var git = new TwoDiffGit(Result<string>.Fail(Boom), Ok("STAGED"));
        var r = await ((IGitService)git).DiffAllAsync(default);
        Assert.Same(Boom, r.Error);
        Assert.Equal(["(all):unstaged"], git.Asked);
    }

    [Fact]
    public async Task Diff_all_fails_when_the_staged_diff_fails_even_though_the_unstaged_one_worked()
    {
        IGitService git = new TwoDiffGit(Ok("UNSTAGED"), Result<string>.Fail(Boom));
        var r = await git.DiffAllAsync(default);
        Assert.True(r.IsFailure);
        Assert.Same(Boom, r.Error);
    }

    [Fact]
    public async Task A_project_service_without_a_preview_store_accepts_clear_previews()
    {
        // FakeProjectService does not override ClearPreviews: a new conversation must be able to call it on any implementation.
        IProjectService svc = new FakeProjectService();
        svc.ClearPreviews();
        Assert.Equal("pe-1", (await svc.ApplyEditAsync("pe-1", default)).Value.PreviewId);
    }
}
