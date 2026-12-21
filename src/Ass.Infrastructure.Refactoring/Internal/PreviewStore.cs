using System.Collections.Concurrent;

namespace Ass.Infrastructure.Refactoring.Internal;

/// <summary>State of a file at preview time; Apply refuses to write when it differs.</summary>
internal sealed record FileFingerprint(string Hash, DateTime LastWriteUtc);

internal enum FileChangeKind { Modify, Create, Rename }

/// <summary>
/// One file operation. Modify: NewText replaces an existing file (Fingerprint required). Create: AbsolutePath must not exist
/// (no fingerprint). Rename: SourceAbsolutePath is moved to AbsolutePath without overwriting (Fingerprint is the source's).
/// NewText already uses the file's original line endings (no BOM).
/// </summary>
internal sealed record FileChange(string AbsolutePath, string RelativePath, string NewText, FileFingerprint? Fingerprint,
    FileChangeKind Kind = FileChangeKind.Modify, string? SourceAbsolutePath = null, string? SourceRelativePath = null);

internal sealed record PendingChange(string Id, string Description, IReadOnlyList<FileChange> Files, DateTimeOffset CreatedAt);

internal interface IPreviewStore
{
    string NewId();
    void Add(PendingChange change);
    bool TryGet(string id, out PendingChange? change);
    void Remove(string id);
    int Count { get; }
}

/// <summary>
/// In-memory, bounded store with TTL. The oldest entries are evicted first. Previews are kept across turn boundaries (the user
/// usually approves a preview in the turn after the one that showed it); what protects the files is not the lifetime but
/// <see cref="ChangeApplier"/>, which refuses a preview whose files differ from their fingerprint at preview time ("refactoring.stale").
/// </summary>
internal sealed class PreviewStore : IPreviewStore, IRefactoringTurnReset
{
    private readonly ConcurrentDictionary<string, PendingChange> _items = new();
    private readonly int _capacity;
    private readonly TimeSpan _ttl;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public PreviewStore(int capacity = 32, TimeSpan? ttl = null, TimeProvider? clock = null)
    {
        _capacity = Math.Max(1, capacity);
        _ttl = ttl ?? TimeSpan.FromMinutes(30);
        _clock = clock ?? TimeProvider.System;
    }

    public int Count { get { Purge(); return _items.Count; } }

    public string NewId() => "prev-" + Guid.NewGuid().ToString("N")[..12];

    public void Add(PendingChange change)
    {
        lock (_gate)
        {
            Purge();
            while (_items.Count >= _capacity)
            {
                var oldest = _items.Values.OrderBy(c => c.CreatedAt).First();
                _items.TryRemove(oldest.Id, out _);
            }
            _items[change.Id] = change;
        }
    }

    public bool TryGet(string id, out PendingChange? change)
    {
        lock (_gate)
        {
            Purge();
            return _items.TryGetValue(id, out change);
        }
    }

    /// <summary>Turn boundary: only expired previews go (see <see cref="IRefactoringTurnReset.Reset"/>).</summary>
    public void Reset() { lock (_gate) Purge(); }

    /// <summary>Drops every pending preview.</summary>
    public void Clear() { lock (_gate) _items.Clear(); }

    public void Remove(string id) => _items.TryRemove(id, out _);

    private void Purge()
    {
        var now = _clock.GetUtcNow();
        foreach (var c in _items.Values.Where(c => now - c.CreatedAt > _ttl).ToList())
            _items.TryRemove(c.Id, out _);
    }
}
