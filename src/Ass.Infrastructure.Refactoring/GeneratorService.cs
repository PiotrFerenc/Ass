using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;
using Ass.Infrastructure.Refactoring.Internal;
using Ass.Infrastructure.Roslyn.Workspace;
using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Refactoring;

/// <summary>Code generators (implement interface, constructor, null checks, primary constructor). Previews go through the shared pipeline; apply is IRefactoringService.ApplyAsync.</summary>
internal sealed class GeneratorService(PreviewFactory previews, IWorkspaceRoot root) : ICodeGenerators
{
    public Task<Result<RefactoringPreview>> PreviewImplementInterfaceAsync(SymbolRef type, string interfaceName, bool explicitImplementation, CancellationToken ct) =>
        previews.RunAsync($"Implement interface '{interfaceName}'", WorkspaceScope.WholeSolution, ctx => ImplementInterfaceGenerator.RunAsync(ctx, type, interfaceName, explicitImplementation, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewGenerateConstructorAsync(SymbolRef type, IReadOnlyList<string>? members, bool nullChecks, CancellationToken ct) =>
        previews.RunAsync("Generate constructor", WorkspaceScope.WholeSolution, ctx => ConstructorGenerator.RunAsync(ctx, type, members, nullChecks, ct), ct);

    public Task<Result<RefactoringPreview>> PreviewAddNullChecksAsync(string path, int? line, string? methodName, string? typeName, CancellationToken ct) =>
        previews.RunAsync($"Add null checks in {path}", ScopeFor(path), async ctx =>
        {
            var doc = ctx.GetDocument(path);
            return doc.IsFailure ? Result<Solution>.Fail(doc.Error!) : await NullCheckGenerator.RunAsync(doc.Value, line, methodName, typeName, ct);
        }, ct);

    public Task<Result<RefactoringPreview>> PreviewConvertToPrimaryConstructorAsync(SymbolRef type, CancellationToken ct) =>
        previews.RunAsync("Convert to primary constructor", WorkspaceScope.WholeSolution, ctx => PrimaryConstructorConverter.RunAsync(ctx, type, ct), ct);

    private WorkspaceScope ScopeFor(string path)
    {
        var r = root.Resolve(path);
        return r.IsSuccess ? WorkspaceScope.ProjectContaining(r.Value) : WorkspaceScope.WholeSolution;
    }
}
