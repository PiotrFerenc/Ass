namespace Ass.Application.Models;

/// <summary>
/// Search for declarations by name. <paramref name="Kind"/> is one of <see cref="SymbolKinds.All"/>, <paramref name="Path"/> a
/// workspace-relative directory, file or .csproj; null means no filter.
/// </summary>
public sealed record SymbolSearch(IReadOnlyList<string> Names, string? Kind = null, string? Path = null, bool IncludeCode = false);

/// <summary>The symbol kinds a search can be limited to; "type" covers all kinds of types.</summary>
public static class SymbolKinds
{
    public static readonly IReadOnlyList<string> All = ["type", "class", "interface", "struct", "enum", "delegate", "method", "property", "field", "event"];
}

/// <summary>How many results a place (project, directory or file; workspace-relative) holds. It can be passed back as a path filter.</summary>
public sealed record PathCount(string Path, int Count);

/// <summary>
/// Where the results are: per project and, when they are all in one project (so naming it narrows nothing), per directory or file.
/// Largest first.
/// </summary>
public sealed record Distribution(IReadOnlyList<PathCount> Projects, IReadOnlyList<PathCount> Places)
{
    public static readonly Distribution Empty = new([], []);
}

/// <summary>
/// What one name of a <see cref="SymbolSearch"/> matched: the best hits first, capped. <see cref="Total"/> counts all matches that pass
/// the filters, <see cref="Unfiltered"/> those without filters. When no match passes, <see cref="Where"/> describes the unfiltered ones.
/// </summary>
public sealed record SymbolMatches(string Name, int Total, int Unfiltered, IReadOnlyList<SymbolHit> Hits, Distribution Where);

public sealed record SymbolHit(SymbolInfo Symbol, SourceSnippet? Code = null);

/// <summary>The first lines of a declaration. Line numbers are 1-based; the declaration ends at <see cref="EndLine"/>, which may be past the lines given.</summary>
public sealed record SourceSnippet(string Path, int StartLine, int EndLine, IReadOnlyList<string> Lines);

/// <summary>
/// References of <see cref="Symbol"/>. <see cref="Items"/> is capped and ordered so that any prefix is a sample spread over projects and
/// files. <see cref="Unfiltered"/> counts the references without the path filter; when none passes it, <see cref="Where"/> describes those.
/// </summary>
public sealed record ReferenceList(string Symbol, int Total, int Unfiltered, IReadOnlyList<ReferenceInfo> Items, Distribution Where);
