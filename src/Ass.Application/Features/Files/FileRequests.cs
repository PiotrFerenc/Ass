using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Files;

public sealed record ReadFileQuery(string Path, int? OffsetLine = null, int? MaxLines = null) : IRequest<Result<FileContent>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.Positive(OffsetLine, nameof(OffsetLine)), Guard.Positive(MaxLines, nameof(MaxLines)));
}

public sealed record PreviewWriteFileQuery(string Path, string NewText) : IRequest<Result<FileDiff>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), NewText is null ? Error.Of(Guard.InvalidCode, "'NewText' is required.") : null);
}

public sealed record WriteFileCommand(string Path, string Text) : IRequest<Result<Unit>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Text is null ? Error.Of(Guard.InvalidCode, "'Text' is required.") : null);
}

public sealed record PreviewEditFileQuery(string Path, string OldText, string NewText, bool ReplaceAll = false) : IRequest<Result<FileDiff>>, IValidatableRequest
{
    public Error? Validate() => EditValidation.Validate(Path, OldText, NewText);
}

public sealed record EditFileCommand(string Path, string OldText, string NewText, bool ReplaceAll = false) : IRequest<Result<FileDiff>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => EditValidation.Validate(Path, OldText, NewText);
}

public sealed record GlobFilesQuery(string Pattern) : IRequest<Result<IReadOnlyList<GlobMatch>>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(Pattern, nameof(Pattern)), Guard.NoNul(Pattern, nameof(Pattern)));
}

public sealed record GrepFilesQuery(GrepOptions Options) : IRequest<Result<IReadOnlyList<GrepMatch>>>, IValidatableRequest
{
    public Error? Validate() => Options is null
        ? Error.Of(Guard.InvalidCode, "'Options' is required.")
        : Guard.First(Guard.NotBlank(Options.Pattern, "Pattern"), Guard.Positive(Options.MaxResults, "MaxResults"));
}

internal static class EditValidation
{
    public static Error? Validate(string path, string oldText, string newText) => Guard.First(
        Guard.Path(path, "Path"),
        Guard.NotBlank(oldText, "OldText"),
        newText is null ? Error.Of(Guard.InvalidCode, "'NewText' is required.") : null,
        oldText == newText ? Error.Of(Guard.InvalidCode, "'OldText' and 'NewText' are identical.") : null);
}
