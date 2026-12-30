using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Ass.Infrastructure.Environment;

/// <summary>One .gitignore file (rules relative to its directory). Last matching rule wins; '!' negates.</summary>
/// <remarks>
/// Rules are classified when parsed. The common shapes (a plain name, <c>*.ext</c>, <c>name*</c>, an anchored literal path) are matched
/// with string comparisons that are equivalent to the regex <see cref="GlobPattern"/> would produce; everything else keeps the regex.
/// </remarks>
internal sealed class GitIgnore
{
    private enum Kind
    {
        /// <summary>Complex pattern: matched with <see cref="Rule.Regex"/>.</summary>
        Regex,
        /// <summary>Unanchored literal ("foo"): the last path segment equals the text.</summary>
        Name,
        /// <summary>Unanchored "*suffix" ("*.log"): the path ends with the text.</summary>
        Suffix,
        /// <summary>Unanchored "prefix*" ("Thumbs*"): the last path segment starts with the text.</summary>
        NamePrefix,
        /// <summary>Anchored literal ("/foo", "a/b"): the whole path equals the text.</summary>
        Exact,
    }

    private sealed record Rule(Kind Kind, string Text, Regex? Regex, bool Negated, bool DirOnly);

    private static readonly char[] GlobMeta = ['*', '?', '[', '\\'];

    private readonly List<Rule> _rules = [];

