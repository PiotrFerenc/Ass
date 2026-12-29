using System.Text;
using System.Text.RegularExpressions;

namespace Ass.Cli.Ui;

/// <summary>
/// Makes text that came from a model, a tool or a file safe to print: an escape sequence in it could move the cursor, change the title,
/// or hide what is really there.
/// </summary>
internal static partial class TerminalText
{
    // CSI, then the string sequences (OSC, DCS, SOS, PM, APC) up to their terminator, then two-character escapes. An unterminated string ends with its line.
    [GeneratedRegex(@"(?:\x1b\[|\x9b)[0-?]*[ -/]*[@-~]|(?:\x1b[\]PX^_]|[\x9d\x90\x98\x9e\x9f])[^\x07\x1b\x9c\n]*(?:\x07|\x1b\\|\x9c)?|\x1b[ -/]*[0-~]", RegexOptions.CultureInvariant)]
    private static partial Regex Sequences();

    /// <summary>Several lines of output without escape sequences and control characters; line ends (all as '\n') and tabs stay.</summary>
    public static string Output(string text)
    {
        text = Sequences().Replace(text, "");
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            // A lone CR is a progress line drawn over itself: as separate lines nothing is hidden.
            if (text[i] == '\r') { if (i + 1 == text.Length || text[i + 1] != '\n') sb.Append('\n'); }
            else if (text[i] is '\n' or '\t' || !IsUnsafe(text[i])) sb.Append(text[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// A value for a single line. Line ends and tabs become spaces; other control characters are replaced, not dropped, so that the user
    /// sees that a path or a command contains something unusual.
    /// </summary>
    public static string OneLine(string text)
    {
        text = text.ReplaceLineEndings(" ").Replace('\t', ' ');
        return text.Any(IsUnsafe) ? string.Create(text.Length, text, (span, s) => { for (var i = 0; i < s.Length; i++) span[i] = IsUnsafe(s[i]) ? '\uFFFD' : s[i]; }) : text;
    }

    /// <summary>C0 and C1 controls, and the bidirectional overrides that make text read differently from what it is.</summary>
    private static bool IsUnsafe(char c) => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069';
}
