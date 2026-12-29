using System.Text.RegularExpressions;
using Spectre.Console;

namespace Ass.Cli.Ui;

/// <summary>
/// Colours single lines of code by the file's extension. A diff shows pieces of a file, so there is no state between lines: inside a
/// comment or string that began on an earlier line the words are coloured as code.
/// </summary>
internal sealed partial class CodeHighlighter
{
    private const string DoubleQuoted = """(?<s>"(?:\\.|[^"\\])*")""";
    private const string Quoted = """(?<s>"(?:\\.|[^"\\])*"|'(?:\\.|[^'\\])*')""";
    private const string Number = @"(?<n>\b(?:0[xX][0-9A-Fa-f_]+|0[bB][01_]+|\d[\d_]*(?:\.\d+)?(?:[eE][+-]?\d+)?)[A-Za-z]{0,3}\b)";
    private const string Word = @"(?<w>\b[A-Za-z_][A-Za-z0-9_]*\b)";
    // The last alternative is a further line of a block comment, which nearly always starts with a star and a space.
    private const string SlashComment = @"(?<c>//.*$|/\*.*?(?:\*/|$)|^\s*\*(?:[\s/].*)?$)";
    private const string HashComment = @"(?<c>(?<=^|\s)#.*$)";

    [GeneratedRegex(SlashComment + """|(?<s>[$@]*""\".*?(?:""\"|$)|\$?@\$?"(?:""|[^"])*"|'(?:\\[^']+|[^'\\])')|""" + DoubleQuoted + "|" + Number + @"|(?<k>^\s*#[a-z]+)|" + Word, RegexOptions.CultureInvariant)]
    private static partial Regex CSharpRx();
    /// <summary>Single quotes hold one character, so a Rust lifetime or a digit separator does not start a string.</summary>
    [GeneratedRegex(SlashComment + "|" + DoubleQuoted + @"|(?<s>'(?:\\[^']+|[^'\\])'|`[^`]*`)|" + Number + @"|(?<k>^\s*#[a-z]+)|" + Word, RegexOptions.CultureInvariant)]
    private static partial Regex CLikeRx();
    [GeneratedRegex(SlashComment + "|" + Quoted + "|(?<s>`[^`]*`)|" + Number + "|" + Word, RegexOptions.CultureInvariant)]
    private static partial Regex ScriptRx();
    [GeneratedRegex(HashComment + "|" + Quoted + "|" + Number + "|" + Word, RegexOptions.CultureInvariant)]
    private static partial Regex HashRx();
    [GeneratedRegex("(?<c>--.*$)|" + Quoted + "|" + Number + "|" + Word, RegexOptions.CultureInvariant)]
    private static partial Regex SqlRx();
    [GeneratedRegex(@"(?<c><!--.*?(?:-->|$))|(?<k></?[A-Za-z][\w:.-]*|/?>)|" + Quoted, RegexOptions.CultureInvariant)]
    private static partial Regex MarkupRx();
    [GeneratedRegex(@"(?<c>/\*.*?(?:\*/|$))|" + Quoted + "|" + Number, RegexOptions.CultureInvariant)]
    private static partial Regex CssRx();

    private static HashSet<string> Set(string words, StringComparer? comparer = null) => new(words.Split(' '), comparer ?? StringComparer.Ordinal);

