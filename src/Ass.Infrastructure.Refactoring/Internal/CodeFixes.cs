using System.Collections.Immutable;
using System.Reflection;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>Applies the first available code fix from analyzer assemblies referenced by the project.</summary>
internal static class CodeFixes
{
    public static async Task<Result<Solution>> RunAsync(Document document, string diagnosticId, int line, CancellationToken ct)
    {
        var compilation = await document.Project.GetCompilationAsync(ct);
        var tree = await document.GetSyntaxTreeAsync(ct);
        var text = await document.GetTextAsync(ct);
        if (compilation is null || tree is null) return Result<Solution>.Fail("refactoring.unsupported", "No compilation available.");
        if (line < 1 || line > text.Lines.Count) return Result<Solution>.Fail("refactoring.invalid_range", "Line out of range.");
        var lineSpan = text.Lines[line - 1].Span;

        var analyzers = document.Project.AnalyzerReferences.SelectMany(r => r.GetAnalyzers(document.Project.Language)).ToImmutableArray();
        var diagnostics = analyzers.IsEmpty
            ? compilation.GetDiagnostics(ct)
            : (await compilation.WithAnalyzers(analyzers).GetAllDiagnosticsAsync(ct));
        var target = diagnostics.FirstOrDefault(d => d.Id == diagnosticId && d.Location.SourceTree == tree && d.Location.SourceSpan.IntersectsWith(lineSpan));
        if (target is null) return Result<Solution>.Fail("refactoring.no_diagnostic", $"Diagnostic {diagnosticId} not found on line {line}.");

        var assemblies = analyzers.Select(a => a.GetType().Assembly).Distinct().ToList();
        foreach (var asm in assemblies)
        {
            foreach (var type in SafeTypes(asm))
            {
                if (type.IsAbstract || !typeof(CodeFixProvider).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null) continue;
                if (type.GetCustomAttribute<System.Composition.ExportAttribute>() is null && type.GetCustomAttribute<ExportCodeFixProviderAttribute>() is null) continue;
                CodeFixProvider provider;
                try { provider = (CodeFixProvider)Activator.CreateInstance(type)!; } catch { continue; }
                if (!provider.FixableDiagnosticIds.Contains(diagnosticId)) continue;

                var actions = new List<CodeAction>();
                var context = new CodeFixContext(document, target, (a, _) => actions.Add(a), ct);
                await provider.RegisterCodeFixesAsync(context);
                var action = actions.FirstOrDefault();
                while (action is { NestedActions.Length: > 0 }) action = action.NestedActions[0];
                if (action is null) continue;
                foreach (var op in await action.GetOperationsAsync(ct))
                    if (op is ApplyChangesOperation apply) return apply.ChangedSolution;
            }
        }
        return Result<Solution>.Fail("refactoring.no_codefix", $"No code fix provider available for {diagnosticId}.");
    }

    private static IEnumerable<Type> SafeTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null)!; }
    }
}
