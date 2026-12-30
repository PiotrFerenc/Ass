using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// Corners of the check against the disk that <see cref="RevalidationTests"/> leaves out. One restored sample for the
/// whole class; every test loads it with a service of its own and puts back what it changed on disk.
/// </summary>
public sealed class RevalidationEdgeTests(RevalidationEdgeTests.Sample sample) : IClassFixture<RevalidationEdgeTests.Sample>, IDisposable
{
    public sealed class Sample : IDisposable
    {
        internal SampleSolution Solution { get; } = new();
        public void Dispose() => Solution.Dispose();
    }

    private readonly SampleSolution _sln = sample.Solution;
    private readonly RoslynWorkspaceService _svc = new(new TestRoot(sample.Solution.Root), NullLogger<RoslynWorkspaceService>.Instance);
    private readonly Dictionary<string, string?> _original = [];

    public void Dispose()
    {
        _svc.Dispose();
        foreach (var (path, text) in _original)
        {
            if (text is null) { File.Delete(path); } else { File.WriteAllText(path, text); }
        }
    }

    /// <summary>Writes a file of the shared sample and remembers what was there, to put it back after the test.</summary>
    private void WriteOnDisk(string path, string text)
    {
        _original.TryAdd(path, File.Exists(path) ? File.ReadAllText(path) : null);
        File.WriteAllText(path, text);
    }

    private async Task<Solution> LoadAsync()
    {
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        return lease.Solution;
    }

    private static async Task<string> TextAsync(Solution sol, string path) =>
        (await sol.GetDocument(sol.GetDocumentIdsWithFilePath(path)[0])!.GetTextAsync()).ToString();

    [Fact]
    public async Task WriteReportedWhileTheCheckReadsTheDisk_IsKept_AndTheDiskIsAskedAgainNextTime()
    {
        const string onDisk = "namespace Lib; public class OnDisk { }";
        const string reported = "namespace Lib; public class Reported { }";
        var path = _sln.Path_("Lib/Shapes.cs");
        await LoadAsync();
        WriteOnDisk(path, onDisk);
        // Our tool reports a write after the check has looked at the disk and before it applies what it read.
        _svc.RevalidationWalked = () => { _svc.RevalidationWalked = null; _svc.NotifyFileWritten(path, reported); };
        _svc.BeginTurn();

        // The newer, reported text is not overwritten by what the check read a moment earlier...
        Assert.Equal(reported, await TextAsync(await LoadAsync(), path));
        Assert.Equal(0, _svc.RefreshedDocuments);
        // ...but which of the two is really on disk is unknown, so the next use checks again without being asked, and the disk wins.
        Assert.Equal(onDisk, await TextAsync(await LoadAsync(), path));
        Assert.Equal(1, _svc.RefreshedDocuments);
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task FileInAnotherEncoding_IsReadWithItsLetters_AndAReportedTextSurvivesTheCheck()
    {
        var windows1250 = System.Text.CodePagesEncodingProvider.Instance.GetEncoding(1250)!;
        const string first = "namespace Lib; public class Gęś { }", second = "namespace Lib; public class Żółw { string S = \"ąśź\"; }";
        var path = _sln.Path_("Lib/Shapes.cs");
        WriteOnDisk(path, first);
        File.WriteAllBytes(path, windows1250.GetBytes(first));
        await LoadAsync();
        _svc.NotifyFileWritten(path, first);   // what a refactoring does when Roslyn chose another code page
        _svc.BeginTurn();
        Assert.Equal(first, await TextAsync(await LoadAsync(), path));

        File.WriteAllBytes(path, windows1250.GetBytes(second));
        _svc.BeginTurn();
        Assert.Equal(second, await TextAsync(await LoadAsync(), path));
        Assert.Equal(1, _svc.LoadCount);
    }

    [Fact]
    public async Task DiskThatCannotBeReadDuringTheCheck_FallsBackToAReload()
    {
        var path = _sln.Path_("Lib/Shapes.cs");
        var first = await LoadAsync();
        WriteOnDisk(path, File.ReadAllText(path) + "\npublic class EditedByUser { }\n");
        _svc.RevalidationWalked = () => { _svc.RevalidationWalked = null; throw new IOException("the disk went away"); };
        _svc.BeginTurn();

        var second = await LoadAsync();
        Assert.Equal(2, _svc.LoadCount);
        Assert.Contains("EditedByUser", await TextAsync(second, path));
        Assert.NotSame(first.Workspace, second.Workspace);
        // the reload left nothing to check: the next use takes the state as it is
        Assert.Same(second, await LoadAsync());
    }

    [Fact]
    public async Task FileDeleted_FromAProjectWithExplicitCompileItems_Reloads()
    {
        var csproj = _sln.Path_("Lib/Lib.csproj");
        var listed = _sln.Path_("Lib/Listed.cs");
        var excluded = _sln.Path_("Lib/Excluded.cs");
        WriteOnDisk(listed, "namespace Lib; public class Listed { }");
        WriteOnDisk(excluded, "namespace Lib; public class Excluded { }");
        WriteOnDisk(csproj, File.ReadAllText(csproj).Replace("</Project>", "<ItemGroup><Compile Remove=\"Excluded.cs\" /></ItemGroup></Project>"));
        var first = await LoadAsync();
        Assert.Single(first.GetDocumentIdsWithFilePath(listed));
        Assert.Empty(first.GetDocumentIdsWithFilePath(excluded));

        // Not a document: deleting it changes nothing, whatever the project file says.
        File.Delete(excluded);
        _svc.BeginTurn();
        Assert.Same(first, await LoadAsync());
        Assert.Equal(1, _svc.LoadCount);

        // A document of a project that does not simply take every file: only MSBuild knows what the items are now.
        File.Delete(listed);
        _svc.BeginTurn();
        var second = await LoadAsync();
        Assert.Equal(2, _svc.LoadCount);
        Assert.Equal(0, _svc.RemovedDocumentCount);
        Assert.Empty(second.GetDocumentIdsWithFilePath(listed));
    }
}
