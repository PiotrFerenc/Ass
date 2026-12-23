namespace Ass.Application.Models;

public sealed record FileContent(string Path, string Text, int TotalLines, bool Truncated);
/// <summary>What a workspace path points at (see <c>IFileSystem.ExistsAsync</c>).</summary>
public enum PathKind { Missing, File, Directory }
public sealed record GlobMatch(string Path);
public sealed record GrepMatch(string Path, int Line, string Text);
public sealed record GrepOptions(string Pattern, string? Glob = null, bool IgnoreCase = false, int MaxResults = 200);
/// <summary>One exact replacement: <paramref name="OldText"/> must occur once unless <paramref name="ReplaceAll"/> is set.</summary>
public sealed record FileEdit(string Path, string OldText, string NewText, bool ReplaceAll = false);
/// <summary>Unified diff of a pending change, used for preview in approval prompts.</summary>
public sealed record FileDiff(string Path, string UnifiedDiff, int Added, int Removed);
