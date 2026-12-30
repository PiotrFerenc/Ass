namespace Ass.Application.Models;

public sealed record FileContent(string Path, string Text, int TotalLines, bool Truncated, string? Encoding = null);
/// <summary>What a workspace path points at (see <c>IFileSystem.ExistsAsync</c>).</summary>
public enum PathKind { Missing, File, Directory }
public sealed record GlobMatch(string Path);
/// <summary>One range of a file to read, as in <c>read_file</c>.</summary>
public sealed record FileRange(string Path, int? OffsetLine = null, int? MaxLines = null);
/// <summary>A line in the surroundings of a match; <paramref name="IsMatch"/> tells the matching lines (its own and neighbouring ones) from the rest.</summary>
public sealed record GrepLine(int Line, string Text, bool IsMatch);
/// <param name="Context">With <see cref="GrepOptions.ContextLines"/>: the match and the lines around it, in line order.</param>
public sealed record GrepMatch(string Path, int Line, string Text, IReadOnlyList<GrepLine>? Context = null);
/// <param name="MaxResults">Most matches returned. The search goes on after it to count the rest.</param>
/// <param name="FilesOnly">Only count: the result has <see cref="GrepResult.Files"/> but no matches.</param>
public sealed record GrepOptions(string Pattern, string? Glob = null, bool IgnoreCase = false, int MaxResults = 200, int ContextLines = 0, bool FilesOnly = false);
/// <summary>A file with matches. <paramref name="Area"/> is the directory of its project, or its top directory when it belongs to none.</summary>
public sealed record GrepFile(string Path, int Matches, string Area);
/// <summary>
/// Matches and files in path order. When there are more matches than asked for, <paramref name="Matches"/> is a sample spread over areas and
/// files instead of the first ones, while <paramref name="Files"/> still counts all of them.
/// </summary>
/// <param name="StoppedAt">The file after which counting was given up because there was too much; the totals are then lower bounds.</param>
public sealed record GrepResult(IReadOnlyList<GrepMatch> Matches, IReadOnlyList<GrepFile> Files, string? StoppedAt = null)
{
    public int TotalMatches { get; } = Files.Sum(f => f.Matches);
}
/// <summary>One exact replacement: <paramref name="OldText"/> must occur once unless <paramref name="ReplaceAll"/> is set.</summary>
public sealed record FileEdit(string Path, string OldText, string NewText, bool ReplaceAll = false);
/// <summary>Unified diff of a pending change, used for preview in approval prompts.</summary>
public sealed record FileDiff(string Path, string UnifiedDiff, int Added, int Removed);
