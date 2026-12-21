using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using Ass.Infrastructure.Roslyn.Tests.Support;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Roslyn.Tests;

/// <summary>
/// AR-3h benchmark; a no-op unless one of its environment variables is set. Two ways to run it:
/// <para>
/// On an existing solution: <c>ASS_BENCH_SLN=/path/to/dir-or-.sln ASS_BENCH_FILE=relative/File.cs dotnet test
/// tests/Ass.Infrastructure.Roslyn.Tests --filter LoadBenchmark --logger "console;verbosity=detailed"</c>.
/// ASS_BENCH_FILE (optional) names the file whose first semantic answer and project-scope load are timed. The run
/// changes the write time of one source file and one project file and creates one temporary .cs file in that tree;
/// all three are undone before it returns.
/// </para>
/// <para>
/// On a generated solution (<see cref="SyntheticSolution"/>): <c>ASS_BENCH_GENERATE="projects=150;files=40"</c> with
/// the same dotnet test command. Further keys: <c>seed=1</c>, <c>dir=/parent/for/the/tree</c> (default: the temp
/// directory), <c>keep=1</c> (do not delete the tree), <c>out=/file</c> (append the printed lines to a file),
/// <c>first=project</c> (time the project-scope load before anything else, i.e. in a cold process, instead of the
/// solution load). Generating and restoring are timed separately and are not part of any measured step.
/// </para>
/// Printed: solution load, first semantic answer for one file, checks against the disk (no change, one touched, added
/// and removed source file), compilations and diagnostics of all projects, a reload after a touched project file, the
/// effect of unloading, the project-scope load, and at each stage the process memory (working set, anonymous resident
/// memory, managed heap) plus the resident memory of child processes (the MSBuild build host).
/// </summary>
public class LoadBenchmark
{
    [Fact]
    public async Task OpenSolution_vs_OpenProject()
    {
        var generate = Environment.GetEnvironmentVariable("ASS_BENCH_GENERATE");
        if (!string.IsNullOrWhiteSpace(generate)) { await RunGeneratedAsync(generate); return; }

        var target = Environment.GetEnvironmentVariable("ASS_BENCH_SLN");
        if (string.IsNullOrWhiteSpace(target)) { return; }   // skipped by default (xunit 2 has no runtime skip)
        var root = File.Exists(target) ? Path.GetDirectoryName(Path.GetFullPath(target))! : Path.GetFullPath(target);
        var file = Environment.GetEnvironmentVariable("ASS_BENCH_FILE");
        var log = new Output(null);
        log.Line($"target: {root}");
        PrintMachine(log);
        var files = string.IsNullOrWhiteSpace(file) ? new List<(string, string)>() : [("ASS_BENCH_FILE", Path.GetFullPath(Path.Combine(root, file)))];
        if (files.Count == 0) { log.Line("set ASS_BENCH_FILE to also measure the first semantic answer and the project-scope load"); }
        await MeasureAsync(root, files, projectFirst: false, log);
        PrintLoad(log, "end");
    }

