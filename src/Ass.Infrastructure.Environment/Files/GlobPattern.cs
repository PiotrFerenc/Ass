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

    public static Regex Compile(string glob, bool ignoreCase = false) =>
        new(ToRegexSource(glob), RegexOptions.CultureInvariant | RegexOptions.Singleline | (ignoreCase ? RegexOptions.IgnoreCase : 0), TimeSpan.FromSeconds(1));
}
