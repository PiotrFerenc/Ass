using System.Collections.Immutable;
using System.Reflection;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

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
        var target = await FindDiagnosticAsync(compilation, tree, analyzers, diagnosticId, lineSpan, ct);
        if (target is null) return Result<Solution>.Fail("refactoring.no_diagnostic", $"Diagnostic {diagnosticId} not found on line {line}.");

        foreach (var provider in ProvidersFor(analyzers, diagnosticId))
        {
            if (await FirstActionAsync(provider, document, target, ct) is not { } action) continue;
            if (await ApplyAsync(action, ct) is { } solution) return solution;
        }
        return Result<Solution>.Fail("refactoring.no_codefix", $"No code fix provider available for {diagnosticId}.");
    }

    /// <summary>The providers of the project's analyzer assemblies that fix the diagnostic, in the order they are tried.</summary>
    public static IEnumerable<CodeFixProvider> ProvidersFor(ImmutableArray<DiagnosticAnalyzer> analyzers, string diagnosticId) =>
        analyzers.Select(a => a.GetType().Assembly).Distinct().SelectMany(asm => Providers.GetValue(asm, Discover)).Where(p => p.FixableDiagnosticIds.Contains(diagnosticId));

    /// <summary>The first fix a provider offers; of a group of variants the first one.</summary>
    public static async Task<CodeAction?> FirstActionAsync(CodeFixProvider provider, Document document, Diagnostic target, CancellationToken ct)
    {
        var actions = new List<CodeAction>();
        await provider.RegisterCodeFixesAsync(new CodeFixContext(document, target, (a, _) => actions.Add(a), ct));
        var action = actions.FirstOrDefault();
        while (action is { NestedActions.Length: > 0 }) action = action.NestedActions[0];
        return action;
    }

    public static async Task<Solution?> ApplyAsync(CodeAction action, CancellationToken ct) =>
        (await action.GetOperationsAsync(ct)).OfType<ApplyChangesOperation>().FirstOrDefault()?.ChangedSolution;

    /// <summary>
    /// Looks for the diagnostic on the line using only that line's part of the semantic model (compiler first, then the
    /// analyzers that can report the id). Diagnostics reported at the end of the compilation are not visible that way,
    /// so a miss falls back to the full pass over the project.
    /// </summary>
    private static async Task<Diagnostic?> FindDiagnosticAsync(Compilation compilation, SyntaxTree tree,
        ImmutableArray<DiagnosticAnalyzer> analyzers, string diagnosticId, TextSpan lineSpan, CancellationToken ct)
    {
        Diagnostic? Pick(IEnumerable<Diagnostic> diagnostics) => diagnostics
            .Where(d => d.Id == diagnosticId && d.Location.SourceTree == tree && d.Location.SourceSpan.IntersectsWith(lineSpan))
            .OrderBy(d => d.Location.SourceSpan.Start)
            .FirstOrDefault();

        var model = compilation.GetSemanticModel(tree);
        if (Pick(model.GetDiagnostics(lineSpan, ct)) is { } fromCompiler) return fromCompiler;

        if (analyzers.IsEmpty) return Pick(compilation.GetDiagnostics(ct));

        try
        {
            var relevant = analyzers.Where(a => a.SupportedDiagnostics.Any(d => d.Id == diagnosticId)).ToImmutableArray();
            if (!relevant.IsEmpty)
            {
                var scoped = compilation.WithAnalyzers(relevant);
                if (Pick(await scoped.GetAnalyzerSemanticDiagnosticsAsync(model, lineSpan, ct)) is { } semantic) return semantic;
                if (Pick(await scoped.GetAnalyzerSyntaxDiagnosticsAsync(tree, ct)) is { } syntactic) return syntactic;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // a misbehaving analyzer: the full pass below decides
        }
        return Pick(await compilation.WithAnalyzers(analyzers).GetAllDiagnosticsAsync(ct));
    }

    /// <summary>
    /// The exported code fix providers of an analyzer assembly, in type order. Finding them means reflecting over every
    /// type of the assembly, and the answer cannot change while the assembly is loaded, so it is kept per assembly
    /// (weakly, so a collectible analyzer load context can still unload). Providers are stateless by contract (hosts
    /// share one instance), so the instances are reused as well. The table is thread-safe; two racing callers may both
    /// discover, one result is kept.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, CodeFixProvider[]> Providers = new();

    private static CodeFixProvider[] Discover(Assembly asm)
    {
        var providers = new List<CodeFixProvider>();
        foreach (var type in SafeTypes(asm))
        {
            if (type.IsAbstract || !typeof(CodeFixProvider).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is null) continue;
            if (type.GetCustomAttribute<System.Composition.ExportAttribute>() is null && type.GetCustomAttribute<ExportCodeFixProviderAttribute>() is null) continue;
            try { providers.Add((CodeFixProvider)Activator.CreateInstance(type)!); } catch { /* a provider that cannot be created is skipped */ }
        }
        return [.. providers];
    }

    private static IEnumerable<Type> SafeTypes(Assembly asm)
    {
        try { return asm.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { return ex.Types.Where(t => t is not null)!; }
    }
}
