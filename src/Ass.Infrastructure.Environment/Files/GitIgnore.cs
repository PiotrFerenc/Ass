using System.Text.RegularExpressions;

namespace Ass.Infrastructure.Environment;

/// <summary>One .gitignore file (rules relative to its directory). Last matching rule wins; '!' negates.</summary>
internal sealed class GitIgnore
{
    private sealed record Rule(Regex Regex, bool Negated, bool DirOnly);

    private readonly List<Rule> _rules = [];

    public static GitIgnore Parse(IEnumerable<string> lines)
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
            var glob = anchored ? line : "**/" + line;
            gi._rules.Add(new Rule(GlobPattern.Compile(glob), negated, dirOnly));
        }
        return gi;
    }

    public static GitIgnore? Load(string file)
    {
        try { return File.Exists(file) ? Parse(File.ReadAllLines(file)) : null; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Returns true/false when a rule matched, null otherwise.</summary>
    public bool? Match(string relativePath, bool isDirectory)
    {
        bool? result = null;
        foreach (var r in _rules)
        {
            if (r.DirOnly && !isDirectory) continue;
            try { if (r.Regex.IsMatch(relativePath)) result = !r.Negated; }
            catch (RegexMatchTimeoutException) { }
        }
        return result;
    }
}
