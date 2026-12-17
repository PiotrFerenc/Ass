using Ass.Application.Models;
using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>
/// Roslyn-based code generators. Same preview contract as <see cref="IRefactoringService"/>: read-only previews that are
/// stored in the shared preview store and written by <c>apply_refactoring</c> (IRefactoringService.ApplyAsync).
/// </summary>
public interface ICodeGenerators
{
    Task<Result<RefactoringPreview>> PreviewImplementInterfaceAsync(SymbolRef type, string interfaceName, bool explicitImplementation, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewGenerateConstructorAsync(SymbolRef type, IReadOnlyList<string>? members, bool nullChecks, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewAddNullChecksAsync(string path, int? line, string? methodName, string? typeName, CancellationToken ct);
    Task<Result<RefactoringPreview>> PreviewConvertToPrimaryConstructorAsync(SymbolRef type, CancellationToken ct);
}
