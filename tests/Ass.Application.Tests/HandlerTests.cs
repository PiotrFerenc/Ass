using Ass.Application.Features.Checkpoints;
using Ass.Application.Features.Code;
using Ass.Application.Features.Diagnostics;
using Ass.Application.Features.Files;
using Ass.Application.Features.Git;
using Ass.Application.Features.Refactoring;
using Ass.Application.Features.Session;
using Ass.Application.Features.Shell;
using Ass.Application.Features.Syntax;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

public class HandlerTests
{
    private static readonly Error Boom = Error.Of("x.fail", "fail");
    private static readonly SymbolRef Sym = new(null, null, null, "N.A");

    [Fact] public async Task ReadFile_Ok() { var h = new TestHost(); var r = await h.Mediator.Send(new ReadFileQuery("a.cs")); Assert.True(r.IsSuccess); Assert.Equal("a.cs", r.Value.Path); }
    [Fact] public async Task ReadFile_PortFailurePropagates() { var h = new TestHost(); h.Fs.Fail = Boom; var r = await h.Mediator.Send(new ReadFileQuery("a.cs")); Assert.Equal("x.fail", r.Error!.Code); }
    [Fact] public async Task WriteFile_Ok_And_Fail()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new WriteFileCommand("a.cs", "t"))).IsSuccess);
        h.Fs.Fail = Boom;
        Assert.True((await h.Mediator.Send(new WriteFileCommand("a.cs", "t"))).IsFailure);
    }
    [Fact] public async Task PreviewWrite_Ok() => Assert.True((await new TestHost().Mediator.Send(new PreviewWriteFileQuery("a.cs", "t"))).IsSuccess);
    [Fact] public async Task PreviewEdit_And_Edit_Ok()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new PreviewEditFileQuery("a.cs", "a", "b"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new EditFileCommand("a.cs", "a", "b"))).IsSuccess);
        h.Fs.Fail = Boom;
        Assert.True((await h.Mediator.Send(new EditFileCommand("a.cs", "a", "b"))).IsFailure);
    }
    [Fact] public async Task Glob_And_Grep()
    {
        var h = new TestHost();
        Assert.Single((await h.Mediator.Send(new GlobFilesQuery("**/*.cs"))).Value);
        Assert.Single((await h.Mediator.Send(new GrepFilesQuery(new GrepOptions("x")))).Value);
        h.Fs.Fail = Boom;
        Assert.True((await h.Mediator.Send(new GrepFilesQuery(new GrepOptions("x")))).IsFailure);
    }
    [Fact] public async Task Shell_Allowed_Runs() { var h = new TestHost(); var r = await h.Mediator.Send(new RunShellCommand("dotnet build")); Assert.True(r.IsSuccess); Assert.Equal(1, h.Shell.Runs); }
    [Fact]
    public async Task Shell_uses_configured_defaults_and_bounds_the_requested_timeout()
    {
        var h = new TestHost();
        await h.Mediator.Send(new RunShellCommand("ls"));
        Assert.Equal(h.Settings.ShellTimeout, h.Shell.Last!.Timeout);
        Assert.Equal(h.Settings.ShellMaxOutputBytes, h.Shell.Last.MaxOutputBytes);

        await h.Mediator.Send(new RunShellCommand("ls", null, TimeSpan.FromDays(3), 2048));
        Assert.Equal(TimeSpan.FromMinutes(30), h.Shell.Last!.Timeout);
        Assert.Equal(2048, h.Shell.Last.MaxOutputBytes);
    }

    [Fact] public async Task Shell_RequireApproval_StillRuns() { var h = new TestHost(CommandDecision.RequireApproval); Assert.True((await h.Mediator.Send(new RunShellCommand("ls"))).IsSuccess); }
    [Fact] public async Task Git_AllOperations()
    {
        var h = new TestHost();
        Assert.Equal("main", (await h.Mediator.Send(new GetGitStatusQuery())).Value.Branch);
        Assert.Equal("diff", (await h.Mediator.Send(new GetGitDiffQuery())).Value);
        Assert.Equal("all", (await h.Mediator.Send(new GetGitAllChangesDiffQuery())).Value);
        Assert.Equal("abc123", (await h.Mediator.Send(new GitCommitCommand("msg"))).Value);
        Assert.True((await h.Mediator.Send(new GitCreateBranchCommand("feature/x"))).IsSuccess);
        h.Git.Fail = Boom;
        Assert.True((await h.Mediator.Send(new GitCreateBranchCommand("feature/x"))).IsFailure);
        Assert.True((await h.Mediator.Send(new GitCommitCommand("msg"))).IsFailure);
    }
    [Fact] public async Task InitGit_ReturnsResult_WithoutCheckpoint()
    {
        var h = new TestHost();
        var res = await h.Mediator.Send(new InitGitRepositoryCommand());
        Assert.Equal("abc123", res.Value.BaselineCommit);
        Assert.Contains("secret.env", res.Value.ExcludedSecretFiles);
        Assert.Equal(0, h.Checkpoints.Created);
    }
    [Fact] public async Task Checkpoints_CreateListRestore()
    {
        var h = new TestHost();
        Assert.Equal("c1", (await h.Mediator.Send(new CreateCheckpointCommand("l"))).Value.Id);
        Assert.Single((await h.Mediator.Send(new ListCheckpointsQuery())).Value);
        Assert.Equal(1, (await h.Mediator.Send(new RestoreCheckpointCommand("c1"))).Value.Written);
        h.Checkpoints.Fail = true;
        Assert.Equal("checkpoint.not_found", (await h.Mediator.Send(new RestoreCheckpointCommand("c1"))).Error!.Code);
    }
    [Fact] public async Task CodeNavigation_All()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new FindSymbolsQuery("A"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new GoToDefinitionQuery(Sym))).IsSuccess);
        Assert.True((await h.Mediator.Send(new FindReferencesQuery(Sym))).IsSuccess);
        Assert.True((await h.Mediator.Send(new GetOutlineQuery("a.cs"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new GetTypeHierarchyQuery(Sym))).IsSuccess);
        h.Nav.Fail = Boom;
        Assert.True((await h.Mediator.Send(new GoToDefinitionQuery(Sym))).IsFailure);
    }
    [Fact] public async Task Diagnostics_Ok_And_Fail()
    {
        var h = new TestHost();
        Assert.Single((await h.Mediator.Send(new GetDiagnosticsQuery())).Value);
        h.Diagnostics.Fail = Boom;
        Assert.True((await h.Mediator.Send(new GetDiagnosticsQuery("a.csproj"))).IsFailure);
    }
    [Fact] public async Task Refactorings_All()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new PreviewRenameQuery(Sym, "B"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewExtractMethodQuery("a.cs", 1, 2, "M"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewChangeSignatureQuery(Sym, "void M()"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewOrganizeUsingsQuery("a.cs"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewApplyCodeFixQuery("a.cs", "CS0", 1))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewExtractInterfaceQuery(Sym, "IA", ["M"]))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewMoveTypeToFileQuery("a.cs", "B"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewRenameFileToTypeQuery("a.cs"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewMoveFileQuery("a.cs", "b/a.cs"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewGenerateTestSkeletonQuery(Sym))).IsSuccess);
        Assert.Equal("validation.invalid", (await h.Mediator.Send(new PreviewMoveTypeToFileQuery("a.cs", " "))).Error!.Code);
        Assert.True((await h.Mediator.Send(new PreviewExtractInterfaceQuery(Sym, "", null))).IsFailure);
        Assert.True((await h.Mediator.Send(new ApplyRefactoringCommand("p1"))).IsSuccess);
        h.Refactoring.Fail = Error.Of("refactoring.stale", "s");
        Assert.Equal("refactoring.stale", (await h.Mediator.Send(new ApplyRefactoringCommand("p1"))).Error!.Code);
    }
    [Fact] public async Task SyntaxEdits_All()
    {
        var h = new TestHost();
        Assert.True((await h.Mediator.Send(new PreviewReplaceMemberQuery("a.cs", "M", "void M(){}"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewInsertMemberQuery("a.cs", "A", "int x;"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new PreviewRemoveMemberQuery("a.cs", "A", "M"))).IsSuccess);
        Assert.True((await h.Mediator.Send(new ApplySyntaxEditCommand("p2"))).IsSuccess);
        h.Syntax.Fail = Boom;
        Assert.True((await h.Mediator.Send(new ApplySyntaxEditCommand("p2"))).IsFailure);
    }
    [Fact] public async Task MemoryAndSessions()
    {
        var h = new TestHost();
        Assert.Equal("mem", (await h.Mediator.Send(new LoadProjectMemoryQuery())).Value);
        Assert.Single((await h.Mediator.Send(new ListSessionsQuery())).Value);
        Assert.Null((await new TestHost(memory: null).Mediator.Send(new LoadProjectMemoryQuery())).Value);
    }
}

public class DiRegistrationTests
{
    [Fact] public void EveryRequestHandlerIsResolvable()
    {
        var h = new TestHost();
        var handlerTypes = typeof(ApplicationServiceCollectionExtensions).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(Mediator.IRequestHandler<,>)))
            .ToList();
        Assert.True(handlerTypes.Count >= 30);
        foreach (var t in handlerTypes)
            Assert.NotNull(h.Provider.GetService(t));
    }
}
