using System.Collections.Immutable;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>
/// Fixes every occurrence of a diagnostic in a file or project through the fix-all support of Roslyn. Fixing line after line would not do:
/// the first fix moves the lines of the others.
/// </summary>
internal static class FixAll
{
    public static async Task<Result<(Solution Solution, int Found)>> RunAsync(OperationContext ctx, string path, string diagnosticId, CancellationToken ct)
    {
        Document? document = null;
        Project project;
        if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var resolved = ctx.Root.Resolve(path);
            if (resolved.IsFailure) return Fail(resolved.Error!.Code, resolved.Error.Message);
            if (ctx.Lease.FindProject(resolved.Value) is not { } found) return Fail("file.not_in_workspace", $"Project '{path}' is not part of the loaded workspace.");
            project = found;
        }
        else
        {
            var doc = ctx.GetDocument(path);
            if (doc.IsFailure) return Fail(doc.Error!.Code, doc.Error.Message);
            document = doc.Value;
            project = document.Project;
        }

        var analyzers = project.AnalyzerReferences.SelectMany(r => r.GetAnalyzers(project.Language)).ToImmutableArray();
        var occurrences = await FindAsync(project, document, analyzers, diagnosticId, ct);
        if (occurrences.Count == 0) return Fail("refactoring.no_diagnostic", $"Diagnostic {diagnosticId} not found in '{path}'.");

        var scope = document is null ? FixAllScope.Project : FixAllScope.Document;
        var single = false;
        foreach (var provider in CodeFixes.ProvidersFor(analyzers, diagnosticId))
        {
            // The first occurrence decides which of the offered fixes is applied everywhere.
            var (firstDocument, firstDiagnostic) = occurrences[0];
            if (await CodeFixes.FirstActionAsync(provider, firstDocument, firstDiagnostic, ct) is not { } action) continue;
            single = true;
            if (provider.GetFixAllProvider() is not { } fixAll || !fixAll.GetSupportedFixAllScopes().Contains(scope)) continue;
            var diagnostics = new Known(occurrences);
            var context = document is null
                ? new FixAllContext(project, provider, scope, action.EquivalenceKey, [diagnosticId], diagnostics, ct)
                : new FixAllContext(document, provider, scope, action.EquivalenceKey, [diagnosticId], diagnostics, ct);
            if (await fixAll.GetFixAsync(context) is { } all && await CodeFixes.ApplyAsync(all, ct) is { } solution) return (solution, occurrences.Count);
        }
        return single
            ? Fail("refactoring.no_fix_all", $"The code fix for {diagnosticId} cannot be applied to all occurrences at once; give a line and fix them one by one.")
            : Fail("refactoring.no_codefix", $"No code fix provider available for {diagnosticId}.");
    }

    private static Result<(Solution, int)> Fail(string code, string message) => Result<(Solution, int)>.Fail(code, message);

    /// <summary>All unsuppressed occurrences in files of the project, in file and text order; build output (obj/) is left out.</summary>
    private static async Task<List<(Document Document, Diagnostic Diagnostic)>> FindAsync(Project project, Document? only,
        ImmutableArray<DiagnosticAnalyzer> analyzers, string diagnosticId, CancellationToken ct)
    {
        if (await project.GetCompilationAsync(ct) is not { } compilation) return [];
        var all = compilation.GetDiagnostics(ct).ToList();
        var relevant = analyzers.Where(a => a.SupportedDiagnostics.Any(d => d.Id == diagnosticId)).ToImmutableArray();
        if (!relevant.IsEmpty) all.AddRange(await compilation.WithAnalyzers(relevant, project.AnalyzerOptions).GetAnalyzerDiagnosticsAsync(ct));

        var obj = Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar;
        return all.Where(d => d.Id == diagnosticId && !d.IsSuppressed && d.Location.SourceTree is not null)
            .Select(d => (Document: project.GetDocument(d.Location.SourceTree), Diagnostic: d))
            .Where(x => x.Document?.FilePath is { } file && !file.Contains(obj, StringComparison.Ordinal) && (only is null || x.Document.Id == only.Id))
            .Select(x => (x.Document!, x.Diagnostic))
            .OrderBy(x => x.Item1.FilePath, StringComparer.Ordinal).ThenBy(x => x.Diagnostic.Location.SourceSpan.Start)
            .ToList();
    }

    /// <summary>Hands the occurrences that were already found to the fix-all provider.</summary>
    private sealed class Known(List<(Document Document, Diagnostic Diagnostic)> occurrences) : FixAllContext.DiagnosticProvider
    {
        public override Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken) =>
            Task.FromResult(occurrences.Where(o => o.Document.Id == document.Id).Select(o => o.Diagnostic));
        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult(Enumerable.Empty<Diagnostic>());   // those without a location in a file
        public override Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken) =>
            Task.FromResult(occurrences.Where(o => o.Document.Project.Id == project.Id).Select(o => o.Diagnostic));
    }
}
