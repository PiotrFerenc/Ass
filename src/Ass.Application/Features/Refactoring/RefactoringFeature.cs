using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Code;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Refactoring;

public sealed record PreviewRenameQuery(SymbolRef Symbol, string NewName) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(SymbolRefValidation.Validate(Symbol), Guard.NotBlank(NewName, nameof(NewName)), Guard.NoNul(NewName, nameof(NewName)));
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

public sealed record PreviewOrganizeUsingsQuery(string Path) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.Path(Path, nameof(Path));
}

public sealed record PreviewApplyCodeFixQuery(string Path, string DiagnosticId, int Line) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.NotBlank(DiagnosticId, nameof(DiagnosticId)), Guard.Positive(Line, nameof(Line)));
}

public sealed record PreviewExtractInterfaceQuery(SymbolRef Type, string InterfaceName, IReadOnlyList<string>? Members) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(SymbolRefValidation.Validate(Type), Guard.NotBlank(InterfaceName, nameof(InterfaceName)), Guard.NoNul(InterfaceName, nameof(InterfaceName)));
}

public sealed record PreviewMoveTypeToFileQuery(string Path, string TypeName) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.NotBlank(TypeName, nameof(TypeName)), Guard.NoNul(TypeName, nameof(TypeName)));
}

public sealed record PreviewRenameFileToTypeQuery(string Path) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.Path(Path, nameof(Path));
}

public sealed record PreviewMoveFileQuery(string Path, string Destination, string? NewNamespace = null) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.Path(Destination, nameof(Destination)), Guard.NoNul(NewNamespace, nameof(NewNamespace)));
}

public sealed record PreviewGenerateTestSkeletonQuery(SymbolRef Target) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Target);
}

public sealed record ApplyRefactoringCommand(string PreviewId) : IRequest<Result<AppliedRefactoring>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(PreviewId, nameof(PreviewId)), Guard.NoNul(PreviewId, nameof(PreviewId)));
}

internal sealed class PreviewRenameHandler(IRefactoringService svc) : IRequestHandler<PreviewRenameQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewRenameQuery r, CancellationToken ct) => await svc.PreviewRenameAsync(r.Symbol, r.NewName, ct);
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
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewOrganizeUsingsQuery r, CancellationToken ct) => await svc.PreviewOrganizeUsingsAsync(r.Path, ct);
}

internal sealed class PreviewApplyCodeFixHandler(IRefactoringService svc) : IRequestHandler<PreviewApplyCodeFixQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewApplyCodeFixQuery r, CancellationToken ct) =>
        await svc.PreviewApplyCodeFixAsync(r.Path, r.DiagnosticId, r.Line, ct);
}

internal sealed class ApplyRefactoringHandler(IRefactoringService svc) : IRequestHandler<ApplyRefactoringCommand, Result<AppliedRefactoring>>
{
    public async ValueTask<Result<AppliedRefactoring>> Handle(ApplyRefactoringCommand r, CancellationToken ct) => await svc.ApplyAsync(r.PreviewId, ct);
}

internal sealed class PreviewExtractInterfaceHandler(IRefactoringService svc) : IRequestHandler<PreviewExtractInterfaceQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewExtractInterfaceQuery r, CancellationToken ct) =>
        await svc.PreviewExtractInterfaceAsync(r.Type, r.InterfaceName, r.Members, ct);
}

internal sealed class PreviewMoveTypeToFileHandler(IRefactoringService svc) : IRequestHandler<PreviewMoveTypeToFileQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewMoveTypeToFileQuery r, CancellationToken ct) => await svc.PreviewMoveTypeToFileAsync(r.Path, r.TypeName, ct);
}

internal sealed class PreviewRenameFileToTypeHandler(IRefactoringService svc) : IRequestHandler<PreviewRenameFileToTypeQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewRenameFileToTypeQuery r, CancellationToken ct) => await svc.PreviewRenameFileToTypeAsync(r.Path, ct);
}

internal sealed class PreviewMoveFileHandler(IRefactoringService svc) : IRequestHandler<PreviewMoveFileQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewMoveFileQuery r, CancellationToken ct) => await svc.PreviewMoveFileAsync(r.Path, r.Destination, r.NewNamespace, ct);
}

internal sealed class PreviewGenerateTestSkeletonHandler(IRefactoringService svc) : IRequestHandler<PreviewGenerateTestSkeletonQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewGenerateTestSkeletonQuery r, CancellationToken ct) => await svc.PreviewGenerateTestSkeletonAsync(r.Target, ct);
}
