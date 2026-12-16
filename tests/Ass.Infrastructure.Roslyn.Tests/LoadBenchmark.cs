using System.Diagnostics;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// AR-3h benchmark. Run: ASS_BENCH_SLN=/path/to/dir-or-.sln ASS_BENCH_FILE=relative/File.cs dotnet test --filter LoadBenchmark
/// (a no-op unless ASS_BENCH_SLN is set). ASS_BENCH_FILE selects the project for OpenProject.
/// </summary>
public class LoadBenchmark
{
    [Fact]
    public async Task OpenSolution_vs_OpenProject()
    {
        var target = Environment.GetEnvironmentVariable("ASS_BENCH_SLN");
        if (string.IsNullOrWhiteSpace(target)) { return; }   // skipped by default (xunit 2 has no runtime skip)
        var root = File.Exists(target) ? Path.GetDirectoryName(Path.GetFullPath(target))! : Path.GetFullPath(target);
        var file = Environment.GetEnvironmentVariable("ASS_BENCH_FILE");

        using var svc = new RoslynWorkspaceService(new TestRoot(root), NullLogger<RoslynWorkspaceService>.Instance);
        var sw = Stopwatch.StartNew();
        await using (var l = await svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            Console.WriteLine($"[bench] OpenSolution: {sw.Elapsed.TotalSeconds:F1} s, projects={l.Solution.Projects.Count()}, mem={GC.GetTotalMemory(false) / 1048576} MB");
        }
        svc.BeginTurn();
        if (file is null) { Console.WriteLine("[bench] set ASS_BENCH_FILE to also measure OpenProject"); return; }
        sw.Restart();
        await using (var l = await svc.AcquireAsync(WorkspaceScope.ProjectContaining(file), default))
        {
            Console.WriteLine($"[bench] OpenProject: {sw.Elapsed.TotalSeconds:F1} s, projects={l.Solution.Projects.Count()}, mem={GC.GetTotalMemory(false) / 1048576} MB");
        }
    }
}
