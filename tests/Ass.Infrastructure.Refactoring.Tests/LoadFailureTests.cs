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
    public void TurnReset_IsRegistered_AsOneInstance()
    {
        using var sp = Build(Path.GetTempPath());
        Assert.NotNull(sp.GetRequiredService<IRefactoringTurnReset>());
        Assert.Same(sp.GetRequiredService<IRefactoringTurnReset>(), sp.GetRequiredService<IRefactoringTurnReset>());
    }

    [Fact]
    public async Task A_preview_is_applied_after_a_turn_boundary()
    {
        using var f = new Fixture();
        f.Write("A.cs", "using System.Linq;\nusing System;\nclass A { }\n");
        var prev = await f.Refactoring.PreviewOrganizeUsingsAsync("A.cs", default);
        Assert.True(prev.IsSuccess, prev.Error?.ToString());
        f.Reset.Reset();   // the next turn starts: "ok, apply it"
        var applied = await f.Refactoring.ApplyAsync(prev.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        Assert.Equal(["A.cs"], applied.Value.ChangedFiles);
    }

    [Fact]
    public async Task A_preview_whose_file_changed_between_turns_is_refused_as_stale()
    {
        using var f = new Fixture();
        var path = f.Write("A.cs", "using System.Linq;\nusing System;\nclass A { }\n");
        var prev = await f.Refactoring.PreviewOrganizeUsingsAsync("A.cs", default);
        Assert.True(prev.IsSuccess, prev.Error?.ToString());
        f.Reset.Reset();
        File.AppendAllText(path, "// edited by the user between the turns\n");
        var applied = await f.Refactoring.ApplyAsync(prev.Value.PreviewId, default);
        Assert.Equal("refactoring.stale", applied.Error!.Code);
        Assert.Contains("changed after the preview; run the preview again", applied.Error.Message);
        Assert.Contains("using System.Linq;\nusing System;", f.Read("A.cs"));   // nothing was written
    }

    [Fact]
    public async Task Syntax_edit_and_generator_previews_follow_the_same_rule()
    {
        // They share the preview store and the apply step with the refactorings, so the fingerprint check covers them too.
        using var f = new Fixture();
        var path = f.Write("A.cs", "class A\n{\n    void M() { }\n}\n");
        f.Write("B.cs", "class B\n{\n    private readonly int _x;\n}\n");

        var edit = await f.Syntax.PreviewRemoveMemberAsync("A.cs", "A", "M", default);
        Assert.True(edit.IsSuccess, edit.Error?.ToString());
        var ctor = await f.Generators.PreviewGenerateConstructorAsync(new Ass.Application.Models.SymbolRef("B.cs", 1, 7, null), null, false, default);
        Assert.True(ctor.IsSuccess, ctor.Error?.ToString());
        f.Reset.Reset();

        File.AppendAllText(path, "// edit\n");
        Assert.Equal("refactoring.stale", (await f.Syntax.ApplyAsync(edit.Value.PreviewId, default)).Error?.Code);
        var applied = await f.Refactoring.ApplyAsync(ctor.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        Assert.Contains("public B(int x)", f.Read("B.cs"));
    }

    [Fact]
    public async Task Clear_DropsPendingPreview()
    {
        using var f = new Fixture();
        f.Write("A.cs", "using System.Linq;\nusing System;\nclass A { }\n");
        var prev = await f.Refactoring.PreviewOrganizeUsingsAsync("A.cs", default);
        Assert.True(prev.IsSuccess, prev.Error?.ToString());
        f.Reset.Clear();   // a new or cleared session
        var applied = await f.Refactoring.ApplyAsync(prev.Value.PreviewId, default);
        Assert.Equal("refactoring.unknown_preview", applied.Error!.Code);
    }
}
