using Ass.Application.Abstractions;
using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Tests;

internal sealed class FakeCodeGenerators : ICodeGenerators
{
    private static Task<Result<RefactoringPreview>> P(string id) =>
        Task.FromResult(Result<RefactoringPreview>.Ok(new RefactoringPreview(id, "Generator", [new FileDiff("Foo.cs", "--- Foo.cs\n+++ Foo.cs\n-a\n+b", 1, 1)])));
    public Task<Result<RefactoringPreview>> PreviewImplementInterfaceAsync(SymbolRef type, string interfaceName, bool explicitImplementation, CancellationToken ct) => P("g1");
    public Task<Result<RefactoringPreview>> PreviewGenerateConstructorAsync(SymbolRef type, IReadOnlyList<string>? members, bool nullChecks, CancellationToken ct) => P("g2");
    public Task<Result<RefactoringPreview>> PreviewAddNullChecksAsync(string path, int? line, string? methodName, string? typeName, CancellationToken ct) => P("g3");
    public Task<Result<RefactoringPreview>> PreviewConvertToPrimaryConstructorAsync(SymbolRef type, CancellationToken ct) => P("g4");
}
