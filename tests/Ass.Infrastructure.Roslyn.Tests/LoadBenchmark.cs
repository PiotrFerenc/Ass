using System.Diagnostics;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// AR-3h benchmark. Run: ASS_BENCH_SLN=/path/to/dir-or-.sln ASS_BENCH_FILE=relative/File.cs dotnet test --filter LoadBenchmark
/// (a no-op unless ASS_BENCH_SLN is set). ASS_BENCH_FILE selects the project for OpenProject. Besides the load times it
/// prints what keeping the workspace costs: revalidation with no change, after one touched, one added and one removed
/// source file, and the managed memory with the compilations of all projects alive. It touches one source file's
/// write time and creates one temporary .cs file in the target tree; both are undone before it returns.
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
        string touched, projectDir;
        await using (var l = await svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            Console.WriteLine($"[bench] OpenSolution: {sw.Elapsed.TotalSeconds:F1} s, projects={l.Solution.Projects.Count()}, documents={l.Solution.Projects.Sum(p => p.DocumentIds.Count)}, mem={GC.GetTotalMemory(false) / 1048576} MB");
            // A source file of the first project that lives next to its project file (not generated into obj).
            var project = l.Solution.Projects.OrderBy(p => p.FilePath, StringComparer.Ordinal).First(p => p.FilePath is not null);
            projectDir = Path.GetDirectoryName(project.FilePath)!;
            touched = project.Documents.Select(d => d.FilePath!).OrderBy(p => p, StringComparer.Ordinal)
                .First(p => p.StartsWith(projectDir, StringComparison.Ordinal) && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        }

        // Revalidation (AR-3a/AR-3g): what a turn boundary costs when the workspace is kept.
        await MeasureCheckAsync(svc, "no change (first)");
        await MeasureCheckAsync(svc, "no change");

        var writeTime = File.GetLastWriteTimeUtc(touched);
        var added = Path.Combine(projectDir, $"AssBench_{Guid.NewGuid():N}.cs");
        try
        {
            File.SetLastWriteTimeUtc(touched, DateTime.UtcNow.AddMinutes(-1));
            await MeasureCheckAsync(svc, "one touched .cs");
            File.WriteAllText(added, "namespace AssBench; internal static class Added { }\n");
            await MeasureCheckAsync(svc, "one added .cs");
        }
        finally
        {
            File.Delete(added);
            File.SetLastWriteTimeUtc(touched, writeTime);
        }
        await MeasureCheckAsync(svc, "one removed .cs");

        await using (var l = await svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            sw.Restart();
            var compilations = new List<Microsoft.CodeAnalysis.Compilation?>();
            foreach (var project in l.Solution.Projects) { compilations.Add(await project.GetCompilationAsync()); }
            Console.WriteLine($"[bench] Compilations of all {compilations.Count} projects: {sw.Elapsed.TotalSeconds:F1} s, managed mem={GC.GetTotalMemory(true) / 1048576} MB (after full GC, solution and compilations alive)");
            GC.KeepAlive(compilations);
        }

        svc.Unload();
        if (file is null) { Console.WriteLine("[bench] set ASS_BENCH_FILE to also measure OpenProject"); return; }
        sw.Restart();
        await using (var l = await svc.AcquireAsync(WorkspaceScope.ProjectContaining(file), default))
        {
            Console.WriteLine($"[bench] OpenProject: {sw.Elapsed.TotalSeconds:F1} s, projects={l.Solution.Projects.Count()}, mem={GC.GetTotalMemory(false) / 1048576} MB");
        }
    }

    /// <summary>Times one check against the disk (BeginTurn + Acquire) and says whether it reloaded.</summary>
    private static async Task MeasureCheckAsync(RoslynWorkspaceService svc, string what)
    {
        var (loads, refreshed, addedDocs, removedDocs) = (svc.LoadCount, svc.RefreshedDocuments, svc.AddedDocumentCount, svc.RemovedDocumentCount);
        svc.BeginTurn();
        var sw = Stopwatch.StartNew();
        await using (await svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        Console.WriteLine($"[bench] Revalidation, {what}: {sw.Elapsed.TotalMilliseconds:F0} ms (reloaded={(svc.LoadCount > loads ? "yes" : "no")}, re-read={svc.RefreshedDocuments - refreshed}, added={svc.AddedDocumentCount - addedDocs}, removed={svc.RemovedDocumentCount - removedDocs})");
    }
}