    private static readonly HashSet<string> CSharpWords = Set("abstract as async await base bool break byte case catch char checked class const continue decimal default delegate do double " +
        "else enum event explicit extern false file finally fixed float for foreach get global goto if implicit in init int interface internal is lock long namespace new not null object operator or " +
        "out override params partial private protected public readonly record ref required return sbyte scoped sealed set short sizeof stackalloc static string struct switch this throw true try " +
        "typeof uint ulong unchecked unsafe ushort using var virtual void volatile when where while with yield");
    private static readonly HashSet<string> CLikeWords = Set("abstract as auto bool boolean break byte case catch chan char class const constexpr continue crate data def default defer delete do double " +
        "else enum export extends extern false final finally float fn for fun func go goto guard if impl implements import in inline instanceof int interface internal let long loop match mod mut " +
        "namespace new nil null nullptr object open operator override package private protected protocol pub public return select self short signed sizeof static struct super switch template this " +
        "throw throws trait true try type typedef union unsafe unsigned use using val var virtual void volatile when where while");
    private static readonly HashSet<string> ScriptWords = Set("abstract any as async await boolean break case catch class const constructor continue debugger declare default delete do echo else enum export " +
        "extends false final finally for foreach from function get if implements import in instanceof interface is keyof let namespace never new null number of private protected public readonly " +
        "return satisfies set static string super switch this throw true try type typeof undefined unknown use var void while yield");
    private static readonly HashSet<string> PythonWords = Set("and as assert async await break class continue def del elif else except False finally for from global if import in is lambda None nonlocal " +
        "not or pass raise return self True try while with yield");
    private static readonly HashSet<string> ShellWords = Set("begin break case class def do done elif else elsif end ensure esac exit export false fi for foreach function if in local module nil param require " +
        "rescue return self set then true unless until while yield");
    private static readonly HashSet<string> DataWords = Set("true false null yes no on off");
    private static readonly HashSet<string> SqlWords = Set("add all alter and as asc begin between by case check column commit constraint create cross default delete desc distinct drop else end exists " +
        "false foreign from full group having if in index inner insert into is join key left like limit not null offset on or order outer primary references returning right rollback select set table then " +
        "true union unique update values view when where with", StringComparer.OrdinalIgnoreCase);

    private readonly Regex _tokens;
    private readonly HashSet<string>? _keywords;

    private CodeHighlighter(Regex tokens, HashSet<string>? keywords = null)
    {
        _tokens = tokens;
        _keywords = keywords;
    }

    private static readonly CodeHighlighter CSharp = new(CSharpRx(), CSharpWords), CLike = new(CLikeRx(), CLikeWords), Script = new(ScriptRx(), ScriptWords),
        Python = new(HashRx(), PythonWords), Shell = new(HashRx(), ShellWords), Data = new(HashRx(), DataWords), Json = new(ScriptRx(), DataWords),
        Sql = new(SqlRx(), SqlWords), Markup = new(MarkupRx()), Css = new(CssRx());

    /// <summary>The highlighter for a file, null when its language is not known (prose stays as it is).</summary>
    public static CodeHighlighter? For(string? path) => path is null ? null : System.IO.Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".cs" or ".csx" => CSharp,
        ".c" or ".h" or ".cc" or ".cpp" or ".cxx" or ".hpp" or ".m" or ".mm" or ".java" or ".kt" or ".kts" or ".go" or ".rs" or ".swift" or ".scala" or ".proto" or ".fs" or ".fsx" => CLike,
        ".js" or ".jsx" or ".mjs" or ".cjs" or ".ts" or ".tsx" or ".mts" or ".cts" or ".php" or ".dart" or ".vue" or ".svelte" => Script,
        ".py" or ".pyi" => Python,
        ".sh" or ".bash" or ".zsh" or ".fish" or ".ps1" or ".psm1" or ".rb" => Shell,
        ".yml" or ".yaml" or ".toml" or ".ini" or ".cfg" or ".conf" or ".editorconfig" or ".gitignore" or ".env" or ".properties" => Data,
        ".json" or ".jsonc" => Json,
        ".sql" => Sql,
        ".xml" or ".html" or ".htm" or ".xaml" or ".axaml" or ".csproj" or ".fsproj" or ".vbproj" or ".props" or ".targets" or ".slnx" or ".config" or ".resx" or ".svg" or ".nuspec"
            or ".razor" or ".cshtml" => Markup,
        ".css" or ".scss" or ".less" => Css,
        _ => System.IO.Path.GetFileName(path) is "Dockerfile" or "Makefile" ? Shell : null,
    };

    /// <summary>The coloured parts of a line, in order; everything between them is ordinary text.</summary>
    public IEnumerable<(int Start, int End, Style Style)> Tokens(string code, Theme theme)
    {
        foreach (Match m in _tokens.Matches(code))
        {
            Style? style = m.Groups["c"].Success ? theme.Comment
                : m.Groups["s"].Success ? theme.StringLiteral
                : m.Groups["n"].Success ? theme.Number
                : m.Groups["k"].Success || _keywords?.Contains(m.Value) == true ? theme.Keyword : (Style?)null;
            if (style is { } s) yield return (m.Index, m.Index + m.Length, s);
        }
    }
}
