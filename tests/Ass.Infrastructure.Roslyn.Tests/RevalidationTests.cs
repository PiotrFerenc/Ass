using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// The workspace is kept across turns; BeginTurn/Invalidate only ask for a check against the disk. These tests pin
/// down what that check must notice (the user edits files between turns) and what it must not reload for.
/// </summary>
public sealed class RevalidationTests : IDisposable
{
    private readonly SampleSolution _sln = new();
    private readonly RoslynWorkspaceService _svc;

    public RevalidationTests() => _svc = new RoslynWorkspaceService(new TestRoot(_sln.Root), NullLogger<RoslynWorkspaceService>.Instance);

    public void Dispose() { _svc.Dispose(); _sln.Dispose(); }

    private async Task<Solution> LoadAsync()
    {
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        return lease.Solution;
    }

    private static async Task<string> TextAsync(Solution sol, string path) =>
        (await sol.GetDocument(sol.GetDocumentIdsWithFilePath(path)[0])!.GetTextAsync()).ToString();

    [Fact]
    public async Task BeginTurn_KeepsTheLoadedWorkspace_WhenNothingChanged()
    {
        var first = await LoadAsync();
        _svc.BeginTurn();
        Assert.True(_svc.HasLoadedState);
        var second = await LoadAsync();
        Assert.Same(first, second);
        Assert.Equal(1, _svc.LoadCount);
        Assert.Equal(0, _svc.RefreshedDocuments);
    }

    [Fact]
    public async Task Invalidate_WithoutChangesOnDisk_DoesNotReload()
    {
        var first = await LoadAsync();
        _svc.Invalidate();
        Assert.Same(first, await LoadAsync());
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task FileEditedOnDiskBetweenTurns_IsReReadInPlace()
    {
        var path = _sln.Path_("Lib/Shapes.cs");
        var first = await LoadAsync();
        Assert.DoesNotContain("EditedByUser", await TextAsync(first, path));

        File.WriteAllText(path, File.ReadAllText(path) + "\npublic class EditedByUser { }\n");
        _svc.BeginTurn();
        var second = await LoadAsync();

        Assert.Contains("EditedByUser", await TextAsync(second, path));
        Assert.Equal(1, _svc.LoadCount);
        Assert.Equal(1, _svc.RefreshedDocuments);
        // semantic results follow the new text
        var lib = second.Projects.Single(p => p.Name == "Lib");
        Assert.NotNull((await lib.GetCompilationAsync())!.GetTypeByMetadataName("Lib.EditedByUser"));

        // a second check with nothing new touches nothing
        _svc.BeginTurn();
        Assert.Same(second, await LoadAsync());
        Assert.Equal(1, _svc.RefreshedDocuments);
    }

    [Fact]
    public async Task EditThatKeepsLengthAndWriteTime_IsStillNoticed()
    {
        // Written right before the load: the timestamp alone cannot be trusted, so the content is hashed.
        var path = _sln.Path_("Lib/Shapes.cs");
        File.WriteAllText(path, "namespace Lib; public class AAAA { }");
        var stamp = File.GetLastWriteTimeUtc(path);
        var first = await LoadAsync();
        Assert.Contains("AAAA", await TextAsync(first, path));

        File.WriteAllText(path, "namespace Lib; public class BBBB { }");
        File.SetLastWriteTimeUtc(path, stamp);
        _svc.BeginTurn();
        Assert.Contains("BBBB", await TextAsync(await LoadAsync(), path));
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task TouchedFileWithSameContent_DoesNotChangeTheSolution()
    {
        var path = _sln.Path_("Lib/Shapes.cs");
        var first = await LoadAsync();
        await TextAsync(first, path); // text is loaded, so the check can compare
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-5));
        _svc.BeginTurn();
        Assert.Same(first, await LoadAsync());
        Assert.Equal(0, _svc.RefreshedDocuments);
    }

