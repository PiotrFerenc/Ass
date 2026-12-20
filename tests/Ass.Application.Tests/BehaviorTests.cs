using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Files;
using Ass.Application.Features.Git;
using Ass.Application.Features.Shell;
using Ass.Application.Models;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Application.Tests;

public class BehaviorTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\0b")]
    public async Task Validation_RejectsBadPath(string path)
    {
        var h = new TestHost();
        var r = await h.Mediator.Send(new ReadFileQuery(path));
        Assert.Equal("validation.invalid", r.Error!.Code);
        Assert.DoesNotContain(h.Fs.Calls, c => c.StartsWith("read"));
    }

    [Fact] public async Task Validation_RejectsIdenticalEdit()
    {
        var h = new TestHost();
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new EditFileCommand("a.cs", "x", "x"))).Error!.Code);
        Assert.Empty(h.Fs.Calls);
    }

    [Fact] public async Task Validation_RejectsEmptyCommitMessageAndBadBranch()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new GitCommitCommand(" "))).IsFailure);
        Assert.True((await h.Mediator.Send(new GitCreateBranchCommand("--force"))).IsFailure);
        Assert.Equal(0, h.Checkpoints.Created);
    }

    [Fact] public async Task Policy_DenyBlocksShell_WithoutRunningOrCheckpoint()
    {
        var h = new TestHost(CommandDecision.Deny);
        var r = await h.Mediator.Send(new RunShellCommand("rm -rf /"));
        Assert.Equal("command.denied", r.Error!.Code);
        Assert.Equal(0, h.Shell.Runs);
        Assert.Equal(0, h.Checkpoints.Created);
    }

    [Fact] public async Task Checkpoint_TakenOncePerTurn()
    {
        var h = new TestHost();
        await h.Mediator.Send(new WriteFileCommand("a.cs", "1"));
        await h.Mediator.Send(new EditFileCommand("a.cs", "a", "b"));
        await h.Mediator.Send(new RunShellCommand("ls"));
        Assert.Equal(1, h.Checkpoints.Created);
        h.Provider.GetRequiredService<ITurnContext>().BeginTurn();
        await h.Mediator.Send(new WriteFileCommand("a.cs", "2"));
        Assert.Equal(2, h.Checkpoints.Created);
    }

    [Fact] public async Task Checkpoint_NotTakenForReadOnly()
    {
        var h = new TestHost();
        await h.Mediator.Send(new ReadFileQuery("a.cs"));
        await h.Mediator.Send(new GetGitStatusQuery());
        Assert.Equal(0, h.Checkpoints.Created);
    }

    [Fact] public async Task Checkpoint_FailureDoesNotBlock()
    {
        var h = new TestHost();
        h.Checkpoints.Fail = true;
        Assert.True((await h.Mediator.Send(new WriteFileCommand("a.cs", "1"))).IsSuccess);
        Assert.Contains("write", h.Fs.Calls);
    }

    [Fact] public async Task Checkpoint_ExceptionDoesNotBlock()
    {
        var h = new TestHost();
        h.Checkpoints.Throw = true;
        Assert.True((await h.Mediator.Send(new WriteFileCommand("a.cs", "1"))).IsSuccess);
    }

    [Fact] public async Task Logging_ConvertsHandlerExceptionToInternalError()
    {
        var h = new TestHost();
        h.Fs.Throw = true;
        var r = await h.Mediator.Send(new ReadFileQuery("a.cs"));
        Assert.Equal("internal.error", r.Error!.Code);
        Assert.DoesNotContain("secret", r.Error.Message);
    }

    [Fact] public async Task Logging_PropagatesCancellation()
    {
        var h = new TestHost();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await h.Mediator.Send(new ReadFileQuery("a.cs"), cts.Token));
    }

    [Fact] public void TurnContext_BeginTurnResetsFlagAndId()
    {
        var t = new Ass.Application.Tests.TestHost().Provider.GetRequiredService<ITurnContext>();
        var id = t.TurnId; t.MarkCheckpointTaken();
        Assert.True(t.CheckpointTaken);
        t.BeginTurn();
        Assert.False(t.CheckpointTaken);
        Assert.NotEqual(id, t.TurnId);
    }

    [Theory]
    [InlineData("ls")]
    [InlineData("ls -la src")]
    [InlineData("pwd")]
    [InlineData("cat README.md")]
    [InlineData("git status")]
    [InlineData("git log --oneline -n 5")]
    [InlineData("git diff --stat")]
    [InlineData("git show HEAD")]
    [InlineData("git log --oneline | head -20")]
    [InlineData("cat a.cs | grep -n class | wc -l")]
    public void ReadOnlyShell_RecognisesClearlyReadOnlyCommands(string command) => Assert.True(ReadOnlyShellCommands.IsReadOnly(command));

    [Theory]
    [InlineData("")]
    [InlineData("dotnet build")]                  // writes bin/obj
    [InlineData("dotnet test")]                   // runs arbitrary test code
    [InlineData("dotnet --version")]
    [InlineData("rm a.cs")]
    [InlineData("ls > out.txt")]
    [InlineData("cat a.cs >> b.cs")]
    [InlineData("ls; rm a.cs")]
    [InlineData("ls && rm a.cs")]
    [InlineData("ls || rm a.cs")]
    [InlineData("ls | tee out.txt")]
    [InlineData("ls |")]
    [InlineData("cat $(rm a.cs)")]
    [InlineData("cat `rm a.cs`")]
    [InlineData("ls\nrm a.cs")]
    [InlineData("/bin/ls")]
    [InlineData("LS")]
    [InlineData("FOO=1 ls")]
    [InlineData("git")]
    [InlineData("git commit -m x")]
    [InlineData("git checkout .")]
    [InlineData("git stash")]
    [InlineData("git -C other status")]
    [InlineData("git diff --output=patch.diff")]
    [InlineData("git log -o x")]
    [InlineData("git show --ext-diff")]
    [InlineData("my-allowed-tool --flag")]        // user-added allow patterns never qualify
    public void ReadOnlyShell_TreatsEverythingElseAsMutating(string command) => Assert.False(ReadOnlyShellCommands.IsReadOnly(command));

    [Fact] public async Task Checkpoint_SkippedForReadOnlyShell_ButLaterMutationStillGetsOne()
    {
        var h = new TestHost();
        var turn = h.Provider.GetRequiredService<ITurnContext>();
        await h.Mediator.Send(new RunShellCommand("git status"));
        await h.Mediator.Send(new RunShellCommand("ls -la"));
        Assert.Equal(2, h.Shell.Runs);
        Assert.Equal(0, h.Checkpoints.Created);
        Assert.False(turn.CheckpointTaken);          // not marked as done: the next real mutation must still be covered

        await h.Mediator.Send(new RunShellCommand("ls > files.txt"));
        Assert.Equal(1, h.Checkpoints.Created);
        Assert.True(turn.CheckpointTaken);
    }

    [Theory]
    [InlineData("dotnet build")]
    [InlineData("dotnet test")]
    [InlineData("my-allowed-tool")]
    public async Task Checkpoint_StillTakenForAllowedButNotReadOnlyShell(string command)
    {
        var h = new TestHost();                      // the fake policy allows everything, like a user-added allow pattern would
        await h.Mediator.Send(new RunShellCommand(command));
        Assert.Equal(1, h.Checkpoints.Created);
    }

    [Fact] public void ResultFactory_ReadsTheErrorOfEveryResultShape()
    {
        var error = Ass.Domain.Common.Error.Of("x.fail", "fail");
        Assert.Same(error, ResultFactory.ErrorOf(Ass.Domain.Common.Result.Fail(error)));
        Assert.Null(ResultFactory.ErrorOf(Ass.Domain.Common.Result.Ok()));
        Assert.Same(error, ResultFactory.ErrorOf(Ass.Domain.Common.Result<int>.Fail(error)));
        Assert.Same(error, ResultFactory.ErrorOf(Ass.Domain.Common.Result<string>.Fail(error)));   // second call for a type uses the cached accessor
        Assert.Same(error, ResultFactory.ErrorOf(Ass.Domain.Common.Result<string>.Fail(error)));
        Assert.Null(ResultFactory.ErrorOf(Ass.Domain.Common.Result<string>.Ok("v")));
        Assert.Null(ResultFactory.ErrorOf("not a result"));
        Assert.Null(ResultFactory.ErrorOf<string?>(null));
    }
}
