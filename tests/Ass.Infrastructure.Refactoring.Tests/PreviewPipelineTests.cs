using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Refactoring.Internal;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.DependencyInjection;

namespace Ass.Infrastructure.Refactoring.Tests;

/// <summary>
/// The shared preview/apply pipeline, driven with hand-made operations: what it refuses, what it never writes and
/// which error code says why. The refactorings themselves are tested elsewhere.
/// </summary>
public class PreviewPipelineTests : IDisposable
{
    private readonly Fixture _f = new();
    private readonly PreviewStore _store = new();
    public void Dispose() => _f.Dispose();

    private PreviewFactory Factory(IWorkspaceService? workspace = null) => new(workspace ?? _f.Workspace, _f.Root, _store);
    private ChangeApplier Applier() => new(_f.Workspace, _f.Root, _store);
    private string Abs(string name) => Path.Combine(_f.Dir, name);

    private Task<Result<RefactoringPreview>> Run(Func<OperationContext, Task<Result<Solution>>> op) =>
        Factory().RunAsync("test", WorkspaceScope.WholeSolution, op, default);

    private Task<Result<RefactoringPreview>> Plan(Func<OperationContext, ChangePlan> plan) =>
        Factory().PlanAsync("test", WorkspaceScope.WholeSolution, ctx => Task.FromResult<Result<ChangePlan>>(plan(ctx)), default);

    private static Solution WithText(OperationContext ctx, string path, string text)
    {
        var doc = ctx.GetDocument(path).Value;
        return doc.Project.Solution.WithDocumentText(doc.Id, SourceText.From(text));
    }

    private sealed class FailingWorkspace(Exception failure) : IWorkspaceService
    {
        public Task<IWorkspaceLease> AcquireAsync(WorkspaceScope scope, CancellationToken ct) => throw failure;
        public void Prefetch(WorkspaceScope scope) { }
        public void Invalidate() { }
        public void NotifyFileWritten(string absolutePath, string newText) { }
        public void BeginTurn() { }
    }

    // ------------------------------------------------------------ workspace and operation failures
    [Fact]
    public async Task WorkspaceThatCannotBeLoaded_IsAFailedResult_ForBothKindsOfPreview()
    {
        var broken = Factory(new FailingWorkspace(new InvalidOperationException("msbuild exploded")));
        var run = await broken.RunAsync("test", WorkspaceScope.WholeSolution, _ => throw new Xunit.Sdk.XunitException("must not run"), default);
        Assert.Equal("workspace.unavailable", run.Error?.Code);
        Assert.Contains("msbuild exploded", run.Error!.Message);
        var plan = await broken.PlanAsync("test", WorkspaceScope.WholeSolution, _ => throw new Xunit.Sdk.XunitException("must not run"), default);
        Assert.Equal("workspace.unavailable", plan.Error?.Code);
        Assert.Contains("msbuild exploded", plan.Error!.Message);

        // the workspace's own error keeps its code, also for file-level refactorings
        var noSolution = Factory(new FailingWorkspace(new WorkspaceLoadException(Error.Of("workspace.no_solution", "No solution found."))));
        var planned = await noSolution.PlanAsync("test", WorkspaceScope.WholeSolution, _ => throw new Xunit.Sdk.XunitException("must not run"), default);
        Assert.Equal("workspace.no_solution", planned.Error?.Code);
        Assert.Equal(0, _store.Count);
    }

