namespace Ass.Application.Models;

/// <param name="Path">Workspace-relative directory, file or .csproj (which stands for its directory); null = everything.</param>
/// <param name="Kind">One of <see cref="CodeSearchKinds.All"/>; null = every kind.</param>
public sealed record CodeSearchRequest(string Query, string? Path, string? Kind, int MaxResults);

/// <summary>The declaration kinds search_code can be restricted to. "type" stands for all of the type kinds.</summary>
public static class CodeSearchKinds
{
    public const string Type = "type";
    public static IReadOnlyList<string> Types { get; } = ["class", "interface", "struct", "record", "enum", "delegate"];
    public static IReadOnlyList<string> All { get; } = [Type, ..Types, "method", "constructor", "property", "field", "event"];
}

/// <summary>Hits in rank order, and enough about the rest to make the next search a narrower one.</summary>
/// <param name="TotalMatches">Declarations in scope matching at least one term, the shown ones included.</param>
/// <param name="FullMatches">How many of them match every known term.</param>
/// <param name="Projects">Where the matches are (the full ones when there are more of them than shown, otherwise all), biggest first.</param>
/// <param name="UnknownTerms">Query terms that occur nowhere in the index, whatever the scope.</param>
/// <param name="OutsideMatches">Matches excluded by path or kind.</param>
/// <param name="FilesInScope">Indexed C# files under the requested path.</param>
public sealed record CodeSearchResult(IReadOnlyList<CodeSearchHit> Hits, int TotalMatches, int FullMatches, IReadOnlyList<CodeSearchProject> Projects,
    IReadOnlyList<string> UnknownTerms, int OutsideMatches, int FilesInScope);

public sealed record CodeSearchProject(string Name, int Matches);

/// <param name="Reason">Which terms matched where, e.g. "name: retry; body: delay; missing: jitter".</param>
/// <param name="Source">The code, for the best hits only.</param>
/// <param name="Usage">Implementations and call sites, only when a solution was already loaded and there was time.</param>
public sealed record CodeSearchHit(string Path, int StartLine, int EndLine, string Kind, string Name, string Container, string Signature, string Reason,
    CodeSearchSource? Source = null, CodeSearchUsage? Usage = null);

/// <summary>The first lines of a declaration; they start at the hit's StartLine.</summary>
public sealed record CodeSearchSource(IReadOnlyList<string> Lines, bool Cut);

public sealed record CodeSearchUsage(int ReferenceCount, IReadOnlyList<CodeSearchSite> References, int ImplementationCount, IReadOnlyList<CodeSearchSite> Implementations);

public sealed record CodeSearchSite(string Path, int Line, string Text);
