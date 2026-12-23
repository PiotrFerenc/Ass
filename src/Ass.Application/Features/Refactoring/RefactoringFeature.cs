using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Code;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Refactoring;

public sealed record PreviewRenameQuery(IReadOnlyList<SymbolRename> Renames) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.List(Renames, nameof(Renames), 50) ?? Guard.First([.. Renames.Select((r, i) =>
        (r is null ? Error.Of(Guard.InvalidCode, "The entry is empty.")
            : Guard.First(SymbolRefValidation.Validate(r.Symbol), Guard.NotBlank(r.NewName, "new_name"), Guard.NoNul(r.NewName, "new_name"))) is { } e
            ? Error.Of(e.Code, $"Rename {i + 1}: {e.Message}") : null)]);
}

public sealed record PreviewExtractMethodQuery(string Path, int StartLine, int EndLine, string MethodName) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.Positive(StartLine, nameof(StartLine)), Guard.Positive(EndLine, nameof(EndLine)),
        EndLine < StartLine ? Error.Of(Guard.InvalidCode, "'EndLine' must not be before 'StartLine'.") : null,
        Guard.NotBlank(MethodName, nameof(MethodName)));
}

public sealed record PreviewChangeSignatureQuery(SymbolRef Method, string NewSignature) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(SymbolRefValidation.Validate(Method), Guard.NotBlank(NewSignature, nameof(NewSignature)));
}

public sealed record PreviewOrganizeUsingsQuery(IReadOnlyList<string> Paths) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.List(Paths, nameof(Paths), 100) ?? Guard.First([.. Paths.Select(p => Guard.Path(p, nameof(Paths)))]);
}

public sealed record PreviewApplyCodeFixQuery(string Path, string DiagnosticId, int? Line = null) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.NotBlank(DiagnosticId, nameof(DiagnosticId)), Guard.Positive(Line, nameof(Line)));
}

public sealed record PreviewExtractInterfaceQuery(SymbolRef Type, string InterfaceName, IReadOnlyList<string>? Members) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(SymbolRefValidation.Validate(Type), Guard.NotBlank(InterfaceName, nameof(InterfaceName)), Guard.NoNul(InterfaceName, nameof(InterfaceName)));
}

public sealed record PreviewMoveTypesToFilesQuery(string Path, IReadOnlyList<string> TypeNames) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.List(TypeNames, nameof(TypeNames), 100))
        ?? Guard.First([.. TypeNames.Select(t => Guard.Path(t, nameof(TypeNames)))])
        ?? (TypeNames.Distinct(StringComparer.Ordinal).Count() < TypeNames.Count ? Error.Of(Guard.InvalidCode, "'TypeNames' names a type twice.") : null);
}

public sealed record PreviewRenameFileToTypeQuery(string Path) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.Path(Path, nameof(Path));
}

public sealed record PreviewMoveFilesQuery(IReadOnlyList<FileMove> Moves) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.List(Moves, nameof(Moves), 100) ?? Guard.First([.. Moves.Select((m, i) =>
        (m is null ? Error.Of(Guard.InvalidCode, "The entry is empty.")
            : Guard.First(Guard.Path(m.Path, "path"), Guard.Path(m.Destination, "destination"), Guard.NoNul(m.NewNamespace, "new_namespace"))) is { } e
            ? Error.Of(e.Code, $"Move {i + 1}: {e.Message}") : null)]);
}

public sealed record PreviewGenerateTestSkeletonQuery(SymbolRef Target) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Target);
}

public sealed record ApplyRefactoringCommand(IReadOnlyList<string> PreviewIds) : IRequest<Result<AppliedRefactoring>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.List(PreviewIds, "preview_ids", 32) ?? Guard.First([.. PreviewIds.Select(id => Guard.First(Guard.NotBlank(id, "preview_ids"), Guard.NoNul(id, "preview_ids")))])
        ?? (PreviewIds.Distinct(StringComparer.Ordinal).Count() < PreviewIds.Count ? Error.Of(Guard.InvalidCode, "'preview_ids' names a preview twice.") : null);
}

internal sealed class PreviewRenameHandler(IRefactoringService svc) : IRequestHandler<PreviewRenameQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewRenameQuery r, CancellationToken ct) => await svc.PreviewRenameAsync(r.Renames, ct);
}

internal sealed class PreviewExtractMethodHandler(IRefactoringService svc) : IRequestHandler<PreviewExtractMethodQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewExtractMethodQuery r, CancellationToken ct) =>
        await svc.PreviewExtractMethodAsync(r.Path, r.StartLine, r.EndLine, r.MethodName, ct);
}

internal sealed class PreviewChangeSignatureHandler(IRefactoringService svc) : IRequestHandler<PreviewChangeSignatureQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewChangeSignatureQuery r, CancellationToken ct) =>
        await svc.PreviewChangeSignatureAsync(r.Method, r.NewSignature, ct);
}

internal sealed class PreviewOrganizeUsingsHandler(IRefactoringService svc) : IRequestHandler<PreviewOrganizeUsingsQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewOrganizeUsingsQuery r, CancellationToken ct) => await svc.PreviewOrganizeUsingsAsync(r.Paths, ct);
}

internal sealed class PreviewApplyCodeFixHandler(IRefactoringService svc) : IRequestHandler<PreviewApplyCodeFixQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewApplyCodeFixQuery r, CancellationToken ct) =>
        await svc.PreviewApplyCodeFixAsync(r.Path, r.DiagnosticId, r.Line, ct);
}

internal sealed class ApplyRefactoringHandler(IRefactoringService svc) : IRequestHandler<ApplyRefactoringCommand, Result<AppliedRefactoring>>
{
    public async ValueTask<Result<AppliedRefactoring>> Handle(ApplyRefactoringCommand r, CancellationToken ct) => await svc.ApplyAsync(r.PreviewIds, ct);
}

internal sealed class PreviewExtractInterfaceHandler(IRefactoringService svc) : IRequestHandler<PreviewExtractInterfaceQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewExtractInterfaceQuery r, CancellationToken ct) =>
        await svc.PreviewExtractInterfaceAsync(r.Type, r.InterfaceName, r.Members, ct);
}

internal sealed class PreviewMoveTypesToFilesHandler(IRefactoringService svc) : IRequestHandler<PreviewMoveTypesToFilesQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewMoveTypesToFilesQuery r, CancellationToken ct) => await svc.PreviewMoveTypesToFilesAsync(r.Path, r.TypeNames, ct);
}

internal sealed class PreviewRenameFileToTypeHandler(IRefactoringService svc) : IRequestHandler<PreviewRenameFileToTypeQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewRenameFileToTypeQuery r, CancellationToken ct) => await svc.PreviewRenameFileToTypeAsync(r.Path, ct);
}

internal sealed class PreviewMoveFilesHandler(IRefactoringService svc) : IRequestHandler<PreviewMoveFilesQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewMoveFilesQuery r, CancellationToken ct) => await svc.PreviewMoveFilesAsync(r.Moves, ct);
}

internal sealed class PreviewGenerateTestSkeletonHandler(IRefactoringService svc) : IRequestHandler<PreviewGenerateTestSkeletonQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewGenerateTestSkeletonQuery r, CancellationToken ct) => await svc.PreviewGenerateTestSkeletonAsync(r.Target, ct);
}
