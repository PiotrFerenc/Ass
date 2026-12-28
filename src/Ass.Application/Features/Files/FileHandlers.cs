using Ass.Application.Abstractions;
using Ass.Application.Common;
using Ass.Application.Models;
using Ass.Domain.Common;
using Mediator;

namespace Ass.Application.Features.Files;

internal sealed class ReadFileHandler(IFileSystem fs) : IRequestHandler<ReadFileQuery, Result<FileContent>>
{
    public async ValueTask<Result<FileContent>> Handle(ReadFileQuery r, CancellationToken ct) =>
        await fs.ReadAsync(r.Path, r.OffsetLine, r.MaxLines, ct);
}

internal sealed class ReadFilesHandler(IFileSystem fs) : IRequestHandler<ReadFilesQuery, Result<IReadOnlyList<Result<FileContent>>>>
{
    public async ValueTask<Result<IReadOnlyList<Result<FileContent>>>> Handle(ReadFilesQuery r, CancellationToken ct) =>
        await Bounded.ComputeAsync(r.Files, Bounded.Files, ReadAsync, ct);

    private async Task<Result<FileContent>> ReadAsync(FileRange? f, CancellationToken ct)
    {
        if (f is null) return Result<FileContent>.Fail(Guard.InvalidCode, "The entry is empty.");
        if (new ReadFileQuery(f.Path, f.OffsetLine, f.MaxLines).Validate() is { } invalid) return Result<FileContent>.Fail(invalid);
        try { return await fs.ReadAsync(f.Path, f.OffsetLine, f.MaxLines, ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Result<FileContent>.Fail("file.read_failed", ex.Message); }
    }
}

internal sealed class PreviewWriteFileHandler(IFileSystem fs) : IRequestHandler<PreviewWriteFileQuery, Result<FileDiff>>
{
    public async ValueTask<Result<FileDiff>> Handle(PreviewWriteFileQuery r, CancellationToken ct) =>
        await fs.PreviewWriteAsync(r.Path, r.NewText, ct);
}

internal sealed class WriteFileHandler(IFileSystem fs) : IRequestHandler<WriteFileCommand, Result<Unit>>
{
    public async ValueTask<Result<Unit>> Handle(WriteFileCommand r, CancellationToken ct)
    {
        var result = await fs.WriteAsync(r.Path, r.Text, ct);
        return result.IsSuccess ? Result<Unit>.Ok(Unit.Value) : Result<Unit>.Fail(result.Error!);
    }
}

internal sealed class PreviewEditFileHandler(IFileSystem fs) : IRequestHandler<PreviewEditFileQuery, Result<FileDiff>>
{
    public async ValueTask<Result<FileDiff>> Handle(PreviewEditFileQuery r, CancellationToken ct) =>
        await fs.PreviewEditAsync(r.Path, r.OldText, r.NewText, r.ReplaceAll, ct);
}

internal sealed class EditFileHandler(IFileSystem fs) : IRequestHandler<EditFileCommand, Result<FileDiff>>
{
    public async ValueTask<Result<FileDiff>> Handle(EditFileCommand r, CancellationToken ct) =>
        await fs.EditAsync(r.Path, r.OldText, r.NewText, r.ReplaceAll, ct);
}

internal sealed class PreviewEditFilesHandler(IFileSystem fs) : IRequestHandler<PreviewEditFilesQuery, Result<IReadOnlyList<FileDiff>>>
{
    public async ValueTask<Result<IReadOnlyList<FileDiff>>> Handle(PreviewEditFilesQuery r, CancellationToken ct) => await fs.PreviewEditManyAsync(r.Edits, ct);
}

internal sealed class EditFilesHandler(IFileSystem fs) : IRequestHandler<EditFilesCommand, Result<IReadOnlyList<FileDiff>>>
{
    public async ValueTask<Result<IReadOnlyList<FileDiff>>> Handle(EditFilesCommand r, CancellationToken ct) => await fs.EditManyAsync(r.Edits, ct);
}

internal sealed class GlobFilesHandler(IFileSystem fs) : IRequestHandler<GlobFilesQuery, Result<IReadOnlyList<GlobMatch>>>
{
    public async ValueTask<Result<IReadOnlyList<GlobMatch>>> Handle(GlobFilesQuery r, CancellationToken ct) =>
        await fs.GlobAsync(r.Pattern, ct);
}

internal sealed class GrepFilesHandler(IFileSystem fs) : IRequestHandler<GrepFilesQuery, Result<GrepResult>>
{
    public async ValueTask<Result<GrepResult>> Handle(GrepFilesQuery r, CancellationToken ct) =>
        await fs.GrepAsync(r.Options, ct);
}
