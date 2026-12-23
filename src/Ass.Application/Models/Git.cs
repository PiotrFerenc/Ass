namespace Ass.Application.Models;

public sealed record GitStatus(string? Branch, IReadOnlyList<GitStatusEntry> Entries);
public sealed record GitStatusEntry(string Path, string Status);
public sealed record Checkpoint(string Id, string Label, DateTimeOffset CreatedAt);

/// <summary>Result of IGitService.InitAsync. BaselineCommit is null when the repository already had history.</summary>
public sealed record GitInitResult(bool AlreadyRepository, string? BaselineCommit, IReadOnlyList<string> ExcludedSecretFiles);

/// <summary>
/// Outcome of ICheckpointService.RestoreAsync. Convention: partial failures are a SUCCESS Result whose report has a
/// non-empty Errors list (one entry per file that could not be written/deleted); callers must check Errors.
/// </summary>
public sealed record RestoreReport(int Written, int Deleted, IReadOnlyList<string> Errors);
