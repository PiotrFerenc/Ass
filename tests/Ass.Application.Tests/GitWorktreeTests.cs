using Ass.Application.Common;
using Ass.Application.Features.Git;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

public class GitWorktreeTests
{
    public static TheoryData<string> BadNames => new()
    {
        "", "   ", "--force", "-b", "-", "../x", "..", "a/b", "a\\b", "a b", "a\nb", "a\tb", "a\0b", ".hidden", "_x", "a..b", "x.", "x.lock",
        "a:b", "a~1", "a^", "a*", "a?", "a[b", "ąę", "a@{1}", "a;rm", "$(x)", new string('a', GitWorktreeRules.MaxNameLength + 1),
    };

    public static TheoryData<string> GoodNames => new() { "feat", "fix-123", "a", "1", "Feature_X.2", "v1.0", new string('a', GitWorktreeRules.MaxNameLength) };

    public static TheoryData<string> BadRefs => new()
    {
        "", "--force", "-b", "--upload-pack=x", "a b", "a\nb", "a\tb", "a\0b", "a\u0001b", "a..b", "../x", "HEAD~1", "HEAD^", "a:b", "a?", "a*", "a[b", "a\\b", "@{-1}",
        "main@{upstream}", new string('a', GitWorktreeRules.MaxRefLength + 1),
    };

    public static TheoryData<string> GoodRefs => new() { "main", "HEAD", "feature/x", "origin/main", "v1.0.0", "0123abc", "release-2.x" };

    [Theory, MemberData(nameof(BadNames))]
    public async Task Add_rejects_bad_name_before_git_is_asked(string name)
    {
        var h = new TestHost();
        var r = await h.Mediator.Send(new GitWorktreeAddCommand(name));
        Assert.Equal(Guard.InvalidCode, r.Error!.Code);
        Assert.Empty(h.Git.WorktreeCalls);
    }

    [Theory, MemberData(nameof(BadNames))]
    public async Task Remove_rejects_bad_name_before_git_is_asked(string name)
    {
        var h = new TestHost();
        var r = await h.Mediator.Send(new GitWorktreeRemoveCommand(name, true));
        Assert.Equal(Guard.InvalidCode, r.Error!.Code);
        Assert.Empty(h.Git.WorktreeCalls);
    }

    [Theory, MemberData(nameof(GoodNames))]
    public void Good_names_pass(string name) => Assert.Null(new GitWorktreeAddCommand(name).Validate());

    [Theory, MemberData(nameof(BadRefs))]
    public async Task Add_rejects_bad_branch_and_base(string value)
    {
        var h = new TestHost();
        Assert.Equal(Guard.InvalidCode, (await h.Mediator.Send(new GitWorktreeAddCommand("feat", Branch: value))).Error!.Code);
        Assert.Equal(Guard.InvalidCode, (await h.Mediator.Send(new GitWorktreeAddCommand("feat", Base: value))).Error!.Code);
        Assert.Empty(h.Git.WorktreeCalls);
    }

    [Theory, MemberData(nameof(GoodRefs))]
    public void Good_refs_pass(string value)
    {
        Assert.Null(new GitWorktreeAddCommand("feat", Branch: value).Validate());
        Assert.Null(new GitWorktreeAddCommand("feat", Base: value).Validate());
    }

    [Fact]
    public async Task Add_rejects_branch_together_with_base()
    {
        var h = new TestHost();
        var r = await h.Mediator.Send(new GitWorktreeAddCommand("feat", "main", "HEAD"));
        Assert.Equal(Guard.InvalidCode, r.Error!.Code);
        Assert.Contains("cannot be combined", r.Error.Message);
        Assert.Empty(h.Git.WorktreeCalls);
    }

    [Fact]
    public async Task Handlers_pass_arguments_through_and_return_the_service_result()
    {
        var h = new TestHost();
        var list = await h.Mediator.Send(new ListGitWorktreesQuery());
        Assert.Equal(2, list.Value.Worktrees.Count);
        Assert.Equal("feat", list.Value.Worktrees[1].ManagedName);
        Assert.True(list.Value.Worktrees[1].IsManaged);
        Assert.False(list.Value.Worktrees[0].IsManaged);

        var added = await h.Mediator.Send(new GitWorktreeAddCommand("feat", Base: "origin/main"));
        Assert.Equal("/repo.worktrees/feat", added.Value.Path);
        Assert.True(added.Value.BranchCreated);
        Assert.True((await h.Mediator.Send(new GitWorktreeAddCommand("wt", Branch: "release/1"))).IsSuccess);
        Assert.Equal("feat", (await h.Mediator.Send(new GitWorktreeRemoveCommand("feat"))).Value.Branch);
        Assert.True((await h.Mediator.Send(new GitWorktreeRemoveCommand("feat", DiscardChanges: true))).IsSuccess);

        Assert.Equal(["list", "add feat branch=- base=origin/main", "add wt branch=release/1 base=-", "remove feat discard=False", "remove feat discard=True"], h.Git.WorktreeCalls);
    }

    [Fact]
    public async Task Service_failures_come_back_unchanged()
    {
        var h = new TestHost();
        h.Git.Fail = Error.Of("git.worktree_dirty", "dirty");
        Assert.Equal("git.worktree_dirty", (await h.Mediator.Send(new GitWorktreeRemoveCommand("feat"))).Error!.Code);
        Assert.Equal("git.worktree_dirty", (await h.Mediator.Send(new GitWorktreeAddCommand("feat"))).Error!.Code);
        Assert.Equal("git.worktree_dirty", (await h.Mediator.Send(new ListGitWorktreesQuery())).Error!.Code);
    }

    /// <summary>
    /// A checkpoint snapshots the CURRENT working tree. Adding or removing another worktree changes no file of it, so these requests
    /// take none (unlike git_create_branch, which switches the working tree).
    /// </summary>
    [Fact]
    public async Task Worktree_requests_take_no_checkpoint()
    {
        var h = new TestHost();
        await h.Mediator.Send(new ListGitWorktreesQuery());
        await h.Mediator.Send(new GitWorktreeAddCommand("feat"));
        await h.Mediator.Send(new GitWorktreeRemoveCommand("feat", true));
        Assert.Equal(0, h.Checkpoints.Created);
        Assert.IsNotAssignableFrom<IMutatingRequest>(new GitWorktreeAddCommand("feat"));
        Assert.IsNotAssignableFrom<IMutatingRequest>(new GitWorktreeRemoveCommand("feat"));

        await h.Mediator.Send(new GitCreateBranchCommand("feature/x"));
        Assert.Equal(1, h.Checkpoints.Created);
    }
}
