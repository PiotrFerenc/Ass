using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;
using System.Diagnostics;

namespace Ass.Infrastructure.Roslyn.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly SampleSolution _sln = new();
    private readonly RoslynWorkspaceService _svc;

    public WorkspaceTests() => _svc = new RoslynWorkspaceService(new TestRoot(_sln.Root), NullLogger<RoslynWorkspaceService>.Instance);

    public void Dispose() { _svc.Dispose(); _sln.Dispose(); }

    [Fact]
    public async Task OpenSolution_LoadsBothProjects_AndReportsLoadTime()
    {
        var sw = Stopwatch.StartNew();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        sw.Stop();
        Console.WriteLine($"[perf] OpenSolution small sample: {sw.ElapsedMilliseconds} ms");
        Assert.Equal(2, lease.Solution.Projects.Count());
        Assert.NotNull(lease.FindDocument(_sln.Path_("Lib/Shapes.cs")));
        Assert.NotNull(lease.FindProject(_sln.Path_("App/App.csproj")));
    }

    [Fact]
    public async Task OpenProject_LoadsProjectContainingFile()
    {
        var sw = Stopwatch.StartNew();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Lib/Shapes.cs"), default);
        Console.WriteLine($"[perf] OpenProject Lib: {sw.ElapsedMilliseconds} ms");
        Assert.Single(lease.Solution.Projects);
        Assert.NotNull(lease.FindDocument(_sln.Path_("Lib/Shapes.cs")));
    }

    [Fact]
    public async Task ProjectScope_ThenWholeSolution_ReloadsWithAllProjects()
    {
        await using (await _svc.AcquireAsync(WorkspaceScope.ProjectContaining("Lib/Shapes.cs"), default)) { }
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Equal(2, lease.Solution.Projects.Count());
    }

    [Fact]
    public async Task Leases_AreSerialised()
    {
        var first = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        var second = _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        await Task.Delay(300);
        Assert.False(second.IsCompleted);
        await first.DisposeAsync();
        await using var lease = await second.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(lease.Solution);
    }

    [Fact]
    public async Task Acquire_HonoursCancellationWhileWaiting()
    {
        await using var held = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        using var cts = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _svc.AcquireAsync(WorkspaceScope.WholeSolution, cts.Token));
    }

    [Fact]
    public async Task NotifyFileWritten_UpdatesInMemoryTextWithoutReload()
    {
        await using (var l = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        var path = _sln.Path_("Lib/Shapes.cs");
        _svc.NotifyFileWritten(path, "namespace Lib; public class Changed { }");
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        var text = (await lease.FindDocument(path)!.GetTextAsync()).ToString();
        Assert.Contains("Changed", text);
    }

    [Fact]
    public async Task NotifyFileWritten_NewFile_IsAddedToOwningProject()
    {
        await using (var l = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        var path = _sln.Path_("Lib/New.cs");
        _svc.NotifyFileWritten(path, "namespace Lib; public class Fresh { }");
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Equal("Lib", lease.FindDocument(path)!.Project.Name);
    }

    [Fact]
    public async Task Invalidate_ReloadsFromDisk()
    {
        var path = _sln.Path_("Lib/Shapes.cs");
        await using (var l = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        _svc.NotifyFileWritten(path, "// in memory only");
        File.WriteAllText(path, "namespace Lib; public class OnDisk { }");
        _svc.Invalidate();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Contains("OnDisk", (await lease.FindDocument(path)!.GetTextAsync()).ToString());
    }

    [Fact]
    public async Task WritingCsproj_TriggersFullReload()
    {
        await using (var l = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        var csproj = _sln.Path_("Lib/Lib.csproj");
        var path = _sln.Path_("Lib/Shapes.cs");
        _svc.NotifyFileWritten(path, "// stale overlay");
        var changed = File.ReadAllText(csproj).Replace("<Nullable>enable</Nullable>", "<Nullable>disable</Nullable>");
        File.WriteAllText(csproj, changed);
        _svc.NotifyFileWritten(csproj, changed);
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Equal(2, _svc.LoadCount);
        Assert.DoesNotContain("stale overlay", (await lease.FindDocument(path)!.GetTextAsync()).ToString());
    }

    [Fact]
    public async Task Invalidate_DropsInMemoryTextThatIsNotOnDisk_WithoutReload()
    {
        await using (var l = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        var path = _sln.Path_("Lib/Shapes.cs");
        _svc.NotifyFileWritten(path, "// in memory only");
        _svc.Invalidate();
        await using var lease = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Contains("IShape", (await lease.FindDocument(path)!.GetTextAsync()).ToString());
        Assert.Equal(1, _svc.LoadCount);
    }

    [Theory]
    [InlineData("/a/b/Directory.Build.props", true)]
    [InlineData("/a/.editorconfig", true)]
    [InlineData("/a/X.csproj", true)]
    [InlineData("/a/X.slnx", true)]
    [InlineData("/a/X.cs", false)]
    public void IsBuildInput_Classifies(string path, bool expected) =>
        Assert.Equal(expected, RoslynWorkspaceService.IsBuildInput(path));

    [Theory]
    [InlineData("/a/obj/project.assets.json", true)]
    [InlineData("/a/Directory.Packages.props", true)]
    public void IsBuildInput_CoversRestoreOutput(string path, bool expected) =>
        Assert.Equal(expected, RoslynWorkspaceService.IsBuildInput(path));

    [Fact]
    public async Task Dispose_ReleasesWorkspace()
    {
        await using (var l = await _svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        Assert.True(_svc.HasLoadedState);
        _svc.Dispose();
        Assert.False(_svc.HasLoadedState);
    }

    [Fact]
    public async Task Prefetch_LoadsInBackground()
    {
        _svc.Prefetch(WorkspaceScope.WholeSolution);
        await _svc.PrefetchTask.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.True(_svc.HasLoadedState);
    }

    [Fact]
    public async Task MissingSolution_ThrowsLoadExceptionWithCode()
    {
        var empty = Path.Combine(Path.GetTempPath(), "ass-empty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            using var svc = new RoslynWorkspaceService(new TestRoot(empty), NullLogger<RoslynWorkspaceService>.Instance);
            var ex = await Assert.ThrowsAsync<WorkspaceLoadException>(() => svc.AcquireAsync(WorkspaceScope.WholeSolution, default));
            Assert.Equal("workspace.no_solution", ex.Error.Code);
            // the gate must have been released: a second call fails the same way instead of hanging
            await Assert.ThrowsAsync<WorkspaceLoadException>(() => svc.AcquireAsync(WorkspaceScope.WholeSolution, default).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally { Directory.Delete(empty, true); }
    }

    [Fact]
    public async Task PathOutsideRoot_IsRejected()
    {
        var ex = await Assert.ThrowsAsync<WorkspaceLoadException>(() => _svc.AcquireAsync(WorkspaceScope.ProjectContaining("../../etc/passwd"), default));
        Assert.Equal("path.outside_root", ex.Error.Code);
    }

    [Fact]
    public void SolutionDiscovery_PrefersSlnxThenShallowThenOrdinal()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ass-disc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        try
        {
            File.WriteAllText(Path.Combine(dir, "b.sln"), "");
            File.WriteAllText(Path.Combine(dir, "a.sln"), "");
            File.WriteAllText(Path.Combine(dir, "c.slnx"), "");
            File.WriteAllText(Path.Combine(dir, "sub", "z.slnx"), "");
            var found = SolutionDiscovery.Find(dir);
            Assert.Equal(["c.slnx", "a.sln", "b.sln"], found.Select(Path.GetFileName));
        }
        finally { Directory.Delete(dir, true); }
    }
}

/// <summary>The loaded solution is dropped when nobody uses it for a while, and each check against the disk is logged.</summary>
public sealed class WorkspaceLifetimeTests : IDisposable
{
    private readonly SampleSolution _sln = new();

    public void Dispose() => _sln.Dispose();

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger<RoslynWorkspaceService>
    {
        public List<(Microsoft.Extensions.Logging.LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) { Entries.Add((logLevel, formatter(state, exception))); }
        }
    }

    [Fact]
    public async Task IdleWorkspace_IsUnloaded_AndLoadedAgainOnNextUse()
    {
        var options = new RoslynWorkspaceOptions { IdleUnloadAfter = TimeSpan.FromMilliseconds(400) };
        using var svc = new RoslynWorkspaceService(new TestRoot(_sln.Root), NullLogger<RoslynWorkspaceService>.Instance, options);
        await using (var held = await svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            await Task.Delay(1200); // in use for longer than the idle period: must stay
            Assert.True(svc.HasLoadedState);
            Assert.Equal(0, svc.IdleUnloads);
        }
        for (var i = 0; i < 100 && svc.HasLoadedState; i++) { await Task.Delay(100); }
        Assert.False(svc.HasLoadedState);
        Assert.Equal(1, svc.IdleUnloads);

        await using var lease = await svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
        Assert.Equal(2, lease.Solution.Projects.Count());
        Assert.Equal(2, svc.LoadCount);
    }

    [Fact]
    public async Task IdleUnload_CanBeSwitchedOff()
    {
        var options = new RoslynWorkspaceOptions { IdleUnloadAfter = TimeSpan.Zero };
        using var svc = new RoslynWorkspaceService(new TestRoot(_sln.Root), NullLogger<RoslynWorkspaceService>.Instance, options);
        await using (await svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        await Task.Delay(800);
        Assert.True(svc.HasLoadedState);
    }

    [Fact]
    public async Task Revalidation_IsLoggedWithCounts_AtDebugWhenFast_AtInformationWhenSlow()
    {
        var log = new ListLogger();
        var options = new RoslynWorkspaceOptions { SlowRevalidation = TimeSpan.FromHours(1) };
        using (var svc = new RoslynWorkspaceService(new TestRoot(_sln.Root), log, options))
        {
            await using (await svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
            File.WriteAllText(_sln.Path_("Lib/Added.cs"), "namespace Lib; public class Added { }");
            svc.BeginTurn();
            await using (await svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        }
        var entry = Assert.Single(log.Entries, e => e.Message.StartsWith("Workspace revalidated", StringComparison.Ordinal));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Debug, entry.Level);
        Assert.Contains("1 added", entry.Message);
        Assert.Contains("reload: no", entry.Message);

        log.Entries.Clear();
        options = new RoslynWorkspaceOptions { SlowRevalidation = TimeSpan.Zero };
        using (var svc = new RoslynWorkspaceService(new TestRoot(_sln.Root), log, options))
        {
            await using (await svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
            svc.BeginTurn();
            await using (await svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        }
        entry = Assert.Single(log.Entries, e => e.Message.StartsWith("Workspace revalidated", StringComparison.Ordinal));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Information, entry.Level);
    }
}