    private static async Task RunGeneratedAsync(string spec)
    {
        var options = spec.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2))
            .ToDictionary(kv => kv[0].Trim().ToLowerInvariant(), kv => kv.Length > 1 ? kv[1].Trim() : "", StringComparer.Ordinal);
        int Number(string key, int fallback) => options.TryGetValue(key, out var v) ? int.Parse(v, CultureInfo.InvariantCulture) : fallback;
        var (projects, filesPerProject, seed) = (Number("projects", 20), Number("files", 20), Number("seed", 1));
        var keep = options.TryGetValue("keep", out var k) && k is "1" or "true";
        var projectFirst = options.TryGetValue("first", out var first) && first == "project";
        var log = new Output(options.GetValueOrDefault("out"));

        log.Line($"=== generated solution: projects={projects}, files per project={filesPerProject}, seed={seed}{(projectFirst ? ", project-scope load first" : "")} ({DateTime.Now:yyyy-MM-dd HH:mm:ss}) ===");
        PrintMachine(log);
        var sw = Stopwatch.StartNew();
        var solution = new SyntheticSolution(projects, filesPerProject, seed, options.GetValueOrDefault("dir"));
        try
        {
            var top = projects - 1;
            log.Line($"Generated in {sw.Elapsed.TotalSeconds:F1} s: {projects} projects ({solution.CoreCount} core, {projects - solution.CoreCount - solution.TopCount} feature, {solution.TopCount} top-level), "
                + $"{projects * filesPerProject} source files, {solution.SourceLines} lines, {solution.SourceBytes / 1024} KiB, "
                + $"project references={solution.References.Sum(r => r.Length)}, {solution.ProjectName(top)} depends on {solution.TransitiveReferenceCount(top)} projects");
            log.Line($"Restore (not part of any measured step): {solution.Restore().TotalSeconds:F1} s");
            PrintLoad(log, "before the measured part");
            await MeasureAsync(solution.Root, [("top-level project", solution.SourceFile(top, 0)), ("core project", solution.SourceFile(0, 0))], projectFirst, log);
            PrintLoad(log, "end");
        }
        finally
        {
            if (keep) { log.Line($"kept: {solution.Root}"); } else { solution.Dispose(); }
        }
    }

    private static async Task MeasureAsync(string root, IReadOnlyList<(string Label, string Path)> files, bool projectFirst, Output log)
    {
        var logger = new CountingLogger();
        // Idle unloading is switched off: the benchmark unloads explicitly where it wants to show the effect.
        using var svc = new RoslynWorkspaceService(new TestRoot(root), logger, new RoslynWorkspaceOptions { IdleUnloadAfter = TimeSpan.Zero });
        PrintMemory(log, "start");

        if (projectFirst)
        {
            foreach (var (label, path) in files) { await MeasureProjectScopeAsync(svc, label + ", first load of the process", path, log); break; }
        }

        var sw = Stopwatch.StartNew();
        string touched, projectDir, projectFile;
        var childPeak = new ChildPeak();
        await using (var l = await svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            var elapsed = sw.Elapsed;
            childPeak.Dispose();
            log.Line($"Child processes during OpenSolution (the MSBuild build host): at most {childPeak.Count}, peak resident {childPeak.PeakKb / 1024} MB (sampled every 500 ms)");
            log.Line($"OpenSolution{(projectFirst ? " (after a project-scope load in this process)" : "")}: {elapsed.TotalSeconds:F1} s, projects={l.Solution.Projects.Count()}, documents={l.Solution.Projects.Sum(p => p.DocumentIds.Count)}, load warnings logged={logger.Warnings}");
            // A source file of the first project that lives next to its project file (not generated into obj).
            var project = l.Solution.Projects.OrderBy(p => p.FilePath, StringComparer.Ordinal).First(p => p.FilePath is not null);
            projectFile = project.FilePath!;
            projectDir = Path.GetDirectoryName(projectFile)!;
            touched = project.Documents.Select(d => d.FilePath!).OrderBy(p => p, StringComparer.Ordinal)
                .First(p => p.StartsWith(projectDir, StringComparison.Ordinal) && !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        }
        PrintMemory(log, "after OpenSolution");

        // What the first Roslyn tool call on one file adds once the solution is loaded: the compilations of the file's
        // project and of everything it references.
        foreach (var (label, path) in files)
        {
            await using var l = await svc.AcquireAsync(WorkspaceScope.WholeSolution, default);
            await MeasureSemanticAsync(l, $"First semantic answer in the loaded solution, {label}", path, log);
        }
        if (files.Count > 0) { PrintMemory(log, "after the first semantic answers"); }

        // Revalidation (AR-3a/AR-3g): what a turn boundary costs when the workspace is kept.
        await MeasureCheckAsync(svc, "no change (first)", log);
        await MeasureCheckAsync(svc, "no change", log);
        await MeasureCheckAsync(svc, "no change", log);

        var writeTime = File.GetLastWriteTimeUtc(touched);
        var added = Path.Combine(projectDir, $"AssBench_{Guid.NewGuid():N}.cs");
        try
        {
            File.SetLastWriteTimeUtc(touched, DateTime.UtcNow.AddMinutes(-1));
            await MeasureCheckAsync(svc, "one touched .cs", log);
            File.WriteAllText(added, "namespace AssBench; internal static class Added { }\n");
            await MeasureCheckAsync(svc, "one added .cs", log);
        }
        finally
        {
            File.Delete(added);
            File.SetLastWriteTimeUtc(touched, writeTime);
        }
        await MeasureCheckAsync(svc, "one removed .cs", log);

        await using (var l = await svc.AcquireAsync(WorkspaceScope.WholeSolution, default))
        {
            sw.Restart();
            var compilations = new List<Compilation>();
            foreach (var project in l.Solution.Projects)
            {
                if (await project.GetCompilationAsync() is { } compilation) { compilations.Add(compilation); }
            }
            log.Line($"Compilations of all {compilations.Count} projects: {sw.Elapsed.TotalSeconds:F1} s");
            PrintMemory(log, "after the compilations (solution and compilations alive)");

            // Declaration and method-body binding of every file: the upper bound of what tools can ask for.
            sw.Restart();
            var (errors, warnings) = (0, 0);
            foreach (var compilation in compilations)
            {
                foreach (var d in compilation.GetDiagnostics())
                {
                    if (d.Severity == DiagnosticSeverity.Error) { if (errors++ < 5) { log.Line($"  error: {d}"); } }
                    else if (d.Severity == DiagnosticSeverity.Warning) { warnings++; }
                }
            }
            log.Line($"Diagnostics of all {compilations.Count} projects: {sw.Elapsed.TotalSeconds:F1} s, errors={errors}, warnings={warnings}");
            PrintMemory(log, "after the diagnostics (solution and compilations alive)");
            GC.KeepAlive(compilations);
        }
        await MeasureCheckAsync(svc, "no change, everything compiled", log);

        // A build input changed (AR-3f): the whole workspace is loaded again, in a process that has loaded it before.
        var projectWriteTime = File.GetLastWriteTimeUtc(projectFile);
        try
        {
            File.SetLastWriteTimeUtc(projectFile, DateTime.UtcNow.AddMinutes(-1));
            await MeasureCheckAsync(svc, "one touched .csproj (full reload)", log);
        }
        finally { File.SetLastWriteTimeUtc(projectFile, projectWriteTime); }
        PrintMemory(log, "after the reload (compilations of the previous state released)");

        // The same thing the idle timer does (RoslynWorkspaceOptions.IdleUnloadAfter): drop the loaded state.
        svc.Unload();
        PrintMemory(log, "after Unload");
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        PrintMemory(log, "after Unload and an aggressive GC", collect: false);

        foreach (var (label, path) in files)
        {
            await MeasureProjectScopeAsync(svc, label + ", in a process that loaded the solution before", path, log);
        }
        log.Line($"Slow-check or load messages logged at Information: {logger.Information}; warnings or errors logged: {logger.Warnings}");
        using var self = Process.GetCurrentProcess();
        log.Line($"Peak working set of the process: {self.PeakWorkingSet64 / 1048576} MB");
    }

    /// <summary>The load a single-file tool asks for (AR-3b) from an unloaded service, then the first answer for the file.</summary>
    private static async Task MeasureProjectScopeAsync(RoslynWorkspaceService svc, string label, string path, Output log)
    {
        svc.Unload();
        var sw = Stopwatch.StartNew();
        await using (var l = await svc.AcquireAsync(WorkspaceScope.ProjectContaining(path), default))
        {
            log.Line($"OpenProject ({label}): {sw.Elapsed.TotalSeconds:F1} s, projects={l.Solution.Projects.Count()}, documents={l.Solution.Projects.Sum(p => p.DocumentIds.Count)}");
            await MeasureSemanticAsync(l, $"First semantic answer after OpenProject ({label})", path, log);
            log.Line($"OpenProject + first semantic answer ({label}): {sw.Elapsed.TotalSeconds:F1} s");
        }
        PrintMemory(log, $"after OpenProject ({label})");
        svc.Unload();
    }

    /// <summary>Semantic model of one file and its diagnostics: what outline, hover or file diagnostics need first.</summary>
    private static async Task MeasureSemanticAsync(IWorkspaceLease lease, string label, string path, Output log)
    {
        var document = lease.FindDocument(path);
        if (document is null) { log.Line($"{label}: '{path}' is not a document of the loaded solution"); return; }
        var sw = Stopwatch.StartNew();
        var model = await document.GetSemanticModelAsync();
        var diagnostics = model!.GetDiagnostics();
        log.Line($"{label}: {sw.Elapsed.TotalMilliseconds:F0} ms (errors={diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error)})");
    }

    /// <summary>Times one check against the disk (BeginTurn + Acquire) and says whether it reloaded.</summary>
    private static async Task MeasureCheckAsync(RoslynWorkspaceService svc, string what, Output log)
    {
        var (loads, refreshed, addedDocs, removedDocs) = (svc.LoadCount, svc.RefreshedDocuments, svc.AddedDocumentCount, svc.RemovedDocumentCount);
        svc.BeginTurn();
        var sw = Stopwatch.StartNew();
        await using (await svc.AcquireAsync(WorkspaceScope.WholeSolution, default)) { }
        log.Line($"Revalidation, {what}: {sw.Elapsed.TotalMilliseconds:F0} ms (reloaded={(svc.LoadCount > loads ? "yes" : "no")}, re-read={svc.RefreshedDocuments - refreshed}, added={svc.AddedDocumentCount - addedDocs}, removed={svc.RemovedDocumentCount - removedDocs})");
    }

    private static void PrintMachine(Output log)
    {
        var gc = GC.GetGCMemoryInfo();
        log.Line($"machine: {Environment.ProcessorCount} logical cores, {gc.TotalAvailableMemoryBytes / 1073741824.0:F1} GiB RAM visible to the runtime, {Environment.OSVersion}, .NET {Environment.Version}, {(GCSettings.IsServerGC ? "server" : "workstation")} GC");
        PrintLoad(log, "start");
    }

    private static void PrintLoad(Output log, string when)
    {
        try { if (File.Exists("/proc/loadavg")) { log.Line($"load average ({when}): {File.ReadAllText("/proc/loadavg").Trim()}"); } }
        catch (IOException) { }
    }

    /// <summary>
    /// Memory of this process after a full collection: the managed heap alone under-reports (MSBuild and Roslyn hold
    /// native memory and the runtime keeps freed heap segments), so the working set and, on Linux, the anonymous
    /// resident memory (what is private to the process) are printed too, and the resident memory of child processes.
    /// </summary>
    private static void PrintMemory(Output log, string when, bool collect = true)
    {
        if (collect)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        using var self = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        var text = $"Memory {when}: working set={self.WorkingSet64 / 1048576} MB, private bytes={self.PrivateMemorySize64 / 1048576} MB";
        if (ProcStatus(Environment.ProcessId, "RssAnon") is { } anon) { text += $", anonymous resident={anon / 1024} MB"; }
        text += $", managed heap={GC.GetTotalMemory(false) / 1048576} MB, GC committed={gc.TotalCommittedBytes / 1048576} MB";
        var (children, childRss) = Children();
        if (children >= 0) { text += $", child processes={children} with {childRss / 1024} MB resident"; }
        log.Line(text);
    }

    /// <summary>A kB field of /proc/&lt;pid&gt;/status, or null where there is no such file or field.</summary>
    private static long? ProcStatus(int pid, string field)
    {
        try
        {
            var path = $"/proc/{pid}/status";
            if (!File.Exists(path)) { return null; }
            foreach (var line in File.ReadLines(path))
            {
                if (!line.StartsWith(field + ":", StringComparison.Ordinal)) { continue; }
                var digits = new string(line.Where(char.IsAsciiDigit).ToArray());
                return digits.Length > 0 ? long.Parse(digits, CultureInfo.InvariantCulture) : null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>Direct and indirect child processes and their resident memory in kB (Linux only; -1 elsewhere).</summary>
    private static (int Count, long RssKb) Children()
    {
        if (!Directory.Exists("/proc/self")) { return (-1, 0); }
        var parents = new Dictionary<int, int>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            if (int.TryParse(Path.GetFileName(dir), CultureInfo.InvariantCulture, out var pid) && ProcStatus(pid, "PPid") is { } parent) { parents[pid] = (int)parent; }
        }
        var (count, rss) = (0, 0L);
        foreach (var pid in parents.Keys)
        {
            var p = pid;
            for (var depth = 0; depth < 16 && parents.TryGetValue(p, out var parent); depth++)
            {
                if (parent == Environment.ProcessId) { count++; rss += ProcStatus(pid, "VmRSS") ?? 0; break; }
                p = parent;
            }
        }
        return (count, rss);
    }

    /// <summary>Samples the child processes while a load runs: the build host is gone again when the load returns.</summary>
    private sealed class ChildPeak : IDisposable
    {
        private readonly Timer _timer;
        public int Count;
        public long PeakKb;

        public ChildPeak() => _timer = new Timer(_ => Sample(), null, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500));

        private void Sample()
        {
            lock (this)
            {
                var (count, rss) = Children();
                Count = Math.Max(Count, count);
                PeakKb = Math.Max(PeakKb, rss);
            }
        }

        public void Dispose()
        {
            using var done = new ManualResetEvent(false);
            if (_timer.Dispose(done)) { done.WaitOne(TimeSpan.FromSeconds(5)); }
        }
    }

    private sealed class Output(string? file)
    {
        public void Line(string text)
        {
            var line = "[bench] " + text;
            Console.WriteLine(line);
            if (!string.IsNullOrWhiteSpace(file)) { File.AppendAllText(file, line + Environment.NewLine); }
        }
    }

    /// <summary>Counts what the service logs, so that load warnings do not go unnoticed.</summary>
    private sealed class CountingLogger : ILogger<RoslynWorkspaceService>
    {
        public int Information;
        public int Warnings;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) { Interlocked.Increment(ref Warnings); }
            else if (logLevel == LogLevel.Information) { Interlocked.Increment(ref Information); }
        }
    }
}