    [Fact]
    public async Task FileAddedOnDisk_IsAddedToItsProject_WithoutReload()
    {
        await LoadAsync();
        Directory.CreateDirectory(_sln.Path_("Lib/Sub"));
        var path = _sln.Path_("Lib/Sub/Added.cs");
        File.WriteAllText(path, "namespace Lib; public class AddedOnDisk { }");
        _svc.BeginTurn();
        Solution second;
        await using (var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            second = lease.Solution;
            Assert.Equal(1, _svc.LoadCount);
            Assert.Equal(1, _svc.AddedDocumentCount);
            var doc = lease.FindDocument(path)!;
            Assert.Equal("Lib", doc.Project.Name);
            Assert.Equal(["Sub"], doc.Folders);
            Assert.NotNull((await doc.Project.GetCompilationAsync())!.GetTypeByMetadataName("Lib.AddedOnDisk"));
        }

        // the file is an ordinary source file from now on: nothing to do when nothing changed, re-read when edited
        _svc.BeginTurn();
        Assert.Same(second, await LoadAsync());
        File.WriteAllText(path, "namespace Lib; public class EditedAfterwards { }");
        _svc.BeginTurn();
        Assert.Contains("EditedAfterwards", await TextAsync(await LoadAsync(), path));
        Assert.Equal(1, _svc.LoadCount);
        Assert.Equal(1, _svc.AddedDocumentCount);
    }