    [Fact]
    public async Task Cancellation_IsNotTurnedIntoAFailedResult()
    {
        var cancelled = Factory(new FailingWorkspace(new OperationCanceledException()));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            cancelled.RunAsync("test", WorkspaceScope.WholeSolution, ctx => Task.FromResult<Result<Solution>>(ctx.Lease.Solution), default));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            cancelled.PlanAsync("test", WorkspaceScope.WholeSolution, _ => Task.FromResult<Result<ChangePlan>>(ChangePlan.Of()), default));

        // cancelled while the refactoring itself runs: through the public services
        _f.Write("A.cs", "namespace N;\npublic class Foo\n{\n    public void M() { }\n}\n");
        var stop = new CancellationToken(canceled: true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _f.Refactoring.PreviewRenameAsync(new SymbolRef(null, null, null, "N.Foo"), "Bar", stop));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _f.Refactoring.PreviewExtractInterfaceAsync(new SymbolRef(null, null, null, "N.Foo"), "IFoo", null, stop));
        Assert.False(File.Exists(Abs("IFoo.cs")));
    }

    [Fact]
    public async Task OperationThatThrows_IsAFailedResult_AndLeavesNoPreview()
    {
        _f.Write("A.cs", "class A { }\n");
        var run = await Run(_ => throw new InvalidOperationException("boom"));
        Assert.Equal("refactoring.failed", run.Error?.Code);
        Assert.Equal("boom", run.Error!.Message);
        var plan = await Factory().PlanAsync("test", WorkspaceScope.WholeSolution, _ => throw new InvalidOperationException("bang"), default);
        Assert.Equal("refactoring.failed", plan.Error?.Code);
        Assert.Equal("bang", plan.Error!.Message);
        Assert.Equal(0, _store.Count);
    }

    // ------------------------------------------------------------ solution-producing operations
    [Fact]
    public async Task SolutionThatAddsOrRemovesProjectsOrDocuments_IsRefused()
    {
        _f.Write("A.cs", "class A { }\n");
        _f.Write("B.cs", "class B { }\n");

        var addedProject = await Run(ctx => Task.FromResult<Result<Solution>>(ctx.Lease.Solution.AddProject("Extra", "Extra", LanguageNames.CSharp).Solution));
        Assert.Equal("refactoring.unsupported", addedProject.Error?.Code);
        Assert.Contains("projects", addedProject.Error!.Message);

        var removedProject = await Run(ctx => Task.FromResult<Result<Solution>>(ctx.Lease.Solution.RemoveProject(ctx.Lease.Solution.ProjectIds[0])));
        Assert.Equal("refactoring.unsupported", removedProject.Error?.Code);

        var addedDocument = await Run(ctx => Task.FromResult<Result<Solution>>(
            ctx.Lease.Solution.Projects.First().AddDocument("C.cs", "class C { }", filePath: Abs("C.cs")).Project.Solution));
        Assert.Equal("refactoring.unsupported", addedDocument.Error?.Code);
        Assert.Contains("documents", addedDocument.Error!.Message);

        var removedDocument = await Run(ctx => Task.FromResult<Result<Solution>>(ctx.Lease.Solution.RemoveDocument(ctx.GetDocument("B.cs").Value.Id)));
        Assert.Equal("refactoring.unsupported", removedDocument.Error?.Code);

        Assert.Equal(0, _store.Count);
        Assert.False(File.Exists(Abs("C.cs")));
        Assert.True(File.Exists(Abs("B.cs")));
    }

    [Fact]
    public async Task SolutionWithoutARealTextChange_IsNoChanges()
    {
        _f.Write("A.cs", "class A { }\r\n");
        var untouched = await Run(ctx => Task.FromResult<Result<Solution>>(ctx.Lease.Solution));
        Assert.Equal("refactoring.no_changes", untouched.Error?.Code);

        // a new document state with the same text, and the same text with other line endings: nothing to write
        var sameText = await Run(ctx => Task.FromResult<Result<Solution>>(WithText(ctx, "A.cs", "class A { }\r\n")));
        Assert.Equal("refactoring.no_changes", sameText.Error?.Code);
        var otherEndings = await Run(ctx => Task.FromResult<Result<Solution>>(WithText(ctx, "A.cs", "class A { }\n")));
        Assert.Equal("refactoring.no_changes", otherEndings.Error?.Code);
        Assert.Equal(0, _store.Count);
    }

    [Fact]
    public async Task FileThatChangedOrVanishedWhileThePreviewWasComputed_IsRefused()
    {
        var path = _f.Write("A.cs", "class A { }\n");
        var stale = await Run(ctx =>
        {
            File.WriteAllText(path, "class A { int x; }\n");
            return Task.FromResult<Result<Solution>>(WithText(ctx, "A.cs", "class B { }\n"));
        });
        Assert.Equal("refactoring.stale", stale.Error?.Code);
        Assert.Contains("A.cs", stale.Error!.Message);
        Assert.Equal("class A { int x; }\n", _f.Read("A.cs"));

        var gone = await Run(ctx =>
        {
            File.Delete(path);
            return Task.FromResult<Result<Solution>>(WithText(ctx, "A.cs", "class B { }\n"));
        });
        Assert.Equal("file.not_found", gone.Error?.Code);
        Assert.Equal(0, _store.Count);
    }

    // ------------------------------------------------------------ change plans
    [Fact]
    public async Task Plan_PathsOutsideTheWorkspaceRoot_AreRefused_WhateverTheOperation()
    {
        var inside = _f.Write("A.cs", "class A { }\n");
        var outside = Path.Combine(Path.GetDirectoryName(_f.Dir)!, "ass-outside-" + Guid.NewGuid().ToString("N") + ".cs");

        var plans = new ChangePlan[]
        {
            ChangePlan.Of(edits: [new PlannedEdit(outside, "x")]),
            ChangePlan.Of(creates: [new PlannedCreate(outside, "x", "\n")]),
            ChangePlan.Of(renames: [new PlannedRename(outside, Abs("B.cs"))]),
            ChangePlan.Of(renames: [new PlannedRename(inside, outside)]),
        };
        foreach (var plan in plans)
        {
            var p = await Plan(_ => plan);
            Assert.Equal("path.outside_root", p.Error?.Code);
        }
        Assert.False(File.Exists(outside));
        Assert.Equal(0, _store.Count);
    }

    [Fact]
    public async Task Plan_ThatTouchesAFileTwice_OrMissesItsFiles_IsRefused()
    {
        var a = _f.Write("A.cs", "class A { }\n");
        Directory.CreateDirectory(Abs("Dir"));

        async Task<Error?> Fail(ChangePlan plan) => (await Plan(_ => plan)).Error;

        var twice = await Fail(ChangePlan.Of(edits: [new PlannedEdit(a, "class A1 { }\n"), new PlannedEdit(a, "class A2 { }\n")]));
        Assert.Equal("refactoring.failed", twice?.Code);
        Assert.Contains("touched twice", twice!.Message);

        var editThenCreate = await Fail(ChangePlan.Of(edits: [new PlannedEdit(a, "class A1 { }\n")], creates: [new PlannedCreate(a, "x", "\n")]));
        Assert.Contains("touched twice", editThenCreate!.Message);

        var editThenRename = await Fail(ChangePlan.Of(edits: [new PlannedEdit(a, "class A1 { }\n")], renames: [new PlannedRename(a, Abs("B.cs"))]));
        Assert.Equal("refactoring.failed", editThenRename?.Code);
        Assert.Contains("touched twice", editThenRename!.Message);

        Assert.Equal("file.not_found", (await Fail(ChangePlan.Of(edits: [new PlannedEdit(Abs("Missing.cs"), "x")])))?.Code);
        Assert.Equal("file.not_found", (await Fail(ChangePlan.Of(renames: [new PlannedRename(Abs("Missing.cs"), Abs("B.cs"))])))?.Code);

        var noDirectory = await Fail(ChangePlan.Of(creates: [new PlannedCreate(Abs("Nope/New.cs"), "x", "\n")]));
        Assert.Equal("refactoring.failed", noDirectory?.Code);
        Assert.Contains("Nope/New.cs", noDirectory!.Message);

        // a directory in the way counts as an existing target, for a new file and for a rename
        Assert.Equal("refactoring.target_exists", (await Fail(ChangePlan.Of(creates: [new PlannedCreate(Abs("Dir"), "x", "\n")])))?.Code);
        Assert.Equal("refactoring.target_exists", (await Fail(ChangePlan.Of(renames: [new PlannedRename(a, Abs("Dir"))])))?.Code);

        Assert.Equal("refactoring.no_changes", (await Fail(ChangePlan.Of()))?.Code);
        Assert.Equal("refactoring.no_changes", (await Fail(ChangePlan.Of(edits: [new PlannedEdit(a, "class A { }\n")])))?.Code);

        Assert.Equal(0, _store.Count);
        Assert.Equal("class A { }\n", _f.Read("A.cs"));
        Assert.Equal(["A.cs"], Directory.EnumerateFiles(_f.Dir, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Plan_EditOfAFileThatChangedOnDiskSinceTheWorkspaceLoaded_IsStale()
    {
        var a = _f.Write("A.cs", "class A { }\n");
        var p = await Plan(_ =>
        {
            File.WriteAllText(a, "class A { int x; }\n");
            return ChangePlan.Of(edits: [new PlannedEdit(a, "class B { }\n")]);
        });
        Assert.Equal("refactoring.stale", p.Error?.Code);
        Assert.Equal("class A { int x; }\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task Plan_EditCreateAndRename_ArePreviewedTogether_AndAppliedInOneGo()
    {
        var a = _f.Write("A.cs", "class A\r\n{\r\n}\r\n");
        var old = _f.Write("old.cs", "class Old { }\n");
        var p = await Plan(_ => ChangePlan.Of(
            edits: [new PlannedEdit(a, "class A\n{\n    int x;\n}\n")],
            creates: [new PlannedCreate(Abs("New.cs"), "class New\n{\n}\n", "\r\n")],
            renames: [new PlannedRename(old, Abs("Old.cs"))]));
        Assert.True(p.IsSuccess, p.Error?.ToString());

        Assert.Equal(["A.cs", "New.cs", "Old.cs"], p.Value.Diffs.Select(d => d.Path));
        Assert.Equal("--- a/A.cs\n+++ b/A.cs\n@@ -1,3 +1,4 @@\n class A\n {\n+    int x;\n }\n", p.Value.Diffs[0].UnifiedDiff);
        Assert.Equal((1, 0), (p.Value.Diffs[0].Added, p.Value.Diffs[0].Removed));
        Assert.Equal("new file: New.cs\n--- /dev/null\n+++ b/New.cs\n@@ -0,0 +1,3 @@\n+class New\n+{\n+}\n", p.Value.Diffs[1].UnifiedDiff);
        Assert.Equal((3, 0), (p.Value.Diffs[1].Added, p.Value.Diffs[1].Removed));
        Assert.Equal("rename from old.cs\nrename to Old.cs\n", p.Value.Diffs[2].UnifiedDiff);

        // nothing on disk yet
        Assert.Equal("class A\r\n{\r\n}\r\n", _f.Read("A.cs"));
        Assert.False(File.Exists(Abs("New.cs")));
        Assert.True(File.Exists(old));

        var applied = await Applier().ApplyAsync(p.Value.PreviewId, default);
        Assert.True(applied.IsSuccess, applied.Error?.ToString());
        Assert.Equal(["A.cs", "New.cs", "Old.cs"], applied.Value.ChangedFiles);
        Assert.Equal("class A\r\n{\r\n    int x;\r\n}\r\n", _f.Read("A.cs"));   // the edit takes the file's line endings
        Assert.Equal("class New\r\n{\r\n}\r\n", _f.Read("New.cs"));               // the new file the ones it was planned with
        Assert.Equal("class Old { }\n", _f.Read("Old.cs"));
        Assert.False(File.Exists(old));
        Assert.Equal([a, Abs("New.cs")], _f.Workspace.Notified.Select(n => n.Path));
        Assert.Equal([(old, Abs("Old.cs"))], _f.Workspace.Renamed);
        Assert.Equal(0, _store.Count);
    }

    // ------------------------------------------------------------ apply
    [Fact]
    public async Task Apply_WhenOneFileOfSeveralIsStale_WritesNone()
    {
        _f.Write("A.cs", "namespace N;\npublic class Foo { }\n");
        var b = _f.Write("B.cs", "namespace N;\npublic class User { Foo f; }\n");
        var p = await _f.Refactoring.PreviewRenameAsync(new SymbolRef(null, null, null, "N.Foo"), "Bar", default);
        Assert.True(p.IsSuccess, p.Error?.ToString());
        Assert.Equal(2, p.Value.Diffs.Count);

        File.WriteAllText(b, "namespace N;\npublic class User { Foo f; int x; }\n");
        var applied = await _f.Refactoring.ApplyAsync(p.Value.PreviewId, default);
        Assert.Equal("refactoring.stale", applied.Error?.Code);
        Assert.Contains("B.cs", applied.Error!.Message);
        Assert.Equal("namespace N;\npublic class Foo { }\n", _f.Read("A.cs"));
        Assert.Empty(_f.Workspace.Notified);
    }

    [Fact]
    public async Task Apply_WhenAFileOfThePreviewWasDeleted_IsStale()
    {
        var a = _f.Write("A.cs", "class Foo { }\n");
        var edit = await _f.Refactoring.PreviewRenameAsync(new SymbolRef(null, null, null, "Foo"), "Bar", default);
        Assert.True(edit.IsSuccess, edit.Error?.ToString());
        File.Delete(a);
        var applied = await _f.Refactoring.ApplyAsync(edit.Value.PreviewId, default);
        Assert.Equal("refactoring.stale", applied.Error?.Code);
        Assert.Contains("no longer exists", applied.Error!.Message);
        Assert.False(File.Exists(a));

        var old = _f.Write("old.cs", "class Widget { }\n");
        var rename = await _f.Refactoring.PreviewRenameFileToTypeAsync("old.cs", default);
        Assert.True(rename.IsSuccess, rename.Error?.ToString());
        File.Delete(old);
        var renamed = await _f.Refactoring.ApplyAsync(rename.Value.PreviewId, default);
        Assert.Equal("refactoring.stale", renamed.Error?.Code);
        Assert.Contains("old.cs", renamed.Error!.Message);
        Assert.False(File.Exists(Abs("Widget.cs")));
        Assert.Empty(_f.Workspace.Renamed);
    }

    [Fact]
    public async Task Apply_WhenWritingFailsHalfWay_NamesTheFilesAlreadyChanged()
    {
        _f.Write("A.cs", "class A { }\n");
        Directory.CreateDirectory(Abs("Sub"));
        var p = await Plan(_ => ChangePlan.Of(edits: [new PlannedEdit(Abs("A.cs"), "class A2 { }\n")],
            creates: [new PlannedCreate(Abs("Sub/New.cs"), "class New { }\n", "\n")]));
        Assert.True(p.IsSuccess, p.Error?.ToString());

        Directory.Delete(Abs("Sub"));
        var applied = await Applier().ApplyAsync(p.Value.PreviewId, default);
        Assert.Equal("refactoring.write_failed", applied.Error?.Code);
        Assert.StartsWith("1 of 2 changes failed:\n  'Sub/New.cs': ", applied.Error!.Message);
        Assert.EndsWith("Already changed: A.cs.", applied.Error.Message);
        Assert.Equal(Abs("A.cs"), Assert.Single(_f.Workspace.Notified).Path);   // the workspace knows what is on the disk
        Assert.Equal("class A2 { }\n", _f.Read("A.cs"));
    }

    [Fact]
    public async Task Apply_WhenWritingFails_ReportsWriteFailed_AndKeepsThePreview()
    {
        _f.Write("A.cs", "class A { }\n");
        Directory.CreateDirectory(Abs("Sub"));
        var p = await Plan(_ => ChangePlan.Of(creates: [new PlannedCreate(Abs("Sub/New.cs"), "class New { }\n", "\n")]));
        Assert.True(p.IsSuccess, p.Error?.ToString());

        Directory.Delete(Abs("Sub"));
        var applied = await Applier().ApplyAsync(p.Value.PreviewId, default);
        Assert.Equal("refactoring.write_failed", applied.Error?.Code);
        Assert.Contains("Sub/New.cs", applied.Error!.Message);
        Assert.Empty(_f.Workspace.Notified);

        // the preview is still there: once the directory is back the same id applies
        Directory.CreateDirectory(Abs("Sub"));
        var again = await Applier().ApplyAsync(p.Value.PreviewId, default);
        Assert.True(again.IsSuccess, again.Error?.ToString());
        Assert.Equal("class New { }\n", _f.Read("Sub/New.cs"));
    }

    [Fact]
    public async Task PathOutsideTheRoot_IsRefusedByEveryPathBasedPreview()
    {
        _f.Write("A.cs", "class A\n{\n    void M(string s) { }\n}\n");
        Assert.Equal("path.outside_root", (await _f.Generators.PreviewAddNullChecksAsync("../A.cs", 3, null, null, default)).Error?.Code);
        Assert.Equal("path.outside_root", (await _f.Syntax.PreviewRemoveMemberAsync("../A.cs", "A", "M", default)).Error?.Code);
        Assert.Equal("path.outside_root", (await _f.Refactoring.PreviewExtractMethodAsync("../A.cs", 3, 3, "X", default)).Error?.Code);
        Assert.Equal("path.outside_root", (await _f.Refactoring.PreviewApplyCodeFixAsync("../A.cs", "CS0168", 3, default)).Error?.Code);
        Assert.Equal("path.outside_root", (await _f.Refactoring.PreviewRenameAsync(new SymbolRef("../A.cs", 1, 7, null), "B", default)).Error?.Code);

        // inside the root, but not a file of the loaded workspace
        Assert.Equal("file.not_in_workspace", (await _f.Generators.PreviewAddNullChecksAsync("Zzz.cs", 3, null, null, default)).Error?.Code);
        Assert.Equal("file.not_in_workspace", (await _f.Syntax.PreviewRemoveMemberAsync("Zzz.cs", "A", "M", default)).Error?.Code);
        Assert.Equal("file.not_in_workspace", (await _f.Refactoring.PreviewOrganizeUsingsAsync("Zzz.cs", default)).Error?.Code);
        Assert.Equal("file.not_in_workspace", (await _f.Refactoring.PreviewRenameFileToTypeAsync("Zzz.cs", default)).Error?.Code);
        Assert.Equal("file.not_in_workspace", (await _f.Refactoring.PreviewMoveTypeToFileAsync("Zzz.cs", "A", default)).Error?.Code);
    }
}
