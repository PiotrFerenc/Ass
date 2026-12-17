using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Features.Code;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Refactoring;

public sealed record PreviewImplementInterfaceQuery(SymbolRef Type, string InterfaceName, bool Explicit) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(SymbolRefValidation.Validate(Type), Guard.NotBlank(InterfaceName, nameof(InterfaceName)), Guard.NoNul(InterfaceName, nameof(InterfaceName)));
}

public sealed record PreviewGenerateConstructorQuery(SymbolRef Type, IReadOnlyList<string>? Members, bool NullChecks) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Type);
}

public sealed record PreviewAddNullChecksQuery(string Path, int? Line, string? MethodName, string? TypeName) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.Positive(Line, nameof(Line)), Guard.NoNul(MethodName, nameof(MethodName)), Guard.NoNul(TypeName, nameof(TypeName)),
        Line is null && string.IsNullOrWhiteSpace(MethodName) ? Error.Of(Guard.InvalidCode, "Give either 'Line' or 'MethodName'.") : null);
}

public sealed record PreviewConvertToPrimaryConstructorQuery(SymbolRef Type) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => SymbolRefValidation.Validate(Type);
}

internal sealed class PreviewImplementInterfaceHandler(ICodeGenerators svc) : IRequestHandler<PreviewImplementInterfaceQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewImplementInterfaceQuery r, CancellationToken ct) =>
        await svc.PreviewImplementInterfaceAsync(r.Type, r.InterfaceName, r.Explicit, ct);
}

internal sealed class PreviewGenerateConstructorHandler(ICodeGenerators svc) : IRequestHandler<PreviewGenerateConstructorQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewGenerateConstructorQuery r, CancellationToken ct) =>
        await svc.PreviewGenerateConstructorAsync(r.Type, r.Members, r.NullChecks, ct);
}

internal sealed class PreviewAddNullChecksHandler(ICodeGenerators svc) : IRequestHandler<PreviewAddNullChecksQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewAddNullChecksQuery r, CancellationToken ct) =>
        await svc.PreviewAddNullChecksAsync(r.Path, r.Line, r.MethodName, r.TypeName, ct);
}

internal sealed class PreviewConvertToPrimaryConstructorHandler(ICodeGenerators svc) : IRequestHandler<PreviewConvertToPrimaryConstructorQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewConvertToPrimaryConstructorQuery r, CancellationToken ct) =>
        await svc.PreviewConvertToPrimaryConstructorAsync(r.Type, ct);
}