    [Fact]
    public async Task FileDeletedOnDisk_IsRemovedFromItsProject_WithoutReload()
    {
        var extra = _sln.Path_("Lib/Extra.cs");
        File.WriteAllText(extra, "namespace Lib; public class Extra { }");
        await using (var l = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { Assert.NotNull(l.FindDocument(extra)); }
        File.Delete(extra);
        _svc.BeginTurn();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Equal(1, _svc.LoadCount);
        Assert.Equal(1, _svc.RemovedDocumentCount);
        Assert.Null(lease.FindDocument(extra));
        var lib = lease.Solution.Projects.Single(p => p.Name == "Lib");
        Assert.Null((await lib.GetCompilationAsync())!.GetTypeByMetadataName("Lib.Extra"));
    }

    [Fact]
    public async Task FileOutsideEveryProject_AddedOrDeleted_ChangesNothing()
    {
        Directory.CreateDirectory(_sln.Path_("Fixtures"));
        var old = _sln.Path_("Fixtures/Old.cs");
        File.WriteAllText(old, "class OldFixture { }");
        var first = await LoadAsync();

        var path = _sln.Path_("Fixtures/Sample.cs");
        File.WriteAllText(path, "class NotCompiled { }");
        File.Delete(old);
        _svc.BeginTurn();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Same(first, lease.Solution);
        Assert.Null(lease.FindDocument(path));
        Assert.Equal(1, _svc.LoadCount);
        Assert.Equal(0, _svc.AddedDocumentCount);
    }

    [Fact]
    public async Task MultiTargetedProject_GetsTheNewFileInEveryTargetFramework()
    {
        var csproj = _sln.Path_("Lib/Lib.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("<TargetFramework>net10.0</TargetFramework>", "<TargetFrameworks>net10.0;net9.0</TargetFrameworks>"));
        _sln.Restore();
        var first = await LoadAsync();
        Assert.Equal(2, first.Projects.Count(p => p.FilePath == csproj));

        // found on disk at the next check
        var onDisk = _sln.Path_("Lib/OnDisk.cs");
        File.WriteAllText(onDisk, "namespace Lib; public class OnDisk { }");
        _svc.BeginTurn();
        var second = await LoadAsync();
        Assert.Equal(2, second.GetDocumentIdsWithFilePath(onDisk).Select(id => id.ProjectId).Distinct().Count());

        // created by our tool: there at once, and kept by the next check
        var byTool = _sln.Path_("Lib/ByTool.cs");
        File.WriteAllText(byTool, "namespace Lib; public class ByTool { }");
        _svc.NotifyFileWritten(byTool, "namespace Lib; public class ByTool { }");
        Assert.Equal(2, (await LoadAsync()).GetDocumentIdsWithFilePath(byTool).Length);
        _svc.BeginTurn();
        var third = await LoadAsync();
        Assert.Equal(2, third.GetDocumentIdsWithFilePath(byTool).Length);
        foreach (var lib in third.Projects.Where(p => p.FilePath == csproj))
        {
            var compilation = (await lib.GetCompilationAsync())!;
            Assert.NotNull(compilation.GetTypeByMetadataName("Lib.OnDisk"));
            Assert.NotNull(compilation.GetTypeByMetadataName("Lib.ByTool"));
        }

        // and a deleted file leaves every target framework
        File.Delete(onDisk);
        _svc.BeginTurn();
        Assert.Empty((await LoadAsync()).GetDocumentIdsWithFilePath(onDisk));
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task ProjectWithExplicitCompileItems_StillReloads_WhenAFileAppears()
    {
        var csproj = _sln.Path_("Lib/Lib.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("</Project>", "<ItemGroup><Compile Remove=\"Excluded/**\" /></ItemGroup></Project>"));
        await LoadAsync();
        Directory.CreateDirectory(_sln.Path_("Lib/Excluded"));
        var excluded = _sln.Path_("Lib/Excluded/X.cs");
        File.WriteAllText(excluded, "namespace Lib; public class X { }");
        _svc.BeginTurn();
        await using (var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            Assert.Equal(2, _svc.LoadCount); // only MSBuild knows whether the items cover the new file
            Assert.Null(lease.FindDocument(excluded));
            Assert.Equal(0, _svc.AddedDocumentCount);
        }

        // a project next to it that uses the default globs is still followed without a reload
        var inApp = _sln.Path_("App/New.cs");
        File.WriteAllText(inApp, "namespace App; public class New { }");
        _svc.BeginTurn();
        await using var again = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Equal(2, _svc.LoadCount);
        Assert.Equal("App", again.FindDocument(inApp)!.Project.Name);
    }

    [Fact]
    public async Task CompileItemsInDirectoryBuildTargets_MakeEveryNewFileReload()
    {
        // .targets, not .props: Directory.Build.props is imported before the SDK adds its default items.
        File.WriteAllText(_sln.Path_("Directory.Build.targets"), "<Project><ItemGroup><Compile Remove=\"**/*.Skipped.cs\" /></ItemGroup></Project>");
        await LoadAsync();
        var path = _sln.Path_("Lib/A.Skipped.cs");
        File.WriteAllText(path, "this does not compile");
        _svc.BeginTurn();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Equal(2, _svc.LoadCount);
        Assert.Null(lease.FindDocument(path));
    }

    [Fact]
    public async Task ProjectFileChangedOnDisk_Reloads()
    {
        await LoadAsync();
        var csproj = _sln.Path_("Lib/Lib.csproj");
        File.WriteAllText(csproj, File.ReadAllText(csproj).Replace("<Nullable>enable</Nullable>", "<Nullable>disable</Nullable><RootNamespace>Changed</RootNamespace>"));
        _svc.BeginTurn();
        var sol = await LoadAsync();
        Assert.Equal(2, _svc.LoadCount);
        Assert.Equal("Changed", sol.Projects.Single(p => p.Name == "Lib").DefaultNamespace);
    }

    [Fact]
    public async Task DirectoryBuildPropsAppearing_Reloads()
    {
        await LoadAsync();
        File.WriteAllText(_sln.Path_("Directory.Build.props"), "<Project><PropertyGroup><DefineConstants>$(DefineConstants);FROM_PROPS</DefineConstants></PropertyGroup></Project>");
        _svc.Invalidate();
        var sol = await LoadAsync();
        Assert.Equal(2, _svc.LoadCount);
        Assert.Contains("FROM_PROPS", sol.Projects.First().ParseOptions!.PreprocessorSymbolNames);
    }

    [Fact]
    public async Task FileCreatedByOurTool_IsVisibleAtOnce_AndProperlyLoadedAtTheNextCheck()
    {
        await LoadAsync();
        var path = _sln.Path_("Lib/Tool.cs");
        File.WriteAllText(path, "namespace Lib; public class ByTool { }");
        _svc.NotifyFileWritten(path, "namespace Lib; public class ByTool { }");
        await using (var l = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { Assert.Equal("Lib", l.FindDocument(path)!.Project.Name); }
        Assert.Equal(1, _svc.LoadCount);

        _svc.BeginTurn(); // Lib uses the default globs, so the file is where MSBuild would put it: no reload
        await using (var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            Assert.Equal(1, _svc.LoadCount);
            Assert.Equal("Lib", lease.FindDocument(path)!.Project.Name);
            Assert.Single(lease.Solution.GetDocumentIdsWithFilePath(path));
        }
        Assert.Equal(0, _svc.AddedDocumentCount); // it was added when written, not found by the check

        // from now on it is tracked like any other source file
        File.WriteAllText(path, "namespace Lib; public class EditedByUser { }");
        _svc.BeginTurn();
        Assert.Contains("EditedByUser", await TextAsync(await LoadAsync(), path));
        File.Delete(path);
        _svc.BeginTurn();
        Assert.Empty((await LoadAsync()).GetDocumentIdsWithFilePath(path));
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task OurOwnEdit_IsNotReadAgain_ButALaterDiskEditWins()
    {
        var path = _sln.Path_("Lib/Shapes.cs");
        await LoadAsync();
        File.WriteAllText(path, "namespace Lib; public class Ours { }");
        _svc.NotifyFileWritten(path, "namespace Lib; public class Ours { }");
        _svc.BeginTurn();
        Assert.Contains("Ours", await TextAsync(await LoadAsync(), path));
        Assert.Equal(0, _svc.RefreshedDocuments); // same content as the workspace already has

        File.WriteAllText(path, "namespace Lib; public class Theirs { }");
        _svc.BeginTurn();
        Assert.Contains("Theirs", await TextAsync(await LoadAsync(), path));
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task NonSourceFileWrittenByOurToolAndDeletedLater_DoesNotReload()
    {
        await LoadAsync();
        var readme = _sln.Path_("README.md");
        File.WriteAllText(readme, "notes");
        _svc.NotifyFileWritten(readme, "notes");
        File.Delete(readme);
        _svc.BeginTurn();
        await LoadAsync();
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task FileCreatedByOurToolAndDeletedAgain_IsNotLeftInTheWorkspace()
    {
        await LoadAsync();
        var path = _sln.Path_("Lib/Temp.cs");
        File.WriteAllText(path, "namespace Lib; public class Temp { }");
        _svc.NotifyFileWritten(path, "namespace Lib; public class Temp { }");
        File.Delete(path); // e.g. by a shell command
        _svc.Invalidate();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Null(lease.FindDocument(path));
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task UnexpectedFailureDuringTheCheck_FallsBackToReload_AndDoesNotBlockLaterRenames()
    {
        var from = _sln.Path_("Lib/Shapes.cs");
        var to = _sln.Path_("Lib/Circle.cs");
        await LoadAsync();
        File.WriteAllText(from, File.ReadAllText(from) + "\npublic class EditedByUser { }\n");
        _svc.RevalidationWalked = () => { _svc.RevalidationWalked = null; throw new InvalidOperationException("boom"); };
        _svc.BeginTurn();
        Assert.Contains("EditedByUser", await TextAsync(await LoadAsync(), from));
        Assert.Equal(2, _svc.LoadCount);

        File.Move(from, to);
        _svc.NotifyFileRenamed(from, to);
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.NotNull(lease.FindDocument(to));
        Assert.Equal(2, _svc.LoadCount); // renamed in place
    }

    [Fact]
    public async Task CancelledCheck_IsRepeated_AndLeavesTheStateUsable()
    {
        var from = _sln.Path_("Lib/Shapes.cs");
        var to = _sln.Path_("Lib/Circle.cs");
        var first = await LoadAsync();
        File.WriteAllText(from, File.ReadAllText(from) + "\npublic class EditedByUser { }\n");
        var added = _sln.Path_("Lib/Added.cs");
        File.WriteAllText(added, "namespace Lib; public class Added { }");

        using var cts = new CancellationTokenSource();
        _svc.RevalidationWalked = () => { _svc.RevalidationWalked = null; cts.Cancel(); };
        _svc.BeginTurn();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _svc.AcquireAsync(WorkspaceScope.WholeSolution, cts.Token));
        Assert.True(_svc.HasLoadedState);

        // no new BeginTurn: the cancelled check is still owed, and it finds both changes
        await using (var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            Assert.NotSame(first, lease.Solution);
            Assert.Contains("EditedByUser", await TextAsync(lease.Solution, from));
            Assert.NotNull(lease.FindDocument(added));
        }
        Assert.Equal(1, _svc.LoadCount);

        File.Move(from, to);
        _svc.NotifyFileRenamed(from, to);
        await using var after = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.NotNull(after.FindDocument(to));
        Assert.Equal(1, _svc.LoadCount); // an in-place rename still works: no check was left "in progress"
    }

    [Fact]
    public async Task CancelledAcquire_BeforeTheFirstLoad_DoesNotLoad()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _svc.AcquireAsync(WorkspaceScope.WholeSolution, cts.Token));
        Assert.False(_svc.HasLoadedState);
    }

    [Fact]
    public async Task BuildInputWrittenByOurTool_IsReloadedInTheBackground()
    {
        await LoadAsync();
        _svc.PrefetchDelay = TimeSpan.FromMilliseconds(20);
        var csproj = _sln.Path_("Lib/Lib.csproj");
        var changed = File.ReadAllText(csproj).Replace("<Nullable>enable</Nullable>", "<Nullable>disable</Nullable><RootNamespace>Changed</RootNamespace>");
        File.WriteAllText(csproj, changed);
        _svc.NotifyFileWritten(csproj, changed);

        // nobody acquires the workspace: the reload has to start by itself
        for (var i = 0; i < 600 && _svc.LoadCount < 2; i++) { await Task.Delay(100); }
        await _svc.PrefetchTask.WaitAsync(TimeSpan.FromSeconds(120));
        Assert.Equal(2, _svc.LoadCount);
        Assert.Equal("Changed", (await LoadAsync()).Projects.Single(p => p.Name == "Lib").DefaultNamespace);
        Assert.Equal(2, _svc.LoadCount);
    }

    [Fact]
    public async Task RenameThatCannotBeFollowedInPlace_IsCheckedInTheBackground()
    {
        await LoadAsync();
        _svc.PrefetchDelay = TimeSpan.FromMilliseconds(20);
        var from = _sln.Path_("Lib/Shapes.cs");
        var to = _sln.Path_("App/Shapes.cs");
        File.Move(from, to);
        _svc.NotifyFileRenamed(from, to);
        // nobody acquires the workspace: the check that moves the document has to start by itself
        for (var i = 0; i < 600 && _svc.AddedDocumentCount < 1; i++) { await Task.Delay(100); }
        await _svc.PrefetchTask.WaitAsync(TimeSpan.FromSeconds(120));
        Assert.Equal(1, _svc.AddedDocumentCount);
        Assert.Equal(1, _svc.RemovedDocumentCount);
    }

    [Fact]
    public async Task DisposeWhileLoading_DoesNotLeaveALoadedWorkspaceBehind()
    {
        _svc.LoadStarting = () => _svc.Dispose();
        _svc.Prefetch(WorkspaceScope.WholeSolution);
        await _svc.PrefetchTask.WaitAsync(TimeSpan.FromSeconds(120));
        Assert.False(_svc.HasLoadedState);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => _svc.AcquireAsync(WorkspaceScope.WholeSolution, default));
    }

    [Fact]
    public async Task EditedThenRenamedFile_SurvivesTheNextCheckWithoutReload()
    {
        var from = _sln.Path_("Lib/Shapes.cs");
        var to = _sln.Path_("Lib/Circle.cs");
        await LoadAsync();
        var text = File.ReadAllText(from) + "\npublic class EditedFirst { }\n";
        File.WriteAllText(from, text);
        _svc.NotifyFileWritten(from, text);
        File.Move(from, to);
        _svc.NotifyFileRenamed(from, to);
        _svc.BeginTurn();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Contains("EditedFirst", (await lease.FindDocument(to)!.GetTextAsync()).ToString());
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task WriteReportedWhileLoading_IsNotLost()
    {
        var path = _sln.Path_("Lib/Shapes.cs");
        _svc.LoadStarting = () => _svc.NotifyFileWritten(path, "namespace Lib; public class WrittenDuringLoad { }");
        _svc.Prefetch(WorkspaceScope.WholeSolution);
        await _svc.PrefetchTask.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Contains("WrittenDuringLoad", await TextAsync(await LoadAsync(), path));
    }

    [Fact]
    public async Task Prefetch_RunsAgain_WhenInvalidatedWhileLoading()
    {
        var path = _sln.Path_("Lib/Shapes.cs");
        _svc.LoadStarting = () =>
        {
            _svc.LoadStarting = null;
            File.WriteAllText(path, "namespace Lib; public class ChangedDuringLoad { }");
            File.WriteAllText(_sln.Path_("Lib/Lib.csproj"), File.ReadAllText(_sln.Path_("Lib/Lib.csproj")).Replace("<Nullable>enable</Nullable>", "<Nullable>disable</Nullable>"));
            _svc.Invalidate();
        };
        _svc.Prefetch(WorkspaceScope.WholeSolution);
        await _svc.PrefetchTask.WaitAsync(TimeSpan.FromSeconds(120));
        Assert.Equal(2, _svc.LoadCount); // the project file changed after the snapshot: reloaded in the background
        Assert.Contains("ChangedDuringLoad", await TextAsync(await LoadAsync(), path));
        Assert.Equal(2, _svc.LoadCount);
    }

    [Fact]
    public async Task RenamedFile_IsRenamedInPlace_AndSurvivesTheNextCheck()
    {
        var from = _sln.Path_("Lib/Shapes.cs");
        var to = _sln.Path_("Lib/Circle.cs");
        await LoadAsync();
        File.Move(from, to);
        _svc.NotifyFileRenamed(from, to);
        await using (var l = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            Assert.Null(l.FindDocument(from));
            var doc = l.FindDocument(to);
            Assert.Equal("Circle.cs", doc!.Name);
            Assert.Equal("Lib", doc.Project.Name);
        }
        _svc.BeginTurn();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.NotNull(lease.FindDocument(to));
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task RenameIntoAnotherDirectory_FallsBackToACheckAgainstTheDisk()
    {
        var from = _sln.Path_("Lib/Shapes.cs");
        var to = _sln.Path_("App/Shapes.cs");
        await LoadAsync();
        File.Move(from, to);
        _svc.NotifyFileRenamed(from, to);
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        // Not renamed in place (another project); the check finds one file gone and one new, both under default globs.
        Assert.Null(lease.FindDocument(from));
        Assert.Equal("App", lease.FindDocument(to)!.Project.Name);
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task FailedSolutionLoad_KeepsTheLoadedProject()
    {
        File.Delete(_sln.Path_("Sample.slnx"));
        await using (await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Lib/Shapes.cs"), default)) { }
        var ex = await Assert.ThrowsAsync<WorkspaceLoadException>(() => _svc.AcquireAsync(WorkspaceScope.WholeSolution, default));
        Assert.Equal("workspace.no_solution", ex.Error.Code);
        Assert.True(_svc.HasLoadedState);
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Lib/Shapes.cs"), default);
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task OpeningAnotherProject_KeepsEditsAndTheOwnerOfAddedFiles()
    {
        // A project nested inside Lib's directory: once it is loaded too, the "nearest project" guess for a new file
        // under it would change. The file must stay where it was put.
        Directory.CreateDirectory(_sln.Path_("Lib/Nested"));
        File.WriteAllText(_sln.Path_("Lib/Nested/Nested.csproj"), File.ReadAllText(_sln.Path_("Lib/Lib.csproj")));
        File.WriteAllText(_sln.Path_("Lib/Nested/N.cs"), "namespace Nested; public class N { }");
        File.WriteAllText(_sln.Path_("Lib/Lib.csproj"), File.ReadAllText(_sln.Path_("Lib/Lib.csproj")).Replace("</Project>", "<ItemGroup><Compile Remove=\"Nested/**\" /></ItemGroup></Project>"));
        File.Delete(_sln.Path_("Sample.slnx"));

        await using (await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Lib/Shapes.cs"), default)) { }
        var shapes = _sln.Path_("Lib/Shapes.cs");
        var added = _sln.Path_("Lib/Nested/New.cs");
        _svc.NotifyFileWritten(shapes, "namespace Lib; public class EditedInMemory { }");
        _svc.NotifyFileWritten(added, "namespace Lib; public class New { }");

        await using var lease = await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Lib/Nested/N.cs"), default);
        Assert.Contains(lease.Solution.Projects, p => p.Name == "Nested");
        Assert.Equal("Lib", lease.FindDocument(added)!.Project.Name);
        Assert.Single(lease.Solution.GetDocumentIdsWithFilePath(added));
        Assert.Contains("EditedInMemory", await TextAsync(lease.Solution, shapes));
    }

    [Fact]
    public async Task RenameInProjectOnlyState_SurvivesOpeningAnotherProject()
    {
        // No solution file: projects are opened one by one, and the MSBuild workspace's own solution (which the next
        // OpenProject starts from) still has the file under its old name.
        File.Delete(_sln.Path_("Sample.slnx"));
        var from = _sln.Path_("Lib/Shapes.cs");
        var to = _sln.Path_("Lib/Circle.cs");
        await using (await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Lib/Shapes.cs"), default)) { }
        File.Move(from, to);
        _svc.NotifyFileRenamed(from, to);

        await using (var lease = await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("App/Program.cs"), default))
        {
            Assert.Contains(lease.Solution.Projects, p => p.Name == "App");
            Assert.Null(lease.FindDocument(from));
            Assert.Equal("Lib", lease.FindDocument(to)!.Project.Name);
            Assert.Contains("ShapeBase", await TextAsync(lease.Solution, to));
        }
        _svc.BeginTurn();
        await using var again = await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("App/Program.cs"), default);
        Assert.Null(again.FindDocument(from));
        Assert.NotNull(again.FindDocument(to));
    }
}

/// <summary>Restore happening after the workspace was loaded (what <c>dotnet build</c> does) must lead to a reload.</summary>
public sealed class RestoreAfterLoadTests : IDisposable
{
    private readonly SampleSolution _sln = new(restore: false);
    private readonly RoslynWorkspaceService _svc;

    public RestoreAfterLoadTests() => _svc = new RoslynWorkspaceService(new TestRoot(_sln.Root), NullLogger<RoslynWorkspaceService>.Instance);

    public void Dispose() { _svc.Dispose(); _sln.Dispose(); }

    [Fact]
    public async Task RestoreAfterLoad_ReloadsAndResolvesReferences()
    {
        Assert.False(File.Exists(_sln.Path_("Lib/obj/project.assets.json")));
        try
        {
            await using var before = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        }
        catch (WorkspaceLoadException) { /* an unrestored solution may not load at all; it must load after the restore */ }
        var loads = _svc.LoadCount;

        _sln.Restore();
        _svc.Invalidate();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Equal(loads + 1, _svc.LoadCount);
        var lib = lease.Solution.Projects.Single(p => p.Name == "Lib");
        var errors = (await lib.GetCompilationAsync())!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        Assert.Empty(errors);

        _svc.Invalidate(); // and once restored, a further check is a no-op
        await using (lease) { }
        await using var again = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Equal(loads + 1, _svc.LoadCount);
    }
}
