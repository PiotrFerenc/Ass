using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// What the workspace service answers when there is nothing it can load: each case has its own error code, names the
/// file it tried, leaves no half-loaded state behind and does not block the next caller.
/// </summary>
public sealed class WorkspaceLoadFailureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ass-wsfail-" + Guid.NewGuid().ToString("N"));
    private readonly RoslynWorkspaceService _svc;

    public WorkspaceLoadFailureTests()
    {
        Directory.CreateDirectory(_dir);
        _svc = new RoslynWorkspaceService(new TestRoot(_dir), NullLogger<RoslynWorkspaceService>.Instance);
    }

    public void Dispose() { _svc.Dispose(); Directory.Delete(_dir, true); }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private async Task<Domain.Common.Error> FailureAsync(WorkspaceScope scope)
    {
        var ex = await Assert.ThrowsAsync<WorkspaceLoadException>(() => _svc.AcquireAsync(scope, default).WaitAsync(TimeSpan.FromSeconds(60)));
        return ex.Error;
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ProjectScope_WithoutAPath_Fails(string path)
    {
        var error = await FailureAsync(WorkspaceScope.ProjectContaining(path));
        Assert.Equal(Domain.Common.Error.Of("workspace.no_project", "Project scope requires a file path."), error);
    }

    [Theory]
    [InlineData("src/deep/File.cs")]       // existing directories without a project
    [InlineData("not/there/File.cs")]      // directories that do not exist
    [InlineData("Missing.csproj")]         // a project file that does not exist is not taken at its word
    public async Task ProjectScope_WithNoProjectUpToTheRoot_Fails_AndLoadsNothing(string path)
    {
        Write("src/deep/File.cs", "class C { }");
        var error = await FailureAsync(WorkspaceScope.ProjectContaining(path));
        Assert.Equal(Domain.Common.Error.Of("workspace.no_project", $"No .csproj found for '{path}'."), error);
        Assert.Equal(0, _svc.LoadCount);
        Assert.False(_svc.HasLoadedState);
    }

    [Fact]
    public async Task ProjectSearch_StopsAtTheWorkspaceRoot()
    {
        // A project above the root is somebody else's: the search must not walk out to it.
        var inner = Path.Combine(_dir, "inner");
        Directory.CreateDirectory(inner);
        Write("Outer.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        using var svc = new RoslynWorkspaceService(new TestRoot(inner), NullLogger<RoslynWorkspaceService>.Instance);
        var ex = await Assert.ThrowsAsync<WorkspaceLoadException>(() => svc.AcquireAsync(WorkspaceScope.ProjectContaining("a/File.cs"), default));
        Assert.Equal("workspace.no_project", ex.Error.Code);
        Assert.Equal(0, svc.LoadCount);
    }

    [Fact]
    public async Task SolutionWithoutProjects_Fails_AsEmpty()
    {
        Write("Empty.slnx", "<Solution>\n</Solution>\n");
        var error = await FailureAsync(WorkspaceScope.WholeSolution);
        Assert.Equal("workspace.empty", error.Code);
        Assert.StartsWith("Solution loaded with no projects.", error.Message);
        Assert.False(_svc.HasLoadedState);
        // the gate was released and nothing was kept: the same question gets the same answer
        Assert.Equal("workspace.empty", (await FailureAsync(WorkspaceScope.WholeSolution)).Code);
        Assert.Equal(2, _svc.LoadCount);
    }

    [Fact]
    public async Task SolutionFileThatCannotBeRead_Fails_NamingTheChosenFile()
    {
        // Two candidates: .slnx before .sln, and it is the chosen one the error is about.
        Write("Broken.slnx", "this is not a solution file");
        Write("Other.sln", "neither is this");
        var error = await FailureAsync(WorkspaceScope.WholeSolution);
        Assert.Equal("workspace.load_failed", error.Code);
        Assert.StartsWith("Failed to open 'Broken.slnx': ", error.Message);
        Assert.False(_svc.HasLoadedState);
    }

    [Fact]
    public async Task SolutionWhoseProjectsAreMissing_Fails_WithTheLoadersOwnReason_WhichIsAlsoLogged()
    {
        Write("Lost.slnx", "<Solution>\n  <Project Path=\"Missing/Missing.csproj\" />\n</Solution>\n");
        var log = new ListLogger();
        using var svc = new RoslynWorkspaceService(new TestRoot(_dir), log);
        var ex = await Assert.ThrowsAsync<WorkspaceLoadException>(() => svc.AcquireAsync(WorkspaceScope.WholeSolution, default));
        Assert.Equal("workspace.empty", ex.Error.Code);
        var missing = Path.Combine(_dir, "Missing", "Missing.csproj");
        Assert.Equal($"Solution loaded with no projects. Details: Project file not found: '{missing}'", ex.Error.Message);
        Assert.Contains((LogLevel.Warning, $"Workspace load failure: Project file not found: '{missing}'"), log.Entries);
        Assert.False(svc.HasLoadedState);
    }

    [Fact]
    public async Task SeveralProjectsInOneDirectory_TheFirstByNameOwnsTheFile_UnlessTheOtherIsNamed()
    {
        const string sdk = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";
        var a = Write("Two/A.csproj", sdk);
        var b = Write("Two/B.csproj", sdk);
        Write("Two/sub/Code.cs", "class C { }");
        await using (var lease = await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Two/sub/Code.cs"), default))
        {
            Assert.Equal([a], lease.Solution.Projects.Select(p => p.FilePath));
        }
        await using (var lease = await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Two/B.csproj"), default))
        {
            Assert.Equal([a, b], lease.Solution.Projects.Select(p => p.FilePath).Order());
            Assert.Equal("B", lease.FindProject(b)!.Name);
        }
    }

    [Fact]
    public async Task ProjectFileThatCannotBeEvaluated_IsRefusedWithTheReason_NotLoadedEmpty()
    {
        Write("Bad/Bad.csproj", "<Project><PropertyGroup>");
        Write("Bad/Code.cs", "class C { int x = \"s\"; }");

        var ex = await Assert.ThrowsAsync<WorkspaceLoadException>(() => _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Bad/Code.cs"), default));

        Assert.Equal("workspace.load_failed", ex.Error.Code);
        Assert.Contains("Bad/Bad.csproj", ex.Error.Message);
        Assert.Contains("Details:", ex.Error.Message);
    }

    private sealed class ListLogger : ILogger<RoslynWorkspaceService>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) { Entries.Add((logLevel, formatter(state, exception))); }
        }
    }

    [Fact]
    public void SolutionDiscovery_LooksThreeLevelsDeep_AndSkipsBuildAndToolDirectories()
    {
        Write("a/b/c/Deep.sln", "");
        Write("a/b/c/d/TooDeep.sln", "");
        Write("a/Mid.SLNX", "");
        Write("a/Notes.txt", "");
        foreach (var skipped in new[] { "bin", "obj", "node_modules", ".git", ".vs", ".ass", ".idea" }) { Write($"{skipped}/Hidden.sln", ""); }
        Assert.Equal(["a/Mid.SLNX", "a/b/c/Deep.sln"], SolutionDiscovery.Find(_dir).Select(p => Path.GetRelativePath(_dir, p)));
        Assert.Empty(SolutionDiscovery.Find(Path.Combine(_dir, "does-not-exist")));
    }
}
