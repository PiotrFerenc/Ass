using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Files;

public sealed record ReadFileQuery(string Path, int? OffsetLine = null, int? MaxLines = null) : IRequest<Result<FileContent>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.Path(Path, nameof(Path)), Guard.Positive(OffsetLine, nameof(OffsetLine)), Guard.Positive(MaxLines, nameof(MaxLines)));
}

/// <summary>Several files or ranges at once. Every entry has its own result, in the order asked for, so a bad one does not cost the others.</summary>
public sealed record ReadFilesQuery(IReadOnlyList<FileRange?> Files) : IRequest<Result<IReadOnlyList<Result<FileContent>>>>, IValidatableRequest
{
    private const int MaxFiles = 20;

    public Error? Validate() => Files is null or { Count: 0 } ? Error.Of(Guard.InvalidCode, "The list of files must not be empty.")
        : Files.Count > MaxFiles ? Error.Of(Guard.InvalidCode, $"At most {MaxFiles} files per call, got {Files.Count}; split the list.") : null;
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

public sealed record PreviewEditFilesQuery(IReadOnlyList<FileEdit> Edits) : IRequest<Result<IReadOnlyList<FileDiff>>>, IValidatableRequest
{
    public Error? Validate() => EditValidation.Validate(Edits);
}

/// <summary>Several edits under one approval and one checkpoint.</summary>
public sealed record EditFilesCommand(IReadOnlyList<FileEdit> Edits) : IRequest<Result<IReadOnlyList<FileDiff>>>, IMutatingRequest, IValidatableRequest
{
    public Error? Validate() => EditValidation.Validate(Edits);
}

public sealed record GlobFilesQuery(string Pattern) : IRequest<Result<IReadOnlyList<GlobMatch>>>, IValidatableRequest
{
    public Error? Validate() => Guard.First(Guard.NotBlank(Pattern, nameof(Pattern)), Guard.NoNul(Pattern, nameof(Pattern)));
}

public sealed record GrepFilesQuery(GrepOptions Options) : IRequest<Result<GrepResult>>, IValidatableRequest
{
    public Error? Validate() => Options is null
        ? Error.Of(Guard.InvalidCode, "'Options' is required.")
        : Guard.First(Guard.NotBlank(Options.Pattern, "Pattern"), Guard.Positive(Options.MaxResults, "MaxResults"),
            Options.ContextLines is < 0 or > MaxContextLines ? Error.Of(Guard.InvalidCode, $"'ContextLines' must be between 0 and {MaxContextLines}.") : null);

    private const int MaxContextLines = 10;
}

internal static class EditValidation
{
    private const int MaxEdits = 100;

    public static Error? Validate(IReadOnlyList<FileEdit?>? edits)
    {
        if (edits is null or { Count: 0 }) return Error.Of(Guard.InvalidCode, "The list of edits must not be empty.");
        if (edits.Count > MaxEdits) return Error.Of(Guard.InvalidCode, $"At most {MaxEdits} edits per call, got {edits.Count}; split the list.");
        for (var i = 0; i < edits.Count; i++)
        {
            var error = edits[i] is { } e ? Validate(e.Path, e.OldText, e.NewText) : Error.Of(Guard.InvalidCode, "The entry is empty.");
            if (error is not null) return Error.Of(error.Code, $"Edit {i + 1}: {error.Message}");
        }
        return null;
    }

    public static Error? Validate(string path, string oldText, string newText) => Guard.First(
        Guard.Path(path, "Path"),
        Guard.NotBlank(oldText, "OldText"),
        newText is null ? Error.Of(Guard.InvalidCode, "'NewText' is required.") : null,
        oldText == newText ? Error.Of(Guard.InvalidCode, "'OldText' and 'NewText' are identical.") : null);
}