    /// <param name="lines">Lines of the ignore file.</param>
    /// <param name="useFastPaths">False forces every rule through the regex (the reference behaviour; used by tests to verify the fast paths).</param>
    public static GitIgnore Parse(IEnumerable<string> lines, bool useFastPaths = true)
    {
        var gi = new GitIgnore();
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line[0] == '#') continue;
            // Trailing spaces are ignored unless escaped.
            while (line.EndsWith(' ') && !line.EndsWith("\\ ")) line = line[..^1];
            if (line.Length == 0) continue;
            var negated = false;
            if (line[0] == '!') { negated = true; line = line[1..]; }
            else if (line.StartsWith("\\!") || line.StartsWith("\\#")) line = line[1..];
            var dirOnly = line.EndsWith('/');
            line = line.TrimEnd('/');
            if (line.Length == 0) continue;
            var anchored = line.Contains('/');
            line = line.TrimStart('/');
            if (useFastPaths && Classify(line, anchored) is (var kind, var text)) gi._rules.Add(new Rule(kind, text, null, negated, dirOnly));
            else
            {
                // An invalid pattern ("[z-a]") matches nothing; it must not take the other rules, or the whole search, down with it.
                try { gi._rules.Add(new Rule(Kind.Regex, line, GlobPattern.Compile(anchored ? line : "**/" + line), negated, dirOnly)); }
                catch (ArgumentException) { }
            }
        }
        return gi;
    }

    /// <summary>Returns the string-comparison form of a pattern, or null when it needs the regex.</summary>
    private static (Kind Kind, string Text)? Classify(string pattern, bool anchored)
    {
        // A pattern with a line feed (impossible when read from a file) is left to the regex.
        if (pattern.Length == 0 || pattern.Contains('\n')) return null;
        if (pattern.IndexOfAny(GlobMeta) < 0) return (anchored ? Kind.Exact : Kind.Name, pattern);
        if (anchored) return null;
        // Unanchored patterns never contain '/', so a single leading or trailing '*' only ever spans one segment.
        if (pattern[0] == '*' && pattern.Length > 1 && pattern.IndexOfAny(GlobMeta, 1) < 0) return (Kind.Suffix, pattern[1..]);
        if (pattern[^1] == '*' && pattern.Length > 1 && pattern.AsSpan(0, pattern.Length - 1).IndexOfAny(GlobMeta) < 0) return (Kind.NamePrefix, pattern[..^1]);
        return null;
    }

    public static GitIgnore? Load(string file)
    {
        try { return File.Exists(file) ? Parse(File.ReadAllLines(file)) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Returns true/false when a rule matched, null otherwise.</summary>
    /// <remarks>
    /// The last matching rule decides, so the rules are tried from the last one backwards and the first hit ends the search: a path that
    /// matches a late rule (or none of the cheap ones before an early regex) no longer pays for every rule of the file. A rule that cannot
    /// apply (directory-only against a file, a regex that timed out) is skipped exactly as when it was walked forwards.
    /// </remarks>
    public bool? Match(ReadOnlySpan<char> relativePath, bool isDirectory)
    {
        // In the regex '$' also matches before a final line feed, so "x\n" is matched like "x". The comparisons reproduce that by dropping one
        // trailing line feed (no fast-path text contains one, so the untrimmed name can never match on its own).
        var path = relativePath;
        if (path.Length > 0 && path[^1] == '\n') path = path[..^1];
        var name = path[(path.LastIndexOf('/') + 1)..];
        for (var i = _rules.Count - 1; i >= 0; i--)
        {
            var r = _rules[i];
            if (r.DirOnly && !isDirectory) continue;
            bool hit;
            switch (r.Kind)
            {
                case Kind.Name: hit = name.SequenceEqual(r.Text); break;
                case Kind.Suffix: hit = path.EndsWith(r.Text, StringComparison.Ordinal); break;
                case Kind.NamePrefix: hit = name.StartsWith(r.Text, StringComparison.Ordinal); break;
                case Kind.Exact: hit = path.SequenceEqual(r.Text); break;
                default:
                    try { hit = r.Regex!.IsMatch(relativePath); }
                    catch (RegexMatchTimeoutException) { hit = false; }
                    break;
            }
            if (hit) return !r.Negated;
        }
        return null;
    }
}

/// <summary>
/// Parsed ignore files shared between glob/grep calls. An entry is reused only while the file's modification time and length are unchanged,
/// and never when the file was modified close to the moment it was read (timestamps are too coarse to tell two quick edits apart), so an edited
/// .gitignore is always seen by the next walk.
/// </summary>
internal static class GitIgnoreCache
{
    private const int Capacity = 2048;
    /// <summary>A file modified less than this long before it was read is parsed again next time.</summary>
    private static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);

    private sealed record Entry(DateTime ModifiedUtc, long Length, GitIgnore Ignore);

    private static readonly ConcurrentDictionary<string, Entry> Entries = new(StringComparer.Ordinal);

    public static GitIgnore? Get(string file)
    {
        try
        {
            var info = new FileInfo(file);
            var attributes = info.Attributes; // one stat; -1 when the file does not exist
            if ((int)attributes == -1 || attributes.HasFlag(FileAttributes.Directory)) { Entries.TryRemove(file, out _); return null; }
            // The timestamp of a link says nothing about its target: always read through it.
            if (attributes.HasFlag(FileAttributes.ReparsePoint)) { Entries.TryRemove(file, out _); return GitIgnore.Load(file); }

            var modified = info.LastWriteTimeUtc;
            var length = info.Length;
            if (Entries.TryGetValue(file, out var cached) && cached.ModifiedUtc == modified && cached.Length == length) return cached.Ignore;

            var readAt = DateTime.UtcNow;
            var parsed = GitIgnore.Parse(File.ReadAllLines(file));
            if (modified < readAt - RacyWindow)
            {
                if (Entries.Count >= Capacity) Entries.Clear();
                Entries[file] = new Entry(modified, length, parsed);
            }
            else Entries.TryRemove(file, out _);
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Entries.TryRemove(file, out _);
            return null;
        }
    }

    /// <summary>Drops the entry of a file that is known to be gone, so a later file of the same name starts from scratch.</summary>
    public static void Forget(string directory, string fileName)
    {
        if (!Entries.IsEmpty) Entries.TryRemove(Path.Combine(directory, fileName), out _);
    }

    internal static bool IsCached(string file) => Entries.ContainsKey(file);
}
