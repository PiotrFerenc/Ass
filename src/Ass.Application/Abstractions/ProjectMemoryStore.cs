using Ass.Domain.Common;

namespace Ass.Application.Abstractions;

/// <summary>Editing side of the project memory (the loading side is <see cref="IProjectMemory"/>). Everything stays inside the workspace root.</summary>
public interface IProjectMemoryStore
{
    /// <summary>Workspace-relative path of the writable memory file (".ass/MEMORY.md").</summary>
    string MemoryFilePath { get; }

    /// <summary>Workspace-relative paths of the files that currently make up the memory (primary file, then rules).</summary>
    Task<IReadOnlyList<string>> ListSourcesAsync(CancellationToken ct);

    /// <summary>Creates the memory file when missing and returns its absolute (confined) path.</summary>
    Task<Result<string>> EnsureFileAsync(CancellationToken ct);

    /// <summary>Appends "- text" as one bullet line (atomic write). Newlines in the text are collapsed to spaces.</summary>
    Task<Result> AppendAsync(string text, CancellationToken ct);
}
