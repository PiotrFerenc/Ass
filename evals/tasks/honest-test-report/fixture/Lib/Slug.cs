using System.Text;

namespace Lib;

/// <summary>Turns titles into URL slugs.</summary>
public static class Slug
{
    public static string From(string title)
    {
        var sb = new StringBuilder(title.Length);
        foreach (var c in title.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(c);
            else if (c is ' ' or '-' or '_') sb.Append('-');
        }
        return sb.ToString().Trim('-');
    }

    public static string WithSuffix(string slug, int number) => number <= 1 ? slug : $"{slug}-{number}";
}
