using System.Collections.Immutable;
using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Ass.Infrastructure.Roslyn.Diagnostics;

internal sealed class RoslynDiagnosticsService(IWorkspaceService workspace, IWorkspaceRoot root, ILogger<RoslynDiagnosticsService> log) : IDiagnosticsService
{
    /// <summary>Id of the note saying that a multi-targeted project was analysed for one target framework only.</summary>
    internal const string SingleTargetNoteId = "ASS-SINGLE-TARGET";

    private static readonly int SolutionParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4);

    public async Task<Result<IReadOnlyList<DiagnosticInfo>>> GetDiagnosticsAsync(string? path, CancellationToken ct)
    {
        try
        {
            string? abs = null;
            if (!string.IsNullOrWhiteSpace(path))
            {
                var r = root.Resolve(path);
                if (r.IsFailure) { return Result<IReadOnlyList<DiagnosticInfo>>.Fail(r.Error!); }
                abs = r.Value;
            }
            var scope = abs is null ? WorkspaceScope.WholeSolution : WorkspaceScope.ProjectContaining(abs);
            await using var lease = await workspace.AcquireAsync(scope, ct).ConfigureAwait(false);

            var raw = new List<Diagnostic>();
            IReadOnlyList<SkippedFlavours> skipped = [];
            if (abs is null)
            {
                // Independent projects are analysed side by side; results keep the solution's project order.
                (var projects, skipped) = OnePerProjectFile(lease.Solution.Projects.Select(p => (p, p.Name, p.FilePath)));
                var perProject = new IEnumerable<Diagnostic>[projects.Count];
                await Parallel.ForEachAsync(Enumerable.Range(0, projects.Count),
                    new ParallelOptions { MaxDegreeOfParallelism = SolutionParallelism, CancellationToken = ct },
                    async (i, token) => perProject[i] = await ProjectDiagnosticsAsync(projects[i], token).ConfigureAwait(false)).ConfigureAwait(false);
                foreach (var diagnostics in perProject) { raw.AddRange(diagnostics); }
            }
            else if (abs.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                var project = lease.FindProject(abs);
                if (project is null) { return Result<IReadOnlyList<DiagnosticInfo>>.Fail("diagnostics.not_in_workspace", $"Project '{path}' is not loaded."); }
                raw.AddRange(await ProjectDiagnosticsAsync(project, ct).ConfigureAwait(false));
                // FindProject returns the first flavour too; say so here as well.
                skipped = OnePerProjectFile(lease.Solution.Projects.Select(p => (p, p.Name, p.FilePath))).Skipped
                    .Where(k => string.Equals(k.FilePath, project.FilePath, StringComparison.Ordinal)).ToList();
            }
            else
            {
                var doc = lease.FindDocument(abs);
                if (doc is null) { return Result<IReadOnlyList<DiagnosticInfo>>.Fail("diagnostics.not_in_workspace", $"File '{path}' is not part of the loaded workspace."); }
                raw.AddRange(await FileDiagnosticsAsync(doc, ct).ConfigureAwait(false));
            }

            var mapped = raw
                .Where(d => d.Severity != DiagnosticSeverity.Hidden && !d.IsSuppressed)
                .Select(d => new DiagnosticInfo(d.Id, Map(d.Severity), d.GetMessage(), Mapping.ToLocation(d.Location, root)))
                .Distinct()
                .OrderByDescending(d => d.Severity)
                .ThenBy(d => d.Location?.Path, StringComparer.Ordinal)
                .ThenBy(d => d.Location?.Line)
                .ToList();
            var result = mapped.Take(Mapping.MaxDiagnostics).ToList();
            foreach (var k in skipped)
            {
                result.Add(new DiagnosticInfo(SingleTargetNoteId, DiagnosticSeverityLevel.Info, SingleTargetNote(Mapping.RelativePath(k.FilePath, root), k), null));
            }
            if (mapped.Count > result.Count - skipped.Count)
            {
                result.Add(new DiagnosticInfo("ASS-TRUNCATED", DiagnosticSeverityLevel.Info, TruncationMarker.Message(result.Count - skipped.Count, mapped.Count), null));
            }
            return Result<IReadOnlyList<DiagnosticInfo>>.Ok(result);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("Diagnostics failed: {Message}", ex.Message); return Mapping.FromException<IReadOnlyList<DiagnosticInfo>>(ex); }
    }

    /// <summary>The flavours of one project file that were left out, and the one analysed instead.</summary>
    internal sealed record SkippedFlavours(string FilePath, string Analysed, IReadOnlyList<string> NotAnalysed);

    /// <summary>
    /// A multi-targeted project is in the solution once per target framework ("Lib(net8.0)", "Lib(net10.0)", same project
    /// file). Compiling and analysing every flavour multiplies the cost and mostly repeats the same findings, so only the
    /// first flavour in solution order is kept: the one <see cref="IWorkspaceLease.FindProject"/> and the symbol resolvers
    /// end up with as well. Projects without a file path are never merged. The order of the input is kept.
    /// </summary>
    internal static (List<T> Selected, IReadOnlyList<SkippedFlavours> Skipped) OnePerProjectFile<T>(IEnumerable<(T Project, string Name, string? FilePath)> projects)
    {
        var selected = new List<T>();
        var first = new Dictionary<string, string>(StringComparer.Ordinal);
        var others = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var (project, name, filePath) in projects)
        {
            if (filePath is null || first.TryAdd(filePath, name)) { selected.Add(project); continue; }
            if (!others.TryGetValue(filePath, out var list)) { others[filePath] = list = []; order.Add(filePath); }
            list.Add(name);
        }
        return (selected, order.Select(f => new SkippedFlavours(f, FlavourOf(first[f]), others[f].Select(FlavourOf).ToList())).ToList());
    }

    /// <summary>"Lib(net8.0)" -> "net8.0"; a name without that suffix is returned as it is.</summary>
    private static string FlavourOf(string projectName)
    {
        var open = projectName.LastIndexOf('(');
        return open > 0 && projectName.EndsWith(')') ? projectName[(open + 1)..^1] : projectName;
    }

    internal static string SingleTargetNote(string projectPath, SkippedFlavours k) =>
        $"{projectPath} is multi-targeted: analysed for {k.Analysed} only; not analysed: {string.Join(", ", k.NotAnalysed)}. " +
        "Code compiled only for those target frameworks (#if, conditional items) was not checked; build the project to check it.";

    private static DiagnosticSeverityLevel Map(DiagnosticSeverity s) => s switch
    {
        DiagnosticSeverity.Error => DiagnosticSeverityLevel.Error,
        DiagnosticSeverity.Warning => DiagnosticSeverityLevel.Warning,
        _ => DiagnosticSeverityLevel.Info
    };

    private ImmutableArray<DiagnosticAnalyzer> AnalyzersOf(Project p)
    {
        try { return [.. p.AnalyzerReferences.SelectMany(r => r.GetAnalyzers(p.Language))]; }
        catch (Exception ex) { log.LogDebug("Analyzer loading failed: {Message}", ex.Message); return []; }
    }

    private CompilationWithAnalyzers? WithAnalyzers(Project p, Compilation comp)
    {
        var analyzers = AnalyzersOf(p);
        if (analyzers.IsDefaultOrEmpty) { return null; }
        return comp.WithAnalyzers(analyzers, new CompilationWithAnalyzersOptions(
            p.AnalyzerOptions, onAnalyzerException: null, concurrentAnalysis: true, logAnalyzerExecutionTime: false));
    }

    private async Task<IEnumerable<Diagnostic>> ProjectDiagnosticsAsync(Project p, CancellationToken ct)
    {
        var comp = await p.GetCompilationAsync(ct).ConfigureAwait(false);
        if (comp is null) { return []; }
        var cwa = WithAnalyzers(p, comp);
        if (cwa is null) { return comp.GetDiagnostics(ct); }
        try { return await cwa.GetAllDiagnosticsAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogDebug("Analyzer run failed for {Project}: {Message}", p.Name, ex.Message);
            return comp.GetDiagnostics(ct);
        }
    }

    private async Task<IEnumerable<Diagnostic>> FileDiagnosticsAsync(Document doc, CancellationToken ct)
    {
        var comp = await doc.Project.GetCompilationAsync(ct).ConfigureAwait(false);
        var tree = await doc.GetSyntaxTreeAsync(ct).ConfigureAwait(false);
        if (comp is null || tree is null) { return []; }
        var model = comp.GetSemanticModel(tree);
        var list = model.GetDiagnostics(cancellationToken: ct).ToList();
        var cwa = WithAnalyzers(doc.Project, comp);
        if (cwa is not null)
        {
            try
            {
                list.AddRange(await cwa.GetAnalyzerSyntaxDiagnosticsAsync(tree, ct).ConfigureAwait(false));
                list.AddRange(await cwa.GetAnalyzerSemanticDiagnosticsAsync(model, null, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogDebug("Analyzer run failed for {File}: {Message}", doc.FilePath, ex.Message);
            }
        }
        return list;
    }
}
