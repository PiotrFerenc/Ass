namespace Ass.Application.Models;

public sealed record FileContent(string Path, string Text, int TotalLines, bool Truncated);
public sealed record GlobMatch(string Path);
public sealed record GrepMatch(string Path, int Line, string Text);
public sealed record GrepOptions(string Pattern, string? Glob = null, bool IgnoreCase = false, int MaxResults = 200);
/// <summary>Unified diff of a pending change, used for preview in approval prompts.</summary>
public sealed record FileDiff(string Path, string UnifiedDiff, int Added, int Removed);
