namespace Ass.Application.Models;

/// <summary>One matching line of a knowledge-base file. <paramref name="Section"/> is the nearest preceding Markdown heading, if any.</summary>
public sealed record KnowledgeLine(int Line, string Text, string? Section);

/// <summary>A knowledge-base file that matched a search, with its best lines. Higher <paramref name="Score"/> is more relevant.</summary>
public sealed record KnowledgeHit(string Path, int Score, int MatchedTerms, IReadOnlyList<KnowledgeLine> Lines);

public sealed record KnowledgeSearchResult(IReadOnlyList<KnowledgeHit> Hits, int FilesScanned, int TotalMatchingFiles);

public sealed record KnowledgeEntry(string Path, long Bytes);
