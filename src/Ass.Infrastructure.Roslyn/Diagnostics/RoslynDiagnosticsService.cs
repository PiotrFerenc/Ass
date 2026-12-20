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
            if (abs is null)
            {
                // Independent projects are analysed side by side; results keep the solution's project order.
                var projects = lease.Solution.Projects.ToList();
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
            if (mapped.Count > result.Count)
            {
                result.Add(new DiagnosticInfo("ASS-TRUNCATED", DiagnosticSeverityLevel.Info, TruncationMarker.Message(result.Count, mapped.Count), null));
            }
            return Result<IReadOnlyList<DiagnosticInfo>>.Ok(result);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { log.LogWarning("Diagnostics failed: {Message}", ex.Message); return Mapping.FromException<IReadOnlyList<DiagnosticInfo>>(ex); }
    }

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
