using System.Text;
using System.Text.RegularExpressions;

namespace Ass.Infrastructure.Environment;

/// <summary>Glob to regex translation shared by gitignore and glob/grep filters. Supports *, **, ?, [...].</summary>
internal static class GlobPattern
{
    /// <summary>Translates a '/'-separated glob into an anchored regex source.</summary>
    public static string ToRegexSource(string glob)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < glob.Length && glob[i + 1] == '*')
                    {
                        var atStart = i == 0 || glob[i - 1] == '/';
                        i++;
                        if (atStart && i + 1 < glob.Length && glob[i + 1] == '/') { sb.Append("(?:.*/)?"); i++; }
                        else sb.Append(".*");
                    }
                    else sb.Append("[^/]*");
                    break;
                case '?': sb.Append("[^/]"); break;
                case '[':
                    var close = glob.IndexOf(']', i + 2 > glob.Length ? glob.Length : i + 2);
                    if (close < 0) { sb.Append("\\["); break; }
                    var body = glob[(i + 1)..close];
                    if (body.StartsWith('!')) body = "^" + body[1..];
                    sb.Append('[').Append(body.Replace("\\", "\\\\")).Append(']');
                    i = close;
                    break;
                case '\\' when i + 1 < glob.Length:
                    sb.Append(Regex.Escape(glob[++i].ToString()));
                    break;
                default: sb.Append(Regex.Escape(c.ToString())); break;
            }
        }
        return sb.Append('$').ToString();
    }

    private static readonly char[] Meta = ['*', '?', '[', '\\'];

    /// <summary>
    /// The leading directory names of a '/'-separated glob that contain no glob syntax ("src/app/**/*.cs" gives src, app). Every path the glob
    /// matches lies under them, so a tree walk can start there. The last segment is never included (it names files).
    /// </summary>
    public static IReadOnlyList<string> LiteralDirectoryPrefix(string glob)
    {
        var segments = glob.Split('/');
        var prefix = new List<string>();
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var s = segments[i];
            if (s.Length == 0 || s == "." || s == ".." || s.IndexOfAny(Meta) >= 0) break;
            prefix.Add(s);
        }
        return prefix;
    }

    private const int MaxAlternatives = 200;

    /// <summary>
    /// The patterns that a glob with brace lists stands for: "*.{cs,md}" gives "*.cs" and "*.md"; lists may be nested. Braces without a comma or
    /// without their counterpart are plain characters. Only for globs of tools: .gitignore has no brace lists.
    /// </summary>
    /// <exception cref="ArgumentException">The lists multiply to too many patterns.</exception>
    public static IReadOnlyList<string> ExpandBraces(string glob)
    {
        var done = new List<string>();
        var pending = new Stack<string>([glob]);
        while (pending.TryPop(out var next))
        {
            if (FirstList(next) is not var (open, close, items)) done.Add(next);
            else for (var i = items.Count - 1; i >= 0; i--) pending.Push(next[..open] + items[i] + next[(close + 1)..]);
            if (done.Count + pending.Count > MaxAlternatives) throw new ArgumentException($"The brace lists stand for more than {MaxAlternatives} patterns.");
        }
        return done;
    }

    private static (int Open, int Close, List<string> Items)? FirstList(string glob)
    {
        for (var open = glob.IndexOf('{'); open >= 0; open = glob.IndexOf('{', open + 1))
        {
            var (depth, from, items) = (0, open + 1, new List<string>());
            for (var i = open; i < glob.Length; i++)
            {
                if (glob[i] == '{') depth++;
                else if (glob[i] == ',' && depth == 1) { items.Add(glob[from..i]); from = i + 1; }
                else if (glob[i] == '}' && --depth == 0)
                {
                    if (items.Count == 0) break;
                    items.Add(glob[from..i]);
                    return (open, i, items);
                }
            }
        }
        return null;
    }

    /// <summary>True when the glob has no wildcards, so it can be the name of one file or directory.</summary>
    public static bool IsLiteral(string glob) => glob.IndexOfAny(Meta) < 0;

    public static Regex Compile(string glob, bool ignoreCase = false) => Compile([glob], ignoreCase);

    /// <summary>Matches what any of the globs matches.</summary>
    public static Regex Compile(IReadOnlyList<string> globs, bool ignoreCase = false) =>
        new(globs.Count == 1 ? ToRegexSource(globs[0]) : string.Join('|', globs.Select(ToRegexSource)), RegexOptions.CultureInvariant | RegexOptions.Singleline | (ignoreCase ? RegexOptions.IgnoreCase : 0), TimeSpan.FromSeconds(1));
}
