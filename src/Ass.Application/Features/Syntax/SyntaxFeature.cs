using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Syntax;

public sealed record PreviewReplaceMemberQuery(string Path, string MemberName, string NewMemberSource) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.NotBlank(MemberName, nameof(MemberName)), Guard.NotBlank(NewMemberSource, nameof(NewMemberSource)));
}

public sealed record PreviewInsertMemberQuery(string Path, string TypeName, string MemberSource) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.NotBlank(TypeName, nameof(TypeName)), Guard.NotBlank(MemberSource, nameof(MemberSource)));
}

public sealed record PreviewRemoveMemberQuery(string Path, string TypeName, string MemberName) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.NotBlank(TypeName, nameof(TypeName)), Guard.NotBlank(MemberName, nameof(MemberName)));
}

public sealed record ApplySyntaxEditCommand(string PreviewId) : IRequest<Result<AppliedRefactoring>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(PreviewId, nameof(PreviewId)), Guard.NoNul(PreviewId, nameof(PreviewId)));
}

internal sealed class PreviewReplaceMemberHandler(ISyntaxEditor ed) : IRequestHandler<PreviewReplaceMemberQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewReplaceMemberQuery r, CancellationToken ct) =>
        await ed.PreviewReplaceMemberAsync(r.Path, r.MemberName, r.NewMemberSource, ct);
}

internal sealed class PreviewInsertMemberHandler(ISyntaxEditor ed) : IRequestHandler<PreviewInsertMemberQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewInsertMemberQuery r, CancellationToken ct) =>
        await ed.PreviewInsertMemberAsync(r.Path, r.TypeName, r.MemberSource, ct);
}

internal sealed class PreviewRemoveMemberHandler(ISyntaxEditor ed) : IRequestHandler<PreviewRemoveMemberQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewRemoveMemberQuery r, CancellationToken ct) =>
        await ed.PreviewRemoveMemberAsync(r.Path, r.TypeName, r.MemberName, ct);
}

internal sealed class ApplySyntaxEditHandler(ISyntaxEditor ed) : IRequestHandler<ApplySyntaxEditCommand, Result<AppliedRefactoring>>
{
    public async ValueTask<Result<AppliedRefactoring>> Handle(ApplySyntaxEditCommand r, CancellationToken ct) => await ed.ApplyAsync(r.PreviewId, ct);
}
