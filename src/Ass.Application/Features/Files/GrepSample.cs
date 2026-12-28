using Ass.Application.Models;

namespace Ass.Application.Features.Files;

/// <summary>
/// Picks the matches to show when not all of them fit. The first ones in path order would describe one corner of a large solution, so
/// every area (project) gets the same share, and within it every file shows one match before any shows a second.
/// </summary>
public static class GrepSample
{
    /// <summary>The indexes of <paramref name="matches"/> (which are in path order), the ones to show first in front.</summary>
    public static IReadOnlyList<int> Rank(IReadOnlyList<GrepMatch> matches, IEnumerable<GrepFile> files)
    {
        var areas = files.ToDictionary(f => f.Path, f => f.Area, StringComparer.Ordinal);
        var perFile = new Dictionary<string, int>(StringComparer.Ordinal);
        return matches.Select((m, i) => (Index: i, Area: areas[m.Path], Round: perFile[m.Path] = perFile.GetValueOrDefault(m.Path) + 1)).ToList()
            .GroupBy(x => x.Area, StringComparer.Ordinal)
            .SelectMany((g, area) => g.OrderBy(x => x.Round).ThenBy(x => x.Index).Select((x, turn) => (x.Index, Turn: turn, Area: area)))
            .OrderBy(x => x.Turn).ThenBy(x => x.Area).Select(x => x.Index).ToList();
    }

    /// <summary>The first <paramref name="count"/> matches of the ranking, back in path order.</summary>
    public static IReadOnlyList<GrepMatch> Take(IReadOnlyList<GrepMatch> matches, IReadOnlyList<int> rank, int count) =>
        rank.Take(count).Order().Select(i => matches[i]).ToList();
}
