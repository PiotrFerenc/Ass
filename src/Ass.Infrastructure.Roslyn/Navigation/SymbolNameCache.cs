using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Ass.Domain.Common;
using Microsoft.CodeAnalysis;

namespace Ass.Infrastructure.Roslyn.Navigation;

/// <summary>
/// What names resolved to, per solution snapshot. A <see cref="Solution"/> never changes, so an answer (also "not found" or
/// "ambiguous") holds for as long as that instance is the current one; the workspace hands out the same instance until a file
/// changes. The table drops a snapshot's answers together with the snapshot. The navigation and the refactoring resolver answer
/// differently on purpose, so each has its own instance.
/// </summary>
public sealed class SymbolNameCache(Func<string, Solution, CancellationToken, Task<Result<ISymbol>>> lookUp)
{
    /// <summary>A turn asks for a handful of names; past the limit the answers are simply looked up again.</summary>
    private const int Capacity = 256;

    private readonly ConditionalWeakTable<Solution, Answers> _snapshots = new();

    /// <summary>Test seam: how many names were actually looked up (not answered from the cache) in this snapshot.</summary>
    public int LookupsIn(Solution solution) => _snapshots.TryGetValue(solution, out var answers) ? Volatile.Read(ref answers.Lookups) : 0;

    public async Task<Result<ISymbol>> ResolveAsync(string name, Solution solution, CancellationToken ct)
    {
        var answers = _snapshots.GetValue(solution, static _ => new Answers());
        if (answers.ByName.TryGetValue(name, out var known)) { return known; }
        // A cancelled lookup throws and leaves nothing behind; two concurrent lookups of one name both compute the same answer.
        var result = await lookUp(name, solution, ct).ConfigureAwait(false);
        Interlocked.Increment(ref answers.Lookups);
        if (answers.ByName.Count >= Capacity) { answers.ByName.Clear(); }
        answers.ByName[name] = result;
        return result;
    }

    private sealed class Answers
    {
        public readonly ConcurrentDictionary<string, Result<ISymbol>> ByName = new(StringComparer.Ordinal);
        public int Lookups;
    }
}
