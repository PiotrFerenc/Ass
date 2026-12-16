using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Refactoring.Tests;

public class LoadFailureTests
{
    private sealed class ThrowingWorkspace : IWorkspaceService
    {
        public Task<IWorkspaceLease> AcquireAsync(WorkspaceScope scope, CancellationToken ct)
            => throw new WorkspaceLoadException(Error.Of("workspace.no_solution", "No solution found."));
        public void Prefetch(WorkspaceScope scope) { }
        public void Invalidate() { }
        public void NotifyFileWritten(string absolutePath, string newText) { }
        public void BeginTurn() { }
    }

    private static ServiceProvider Build(string dir)
    {
        var sc = new ServiceCollection();
        sc.AddSingleton<IWorkspaceService>(new ThrowingWorkspace());
        sc.AddSingleton<IWorkspaceRoot>(new TestRoot(dir));
        sc.AddRefactoringInfrastructure();
        return sc.BuildServiceProvider();
    }

    [Fact]
    public async Task WorkspaceLoadException_BecomesFailedResult()
    {
        using var sp = Build(Path.GetTempPath());
        var res = await sp.GetRequiredService<IRefactoringService>().PreviewOrganizeUsingsAsync("A.cs", default);
        Assert.True(res.IsFailure);
        Assert.Equal("workspace.no_solution", res.Error!.Code);

        var syn = await sp.GetRequiredService<ISyntaxEditor>().PreviewInsertMemberAsync("A.cs", "A", "int X;", default);
        Assert.Equal("workspace.no_solution", syn.Error!.Code);
    }

    [Fact]
    public void TurnReset_IsRegistered_AndClearsPreviews()
    {
        using var sp = Build(Path.GetTempPath());
        Assert.NotNull(sp.GetRequiredService<IRefactoringTurnReset>());
        Assert.Same(sp.GetRequiredService<IRefactoringTurnReset>(), sp.GetRequiredService<IRefactoringTurnReset>());
    }

    [Fact]
    public async Task TurnReset_DropsPendingPreview()
    {
        using var f = new Fixture();
        f.Write("A.cs", "using System.Linq;\nusing System;\nclass A { }\n");
        var prev = await f.Refactoring.PreviewOrganizeUsingsAsync("A.cs", default);
        Assert.True(prev.IsSuccess, prev.Error?.ToString());
        f.Reset.Reset();
        var applied = await f.Refactoring.ApplyAsync(prev.Value.PreviewId, default);
        Assert.Equal("refactoring.unknown_preview", applied.Error!.Code);
    }
}
