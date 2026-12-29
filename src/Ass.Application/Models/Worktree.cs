namespace Ass.Application.Models;

/// <summary>A copy of the repository. RootPath = the workspace inside it (the workspace may be a subdirectory of the repository); BaseTree = the state changes are measured against; Continues = the earlier change it already contains.</summary>
public sealed record Worktree(string Id, string Path, string RootPath, string BaseTree, string? Continues = null);

/// <summary>What one edit sub-agent changed; Files is empty when it changed nothing.</summary>
public sealed record WorktreeChange(string Id, IReadOnlyList<WorktreeFile> Files);

/// <summary>Status: 'A' added, 'M' modified, 'D' deleted. Lines are 0 for a binary file.</summary>
public sealed record WorktreeFile(string Path, char Status, int Added, int Removed);
