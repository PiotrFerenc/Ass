using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Syntax;

public sealed record PreviewEditMembersQuery(IReadOnlyList<MemberEdit> Edits) : IRequest<Result<RefactoringPreview>>, IValidatableRequest
{
    private const int MaxEdits = 100;

    public Error? Validate()
    {
        if (Guard.List(Edits, "edits", MaxEdits) is { } invalid) return invalid;
        for (var i = 0; i < Edits.Count; i++)
            if (Validate(Edits[i]) is { } error) return Error.Of(error.Code, $"Edit {i + 1}: {error.Message}");
        return null;
    }

    private static Error? Validate(MemberEdit? e) => e is null ? Error.Of(Guard.InvalidCode, "The entry is empty.") : Guard.First(Guard.Path(e.Path, "path"), e.Op switch
    {
        MemberEdit.Replace => Guard.First(Guard.NotBlank(e.Member, "member"), Guard.NotBlank(e.Source, "source")),
        MemberEdit.Insert => Guard.First(Guard.NotBlank(e.Type, "type"), Guard.NotBlank(e.Source, "source")),
        MemberEdit.Remove => Guard.NotBlank(e.Member, "member"),
        _ => Error.Of(Guard.InvalidCode, $"Unknown op '{e.Op}'; use replace, insert or remove."),
    });
}

public sealed record ApplySyntaxEditCommand(string PreviewId) : IRequest<Result<AppliedRefactoring>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(PreviewId, nameof(PreviewId)), Guard.NoNul(PreviewId, nameof(PreviewId)));
}

internal sealed class PreviewEditMembersHandler(ISyntaxEditor ed) : IRequestHandler<PreviewEditMembersQuery, Result<RefactoringPreview>>
{
    public async ValueTask<Result<RefactoringPreview>> Handle(PreviewEditMembersQuery r, CancellationToken ct) => await ed.PreviewEditMembersAsync(r.Edits, ct);
}

internal sealed class ApplySyntaxEditHandler(ISyntaxEditor ed) : IRequestHandler<ApplySyntaxEditCommand, Result<AppliedRefactoring>>
{
    public async ValueTask<Result<AppliedRefactoring>> Handle(ApplySyntaxEditCommand r, CancellationToken ct) => await ed.ApplyAsync(r.PreviewId, ct);
}
